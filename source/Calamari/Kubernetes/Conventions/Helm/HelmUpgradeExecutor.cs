using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Calamari.Common.Commands;
using Calamari.Common.Features.Packages;
using Calamari.Common.FeatureToggles;
using Calamari.Common.Plumbing.FileSystem;
using Calamari.Common.Plumbing.Logging;
using Calamari.Common.Plumbing.Variables;
using Calamari.Kubernetes.Commands.Executors;
using Calamari.Kubernetes.Helm;
using Calamari.Kubernetes.Integration;
using Calamari.Util;
using Newtonsoft.Json;

namespace Calamari.Kubernetes.Conventions.Helm
{
    public class HelmUpgradeExecutor
    {
        readonly ILog log;
        readonly ICalamariFileSystem fileSystem;
        readonly HelmTemplateValueSourcesParser templateValueSourcesParser;
        readonly HelmCli helmCli;
        readonly IKubernetesManifestNamespaceResolver namespaceResolver;
        readonly IManifestReporter manifestReporter;

        public HelmUpgradeExecutor(ILog log,
                                   ICalamariFileSystem fileSystem,
                                   HelmTemplateValueSourcesParser templateValueSourcesParser,
                                   HelmCli helmCli,
                                   IKubernetesManifestNamespaceResolver namespaceResolver,
                                   IManifestReporter manifestReporter = null)
        {
            this.log = log;
            this.fileSystem = fileSystem;
            this.templateValueSourcesParser = templateValueSourcesParser;
            this.helmCli = helmCli;
            this.namespaceResolver = namespaceResolver;
            this.manifestReporter = manifestReporter;
        }

        public void ExecuteHelmUpgrade(RunningDeployment deployment,
                                       string releaseName,
                                       int newRevisionNumber,
                                       CancellationTokenSource installCompletedCts,
                                       CancellationTokenSource installErrorCts)
        {
            string packagePath;
            List<string> args;
            try
            {
                packagePath = GetChartLocation(deployment);
                args = GetUpgradeCommandArgs(deployment);
            }
            catch
            {
                //if there is any exception, throw the error cancel
                installErrorCts.Cancel();
                throw;
            }

            var result = helmCli.Upgrade(releaseName, packagePath, args);

            if (result.ExitCode != 0)
            {
                installErrorCts.Cancel();
                throw new CommandException($"Helm Upgrade returned non-zero exit code: {result.ExitCode}. Deployment terminated.");
            }

            if (result.HasErrors && deployment.Variables.GetFlag(Deployment.SpecialVariables.Action.FailScriptOnErrorOutput))
            {
                installErrorCts.Cancel();
                throw new CommandException("Helm Upgrade returned zero exit code but had error output. Deployment terminated.");
            }

            if (OctopusFeatureToggles.ArgoRolloutsSupportFeatureToggle.IsEnabled(deployment.Variables))
            {
                ReportManifestAndSetAppliedResources(deployment, releaseName, newRevisionNumber);
            }

            installCompletedCts.Cancel();
        }

        void ReportManifestAndSetAppliedResources(RunningDeployment deployment, string releaseName, int revisionNumber)
        {
            string manifest;
            try
            {
                manifest = helmCli.GetManifest(releaseName, revisionNumber);
            }
            catch (Exception ex)
            {
                log.Warn($"Failed to get manifest for {releaseName} revision {revisionNumber}: {ex.Message}");
                return;
            }

            if (string.IsNullOrWhiteSpace(manifest))
            {
                log.Verbose($"Helm manifest for {releaseName} revision {revisionNumber} is empty, skipping applied resources output variable.");
                return;
            }

            //Manifest reporting normally happens inside HelmManifestAndStatusReporter, which is
            //skipped on this path; emit it inline so the UI still gets the applied manifest.
            manifestReporter?.ReportManifestApplied(manifest);

            var resources = ManifestParser.GetResourcesFromManifest(manifest, namespaceResolver, deployment.Variables, log);
            AppliedResourcesOutputHelper.SetAppliedResourcesOutputVariable(log, deployment, resources);
        }

        // Checks for a stuck pending release and recovers by uninstalling or rolling back.
        // Returns the correct newRevisionNumber to use for the upgrade.
        public int RecoverFromPendingRelease(RunningDeployment deployment, string releaseName, string status, int expectedRevisionNumber)
        {
            var normalisedStatus = status?.ToLowerInvariant();
            var isUninstallRecovery = normalisedStatus == "pending-install" || normalisedStatus == "uninstalling";
            var isRollbackRecovery = normalisedStatus == "pending-upgrade" || normalisedStatus == "pending-rollback";

            if (!isUninstallRecovery && !isRollbackRecovery)
                return expectedRevisionNumber;

            if (!deployment.Variables.GetFlag(SpecialVariables.Helm.RecoverPendingRelease, true))
                throw new CommandException($"Release {releaseName} is stuck in {status} state, likely from a cancelled deployment, and automatic recovery is disabled by {SpecialVariables.Helm.RecoverPendingRelease}. "
                                           + "Recover the release manually (for example with `helm rollback` or `helm uninstall`) before deploying again.");

            if (isUninstallRecovery)
            {
                log.Warn($"Release {releaseName} is stuck in {status} state, likely from a cancelled first install or uninstall. Uninstalling to recover...");
                var uninstallResult = helmCli.Uninstall(releaseName);
                if (uninstallResult.ExitCode != 0)
                    throw new CommandException($"Failed to recover release {releaseName} from {status} state: helm uninstall returned non-zero exit code {uninstallResult.ExitCode}.");

                // Uninstall resets the revision number
                return 1;
            }

            // Helm only marks the previous release superseded once an upgrade or rollback succeeds,
            // so while stuck pending the last good release is still the one marked deployed.
            var lastDeployedRevision = helmCli.GetReleaseHistory(releaseName)
                                              .Where(h => string.Equals(h.Status, "deployed", StringComparison.OrdinalIgnoreCase))
                                              .Select(h => (int?)h.Revision)
                                              .Max();

            if (lastDeployedRevision == null)
                throw new CommandException($"Release {releaseName} is stuck in {status} state, likely from a cancelled deployment, but has no deployed revision to roll back to. "
                                           + "Recover the release manually (for example with `helm rollback <revision>` or `helm uninstall`) before deploying again.");

            log.Warn($"Release {releaseName} is stuck in {status} state, likely from a cancelled deployment. Rolling back to last deployed revision {lastDeployedRevision} to recover...");
            var rollbackResult = helmCli.Rollback(releaseName, lastDeployedRevision.Value);
            if (rollbackResult.ExitCode != 0)
                throw new CommandException($"Failed to recover release {releaseName} from {status} state: helm rollback to revision {lastDeployedRevision} returned non-zero exit code {rollbackResult.ExitCode}.");

            // Rollback creates a new revision, so the subsequent upgrade will be one higher than expected.
            return expectedRevisionNumber + 1;
        }

        List<string> GetUpgradeCommandArgs(RunningDeployment deployment)
        {
            var args = new List<string>();

            AssertSupportedHelmVersion();

            SetResetValuesParameter(deployment, args);
            SetTimeoutParameter(deployment, args);
            SetValuesParameters(deployment, args);
            var hasAdditionalArgs = SetAdditionalArguments(deployment, args);

            //Adjust args based on KOS. When ArgoRollouts support is enabled, status checking moves
            //to a separate verification action, so we don't force --wait on the deploy step.
            if (deployment.Variables.GetFlag(SpecialVariables.ResourceStatusCheck)
                && !OctopusFeatureToggles.ArgoRolloutsSupportFeatureToggle.IsEnabled(deployment.Variables))
            {
                AddKOSArgs(deployment.Variables, hasAdditionalArgs, args);
            }

            return args;
        }

        static void AddKOSArgs(IVariables variables, bool hasAdditionalArgs, List<string> args)
        {
            var additionalArgs = string.Empty;
            if (hasAdditionalArgs)
            {
                //the additional args are always the last in the list
                additionalArgs = args.Last();
            }

            //if wait for jobs is enabled in KOS and the helm flag is not set by the user, set it
            var waitForJobs = variables.GetFlag(SpecialVariables.WaitForJobs);
            if (!additionalArgs.Contains("--wait-for-jobs") && waitForJobs)
            {
                additionalArgs = $"{additionalArgs} --wait-for-jobs";
            }

            //if wait or atomic is not set, we need it for KOS, so just set wait
            //atomic is a superset of wait
            //--wait-for-jobs doesn't imply --wait
            if (!Regex.IsMatch(additionalArgs, "--wait(?!-)") && !additionalArgs.Contains("--atomic") && !additionalArgs.Contains("--rollback-on-failure"))
            {
                additionalArgs = $"{additionalArgs} --wait";
            }

            //update or add the additional args
            if (hasAdditionalArgs)
            {
                args[^1] = additionalArgs;
            }
            else
            {
                args.Add(additionalArgs.Trim());
            }
        }

        string GetChartLocation(RunningDeployment deployment)
        {
            var installDir = deployment.Variables.Get(PackageVariables.Output.InstallationDirectoryPath);

            var chartDirectoryVariable = deployment.Variables.Get(SpecialVariables.Helm.ChartDirectory);

            // Try the specific chart directory if the variable has been set
            if (!string.IsNullOrEmpty(chartDirectoryVariable))
            {
                log.Verbose($"Attempting to find chart using configured directory '{chartDirectoryVariable}'");

                var chartDirectory = Path.Combine(installDir, chartDirectoryVariable);
                if (fileSystem.DirectoryExists(chartDirectory) && fileSystem.FileExists(Path.Combine(chartDirectory, "Chart.yaml")))
                {
                    log.Verbose($"Using chart found in configured directory '{chartDirectory}'");
                    return chartDirectory;
                }

                throw new CommandException($"Chart was not found in '{chartDirectoryVariable}'");
            }

            // Try the root directory
            log.Verbose($"Attempting to find chart in root of package installation directory '{installDir}'");

            if (fileSystem.FileExists(Path.Combine(installDir, "Chart.yaml")))
            {
                log.Verbose($"Using chart found at root of package installation directory '{installDir}'");
                return installDir;
            }

            var packageId = deployment.Variables.Get(PackageVariables.IndexedPackageId(string.Empty));

            if (!string.IsNullOrEmpty(packageId))
            {
                log.Verbose($"Attempting to find chart in directory based on package id '{packageId}'");

                // Try the directory that matches the package id
                var packageIdPath = Path.Combine(installDir, packageId);
                if (fileSystem.DirectoryExists(packageIdPath) && fileSystem.FileExists(Path.Combine(packageIdPath, "Chart.yaml")))
                {
                    log.Verbose($"Using chart found in directory based on package id '{packageIdPath}'");
                    return packageIdPath;
                }
            }

            /*
             * Although conventions suggests that the directory inside the helm archive matches the package ID, this
             * can not be assumed. If the standard locations above failed to locate the Chart.yaml file, loop over
             * all subdirectories to try and find the file.
             */
            log.Verbose($"Attempting to find chart in sub-directories of package");

            foreach (var dir in fileSystem.EnumerateDirectories(installDir))
            {
                if (fileSystem.FileExists(Path.Combine(dir, "Chart.yaml")))
                {
                    log.Verbose($"Using chart found in sub-directory '{dir}'");
                    return dir;
                }
            }

            // Nothing worked
            throw new CommandException($"Unexpected error. Chart.yaml was not found in any directories inside '{installDir}'");
        }

        static void SetResetValuesParameter(RunningDeployment deployment, List<string> args)
        {
            if (deployment.Variables.GetFlag(SpecialVariables.Helm.ResetValues, true))
            {
                args.Add("--reset-values");
            }
        }

        void SetValuesParameters(RunningDeployment deployment, List<string> args)
        {
            SetOrderedTemplateValues(deployment, args);

            //We leave the remaining values here as the users may not have migrated to the new structure
            foreach (var additionalValuesFile in AdditionalValuesFiles(deployment))
            {
                args.Add($"--values \"{additionalValuesFile}\"");
            }

            if (TryAddRawValuesYaml(deployment, out var rawValuesFile))
            {
                args.Add($"--values \"{rawValuesFile}\"");
            }

            if (TryGenerateVariablesFile(deployment, out var valuesFile))
            {
                args.Add($"--values \"{valuesFile}\"");
            }
        }

        bool TryAddRawValuesYaml(RunningDeployment deployment, out string fileName)
        {
            fileName = null;
            var yaml = deployment.Variables.Get(SpecialVariables.Helm.YamlValues);

            fileName = InlineYamlValuesFileWriter.WriteToFile(deployment, fileSystem, yaml);

            return fileName != null;
        }

        bool TryGenerateVariablesFile(RunningDeployment deployment, out string fileName)
        {
            fileName = null;
            var variables = deployment.Variables.Get(SpecialVariables.Helm.KeyValues, "{}");
            var values = JsonConvert.DeserializeObject<Dictionary<string, object>>(variables);

            fileName = KeyValuesValuesFileWriter.WriteToFile(deployment, fileSystem, values);

            return fileName != null;
        }

        void SetOrderedTemplateValues(RunningDeployment deployment, List<string> args)
        {
            var filenames = templateValueSourcesParser.ParseAndWriteTemplateValuesFilesFromAllSources(deployment);

            foreach (var filename in filenames)
            {
                args.Add($"--values \"{filename}\"");
            }
        }

        static bool SetAdditionalArguments(RunningDeployment deployment, List<string> args)
        {
            var additionalArguments = deployment.Variables.Get(SpecialVariables.Helm.AdditionalArguments);

            if (!string.IsNullOrWhiteSpace(additionalArguments))
            {
                args.Add(additionalArguments);
                return true;
            }

            return false;
        }

        static void SetTimeoutParameter(RunningDeployment deployment, List<string> args)
        {
            if (!deployment.Variables.IsSet(SpecialVariables.Helm.Timeout)) return;

            var timeout = deployment.Variables.Get(SpecialVariables.Helm.Timeout);

            if (!GoDurationParser.ValidateDuration(timeout))
            {
                throw new CommandException($"Timeout period is not a valid duration: {timeout}");
            }

            args.Add($"--timeout \"{timeout}\"");
        }

        IEnumerable<string> AdditionalValuesFiles(RunningDeployment deployment)
        {
            var variables = deployment.Variables;
            var packageReferenceNames = variables.GetIndexes(PackageVariables.PackageCollection);

            List<string> files = new List<string>();
            List<string> errors = new List<string>();

            foreach (var packageReferenceName in packageReferenceNames)
            {
                var sanitizedPackageReferenceName = PackageName.ExtractPackageNameFromPathedPackageId(fileSystem.RemoveInvalidFileNameChars(packageReferenceName));
                var valuesPaths = variables.GetPaths(SpecialVariables.Helm.Packages.ValuesFilePath(sanitizedPackageReferenceName));
                foreach (var valuePath in valuesPaths)
                {
                    var packageId = PackageName.ExtractPackageNameFromPathedPackageId(variables.Get(PackageVariables.IndexedPackageId(packageReferenceName)));
                    var version = variables.Get(PackageVariables.IndexedPackageVersion(packageReferenceName));
                    var relativePath = Path.Combine(sanitizedPackageReferenceName, valuePath);
                    var currentFiles = fileSystem.EnumerateFilesWithGlob(deployment.CurrentDirectory, relativePath).ToList();

                    if (!currentFiles.Any() && string.IsNullOrEmpty(packageReferenceName)) // Chart archives have chart name root directory
                    {
                        log.Verbose($"Unable to find values files at path `{valuePath}`. Chart package contains root directory with chart name, so looking for values in there.");
                        var chartRelativePath = Path.Combine(packageId, relativePath);
                        currentFiles = fileSystem.EnumerateFilesWithGlob(deployment.CurrentDirectory, chartRelativePath).ToList();
                    }

                    if (!currentFiles.Any())
                    {
                        errors.Add($"Unable to find file `{valuePath}` for package {packageId} v{version}");
                    }

                    foreach (var file in currentFiles)
                    {
                        var relative = file.Substring(Path.Combine(deployment.CurrentDirectory, sanitizedPackageReferenceName).Length);
                        log.Info($"Including values file `{relative}` from package {packageId} v{version}");
                        files.Add(file);
                    }
                }
            }

            if (!files.Any() && errors.Any())
            {
                throw new CommandException(string.Join(Environment.NewLine, errors));
            }

            return files;
        }

        void AssertSupportedHelmVersion()
        {
            var (exitCode, infoOutput) = helmCli.GetExecutableVersion();
            if (exitCode != 0)
            {
                log.Warn("Unable to retrieve the Helm tool version");
                return;
            }

            var majorVersion = HelmVersionParser.ParseMajorVersion(infoOutput);
            if (!majorVersion.HasValue)
            {
                log.Warn("Unable to parse the Helm tool version text: " + infoOutput);
            }
            else if (majorVersion.Value < 3)
            {
                throw new CommandException("Helm V2 is no longer supported. Please migrate to Helm V3 or later.");
            }
        }
    }
}
