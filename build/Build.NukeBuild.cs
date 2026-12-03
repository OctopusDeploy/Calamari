using Calamari.Build.Utilities;

namespace Calamari.Build;

public partial class Build
{
    Target PublishNukeBuild =>
        d =>
            d.Executes(() =>
                       {
                           // Only publish for runtimes the CI test configurations actually run on
                           foreach (var runtime in TestedRuntimes)
                           {
                               var nukeBuildOutputDirectory = KnownPaths.BuildDirectory / "outputs" / runtime / "nukebuild";
                               nukeBuildOutputDirectory.CreateOrCleanDirectory();

                               DotNetPublish(p => p
                                                  .SetProject(KnownPaths.RootDirectory / "build" / "_build.csproj")
                                                  .SetConfiguration(Configuration)
                                                  .SetRuntime(runtime)
                                                  .SetVersion(NugetVersion.Value)
                                                  .SetInformationalVersion(OctoVersionInfo.Value?.InformationalVersion)
                                                  .SetVerbosity(BuildVerbosity)
                                                  .EnableSelfContained());

                               Ci.ZipFolderAndUploadArtifact(nukeBuildOutputDirectory, KnownPaths.ArtifactsDirectory / $"nukebuild.{runtime}.zip");
                           }
                       });
}