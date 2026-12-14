using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Calamari.Common.Features.Processes.NamedLocks;
using Calamari.Common.Plumbing.Logging;
using Calamari.Integration.Certificates.WindowsNative;
using static Calamari.Integration.Certificates.WindowsNative.WindowsX509Native;
using Native = Calamari.Integration.Certificates.WindowsNative.WindowsX509Native;

namespace Calamari.Integration.Certificates
{
    [SupportedOSPlatform("windows")]
    public class WindowsX509CertificateStore : IWindowsX509CertificateStore
    {
        readonly ILog log;
        public static readonly INamedLockManager NamedLocks = new MutexBasedNamedLockManager();
        public static readonly string NamedLockName = nameof(WindowsX509CertificateStore);

        const string IntermediateAuthorityStoreName = "CA";
        public static readonly string RootAuthorityStoreName = "Root";

        public WindowsX509CertificateStore(ILog log)
        {
            this.log = log;
        }

        // This should only be used in tests
        public WindowsX509CertificateStore() : this(ConsoleLog.Instance)
        {
        }

        private static IDisposable AcquireNamedLock()
        {
            return NamedLocks.Acquire(NamedLockName, "Another process is working with the certificate store, please wait...");
        }

        public string? FindCertificateStore(string thumbprint, StoreLocation storeLocation)
        {
            foreach (var storeName in GetStoreNames(storeLocation))
            {
                var store = new X509Store(storeName, storeLocation);
                store.Open(OpenFlags.ReadOnly);

                var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false);
                if (found.Count != 0 && found[0].HasPrivateKey)
                {
                    return storeName;
                }

                store.Close();
            }

            return null;
        }

        public void ImportCertificateToStore(byte[] pfxBytes,
                                             string password,
                                             StoreLocation storeLocation,
                                             string storeName,
                                             bool privateKeyExportable)
        {
            using (AcquireNamedLock())
            {
                CertificateSystemStoreLocation systemStoreLocation;
                bool useUserKeyStore;

                switch (storeLocation)
                {
                    case StoreLocation.CurrentUser:
                        systemStoreLocation = CertificateSystemStoreLocation.CurrentUser;
                        useUserKeyStore = true;
                        break;
                    case StoreLocation.LocalMachine:
                        systemStoreLocation = CertificateSystemStoreLocation.LocalMachine;
                        useUserKeyStore = false;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(storeLocation), storeLocation, null);
                }

                ImportPfxToStore(systemStoreLocation,
                    storeName,
                    pfxBytes,
                    password,
                    useUserKeyStore,
                    privateKeyExportable);
            }
        }

        /// <summary>
        /// Import a certificate into a specific user's store 
        /// </summary>
        public void ImportCertificateToStore(byte[] pfxBytes,
                                             string password,
                                             string userName,
                                             string storeName,
                                             bool privateKeyExportable)
        {
            using (AcquireNamedLock())
            {
                var account = new NTAccount(userName);
                var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
                var userStoreName = sid + "\\" + storeName;

                // Note we use the machine key-store. There is no way to store the private-key in 
                // another user's key-store.  
                var certificate = ImportPfxToStore(CertificateSystemStoreLocation.Users,
                    userStoreName,
                    pfxBytes,
                    password,
                    false,
                    privateKeyExportable);

                if (certificate.HasPrivateKey())
                {
                    // Because we have to store the private-key in the machine key-store, we must grant the user access to it
                    var keySecurity = new[] { new PrivateKeyAccessRule(account.Value, PrivateKeyAccess.FullControl) };
                    CryptoKeySecurityAccessRules.AddPrivateKeyAccessRules(keySecurity, certificate);
                }
            }
        }

        public void AddPrivateKeyAccessRules(string thumbprint, StoreLocation storeLocation, ICollection<PrivateKeyAccessRule> privateKeyAccessRules)
        {
            var storeName = FindCertificateStore(thumbprint, StoreLocation.LocalMachine);
            AddPrivateKeyAccessRules(thumbprint, storeLocation, storeName, privateKeyAccessRules);
        }

        public void AddPrivateKeyAccessRules(string thumbprint,
                                             StoreLocation storeLocation,
                                             string storeName,
                                             ICollection<PrivateKeyAccessRule> privateKeyAccessRules)
        {
            using (AcquireNamedLock())
            {
                var store = new X509Store(storeName, storeLocation);
                store.Open(OpenFlags.ReadWrite);

                var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false);

                if (found.Count == 0)
                    throw new Exception(
                        $"Could not find certificate with thumbprint '{thumbprint}' in store Cert:\\{storeLocation}\\{storeName}");

                var certificate = new SafeCertContextHandle(found[0].Handle, false);

                if (!certificate.HasPrivateKey())
                    throw new Exception("Certificate does not have a private-key");

                CryptoKeySecurityAccessRules.AddPrivateKeyAccessRules(privateKeyAccessRules, certificate);

                store.Close();
            }
        }

        /// <summary>
        /// Unlike X509Store.Remove() this function also cleans up private-keys
        /// </summary>
        public void RemoveCertificateFromStore(string thumbprint, StoreLocation storeLocation, string storeName)
        {
            using (AcquireNamedLock())
            {
                var store = new X509Store(storeName, storeLocation);
                store.Open(OpenFlags.ReadWrite);

                var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false);

                if (found.Count == 0)
                    return;

                var certificate = found[0];
                var certificateHandle = new SafeCertContextHandle(found[0].Handle, false);

                // If the certificate has a private-key, remove it
                if (certificateHandle.HasPrivateKey())
                {
                    var keyProvInfo =
                        certificateHandle.GetCertificateProperty<KeyProviderInfo>(CertificateProperty.KeyProviderInfo);

                    // If it is a CNG key
                    if (keyProvInfo.dwProvType == 0)
                    {
                        try
                        {
                            var key = CertificatePal.GetCngPrivateKey(certificateHandle);
                            CertificatePal.DeleteCngKey(key);
                        }
                        catch (Exception ex)
                        {
                            throw new Exception("Exception while deleting CNG private key", ex);
                        }
                    }
                    else // CAPI key
                    {
                        try
                        {
                            IntPtr providerHandle;
                            var acquireContextFlags = CryptAcquireContextFlags.Delete | CryptAcquireContextFlags.Silent;
                            if (storeLocation == StoreLocation.LocalMachine)
                                acquireContextFlags = acquireContextFlags | CryptAcquireContextFlags.MachineKeySet;

                            var success = Native.CryptAcquireContext(out providerHandle,
                                keyProvInfo.pwszContainerName,
                                keyProvInfo.pwszProvName,
                                keyProvInfo.dwProvType,
                                acquireContextFlags);

                            if (!success)
                            {
                                var err = Marshal.GetLastWin32Error();
                                throw new CryptographicException(err);
                            }
                        }
                        catch (Exception ex)
                        {
                            // Swallow keyset does not exist
                            if (!(ex is CryptographicException && (ex.Message.Contains("Keyset does not exist") || ex.HResult == -2146893802)))
                            {
                                throw new Exception("Exception while deleting CAPI private key", ex);
                            }
                        }
                    }
                }

                store.Remove(certificate);
                store.Close();
            }
        }

        public static ICollection<string> GetStoreNames(StoreLocation location)
        {
            var callback = new CertEnumSystemStoreCallBackProto(CertEnumSystemStoreCallBack);
            var names = new List<string>();
            CertificateSystemStoreLocation locationFlags;

            switch (location)
            {
                case StoreLocation.CurrentUser:
                    locationFlags = CertificateSystemStoreLocation.CurrentUser;
                    break;
                case StoreLocation.LocalMachine:
                    locationFlags = CertificateSystemStoreLocation.LocalMachine;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(location), location, null);
            }

            lock (StoreNamesSyncLock)
            {
                EnumeratedStoreNames.Clear();
                CertEnumSystemStore(locationFlags, IntPtr.Zero, IntPtr.Zero, callback);
                names.AddRange(EnumeratedStoreNames);
            }

            return names;
        }

        private static readonly IList<string> EnumeratedStoreNames = new List<string>();
        private static readonly object StoreNamesSyncLock = new object();

        /// <summary>
        /// call back function used by CertEnumSystemStore
        ///
        /// Currently, there is no managed support for enumerating store
        /// names on a machine. We use the win32 function CertEnumSystemStore()
        /// to get a list of stores for a given context.
        ///
        /// Each time this callback is called, we add the passed store name
        /// to the list of stores
        /// </summary>
        internal static bool CertEnumSystemStoreCallBack(string storeName,
                                                         uint dwFlagsNotUsed,
                                                         IntPtr notUsed1,
                                                         IntPtr notUsed2,
                                                         IntPtr notUsed3)
        {
            EnumeratedStoreNames.Add(storeName);
            return true;
        }

        SafeCertContextHandle ImportPfxToStore(CertificateSystemStoreLocation storeLocation,
                                               string storeName,
                                               byte[] pfxBytes,
                                               string password,
                                               bool useUserKeyStore,
                                               bool privateKeyExportable)
        {
            var pfxImportFlags = useUserKeyStore
                ? PfxImportFlags.CRYPT_USER_KEYSET
                : PfxImportFlags.CRYPT_MACHINE_KEYSET;

            if (privateKeyExportable)
            {
                pfxImportFlags = pfxImportFlags | PfxImportFlags.CRYPT_EXPORTABLE;
            }

            var certificates = GetCertificatesFromPfx(pfxBytes, password, pfxImportFlags);

            // Import the first certificate into the specified store
            AddCertificateToStore(storeLocation, storeName, certificates.First());

            // Any other certificates in the chain are imported into the Intermediate Authority and Root stores
            // of the Local Machine (importing into user CA stores causes a security-warning dialog to be shown)
            for (var i = 1; i < certificates.Count; i++)
            {
                var certificate = certificates[i];

                // If it is the last certificate in the chain and is self-signed then it goes into the Root store
                if (i == certificates.Count - 1 && IsSelfSigned(certificate))
                {
                    AddCertificateToStore(CertificateSystemStoreLocation.LocalMachine, RootAuthorityStoreName, certificate);
                    continue;
                }

                // Otherwise into the Intermediate Authority store
                AddCertificateToStore(CertificateSystemStoreLocation.LocalMachine, IntermediateAuthorityStoreName, certificate);
            }

            return certificates.First();
        }

        void AddCertificateToStore(CertificateSystemStoreLocation storeLocation, string storeName, SafeCertContextHandle certificate)
        {
            try
            {
                using (var store = CertOpenStore(CertStoreProviders.CERT_STORE_PROV_SYSTEM,
                           IntPtr.Zero,
                           IntPtr.Zero,
                           storeLocation,
                           storeName))
                {
                    var subjectName = CertificatePal.GetSubjectName(certificate);

                    var storeContext = IntPtr.Zero;
                    if (!CertAddCertificateContextToStore(store,
                            certificate,
                            AddCertificateDisposition.CERT_STORE_ADD_NEW,
                            ref storeContext))
                    {
                        var error = Marshal.GetLastWin32Error();

                        if (error == (int)CapiErrorCode.CRYPT_E_EXISTS)
                        {
                            log.Info($"Certificate '{subjectName}' already exists in store '{storeName}'.");
                            return;
                        }

                        throw new CryptographicException(error);
                    }

                    log.Info($"Imported certificate '{subjectName}' into store '{storeName}'");
                }
            }
            catch (Exception ex)
            {
                throw new Exception("Could not add certificate to store", ex);
            }
        }

        static IList<SafeCertContextHandle> GetCertificatesFromPfx(byte[] pfxBytes, string password, PfxImportFlags pfxImportFlags)
        {
            // Marshal PFX bytes into native data structure
            var pfxData = new CryptoData
            {
                cbData = pfxBytes.Length,
                pbData = Marshal.AllocHGlobal(pfxBytes.Length)
            };

            Marshal.Copy(pfxBytes, 0, pfxData.pbData, pfxBytes.Length);

            var certificates = new List<SafeCertContextHandle>();

            try
            {
                using (var memoryStore = PFXImportCertStore(ref pfxData, password, pfxImportFlags))
                {
                    if (memoryStore.IsInvalid)
                        throw new CryptographicException(Marshal.GetLastWin32Error());

                    var certificateThumbprints = LoadCertificateThumbprints(pfxBytes, password);

                    foreach (var thumbprint in certificateThumbprints)
                    {
                        // Marshal PFX bytes into native data structure
                        var thumbprintData = new CryptoData
                        {
                            cbData = thumbprint.Length,
                            pbData = Marshal.AllocHGlobal(thumbprint.Length)
                        };

                        Marshal.Copy(thumbprint, 0, thumbprintData.pbData, thumbprint.Length);

                        var certificateHandle = CertFindCertificateInStore(memoryStore,
                            CertificateEncodingType.Pkcs7OrX509AsnEncoding,
                            IntPtr.Zero,
                            CertificateFindType.Sha1Hash,
                            ref thumbprintData,
                            IntPtr.Zero);

                        if (certificateHandle == null || certificateHandle.IsInvalid)
                            throw new Exception("Could not find certificate");

                        certificates.Add(certificateHandle);

                        Marshal.FreeHGlobal(thumbprintData.pbData);
                    }

                    return certificates;
                }
            }
            catch (Exception ex)
            {
                throw new Exception("Could not read PFX", ex);
            }
            finally
            {
                Marshal.FreeHGlobal(pfxData.pbData);
            }
        }

        // The PFX is imported natively, so don't reject files the native import accepts
        static readonly Pkcs12LoaderLimits Pkcs12Limits = new()
        {
            MacIterationLimit = null,
            IndividualKdfIterationLimit = null,
            TotalKdfIterationLimit = null
        };

        internal static IEnumerable<byte[]> LoadCertificateThumbprints(byte[] pfxBytes, string? password)
        {
            // load the cert collection
            var certCollection = X509CertificateLoader.LoadPkcs12Collection(pfxBytes, password, X509KeyStorageFlags.EphemeralKeySet, Pkcs12Limits);
            try
            {
                return GetChainThumbprints(certCollection);
            }
            finally
            {
                foreach (var certificate in certCollection)
                    certificate.Dispose();
            }
        }

        static IEnumerable<byte[]> GetChainThumbprints(X509Certificate2Collection certCollection)
        {
            if (certCollection.Count == 0)
                throw new Exception("No certificates were found in PFX");

            // find the private key cert
            var privateKeyCert = certCollection.FirstOrDefault(cert => cert.HasPrivateKey);

            //no private key, return the leaf certificate's hash
            if (privateKeyCert is null)
            {
                var leaf = certCollection.MaxBy(c => BuildChain(c, certCollection).Count)!;
                return [leaf.GetCertHash(HashAlgorithmName.SHA1)];
            }

            return BuildChain(privateKeyCert, certCollection);
        }

        // Chain built only from the PFX's certificates, ignoring trust, validity and revocation
        static List<byte[]> BuildChain(X509Certificate2 certificate, X509Certificate2Collection certificates)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(certificates.Where(IsSelfSigned).ToArray());
            chain.ChainPolicy.ExtraStore.AddRange(certificates);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllFlags;
            chain.Build(certificate);

            var pfxThumbprints = certificates.Select(c => c.Thumbprint).ToHashSet();
            return chain.ChainElements
                        .Select(e => e.Certificate)
                        .Where(c => pfxThumbprints.Contains(c.Thumbprint))
                        .Select(c => c.GetCertHash(HashAlgorithmName.SHA1))
                        .ToList();
        }

        static bool IsSelfSigned(X509Certificate2 certificate)
            => certificate.IssuerName.RawData.SequenceEqual(certificate.SubjectName.RawData);

        static bool IsSelfSigned(SafeCertContextHandle certificate)
        {
            var certificateInfo = (CERT_INFO)Marshal.PtrToStructure(certificate.CertificateContext.pCertInfo, typeof(CERT_INFO));
            return CertCompareCertificateName(CertificateEncodingType.Pkcs7OrX509AsnEncoding, ref certificateInfo.Subject, ref certificateInfo.Issuer);
        }
    }
}