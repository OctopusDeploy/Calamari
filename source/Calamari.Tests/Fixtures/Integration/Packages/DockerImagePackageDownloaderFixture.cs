using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Calamari.Common.Commands;
using Calamari.Common.Features.Processes;
using Calamari.Common.Features.Scripting;
using Calamari.Common.Features.Scripting.DotnetScript;
using Calamari.Common.Plumbing.FileSystem;
using Calamari.Common.Plumbing.Logging;
using Calamari.Common.Plumbing.Variables;
using Calamari.Integration.Packages.Download;
using Calamari.Testing;
using Calamari.Testing.Helpers;
using Calamari.Testing.Requirements;
using Calamari.Tests.Helpers;
using FluentAssertions;
using NSubstitute;
using NUnit.Framework;
using Octopus.Versioning.Semver;

namespace Calamari.Tests.Fixtures.Integration.Packages
{
    [TestFixture]
    public class DockerImagePackageDownloaderFixture
    {
        string authFeedUri; 
        string feedUsername; 
        string feedPassword; 
        string dockerHubFeedUri; 
        string dockerTestUsername; 
        string dockerTestPassword;  
        static readonly CancellationTokenSource CancellationTokenSource = new CancellationTokenSource();
        readonly CancellationToken cancellationToken = CancellationTokenSource.Token;

        [OneTimeSetUp]
        public async Task TestFixtureSetUp()
        {
            authFeedUri = await ExternalVariables.Get(ExternalVariable.ArtifactoryDockerUrl, cancellationToken);
            feedUsername = await ExternalVariables.Get(ExternalVariable.ArtifactoryUsername, cancellationToken);
            feedPassword = await ExternalVariables.Get(ExternalVariable.ArtifactoryPassword, cancellationToken);
            dockerHubFeedUri = await ExternalVariables.Get(ExternalVariable.DockerHubOrgAccessUrl, cancellationToken);
            dockerTestUsername = await ExternalVariables.Get(ExternalVariable.DockerHubOrgAccessUsername, cancellationToken);
            dockerTestPassword = await ExternalVariables.Get(ExternalVariable.DockerHubOrgAccessToken, cancellationToken);
        }

        [OneTimeTearDown]
        public void TestFixtureTearDown()
        {
            Environment.SetEnvironmentVariable("TentacleHome", null);
        }

        [Test]
        [RequiresDockerInstalled]
        public void PackageWithoutCredentials_Loads()
        {
            var downloader = GetDownloader();
            var pkg = downloader.DownloadPackage("alpine",
                new SemanticVersion("3.6.5"), "docker-feed",
                new Uri(dockerHubFeedUri), null, null, true, 1,
                TimeSpan.FromSeconds(3));

            Assert.AreEqual("alpine", pkg.PackageId);
            Assert.AreEqual(new SemanticVersion("3.6.5"), pkg.Version);
            Assert.AreEqual(string.Empty, pkg.FullFilePath);
        }

        [Test]
        [RequiresDockerInstalled]
        public void DockerHubWithCredentials_Loads()
        {
            const string privateImage = "octopustestaccount/octopetshop-productservice";
            var version =  new SemanticVersion("13.0");

            var downloader = GetDownloader();
            var pkg = downloader.DownloadPackage(privateImage,
                version,
                "docker-feed",
                new Uri(dockerHubFeedUri),
                dockerTestUsername, 
                dockerTestPassword,
                true,
                1,
                TimeSpan.FromSeconds(3));

            Assert.AreEqual(privateImage, pkg.PackageId);
            Assert.AreEqual(version, pkg.Version);
            Assert.AreEqual(string.Empty, pkg.FullFilePath);
        }

        [Test]
        [RequiresDockerInstalled]
        public void PackageWithCredentials_Loads()
        {
            var downloader = GetDownloader();
            var pkg = downloader.DownloadPackage("octopus-echo",
                new SemanticVersion("1.1"),
                "docker-feed",
                new Uri(authFeedUri),
                feedUsername,feedPassword,
                true, 1,
                TimeSpan.FromSeconds(3));

            Assert.AreEqual("octopus-echo", pkg.PackageId);
            Assert.AreEqual(new SemanticVersion("1.1"), pkg.Version);
            Assert.AreEqual(string.Empty, pkg.FullFilePath);
        }

        [Test]
        [RequiresDockerInstalled]
        public void PackageWithWrongCredentials_FailsWithRetry()
        {
            var memoryLog = new InMemoryLog();
            var downloader = GetDownloader(memoryLog);
            RemoveCachedImage($"{new Uri(authFeedUri).Authority}/octopus-echo", "1.1");

            var exception = Assert.Throws<CommandException>(() => downloader.DownloadPackage("octopus-echo",
                new SemanticVersion("1.1"), "docker-feed",
                new Uri(authFeedUri),
                "Nonexistantuser", "SuperDooper",
                true, 
                //we don't want to perform too many of these otherwise jfrog / artifactory gets sad at us
                2,
                TimeSpan.FromSeconds(5)));
            
            StringAssert.Contains("Unable to log in Docker registry", exception.Message);
            memoryLog.Messages
                     .Where(msg => msg.Level == InMemoryLog.Level.Verbose)
                     .Where(msg => msg.FormattedMessage.Contains("before attempting the download from the external feed again"))
                     .Should()
                     .HaveCount(2);
        }

        [Test]
        [RequiresDockerInstalled]
        public void CachedPackage_WhenRegistryIsUnreachable_UsesLocalImage()
        {
            const string unreachableFeedUri = "http://localhost:1";
            PreCacheImage("alpine", "3.6.5", dockerHubFeedUri, dockerTestUsername, dockerTestPassword);
            SilentProcessRunner.ExecuteCommand("docker", "tag alpine:3.6.5 localhost:1/alpine:3.6.5", ".", new Dictionary<string, string>(), _ => { }, _ => { });

            try
            {
                var log = new InMemoryLog();
                var pkg = GetDownloader(log).DownloadPackage("alpine", new SemanticVersion("3.6.5"), "docker-feed", new Uri(unreachableFeedUri), null, null, true, 1, TimeSpan.FromSeconds(1));

                pkg.PackageId.Should().Be("alpine");
                pkg.Hash.Should().NotBeNullOrEmpty();
                log.MessagesWarnFormatted.Should().Contain(m => m.Contains("Using the docker image 'localhost:1/alpine:3.6.5' already on this machine"));
            }
            finally
            {
                RemoveCachedImage("localhost:1/alpine", "3.6.5");
            }
        }

        [Test]
        [RequiresDockerInstalled]
        [TestCase("octopusdeploy/kubernetes-agent-tools-base", "1.33")]
        [TestCase("alpine", "3.6.5")]
        public void CachedDockerHubPackage_DoesNotGenerateImageNotCachedMessage(string image, string tag)
        {
            PreCacheImage(image, tag, dockerHubFeedUri, dockerTestUsername, dockerTestPassword);
            
            var log = new InMemoryLog();
            var downloader = GetDownloader(log);
            downloader.DownloadPackage(image, 
                                       new SemanticVersion(tag), 
                                       "docker-feed", 
                                       new Uri(dockerHubFeedUri), 
                                       dockerTestUsername, 
                                       dockerTestPassword, 
                                       true, 
                                       1, 
                                       TimeSpan.FromSeconds(3));

            Assert.False(log.Messages.Any(m => m.FormattedMessage.Contains($"The docker image '{image}:{tag}' may not be cached")));
        }
        
        [Test]
        [RequiresDockerInstalled]
        public void CachedNonDockerHubPackage_DoesNotGenerateImageNotCachedMessage()
        {
            const string image = "octopus-echo";
            const string tag = "1.1";
            var log = new InMemoryLog();
            var downloader = GetDownloader(log);

            PreCacheImage(image, tag, authFeedUri, feedUsername, feedPassword);
            
            downloader.DownloadPackage(image, 
                                       new SemanticVersion(tag), 
                                       "docker-feed", 
                                       new Uri(authFeedUri), 
                                       feedUsername,
                                       feedPassword,  
                                       true, 
                                       1, 
                                       TimeSpan.FromSeconds(3));

            Assert.False(log.Messages.Any(m => m.FormattedMessage.Contains($"The docker image '{image}:{tag}' may not be cached")));
        }
        
        [Test]
        [RequiresDockerInstalled]
        [TestCase("octopusdeploy/kubernetes-agent-tools-base", "1.33")]
        [TestCase("alpine", "3.6.5")]
        public void NotCachedDockerHubPackage_GeneratesImageNotCachedMessage(string image, string tag)
        {
            var log = new InMemoryLog();
            var downloader = GetDownloader(log);
            
            RemoveCachedImage(image, tag);

            downloader.DownloadPackage(image, 
                                       new SemanticVersion(tag), 
                                       "docker-feed", 
                                       new Uri(dockerHubFeedUri), 
                                       dockerTestUsername, 
                                       dockerTestPassword, 
                                       true, 
                                       1, 
                                       TimeSpan.FromSeconds(3));

            Assert.True(log.Messages.Any(m => m.FormattedMessage.Contains($"The docker image '{image}:{tag}' may not be cached")));
        }
        
        [Test]
        [RequiresDockerInstalled]
        public void NotCachedNonDockerHubPackage_GeneratesImageNotCachedMessage()
        {
            const string image = "octopus-echo";
            const string tag = "1.1";
            var feed = new Uri(authFeedUri);
            var imageFullName = $"{feed.Authority}/{image}";
            var log = new InMemoryLog();
            var downloader = GetDownloader(log);
            
            RemoveCachedImage(imageFullName, tag);

            downloader.DownloadPackage(image, 
                                       new SemanticVersion(tag), 
                                       "docker-feed", 
                                       feed, 
                                       feedUsername, 
                                       feedPassword, 
                                       true, 
                                       1, 
                                       TimeSpan.FromSeconds(3));

            Assert.True(log.Messages.Any(m => m.FormattedMessage.Contains($"The docker image '{imageFullName}:{tag}' may not be cached")));
        }

        [Test]
        [RequiresDockerInstalled]
        public void AfterCreatingDockerConfigFile_ShouldRemoveIt()
        {
            // Arrange
            var log = new InMemoryLog();
            var downloader = GetDownloader(log);

            var dockerConfigPath = "./octo-docker-configs";
            var configFilePath = Path.Combine(dockerConfigPath, "config.json");

            // Ensure config directory doesn't exist before test
            if (Directory.Exists(dockerConfigPath))
            {
                Directory.Delete(dockerConfigPath, true);
            }

            // Act
            var pkg = downloader.DownloadPackage("octopustestaccount/octopetshop-productservice",
                new SemanticVersion("13.0"), "docker-feed",
                new Uri(dockerHubFeedUri), dockerTestUsername, dockerTestPassword, true, 1,
                TimeSpan.FromSeconds(10));

            // Assert
            pkg.Should().NotBeNull();

            // Verify that the config file was cleaned up (should not exist after download)
            File.Exists(configFilePath).Should().BeFalse("Config file should be removed after use");
            Directory.Exists(dockerConfigPath).Should().BeFalse("Config directory should be removed after use");
        }

        static void PreCacheImage(string packageId, string tag, string feedUri, string username, string password)
        {
            GetDownloader(new SilentLog()).DownloadPackage(packageId, 
                                                           new SemanticVersion(tag), 
                                                           "docker-feed", 
                                                           new Uri(feedUri), 
                                                           username, 
                                                           password, 
                                                           true, 
                                                           1, 
                                                           TimeSpan.FromSeconds(3));
        }

        static void RemoveCachedImage(string image, string tag)
        {
            SilentProcessRunner.ExecuteCommand("docker", 
                                               $"rmi {image}:{tag}",
                                               ".", 
                                               new Dictionary<string, string>(),
                                               (output) => { },
                                               (error) => { });
        }

        static DockerImagePackageDownloader GetDownloader()
        {
            return GetDownloader(ConsoleLog.Instance);
        }

        static DockerImagePackageDownloader GetDownloader(ILog log)
        {
            return new DockerImagePackageDownloader(new ScriptEngine(Enumerable.Empty<IScriptWrapper>(), log), CalamariPhysicalFileSystem.GetPhysicalFileSystem(), new CalamariVariables(), log, new FeedLoginDetailsProviderFactory());
        }
    }
}
