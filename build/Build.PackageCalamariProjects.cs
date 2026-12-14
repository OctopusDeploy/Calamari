using System.Collections.Concurrent;
using System.Collections.Generic;
using Calamari.Build.Utilities;
using Nuke.Common.ProjectModel;

namespace Calamari.Build;

public partial class Build
{
    List<CalamariPackageMetadata> PackagesToPublish = new();
    List<Project> CalamariProjects = new();

    // We only test on a subset of the published runtimes, so only build .Test projects for those runtimes
    static readonly HashSet<string> TestedRuntimes = ["win-x64", "linux-x64", "linux-arm64"];

    Target GetCalamariFlavourProjectsToPublish =>
        d =>
            d.DependsOn(RestoreSolution)
             .Executes(() =>
                       {
                           var projectNames = GetCalamariFlavours();

                           // Calamari.Scripting is a library that other calamari flavours depend on; not a flavour on its own right.
                           // Unlike other *Calamari* tests, we would still want to produce Calamari.Scripting.Zip and its tests, like its flavours.
                           //We put this at the front of the list so they build in the correct order?
                           projectNames = [.. projectNames, "Calamari.Scripting"];

                           //its assumed each project has a corresponding test project
                           var testProjectNames = projectNames.Select(f => $"{f}.Tests");
                           var allProjectNames = projectNames.Concat(testProjectNames).ToHashSet();

                           var calamariProjects = Solution.Projects
                                                          .Where(project => allProjectNames.Contains(project.Name))
                                                          .ToList();

                           CalamariProjects = calamariProjects;

                           //all packages are cross-platform
                           var packages = calamariProjects
                                          .SelectMany(project => GetRuntimeIdentifiers(project)
                                                          .Where(rid => !project.Name.EndsWith(".Tests") || TestedRuntimes.Contains(rid))
                                                          .Select(rid =>
                                                                  {
                                                                      //we are making the bold assumption all projects only have a single target framework
                                                                      var framework = project.GetTargetFrameworks()?.Single() ?? Frameworks.Net100;
                                                                      return new CalamariPackageMetadata(project, framework, rid);
                                                                  }))
                                          .ToList();

                           PackagesToPublish = packages;

                           Log.Information("Packages to publish:");
                           foreach (var calamariPackageMetadata in packages)
                           {
                               Log.Information("Project: {Project}, Framework: {Framework}, Arch: {Architecture}", calamariPackageMetadata.Project.Name, calamariPackageMetadata.Framework, calamariPackageMetadata.Architecture);
                           }
                       });

    Target BuildCalamariProjects =>
        d =>
            d.DependsOn(GetCalamariFlavourProjectsToPublish)
             .Executes(() =>
                       {
                           // Build the solution once without a RID. Per-RID self-contained
                           // compilation happens in the publish step.
                           DotNetBuild(s =>
                                           s.SetProjectFile(Solution)
                                            .SetConfiguration(Configuration)
                                            .SetVersion(NugetVersion.Value)
                                            .SetInformationalVersion(OctoVersionInfo.Value?.InformationalVersion)
                                            .SetVerbosity(BuildVerbosity)
                                            .EnableNoRestore());
                       });

    Target PublishCalamariProjects =>
        d =>
            d.DependsOn(GetCalamariFlavourProjectsToPublish)
             .Executes(async () =>
                       {
                           var outputPaths = new ConcurrentBag<AbsolutePath?>();

                           //just do them all in sequence
                           foreach (var package in PackagesToPublish)
                           {
                               var outputPath = await PublishPackageAsync(package);
                               outputPaths.Add(outputPath);
                           }

                           // Parallel across RIDs, sequential within each RID.
                           // --no-restore prevents project.assets.json contention.
                           // Sequential within RID avoids Unzip post-build target contention.
                           // Log.Information("Publishing projects...");
                           // var ridTasks = PackagesToPublish
                           //                .GroupBy(p => p.Architecture)
                           //                .Select(async ridGroup =>
                           //                        {
                           //                            foreach (var package in ridGroup)
                           //                            {
                           //                                var outputPath = await PublishPackageAsync(package);
                           //                                outputPaths.Add(outputPath);
                           //                            }
                           //                        });
                           //
                           // await Task.WhenAll(ridTasks);

                           // Publish the standalone docker-credential-octopus (a single self-contained,
                           // trimmed binary) and drop it straight into Calamari's folder. Its name is unique,
                           // so it doesn't collide with any Calamari file; the downloader adds the Calamari
                           // folder to PATH so Docker can invoke it, and it gets signed with Calamari's binaries.
                           var calamariProject = Solution.AllProjects.FirstOrDefault(p => p.Name == "Calamari")
                                                 ?? throw new InvalidOperationException("Could not find the 'Calamari' project.");
                           var helperProject = Solution.AllProjects.FirstOrDefault(p => p.Name == "Calamari.DockerCredentialHelper")
                                               ?? throw new InvalidOperationException("Could not find the 'Calamari.DockerCredentialHelper' project.");
                           foreach (var rid in GetRuntimeIdentifiers(calamariProject))
                           {
                               var stagingDirectory = KnownPaths.PublishDirectory / "Calamari.DockerCredentialHelper" / rid;
                               Log.Information("Publishing docker-credential-octopus for {Rid}", rid);
                               // Trimming / single-file / invariant-globalization are applied here (not in the
                               // csproj) so they don't leak into how Calamari.Tests consumes the project reference.
                               DotNetPublish(s => s
                                                  .SetConfiguration(Configuration)
                                                  .SetProject(helperProject)
                                                  .SetFramework(Frameworks.Net100)
                                                  .SetRuntime(rid)
                                                  .SetVersion(NugetVersion.Value)
                                                  .SetInformationalVersion(OctoVersionInfo.Value?.InformationalVersion)
                                                  .EnableSelfContained()
                                                  .EnablePublishSingleFile()
                                                  .EnablePublishTrimmed()
                                                  .SetOutput(stagingDirectory));

                               var calamariRidDirectory = (KnownPaths.PublishDirectory / "Calamari" / rid).ToString();
                               foreach (var helperFile in Directory.GetFiles(stagingDirectory.ToString(), "docker-credential-octopus*"))
                                   File.Copy(helperFile, Path.Combine(calamariRidDirectory, Path.GetFileName(helperFile)), overwrite: true);

                               stagingDirectory.DeleteDirectory();
                           }

                           // Sign and compress tasks
                           Log.Information("Signing published binaries...");
                           var signTasks = outputPaths
                                           .Where(output => output != null && !output.ToString().Contains("Tests"))
                                           .Select(output => Task.Run(async () => await SignDirectory(output!)))
                                           .ToList();

                           await Task.WhenAll(signTasks);

                           Log.Information("Compressing published projects...");
                           var compressTasks = CalamariProjects.Select(async proj => await CompressCalamariProject(proj));
                           await Task.WhenAll(compressTasks);
                       });

    async Task<AbsolutePath?> PublishPackageAsync(CalamariPackageMetadata calamariPackageMetadata)
    {
        Log.Information("Publishing {ProjectName} for framework '{Framework}' and arch '{Architecture}'", calamariPackageMetadata.Project.Name, calamariPackageMetadata.Framework, calamariPackageMetadata.Architecture);

        var project = calamariPackageMetadata.Project;
        var outputDirectory = KnownPaths.PublishDirectory / project.Name / calamariPackageMetadata.Architecture;

        await Task.Run(() =>
                           DotNetPublish(s =>
                                             s.SetConfiguration(Configuration)
                                              .SetProject(project)
                                              .SetFramework(calamariPackageMetadata.Framework)
                                              .SetRuntime(calamariPackageMetadata.Architecture)
                                              .SetVersion(NugetVersion.Value)
                                              .SetInformationalVersion(OctoVersionInfo.Value?.InformationalVersion)
                                              .SetVerbosity(BuildVerbosity)
                                              .EnableSelfContained()
                                              .SetOutput(outputDirectory)));

        File.Copy(KnownPaths.RootDirectory / "global.json", outputDirectory / "global.json");

        return outputDirectory;
    }

    async Task CompressCalamariProject(Project project)
    {
        Log.Information($"Compressing Calamari flavour {KnownPaths.PublishDirectory}/{project.Name}");
        var compressionSource = KnownPaths.PublishDirectory / project.Name;
        if (!Directory.Exists(compressionSource))
        {
            Log.Information($"Skipping compression for {project.Name} since nothing was built");
            return;
        }

        await Task.Run(() => compressionSource.CompressTo($"{KnownPaths.ArtifactsDirectory / project.Name}.zip"));
    }
}