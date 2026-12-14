using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Calamari.Integration.Certificates;
using Calamari.Testing.Helpers;
using Calamari.Tests.Helpers.Certificates;
using NUnit.Framework;

namespace Calamari.Tests.Fixtures.Certificates
{
    [TestFixture]
    [Category(TestCategory.CompatibleOS.OnlyWindows)]
    [SupportedOSPlatform("windows")]
    public class WindowsX509CertificateStoreFixture
    {
        [Test]
        [TestCase(SampleCertificate.CngPrivateKeyId, StoreLocation.LocalMachine, "My")]
        [TestCase(SampleCertificate.CngPrivateKeyId, StoreLocation.CurrentUser, "My")]
        [TestCase(SampleCertificate.CngPrivateKeyId, StoreLocation.LocalMachine, "Foo")]
        [TestCase(SampleCertificate.CapiWithPrivateKeyId, StoreLocation.LocalMachine, "My")]
        [TestCase(SampleCertificate.CapiWithPrivateKeyId, StoreLocation.CurrentUser, "My")]
        [TestCase(SampleCertificate.CapiWithPrivateKeyId, StoreLocation.CurrentUser, "Foo")]
        [TestCase(SampleCertificate.CapiWithPrivateKeyNoPasswordId, StoreLocation.LocalMachine, "My")]
        public void CanImportCertificate(string sampleCertificateId, StoreLocation storeLocation, string storeName)
        {
            var sampleCertificate = SampleCertificate.SampleCertificates[sampleCertificateId];

            sampleCertificate.EnsureCertificateNotInStore(storeName, storeLocation);

            new WindowsX509CertificateStore().ImportCertificateToStore(Convert.FromBase64String(sampleCertificate.Base64Bytes()), sampleCertificate.Password,
                                                                     storeLocation, storeName, sampleCertificate.HasPrivateKey);

            sampleCertificate.AssertCertificateIsInStore(storeName, storeLocation);

            if (sampleCertificate.HasPrivateKey)
            {
                var certificate = sampleCertificate.GetCertificateFromStore(storeName, storeLocation);
                Assert.True(certificate.HasPrivateKey);
            }

            sampleCertificate.EnsureCertificateNotInStore(storeName, storeLocation);
        }

        [Test]
        public void CanImportCertificateWithNoPrivateKeyForSpecificUser()
        {
            // This test cheats a little bit, using the current user 
            var user = WindowsIdentity.GetCurrent().Name;
            var storeName = "My";
            var sampleCertificate = SampleCertificate.CertWithNoPrivateKey;

            sampleCertificate.EnsureCertificateNotInStore(storeName, StoreLocation.CurrentUser);

            new WindowsX509CertificateStore().ImportCertificateToStore(Convert.FromBase64String(sampleCertificate.Base64Bytes()), sampleCertificate.Password,
                                                                       user, storeName, sampleCertificate.HasPrivateKey);

            sampleCertificate.AssertCertificateIsInStore(storeName, StoreLocation.CurrentUser);

            sampleCertificate.EnsureCertificateNotInStore(storeName, StoreLocation.CurrentUser);
        }

        [Test]
        public void CanImportCertificateForSpecificUser()
        {
            // This test cheats a little bit, using the current user

            var user = WindowsIdentity.GetCurrent().Name;
            var storeName = "My";
            var sampleCertificate = SampleCertificate.CapiWithPrivateKey;

            sampleCertificate.EnsureCertificateNotInStore(storeName, StoreLocation.CurrentUser);

            new WindowsX509CertificateStore().ImportCertificateToStore(Convert.FromBase64String(sampleCertificate.Base64Bytes()), sampleCertificate.Password,
                                                                       user, storeName, sampleCertificate.HasPrivateKey);

            sampleCertificate.AssertCertificateIsInStore(storeName, StoreLocation.CurrentUser);

            sampleCertificate.EnsureCertificateNotInStore(storeName, StoreLocation.CurrentUser);
        }

        [Test(Description = "This test proves, to a degree of certainty, the WindowsX509CertificateStore is safe for concurrent operations. We were seeing exceptions when multiple processes attempted to get/set private key ACLs at the same time.")]
        public void SafeForConcurrentOperations()
        {
            var maxTimeAllowedForTest = TimeSpan.FromSeconds(20);
            var sw = Stopwatch.StartNew();
            try
            {
                using (var cts = new CancellationTokenSource(maxTimeAllowedForTest))
                {
                    var cancellationToken = cts.Token;
                    var sampleCertificate = SampleCertificate.SampleCertificates[SampleCertificate.CngPrivateKeyId];

                    var numThreads = 20;
                    var numIterationsPerThread = 1;
                    var exceptions = new BlockingCollection<Exception>();
                    void Log(string message) => Console.WriteLine($"{sw.Elapsed} {Thread.CurrentThread.Name}: {message}");

                    new WindowsX509CertificateStore().ImportCertificateToStore(
                                                                             Convert.FromBase64String(sampleCertificate.Base64Bytes()), sampleCertificate.Password,
                                                                             StoreLocation.LocalMachine, "My", sampleCertificate.HasPrivateKey);

                    CountdownEvent allThreadsReady = null;
                    CountdownEvent allThreadsFinished = null;
                    ManualResetEventSlim goForIt = new ManualResetEventSlim(false);

                    Thread[] CreateThreads(int number, string name, Action action) => Enumerable.Range(0, number)
                        .Select(i => new Thread(() =>
                            {
                                allThreadsReady.Signal();
                                goForIt.Wait(cancellationToken);
                                for (int j = 0; j < numIterationsPerThread; j++)
                                {
                                    try
                                    {
                                        Log($"{name} {j}");
                                        action();
                                    }
                                    catch (Exception e)
                                    {
                                        Log(e.ToString());
                                        exceptions.Add(e);
                                    }
                                }
                                allThreadsFinished.Signal();
                            })
                            {Name = $"{name}#{i}"}).ToArray();

                    var threads =
                        CreateThreads(numThreads, "ImportCertificateToStore", () =>
                            {
                                new WindowsX509CertificateStore().ImportCertificateToStore(
                                                                                         Convert.FromBase64String(sampleCertificate.Base64Bytes()),
                                                                                         sampleCertificate.Password,
                                                                                         StoreLocation.LocalMachine, "My", sampleCertificate.HasPrivateKey);
                            })
                            .Concat(CreateThreads(numThreads, "AddPrivateKeyAccessRules", () =>
                            {
                                new WindowsX509CertificateStore().AddPrivateKeyAccessRules(
                                    sampleCertificate.Thumbprint, StoreLocation.LocalMachine, "My",
                                    new List<PrivateKeyAccessRule>
                                    {
                                        new PrivateKeyAccessRule("BUILTIN\\Users", PrivateKeyAccess.FullControl)
                                    });
                            })).ToArray();

                    allThreadsReady = new CountdownEvent(threads.Length);
                    allThreadsFinished = new CountdownEvent(threads.Length);

                    foreach (var thread in threads)
                    {
                        thread.Start();
                    }

                    allThreadsReady.Wait(cancellationToken);
                    goForIt.Set();
                    allThreadsFinished.Wait(cancellationToken);

                    foreach (var thread in threads)
                    {
                        Log($"Waiting for {thread.Name} to join...");
                        if (!thread.Join(TimeSpan.FromSeconds(1)))
                        {
                            Log($"Aborting {thread.Name}");
                            cts.Cancel();
                        }
                    }

                    sw.Stop();

                    sampleCertificate.EnsureCertificateNotInStore("My", StoreLocation.LocalMachine);

                    if (exceptions.Any())
                        throw new AssertionException(
                            $"The following exceptions were thrown during the test causing it to fail:{Environment.NewLine}{string.Join($"{Environment.NewLine}{new string('=', 80)}", exceptions.GroupBy(ex => ex.Message).Select(g => g.First().ToString()))}");

                    if (sw.Elapsed > maxTimeAllowedForTest)
                        throw new TimeoutException(
                            $"This test exceeded the {maxTimeAllowedForTest} allowed for this test to complete.");
                }

            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"This test took longer than {maxTimeAllowedForTest} to run");
            }
        }


        
        [Test]
        [TestCase(SampleCertificate.CngPrivateKeyId, StoreLocation.LocalMachine, "My")]
        [TestCase(SampleCertificate.CngPrivateKeyId, StoreLocation.LocalMachine, "Foo")]
        [TestCase(SampleCertificate.CapiWithPrivateKeyId, StoreLocation.LocalMachine, "My")]
        [TestCase(SampleCertificate.CapiWithPrivateKeyId, StoreLocation.LocalMachine, "Foo")]
        public void ImportExistingCertificateShouldNotOverwriteExistingPrivateKeyRights(string sampleCertificateId,
            StoreLocation storeLocation, string storeName)
        {
            var sampleCertificate = SampleCertificate.SampleCertificates[sampleCertificateId];

            sampleCertificate.EnsureCertificateNotInStore(storeName, storeLocation);

            new WindowsX509CertificateStore().ImportCertificateToStore(
                Convert.FromBase64String(sampleCertificate.Base64Bytes()), sampleCertificate.Password,
                storeLocation, storeName, sampleCertificate.HasPrivateKey);

            new WindowsX509CertificateStore().AddPrivateKeyAccessRules(sampleCertificate.Thumbprint, storeLocation, storeName,
                new List<PrivateKeyAccessRule>
                {
                    new PrivateKeyAccessRule("BUILTIN\\Users", PrivateKeyAccess.FullControl)
                });

            new WindowsX509CertificateStore().ImportCertificateToStore(
                Convert.FromBase64String(sampleCertificate.Base64Bytes()), sampleCertificate.Password,
                storeLocation, storeName, sampleCertificate.HasPrivateKey);

            var privateKeySecurity = CryptoKeySecurityAccessRules.GetPrivateKeySecurity(sampleCertificate.Thumbprint, storeLocation, storeName);
            SampleCertificate.AssertHasPrivateKeyRights(privateKeySecurity, new NTAccount("BUILTIN\\Users"), CryptoKeyRights.GenericAll);

            sampleCertificate.EnsureCertificateNotInStore(storeName, storeLocation);
        }

        [Test]
        [TestCase(SampleCertificate.CertificateChainId, "2E5DEC036985A4028351FD8DF3532E49D7B34049", "CC7ED077F0F292595A8166B01709E20C0884A5F8", StoreLocation.LocalMachine, "My")]
        [TestCase(SampleCertificate.CertificateChainId, "2E5DEC036985A4028351FD8DF3532E49D7B34049", "CC7ED077F0F292595A8166B01709E20C0884A5F8", StoreLocation.CurrentUser, "My")]
        [TestCase(SampleCertificate.CertificateChainId, "2E5DEC036985A4028351FD8DF3532E49D7B34049", "CC7ED077F0F292595A8166B01709E20C0884A5F8", StoreLocation.LocalMachine, "Foo")]
        [TestCase(SampleCertificate.CertificateChainId, "2E5DEC036985A4028351FD8DF3532E49D7B34049", "CC7ED077F0F292595A8166B01709E20C0884A5F8", StoreLocation.CurrentUser, "Foo")]
        [TestCase(SampleCertificate.ChainSignedByLegacySha1RsaId, null, "A87058F92D01C0B7D4ED21F83D12DD270E864F50", StoreLocation.LocalMachine, "My")]
        public void CanImportCertificateChain(string sampleCertificateId, string intermediateAuthorityThumbprint, string rootAuthorityThumbprint, StoreLocation storeLocation, string storeName)
        {
            var sampleCertificate = SampleCertificate.SampleCertificates[sampleCertificateId];

            // intermediate and root authority certificates are always imported to LocalMachine
            var rootAuthorityStore = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
            rootAuthorityStore.Open(OpenFlags.ReadWrite);
            var intermediateAuthorityStore = new X509Store(StoreName.CertificateAuthority, StoreLocation.LocalMachine);
            intermediateAuthorityStore.Open(OpenFlags.ReadWrite);

            RemoveChainCertificatesFromStore(rootAuthorityStore, intermediateAuthorityStore, "CC7ED077F0F292595A8166B01709E20C0884A5999", intermediateAuthorityThumbprint);

            sampleCertificate.EnsureCertificateNotInStore(storeName, storeLocation);

            new WindowsX509CertificateStore().ImportCertificateToStore(Convert.FromBase64String(sampleCertificate.Base64Bytes()), sampleCertificate.Password,
                storeLocation, storeName, sampleCertificate.HasPrivateKey);

            sampleCertificate.AssertCertificateIsInStore(storeName, storeLocation);

            // Assert chain certificates were imported
            if (!string.IsNullOrEmpty(intermediateAuthorityThumbprint))
                AssertCertificateInStore(intermediateAuthorityStore, intermediateAuthorityThumbprint);

            AssertCertificateInStore(rootAuthorityStore, rootAuthorityThumbprint);

            var certificate = sampleCertificate.GetCertificateFromStore(storeName, storeLocation);
            Assert.True(certificate.HasPrivateKey);

            sampleCertificate.EnsureCertificateNotInStore(storeName, storeLocation);

            RemoveChainCertificatesFromStore(rootAuthorityStore, intermediateAuthorityStore, rootAuthorityThumbprint, intermediateAuthorityThumbprint);
        }

        [Test]
        public void LoadCertificateThumbprintsTerminatesOnIssuerCycle()
        {
            using var keyA = RSA.Create(2048);
            using var keyB = RSA.Create(2048);
            using var leafKey = RSA.Create(2048);

            using var caA = CreateCertificate("CN=Cycle A", keyA, "CN=Cycle B", keyB);
            using var caB = CreateCertificate("CN=Cycle B", keyB, "CN=Cycle A", keyA);
            using var leaf = CreateCertificate("CN=Cycle Leaf", leafKey, "CN=Cycle A", keyA);
            using var leafWithKey = leaf.CopyWithPrivateKey(leafKey);

            var pfx = new X509Certificate2Collection { leafWithKey, caA, caB }.Export(X509ContentType.Pfx, "password");

            var task = Task.Run(() => WindowsX509CertificateStore.LoadCertificateThumbprints(pfx, "password").ToList());

            Assert.IsTrue(task.Wait(TimeSpan.FromSeconds(10)), "Chain walk did not terminate");
            Assert.AreEqual(3, task.Result.Count);
        }

        [Test]
        public void LoadCertificateThumbprintsPicksIssuerThatSignedTheCertificate()
        {
            using var rootKey = RSA.Create(2048);
            using var otherKey = RSA.Create(2048);
            using var intermediateKey = RSA.Create(2048);
            using var leafKey = RSA.Create(2048);

            using var root = CreateCertificate("CN=Root", rootKey, "CN=Root", rootKey);
            using var otherIntermediate = CreateCertificate("CN=Intermediate", otherKey, "CN=Root", rootKey);
            using var intermediate = CreateCertificate("CN=Intermediate", intermediateKey, "CN=Root", rootKey);
            using var leaf = CreateCertificate("CN=Leaf", leafKey, "CN=Intermediate", intermediateKey);
            using var leafWithKey = leaf.CopyWithPrivateKey(leafKey);

            var pfx = new X509Certificate2Collection { leafWithKey, otherIntermediate, intermediate, root }.Export(X509ContentType.Pfx, "password");

            var thumbprints = WindowsX509CertificateStore.LoadCertificateThumbprints(pfx, "password");

            CollectionAssert.AreEqual(new[] { leaf.Thumbprint, intermediate.Thumbprint, root.Thumbprint }, thumbprints.Select(Convert.ToHexString));
        }

        [Test]
        public void LoadCertificateThumbprintsAcceptsHighIterationCount()
        {
            using var key = RSA.Create(2048);
            using var certificate = CreateCertificate("CN=Iterations", key, "CN=Iterations", key);

            var contents = new Pkcs12SafeContents();
            contents.AddCertificate(certificate);
            var builder = new Pkcs12Builder();
            builder.AddSafeContentsUnencrypted(contents);
            builder.SealWithMac("password", HashAlgorithmName.SHA256, 1_000_000);

            var thumbprints = WindowsX509CertificateStore.LoadCertificateThumbprints(builder.Encode(), "password");

            Assert.AreEqual(1, thumbprints.Count());
        }

        [Test]
        public void LoadCertificateThumbprintsWithoutPrivateKeyReturnsLeaf()
        {
            using var rootKey = RSA.Create(2048);
            using var leafKey = RSA.Create(2048);

            using var root = CreateCertificate("CN=Root", rootKey, "CN=Root", rootKey);
            using var leaf = CreateCertificate("CN=Leaf", leafKey, "CN=Root", rootKey);

            var pfx = new X509Certificate2Collection { root, leaf }.Export(X509ContentType.Pfx, "password");

            var thumbprints = WindowsX509CertificateStore.LoadCertificateThumbprints(pfx, "password");

            CollectionAssert.AreEqual(new[] { leaf.Thumbprint }, thumbprints.Select(Convert.ToHexString));
        }

        static X509Certificate2 CreateCertificate(string subject, RSA subjectKey, string issuer, RSA issuerKey)
        {
            var request = new CertificateRequest(subject, subjectKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromSubjectKeyIdentifier(new X509SubjectKeyIdentifierExtension(new PublicKey(issuerKey), false)));

            return request
                .Create(new X500DistinguishedName(issuer),
                        X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                        DateTimeOffset.UtcNow.AddDays(-1),
                        DateTimeOffset.UtcNow.AddYears(1),
                        RandomNumberGenerator.GetBytes(16));
        }

        void RemoveChainCertificatesFromStore(X509Store rootAuthorityStore, X509Store intermediateAuthorityStore, string rootAuthorityThumbprint, string intermediateAuthorityThumbprint)
        {
            new WindowsX509CertificateStore().RemoveCertificateFromStore(rootAuthorityThumbprint, StoreLocation.LocalMachine, rootAuthorityStore.Name);

            if (!string.IsNullOrEmpty(intermediateAuthorityThumbprint))
                new WindowsX509CertificateStore().RemoveCertificateFromStore(intermediateAuthorityThumbprint, StoreLocation.LocalMachine, intermediateAuthorityStore.Name);
        }

        private static void AssertCertificateInStore(X509Store store, string thumbprint)
        {
            Thread.Sleep(TimeSpan.FromSeconds(2)); //Lets try this for the hell of it and see if the test gets less flakey
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false);
            Assert.AreEqual(1, found.Count);
        }


    }
}
