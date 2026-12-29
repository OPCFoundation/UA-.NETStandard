// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: test code; many disposables are ownership-transferred to test fixtures or short-lived,
// making CA2000 noisy without a real leak risk. Disabled file-level for the suite.
#pragma warning disable CA2000
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    [TestFixture]
    [Category("DirectoryCertificateStore")]
    [NonParallelizable]
    public class DirectoryCertificateStoreTests
    {
        private ITelemetryContext m_telemetry;
        private string m_tempDir;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_tempDir = Path.Combine(Path.GetTempPath(), "OpcUaDirStoreTest_" + Guid.NewGuid().ToString("N"));
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            (m_telemetry as IDisposable)?.Dispose();

            if (Directory.Exists(m_tempDir))
            {
                Directory.Delete(m_tempDir, true);
            }
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(m_tempDir))
            {
                Directory.Delete(m_tempDir, true);
            }
        }

        [Test]
        public void ConstructorCreatesInstance()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            Assert.That(store, Is.Not.Null);
        }

        [Test]
        public void ConstructorWithNoSubDirsCreatesInstance()
        {
            using var store = new DirectoryCertificateStore(true, m_telemetry);
            Assert.That(store, Is.Not.Null);
        }

        [Test]
        public void StoreTypeReturnsDirectory()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            Assert.That(store.StoreType, Is.EqualTo(CertificateStoreType.Directory));
        }

        [Test]
        public void SupportsLoadPrivateKeyReturnsTrue()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            Assert.That(store.SupportsLoadPrivateKey, Is.True);
        }

        [Test]
        public void SupportsCRLsReturnsTrue()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            Assert.That(store.SupportsCRLs, Is.True);
        }

        [Test]
        public void OpenSetsStorePathAndDirectory()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            Assert.That(store.StorePath, Is.EqualTo(m_tempDir));
            Assert.That(store.Directory, Is.Not.Null);
            Assert.That(store.NoPrivateKeys, Is.False);
        }

        [Test]
        public void OpenWithNoPrivateKeysSetsFlag()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir, true);

            Assert.That(store.NoPrivateKeys, Is.True);
        }

        [Test]
        public void OpenTwiceWithSamePathDoesNotReset()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);
            store.Open(m_tempDir);

            Assert.That(store.StorePath, Is.EqualTo(m_tempDir));
        }

        [Test]
        public void CloseDoesNotThrow()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);
            Assert.That(store.Close, Throws.Nothing);
        }

        [Test]
        public async Task EnumerateAsyncOnEmptyStoreReturnsEmptyCollectionAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using CertificateCollection certs = await store.EnumerateAsync().ConfigureAwait(false);
            Assert.That(certs, Is.Not.Null);
            Assert.That(certs, Has.Count.Zero);
        }

        [Test]
        public async Task FindByThumbprintAsyncWithNonExistentThumbprintReturnsEmptyAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using CertificateCollection certs = await store.FindByThumbprintAsync("0000000000000000000000000000000000000000")
                .ConfigureAwait(false);
            Assert.That(certs, Is.Not.Null);
            Assert.That(certs, Has.Count.Zero);
        }

        [Test]
        public void GetPublicKeyFilePathWithNonExistentThumbprintReturnsNull()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            string? path = store.GetPublicKeyFilePath("0000000000000000000000000000000000000000");
            Assert.That(path, Is.Null);
        }

        [Test]
        public void GetPrivateKeyFilePathWithNonExistentThumbprintReturnsNull()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            string? path = store.GetPrivateKeyFilePath("0000000000000000000000000000000000000000");
            Assert.That(path, Is.Null);
        }

        [Test]
        public async Task DeleteAsyncWithNonExistentThumbprintReturnsFalseAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            bool deleted = await store.DeleteAsync("0000000000000000000000000000000000000000")
                .ConfigureAwait(false);
            Assert.That(deleted, Is.False);
        }

        [Test]
        public async Task AddAsyncAndEnumerateAsyncRoundTripAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using Certificate cert = CertificateBuilder
                .Create("CN=DirStoreTestCert")
                .SetLifeTime(365)
                .CreateForRSA();

            using var publicKey = Certificate.FromRawData(cert.RawData);
            await store.AddAsync(publicKey).ConfigureAwait(false);

            using CertificateCollection certs = await store.EnumerateAsync().ConfigureAwait(false);
            Assert.That(certs, Has.Count.EqualTo(1));
            Assert.That(certs[0].Thumbprint, Is.EqualTo(publicKey.Thumbprint));
        }

        [Test]
        public async Task AddAsyncAndFindByThumbprintAsyncReturnsMatchAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using Certificate cert = CertificateBuilder
                .Create("CN=DirStoreFindTest")
                .SetLifeTime(365)
                .CreateForRSA();

            using var publicKey = Certificate.FromRawData(cert.RawData);
            await store.AddAsync(publicKey).ConfigureAwait(false);

            using CertificateCollection found = await store.FindByThumbprintAsync(publicKey.Thumbprint)
                .ConfigureAwait(false);
            Assert.That(found, Has.Count.EqualTo(1));
            Assert.That(found[0].Thumbprint, Is.EqualTo(publicKey.Thumbprint));
        }

        [Test]
        public async Task AddAsyncAndGetPublicKeyFilePathReturnsPathAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using Certificate cert = CertificateBuilder
                .Create("CN=DirStorePathTest")
                .SetLifeTime(365)
                .CreateForRSA();

            using var publicKey = Certificate.FromRawData(cert.RawData);
            await store.AddAsync(publicKey).ConfigureAwait(false);

            string path = store.GetPublicKeyFilePath(publicKey.Thumbprint)!;
            Assert.That(path, Is.Not.Null);
            Assert.That(File.Exists(path), Is.True);
        }

        [Test]
        public async Task AddAsyncAndDeleteAsyncRemovesCertificateAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using Certificate cert = CertificateBuilder
                .Create("CN=DirStoreDeleteTest")
                .SetLifeTime(365)
                .CreateForRSA();

            using var publicKey = Certificate.FromRawData(cert.RawData);
            await store.AddAsync(publicKey).ConfigureAwait(false);

            bool deleted = await store.DeleteAsync(publicKey.Thumbprint).ConfigureAwait(false);
            Assert.That(deleted, Is.True);

            using CertificateCollection remaining = await store.EnumerateAsync().ConfigureAwait(false);
            Assert.That(remaining, Has.Count.Zero);
        }

        [Test]
        public async Task AddAsyncWithPrivateKeyAndDeleteAsyncRemovesBothAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using Certificate cert = CertificateBuilder
                .Create("CN=DirStorePfxTest")
                .SetLifeTime(365)
                .CreateForRSA();

            await store.AddAsync(cert, "password".ToCharArray()).ConfigureAwait(false);

            string privateKeyPath = store.GetPrivateKeyFilePath(cert.Thumbprint)!;
            Assert.That(privateKeyPath, Is.Not.Null);
            Assert.That(File.Exists(privateKeyPath), Is.True);

            bool deleted = await store.DeleteAsync(cert.Thumbprint).ConfigureAwait(false);
            Assert.That(deleted, Is.True);
        }

        [Test]
        public async Task NewPrivateKeyPreservesInheritedAccessToExistingKeysAsync()
        {
            using Certificate existing = CertificateBuilder.Create("CN=Existing Private Key").CreateForRSA();
            using Certificate added = CertificateBuilder.Create("CN=Added Private Key").CreateForRSA();
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);
            using var publicOnly = Certificate.FromRawData(existing.RawData);
            await store.AddAsync(publicOnly).ConfigureAwait(false);
            DirectoryInfo privateDirectory = Directory.CreateDirectory(Path.Combine(m_tempDir, "private"));
            var existingKey = new FileInfo(Path.Combine(privateDirectory.FullName,
                Path.ChangeExtension(Path.GetFileName(store.GetPublicKeyFilePath(existing.Thumbprint)), ".pfx")!));

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                using var identity = WindowsIdentity.GetCurrent();
                var directorySecurity = new DirectorySecurity();
                directorySecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                directorySecurity.AddAccessRule(new FileSystemAccessRule(
                    identity.User!, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(m_tempDir).SetAccessControl(directorySecurity);
            }
            byte[] keyBytes = existing.Export(X509ContentType.Pfx);
            try
            {
                using var stream = new FileStream(existingKey.FullName, FileMode.CreateNew, FileAccess.Write);
#if NET8_0_OR_GREATER
                await stream.WriteAsync(keyBytes.AsMemory()).ConfigureAwait(false);
#else
                await stream.WriteAsync(keyBytes, 0, keyBytes.Length).ConfigureAwait(false);
#endif
            }
            finally
            {
                CryptoUtils.ZeroMemory(keyBytes);
            }
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.That(privateDirectory.GetAccessControl().GetAccessRules(
                    includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)), Is.Empty);
                Assert.That(existingKey.GetAccessControl().GetAccessRules(
                    includeExplicit: false, includeInherited: true, typeof(SecurityIdentifier)), Is.Not.Empty);
                Assert.That(existingKey.GetAccessControl().GetAccessRules(
                    includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)), Is.Empty);
            }

            await store.AddAsync(added).ConfigureAwait(false);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                AuthorizationRuleCollection rules = existingKey.GetAccessControl().GetAccessRules(
                    includeExplicit: false, includeInherited: true, typeof(SecurityIdentifier));
                using var identity = WindowsIdentity.GetCurrent();
                SecurityIdentifier[] trusted =
                [
                    identity.User!,
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
                ];
                foreach (SecurityIdentifier sid in trusted)
                {
                    bool permitted = false;
                    foreach (FileSystemAccessRule rule in rules)
                    {
                        if (rule.IdentityReference.Equals(sid) &&
                            rule.AccessControlType == AccessControlType.Allow &&
                            (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl)
                        {
                            permitted = true;
                            break;
                        }
                    }
                    Assert.That(permitted, Is.True, "Existing keys must retain access for every trusted identity.");
                }
            }
            using (FileStream readable = existingKey.OpenRead())
            {
                Assert.That(readable.Length, Is.GreaterThan(0));
            }
            using var reopened = new DirectoryCertificateStore(m_telemetry);
            reopened.Open(m_tempDir);
            using Certificate loaded = (await reopened.LoadPrivateKeyAsync(
                existing.Thumbprint, null, null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;
            Assert.That(loaded, Is.Not.Null);
            using RSA privateKey = loaded.GetRSAPrivateKey()!;
            using RSA publicKey = existing.GetRSAPublicKey()!;
            byte[] digest = new byte[32];
            byte[] signature = privateKey!.SignHash(digest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            Assert.That(publicKey!.VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                Is.True);
        }

        [Test]
        public void RestrictPrivateKeyAccessDefaultsToTrueAndProviderOverridesIt()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            Assert.That(store.RestrictPrivateKeyAccess, Is.True);

            using ICertificateStore defaultStore = new DirectoryStoreProvider().CreateStore(m_telemetry);
            Assert.That(((DirectoryCertificateStore)defaultStore).RestrictPrivateKeyAccess, Is.True);

            using ICertificateStore keepStore = new DirectoryStoreProvider(restrictPrivateKeyAccess: false)
                .CreateStore(m_telemetry);
            Assert.That(((DirectoryCertificateStore)keepStore).RestrictPrivateKeyAccess, Is.False);
        }

        [Test]
        public async Task PrivateKeyKeepsAdministratorPermissionsWhenRestrictionIsOffAsync()
        {
            using Certificate certificate = CertificateBuilder.Create("CN=Shared Private Key").CreateForRSA();
            using Certificate renewed = CertificateBuilder.Create("CN=Shared Private Key").CreateForRSA();
            DirectoryInfo privateDirectory = Directory.CreateDirectory(Path.Combine(m_tempDir, "private"));
            SecurityIdentifier? networkService = null;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                networkService = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
                // The administrator cuts inheritance at the store root and grants a second
                // (service) account read access, inherited by the private key folder.
                using var identity = WindowsIdentity.GetCurrent();
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    identity.User!, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(
                    networkService, FileSystemRights.ReadAndExecute,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(m_tempDir).SetAccessControl(security);
            }
#if NET8_0_OR_GREATER
            const UnixFileMode groupReadable =
                UnixFileMode.UserRead |
                UnixFileMode.UserWrite |
                UnixFileMode.UserExecute |
                UnixFileMode.GroupRead |
                UnixFileMode.GroupExecute;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(privateDirectory.FullName, groupReadable);
            }
#endif

            using (var store = new DirectoryCertificateStore(m_telemetry) { RestrictPrivateKeyAccess = false })
            {
                store.Open(m_tempDir);
                await store.AddAsync(certificate).ConfigureAwait(false);
                // A later key written to the same folder (for example after a certificate
                // update) must not take the access to the first key away.
                await store.AddAsync(renewed).ConfigureAwait(false);
            }

            using var reader = new DirectoryCertificateStore(m_telemetry);
            reader.Open(m_tempDir);
            string keyPath = reader.GetPrivateKeyFilePath(certificate.Thumbprint)!;
            Assert.That(keyPath, Is.Not.Null);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                DirectorySecurity directorySecurity = privateDirectory.GetAccessControl();
                FileSecurity fileSecurity = new FileInfo(keyPath).GetAccessControl();
                Assert.That(directorySecurity.AreAccessRulesProtected, Is.False);
                Assert.That(fileSecurity.AreAccessRulesProtected, Is.False);
                Assert.That(HasInheritedRead(directorySecurity, networkService!), Is.True);
                Assert.That(HasInheritedRead(fileSecurity, networkService!), Is.True);
                FileSecurity renewedSecurity = new FileInfo(
                    reader.GetPrivateKeyFilePath(renewed.Thumbprint)!).GetAccessControl();
                Assert.That(renewedSecurity.AreAccessRulesProtected, Is.False);
                Assert.That(HasInheritedRead(renewedSecurity, networkService!), Is.True);
            }
#if NET8_0_OR_GREATER
            if (!OperatingSystem.IsWindows())
            {
                Assert.That(File.GetUnixFileMode(privateDirectory.FullName), Is.EqualTo(groupReadable));
            }
#endif

            using Certificate loaded = (await reader.LoadPrivateKeyAsync(
                certificate.Thumbprint, null, null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded.HasPrivateKey, Is.True);
        }

#if NET5_0_OR_GREATER
        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
#endif
        private static bool HasInheritedRead(FileSystemSecurity security, SecurityIdentifier sid)
        {
            foreach (FileSystemAccessRule rule in security.GetAccessRules(
                includeExplicit: false, includeInherited: true, typeof(SecurityIdentifier)))
            {
                if (rule.IdentityReference.Equals(sid) &&
                    rule.AccessControlType == AccessControlType.Allow &&
                    (rule.FileSystemRights & FileSystemRights.ReadData) != 0)
                {
                    return true;
                }
            }
            return false;
        }

        [Test]
        public async Task ExistingDirectoryPermissionFailureIsAcceptedOnlyForPrivateAccessAsync(
            [Values("private", "read", "write-attributes")] string access)
        {
            bool unsafeAccess = access != "private";
            DirectoryInfo directory = Directory.CreateDirectory(Path.Combine(m_tempDir, "private"));
            using Certificate certificate = CertificateBuilder.Create("CN=Permission Upgrade").CreateForRSA();
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                using var identity = WindowsIdentity.GetCurrent();
                var security = new DirectorySecurity();
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(
                    identity.User!, FileSystemRights.ChangePermissions, AccessControlType.Deny));
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier("S-1-3-4"), FileSystemRights.ReadPermissions, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(
                    identity.User!, FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                if (unsafeAccess)
                {
                    security.AddAccessRule(new FileSystemAccessRule(
                        new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                        access == "read" ? FileSystemRights.Read : FileSystemRights.WriteAttributes,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                }
                directory.SetAccessControl(security);

                if (unsafeAccess)
                {
                    Assert.That(async () => await store.AddAsync(certificate).ConfigureAwait(false),
                        Throws.TypeOf<UnauthorizedAccessException>());
                    Assert.That(directory.GetFiles(), Is.Empty);
                    return;
                }
            }

            await store.AddAsync(certificate).ConfigureAwait(false);
            using Certificate loaded = (await store.LoadPrivateKeyAsync(
                certificate.Thumbprint, null, null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;
            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded.HasPrivateKey, Is.True);
#if NET8_0_OR_GREATER
            if (!OperatingSystem.IsWindows())
            {
                Assert.That(File.GetUnixFileMode(directory.FullName),
                    Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
                Assert.That(File.GetUnixFileMode(store.GetPrivateKeyFilePath(certificate.Thumbprint)!),
                    Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
            }
#endif
        }

        [Test]
        public async Task LoadPrivateKeyAsyncFindsMatchAmongSeveralCertificatesAsync()
        {
            using Certificate first = CertificateBuilder.Create("CN=FirstKey, O=OPC Foundation")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate second = CertificateBuilder.Create("CN=SecondKey, O=OPC Foundation")
                .SetRSAKeySize(2048).CreateForRSA();
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir, false);
            await store.AddAsync(first).ConfigureAwait(false);
            await store.AddAsync(second).ConfigureAwait(false);
            // An unreadable certificate file is skipped, not fatal.
            File.WriteAllBytes(Path.Combine(m_tempDir, "certs", "broken.der"), [1, 2, 3]);
            NodeId rsaType = ObjectTypeIds.RsaSha256ApplicationCertificateType;

            using (Certificate bySubject = (await store.LoadPrivateKeyAsync(
                null!, "CN=SecondKey, O=OPC Foundation", null, rsaType, null).ConfigureAwait(false))!)
            {
                Assert.That(bySubject, Is.Not.Null);
                Assert.That(bySubject.Thumbprint, Is.EqualTo(second.Thumbprint));
                Assert.That(bySubject.HasPrivateKey, Is.True);
            }
            using (Certificate byCommonName = (await store.LoadPrivateKeyAsync(
                null!, "FirstKey", null, rsaType, null).ConfigureAwait(false))!)
            {
                Assert.That(byCommonName, Is.Not.Null);
                Assert.That(byCommonName.Thumbprint, Is.EqualTo(first.Thumbprint));
                Assert.That(byCommonName.HasPrivateKey, Is.True);
            }
            using (Certificate byThumbprint = (await store.LoadPrivateKeyAsync(
                second.Thumbprint, null, null, rsaType, null).ConfigureAwait(false))!)
            {
                Assert.That(byThumbprint, Is.Not.Null);
                Assert.That(byThumbprint.Thumbprint, Is.EqualTo(second.Thumbprint));
            }
            Assert.That(
                await store.LoadPrivateKeyAsync(
                    first.Thumbprint, "CN=SecondKey, O=OPC Foundation", null, rsaType, null).ConfigureAwait(false),
                Is.Null);
            Assert.That(
                await store.LoadPrivateKeyAsync(
                    null!, "FirstKey", null, ObjectTypeIds.EccNistP256ApplicationCertificateType, null)
                    .ConfigureAwait(false),
                Is.Null);

            // A certificate added after the first lookup is found on the same
            // store instance.
            using Certificate third = CertificateBuilder.Create("CN=ThirdKey")
                .SetRSAKeySize(2048).CreateForRSA();
            using (var writer = new DirectoryCertificateStore(m_telemetry))
            {
                writer.Open(m_tempDir, false);
                await writer.AddAsync(third).ConfigureAwait(false);
            }
            using Certificate byNewSubject = (await store.LoadPrivateKeyAsync(
                null!, "CN=ThirdKey", null, rsaType, null).ConfigureAwait(false))!;
            Assert.That(byNewSubject, Is.Not.Null);
            Assert.That(byNewSubject.Thumbprint, Is.EqualTo(third.Thumbprint));
            Assert.That(byNewSubject.HasPrivateKey, Is.True);
        }

        [TestCase(0)]
        [TestCase(1)]
        public async Task LoadPrivateKeyAsyncSkipsMatchWithUnreadableKeyAsync(int corrupted)
        {
            using Certificate first = CertificateBuilder.Create("CN=SameSubject")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate second = CertificateBuilder.Create("CN=SameSubject")
                .SetRSAKeySize(2048).CreateForRSA();
            using (var writer = new DirectoryCertificateStore(m_telemetry))
            {
                writer.Open(m_tempDir, false);
                await writer.AddAsync(first).ConfigureAwait(false);
                await writer.AddAsync(second).ConfigureAwait(false);
                Certificate broken = corrupted == 0 ? first : second;
                File.WriteAllBytes(writer.GetPrivateKeyFilePath(broken.Thumbprint)!, [1, 2, 3]);
            }
            Certificate intact = corrupted == 0 ? second : first;

            // A fresh store instance reads the directory for this lookup.
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir, false);
            using Certificate loaded = (await store.LoadPrivateKeyAsync(
                null!, "CN=SameSubject", null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;

            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded.Thumbprint, Is.EqualTo(intact.Thumbprint));
            Assert.That(loaded.HasPrivateKey, Is.True);
        }

        [TestCase(0)]
        [TestCase(1)]
        public async Task LoadPrivateKeyAsyncTriesEveryFileOfDuplicateCertificateAsync(int corrupted)
        {
            using Certificate certificate = CertificateBuilder.Create("CN=DuplicateFiles")
                .SetRSAKeySize(2048).CreateForRSA();
            string[] keyFiles;
            using (var writer = new DirectoryCertificateStore(m_telemetry))
            {
                writer.Open(m_tempDir, false);
                await writer.AddAsync(certificate).ConfigureAwait(false);
                string certFile = writer.GetPublicKeyFilePath(certificate.Thumbprint)!;
                string keyFile = writer.GetPrivateKeyFilePath(certificate.Thumbprint)!;
                // The same certificate and key a second time under another name.
                File.Copy(certFile, Path.Combine(Path.GetDirectoryName(certFile)!, "copy.der"));
                string copiedKey = Path.Combine(Path.GetDirectoryName(keyFile)!, "copy.pfx");
                File.Copy(keyFile, copiedKey);
                keyFiles = [keyFile, copiedKey];
            }
            File.WriteAllBytes(keyFiles[corrupted], [1, 2, 3]);

            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir, false);
            using Certificate loaded = (await store.LoadPrivateKeyAsync(
                null!, "CN=DuplicateFiles", null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;

            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded.Thumbprint, Is.EqualTo(certificate.Thumbprint));
            Assert.That(loaded.HasPrivateKey, Is.True);
        }

        [Test]
        public async Task LoadPrivateKeyAsyncDoesNotReturnKeyReplacedBehindCachedEntryAsync()
        {
            using Certificate original = CertificateBuilder.Create("CN=ReplacedInPlace")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate replacement = CertificateBuilder.Create("CN=ReplacedInPlace")
                .SetRSAKeySize(2048).CreateForRSA();
            string replacementDir = Path.Combine(m_tempDir, "replacement");
            byte[] replacementCert;
            byte[] replacementKey;
            using (var other = new DirectoryCertificateStore(m_telemetry))
            {
                other.Open(replacementDir, false);
                await other.AddAsync(replacement).ConfigureAwait(false);
                replacementCert = File.ReadAllBytes(other.GetPublicKeyFilePath(replacement.Thumbprint)!);
                replacementKey = File.ReadAllBytes(other.GetPrivateKeyFilePath(replacement.Thumbprint)!);
            }
            string storeDir = Path.Combine(m_tempDir, "store");
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(storeDir, false);
            await store.AddAsync(original).ConfigureAwait(false);
            // Read the whole store into the store's entry cache.
            using (CertificateCollection all = await store.EnumerateAsync().ConfigureAwait(false))
            {
                Assert.That(all, Has.Count.EqualTo(1));
            }
            NodeId rsaType = ObjectTypeIds.RsaSha256ApplicationCertificateType;
            using (Certificate warm = (await store.LoadPrivateKeyAsync(
                original.Thumbprint, null, null, rsaType, null).ConfigureAwait(false))!)
            {
                Assert.That(warm.Thumbprint, Is.EqualTo(original.Thumbprint));
            }

            // Replace certificate and key in place: same names and file count,
            // so the store's cached entries still describe the original.
            string certFile = store.GetPublicKeyFilePath(original.Thumbprint)!;
            string keyFile = store.GetPrivateKeyFilePath(original.Thumbprint)!;
            File.WriteAllBytes(certFile, replacementCert);
            File.WriteAllBytes(keyFile, replacementKey);

            using (Certificate byNewThumbprint = (await store.LoadPrivateKeyAsync(
                replacement.Thumbprint, null, null, rsaType, null).ConfigureAwait(false))!)
            {
                Assert.That(byNewThumbprint, Is.Not.Null);
                Assert.That(byNewThumbprint.Thumbprint, Is.EqualTo(replacement.Thumbprint));
            }
            Assert.That(
                await store.LoadPrivateKeyAsync(original.Thumbprint, null, null, rsaType, null)
                    .ConfigureAwait(false),
                Is.Null);
            using Certificate bySubject = (await store.LoadPrivateKeyAsync(
                null!, "CN=ReplacedInPlace", null, rsaType, null).ConfigureAwait(false))!;
            Assert.That(bySubject, Is.Not.Null);
            Assert.That(bySubject.Thumbprint, Is.EqualTo(replacement.Thumbprint));
            Assert.That(bySubject.HasPrivateKey, Is.True);
        }

        [Test]
        public async Task LoadPrivateKeyAsyncRejectsKeyFileOfAnotherCertificateAsync()
        {
            using Certificate original = CertificateBuilder.Create("CN=ForeignKey")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate other = CertificateBuilder.Create("CN=ForeignKey")
                .SetRSAKeySize(2048).CreateForRSA();
            string otherDir = Path.Combine(m_tempDir, "other");
            byte[] otherKey;
            using (var store = new DirectoryCertificateStore(m_telemetry))
            {
                store.Open(otherDir, false);
                await store.AddAsync(other).ConfigureAwait(false);
                otherKey = File.ReadAllBytes(store.GetPrivateKeyFilePath(other.Thumbprint)!);
            }
            string storeDir = Path.Combine(m_tempDir, "store");
            using (var store = new DirectoryCertificateStore(m_telemetry))
            {
                store.Open(storeDir, false);
                await store.AddAsync(original).ConfigureAwait(false);
                // The key file next to the certificate holds another certificate.
                File.WriteAllBytes(store.GetPrivateKeyFilePath(original.Thumbprint)!, otherKey);
            }

            using var reader = new DirectoryCertificateStore(m_telemetry);
            reader.Open(storeDir, false);
            Assert.That(
                await reader.LoadPrivateKeyAsync(
                    original.Thumbprint, null, null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                    .ConfigureAwait(false),
                Is.Null);
        }

        [Test]
        public async Task LoadPrivateKeyAsyncTriesFilesInScanOrderAcrossDuplicatesAsync()
        {
            // Two certificates with the same subject in three files: "a" and
            // "c" hold the same certificate, "b" the other one. The key next
            // to "a" is unreadable, so the result is the certificate of the
            // first of "b" and "c" in the directory's file order.
            using Certificate first = CertificateBuilder.Create("CN=Interleaved")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate second = CertificateBuilder.Create("CN=Interleaved")
                .SetRSAKeySize(2048).CreateForRSA();
            string certs = Path.Combine(m_tempDir, "certs");
            string keys = Path.Combine(m_tempDir, "private");
            using (var writer = new DirectoryCertificateStore(m_telemetry))
            {
                writer.Open(m_tempDir, false);
                await writer.AddAsync(first).ConfigureAwait(false);
                await writer.AddAsync(second).ConfigureAwait(false);
                foreach ((Certificate certificate, string[] names) in
                    new[] { (first, new[] { "a", "c" }), (second, new[] { "b" }) })
                {
                    string certFile = writer.GetPublicKeyFilePath(certificate.Thumbprint)!;
                    string keyFile = writer.GetPrivateKeyFilePath(certificate.Thumbprint)!;
                    foreach (string name in names)
                    {
                        File.Copy(certFile, Path.Combine(certs, name + ".der"));
                        File.Copy(keyFile, Path.Combine(keys, name + ".pfx"));
                    }
                    File.Delete(certFile);
                    File.Delete(keyFile);
                }
            }
            File.WriteAllBytes(Path.Combine(keys, "a.pfx"), [1, 2, 3]);
            string firstReadable = new DirectoryInfo(certs).GetFiles("*.der")
                .Select(file => Path.GetFileNameWithoutExtension(file.Name))
                .First(name => name != "a");
            string expected = firstReadable == "b" ? second.Thumbprint : first.Thumbprint;

            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir, false);
            using Certificate loaded = (await store.LoadPrivateKeyAsync(
                null!, "CN=Interleaved", null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;

            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded.Thumbprint, Is.EqualTo(expected));
        }
        [Test]
        public async Task LoadPrivateKeyAsyncTriesCertificatesOfPemBundleInFileOrderAsync()
        {
            // "old.der" holds A with an unreadable key; "bundle.pem" holds B,
            // a renewal of A with the same key, followed by A. The bundle's
            // key matches both, so the first certificate of the bundle wins.
            using Certificate a = CertificateBuilder.Create("CN=Bundle")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate b = CreateRenewal(a);

            string certs = Path.Combine(m_tempDir, "certs");
            string keys = Path.Combine(m_tempDir, "private");
            Directory.CreateDirectory(certs);
            Directory.CreateDirectory(keys);
            File.WriteAllBytes(Path.Combine(certs, "old.der"), a.RawData);
            File.WriteAllBytes(Path.Combine(keys, "old.pfx"), [1, 2, 3]);
            File.WriteAllBytes(
                Path.Combine(certs, "bundle.pem"),
                [.. PEMWriter.ExportCertificateAsPEM(b), .. PEMWriter.ExportCertificateAsPEM(a)]);
            File.WriteAllBytes(Path.Combine(keys, "bundle.pem"), PEMWriter.ExportPrivateKeyAsPEM(a));

            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir, false);
            using Certificate loaded = (await store.LoadPrivateKeyAsync(
                null!, "CN=Bundle", null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;

            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded.Thumbprint, Is.EqualTo(b.Thumbprint));
            Assert.That(loaded.HasPrivateKey, Is.True);
        }

        [Test]
        public async Task LoadPrivateKeyAsyncUsesFirstPositionOfRepeatedBundleCertificateAsync()
        {
            // "bundle.pem" holds A, B (a renewal of A with the same key) and A
            // again: A comes first.
            using Certificate a = CertificateBuilder.Create("CN=Repeated")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate b = CreateRenewal(a);

            string certs = Path.Combine(m_tempDir, "certs");
            string keys = Path.Combine(m_tempDir, "private");
            Directory.CreateDirectory(certs);
            Directory.CreateDirectory(keys);
            File.WriteAllBytes(
                Path.Combine(certs, "bundle.pem"),
                [
                    .. PEMWriter.ExportCertificateAsPEM(a),
                    .. PEMWriter.ExportCertificateAsPEM(b),
                    .. PEMWriter.ExportCertificateAsPEM(a)
                ]);
            File.WriteAllBytes(Path.Combine(keys, "bundle.pem"), PEMWriter.ExportPrivateKeyAsPEM(a));

            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir, false);
            using Certificate loaded = (await store.LoadPrivateKeyAsync(
                null!, "CN=Repeated", null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;

            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded.Thumbprint, Is.EqualTo(a.Thumbprint));
            Assert.That(loaded.HasPrivateKey, Is.True);
        }

        /// <summary>
        /// Creates a self-signed certificate with the subject, key and
        /// extensions of <paramref name="original"/> but another thumbprint.
        /// </summary>
        private static Certificate CreateRenewal(Certificate original)
        {
            using RSA key = original.GetRSAPrivateKey()!;
            var request = new CertificateRequest(
                original.Subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using (X509Certificate2 template = X509CertificateLoader.LoadCertificate(original.RawData))
            {
                foreach (X509Extension extension in template.Extensions)
                {
                    // The authority key identifier names the original's serial number.
                    if (extension.Oid?.Value != "2.5.29.35")
                    {
                        request.CertificateExtensions.Add(extension);
                    }
                }
            }
            Certificate renewal = Certificate.From(request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1)));
            Assert.That(renewal.Thumbprint, Is.Not.EqualTo(original.Thumbprint));
            return renewal;
        }
        [Test]
        public async Task LoadPrivateKeyAsyncFindsCertificateFileRepairedInPlaceAsync()
        {
            // Two certificates in one PEM file and an unreadable DER file:
            // the store caches two entries for two files.
            using Certificate first = CertificateBuilder.Create("CN=InBundleOne")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate second = CertificateBuilder.Create("CN=InBundleTwo")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate repaired = CertificateBuilder.Create("CN=Repaired")
                .SetRSAKeySize(2048).CreateForRSA();
            string certs = Path.Combine(m_tempDir, "certs");
            string keys = Path.Combine(m_tempDir, "private");
            Directory.CreateDirectory(certs);
            Directory.CreateDirectory(keys);
            File.WriteAllBytes(
                Path.Combine(certs, "bundle.pem"),
                [.. PEMWriter.ExportCertificateAsPEM(first), .. PEMWriter.ExportCertificateAsPEM(second)]);
            string repairedFile = Path.Combine(certs, "repaired.der");
            File.WriteAllBytes(repairedFile, [1, 2, 3]);
            File.WriteAllBytes(
                Path.Combine(keys, "repaired.pfx"),
                repaired.Export(X509ContentType.Pfx));

            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir, false);
            using (CertificateCollection all = await store.EnumerateAsync().ConfigureAwait(false))
            {
                Assert.That(all, Has.Count.EqualTo(2));
            }

            File.WriteAllBytes(repairedFile, repaired.RawData);
            using Certificate loaded = (await store.LoadPrivateKeyAsync(
                repaired.Thumbprint, null, null, ObjectTypeIds.RsaSha256ApplicationCertificateType, null)
                .ConfigureAwait(false))!;

            Assert.That(loaded, Is.Not.Null);
            Assert.That(loaded.Thumbprint, Is.EqualTo(repaired.Thumbprint));
            Assert.That(loaded.HasPrivateKey, Is.True);
        }

        [Test]
        public async Task LoadPrivateKeyAsyncFindsSameKeyPemRenewalRewrittenInPlaceAsync()
        {
            // "app.pem" holds A and "private/app.pem" its key. After a lookup
            // warmed the store's cache, "app.pem" is rewritten with B, a
            // renewal of A with the same key; the key file is not touched.
            // The file names and count stay the same, so only the per-file
            // check of the lookup notices that the cached entry is stale.
            using Certificate a = CertificateBuilder.Create("CN=PemRenewal")
                .SetRSAKeySize(2048).CreateForRSA();
            using Certificate b = CreateRenewal(a);
            string certs = Path.Combine(m_tempDir, "certs");
            string keys = Path.Combine(m_tempDir, "private");
            Directory.CreateDirectory(certs);
            Directory.CreateDirectory(keys);
            string certFile = Path.Combine(certs, "app.pem");
            string keyFile = Path.Combine(keys, "app.pem");
            File.WriteAllBytes(certFile, PEMWriter.ExportCertificateAsPEM(a));
            File.WriteAllBytes(keyFile, PEMWriter.ExportPrivateKeyAsPEM(a));
            NodeId rsaType = ObjectTypeIds.RsaSha256ApplicationCertificateType;

            // The clock runs ahead of every file and directory timestamp, so
            // the directory-level check keeps the cache: only the per-file
            // check can notice the rewrite.
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(1));
            using var store = new DirectoryCertificateStore(noSubDirs: false, m_telemetry, time);
            store.Open(m_tempDir, false);

            // A full enumeration completes the directory scan. A lookup alone
            // stops at the first match and leaves the cache incomplete, and
            // the next lookup would then reread every file anyway.
            using (CertificateCollection all = await store.EnumerateAsync().ConfigureAwait(false))
            {
                Assert.That(all, Has.Count.EqualTo(1));
            }
            using (Certificate warm = (await store.LoadPrivateKeyAsync(
                null!, "CN=PemRenewal", null, rsaType, null).ConfigureAwait(false))!)
            {
                Assert.That(warm, Is.Not.Null);
                Assert.That(warm.Thumbprint, Is.EqualTo(a.Thumbprint));
            }
            DateTime keyWritten = File.GetLastWriteTimeUtc(keyFile);
            DateTime certWritten = File.GetLastWriteTimeUtc(certFile);
            DateTime certsDirWritten = Directory.GetLastWriteTimeUtc(certs);

            File.WriteAllBytes(certFile, PEMWriter.ExportCertificateAsPEM(b));
            // A distinct file timestamp, and the directory timestamp as before.
            File.SetLastWriteTimeUtc(certFile, certWritten.AddSeconds(2));
            Directory.SetLastWriteTimeUtc(certs, certsDirWritten);

            using Certificate renewed = (await store.LoadPrivateKeyAsync(
                null!, "CN=PemRenewal", null, rsaType, null).ConfigureAwait(false))!;
            Assert.That(renewed, Is.Not.Null);
            Assert.That(renewed.Thumbprint, Is.EqualTo(b.Thumbprint));
            Assert.That(renewed.HasPrivateKey, Is.True);
            Assert.That(
                await store.LoadPrivateKeyAsync(a.Thumbprint, null, null, rsaType, null)
                    .ConfigureAwait(false),
                Is.Null);
            Assert.That(File.GetLastWriteTimeUtc(keyFile), Is.EqualTo(keyWritten));
        }

        [Test]
        public async Task EnumerateCRLsAsyncOnEmptyStoreReturnsEmptyAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            X509CRLCollection crls = await store.EnumerateCRLsAsync().ConfigureAwait(false);
            Assert.That(crls, Is.Not.Null);
            Assert.That(crls, Has.Count.Zero);
        }

        [Test]
        public async Task EnumerateAsyncOnEmptyStoreWithNoSubDirsReturnsEmptyAsync()
        {
            using var store = new DirectoryCertificateStore(true, m_telemetry);
            store.Open(m_tempDir);

            using CertificateCollection certs = await store.EnumerateAsync().ConfigureAwait(false);
            Assert.That(certs, Is.Not.Null);
            Assert.That(certs, Has.Count.Zero);
        }

        [Test]
        public async Task AddRejectedAsyncWithMaxCertificatesLimitsStoreSizeAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using var certs = new CertificateCollection();
            for (int i = 0; i < 3; i++)
            {
                using Certificate cert = CertificateBuilder
                    .Create($"CN=RejectedCert{i}")
                    .SetLifeTime(365)
                    .CreateForRSA();
                using var publicKey = Certificate.FromRawData(cert.RawData);
                certs.Add(publicKey);
            }

            await store.AddRejectedAsync(certs, 5).ConfigureAwait(false);

            // use a separate store to verify; the original store's entries
            // hold AddRef'd references that share objects with certs above
            using var verifyStore = new DirectoryCertificateStore(m_telemetry);
            verifyStore.Open(m_tempDir);
            using CertificateCollection found = await verifyStore.EnumerateAsync().ConfigureAwait(false);
            Assert.That(found, Has.Count.EqualTo(3));
        }

        [Test]
        public void DisposeDoesNotThrow()
        {
            var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);
            Assert.That(store.Dispose, Throws.Nothing);
        }

        [Test]
        public void DisposeWithoutOpenDoesNotThrow()
        {
            var store = new DirectoryCertificateStore(m_telemetry);
            Assert.That(store.Dispose, Throws.Nothing);
        }

        [Test]
        public async Task OpenWithDifferentPathReloadsStoreAsync()
        {
            using var store = new DirectoryCertificateStore(m_telemetry);
            string tempDir2 = m_tempDir + "_alt";

            try
            {
                store.Open(m_tempDir);

                using Certificate cert = CertificateBuilder
                    .Create("CN=ReloadTest")
                    .SetLifeTime(365)
                    .CreateForRSA();

                using var publicKey = Certificate.FromRawData(cert.RawData);
                await store.AddAsync(publicKey).ConfigureAwait(false);

                store.Open(tempDir2);
                using CertificateCollection certs = await store.EnumerateAsync().ConfigureAwait(false);
                Assert.That(certs, Has.Count.Zero);
            }
            finally
            {
                if (Directory.Exists(tempDir2))
                {
                    Directory.Delete(tempDir2, true);
                }
            }
        }

        /// <summary>
        /// Removing one certificate from a PEM file that holds several rewrites
        /// the file to exactly what is left. The rewrite opened the file without
        /// truncating it, and the replacement is shorter than what it replaces,
        /// so the tail of the old content stayed behind and parsed again - the
        /// deleted certificate came back, or a duplicate of its neighbour did.
        /// </summary>
        [Test]
        public async Task DeleteFromAMultiCertificatePemFileTruncatesTheFileAsync()
        {
            using Certificate first = CertificateBuilder
                .Create("CN=PemFirst")
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate second = CertificateBuilder
                .Create("CN=PemSecond")
                .SetRSAKeySize(2048)
                .CreateForRSA();

            string certificatesDir = Path.Combine(m_tempDir, "certs");
            Directory.CreateDirectory(certificatesDir);

            byte[] firstPem = PEMWriter.ExportCertificateAsPEM(first);
            byte[] secondPem = PEMWriter.ExportCertificateAsPEM(second);
            byte[] combined = new byte[firstPem.Length + secondPem.Length];
            firstPem.CopyTo(combined, 0);
            secondPem.CopyTo(combined, firstPem.Length);

            string pemFile = Path.Combine(certificatesDir, "bundle.pem");
            File.WriteAllBytes(pemFile, combined);

            using (var store = new DirectoryCertificateStore(m_telemetry))
            {
                store.Open(m_tempDir, noPrivateKeys: true);

                using (CertificateCollection before = await store.EnumerateAsync()
                    .ConfigureAwait(false))
                {
                    Assert.That(before, Has.Count.EqualTo(2));
                }

                // the last certificate in the file: what is left is shorter than
                // what was there, so anything not truncated is still readable.
                Assert.That(
                    await store.DeleteAsync(second.Thumbprint).ConfigureAwait(false),
                    Is.True);
            }

            // read back from disk through a store that shares no cache with the
            // one that performed the delete.
            using var reopened = new DirectoryCertificateStore(m_telemetry);
            reopened.Open(m_tempDir, noPrivateKeys: true);

            using CertificateCollection after = await reopened.EnumerateAsync()
                .ConfigureAwait(false);

            Assert.That(after, Has.Count.EqualTo(1));
            Assert.That(after[0].Thumbprint, Is.EqualTo(first.Thumbprint));

            using var remaining = CertificateCollection.From(
                PEMReader.ImportPublicKeysFromPEM(File.ReadAllBytes(pemFile)));
            Assert.That(remaining, Has.Count.EqualTo(1));

            // nothing of the removed block is left behind the rewritten content.
            Assert.That(new FileInfo(pemFile).Length, Is.LessThan(combined.Length));
        }

        [Test]
        public async Task IsRevokedAsyncReflectsCrlAddedAfterCacheWarmupAsync()
        {
            // Part C regression: IsRevokedAsync caches parsed CRLs. A CRL added
            // after the cache is warmed must be observed on the next check so a
            // newly revoked certificate is not accepted from a stale cache.
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using Certificate issuer = CertificateBuilder
                .Create("CN=CrlCacheIssuer")
                .SetCAConstraint()
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate leaf = CertificateBuilder
                .Create("CN=CrlCacheLeaf")
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            // AddCRLAsync requires the issuer cert to already be in the store.
            await store.AddAsync(issuer).ConfigureAwait(false);

            // Warm the CRL cache while no CRL is present.
            StatusCode before = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(before.Code, Is.EqualTo(StatusCodes.BadCertificateRevocationUnknown));

            // Add a CRL that revokes the leaf.
            var crl = new X509CRL(CrlBuilder
                .Create(issuer.SubjectName)
                .AddRevokedCertificate(leaf)
                .CreateForRSA(issuer));
            await store.AddCRLAsync(crl).ConfigureAwait(false);

            // The cache must be invalidated so the new CRL is observed.
            StatusCode after = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(after.Code, Is.EqualTo(StatusCodes.BadCertificateRevoked),
                "A CRL added after the cache was warmed must revoke the certificate.");
        }

        [Test]
        public async Task IsRevokedAsyncReflectsCrlRemovedAfterCacheWarmupAsync()
        {
            // Part C regression: removing a CRL must also invalidate the cache.
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using Certificate issuer = CertificateBuilder
                .Create("CN=CrlRemoveIssuer")
                .SetCAConstraint()
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate leaf = CertificateBuilder
                .Create("CN=CrlRemoveLeaf")
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            await store.AddAsync(issuer).ConfigureAwait(false);

            var crl = new X509CRL(CrlBuilder
                .Create(issuer.SubjectName)
                .AddRevokedCertificate(leaf)
                .CreateForRSA(issuer));
            await store.AddCRLAsync(crl).ConfigureAwait(false);

            // Warm the cache with the revoking CRL present.
            StatusCode before = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(before.Code, Is.EqualTo(StatusCodes.BadCertificateRevoked));

            // Remove the CRL; the next check must no longer see it.
            bool deleted = await store.DeleteCRLAsync(crl).ConfigureAwait(false);
            Assert.That(deleted, Is.True);

            StatusCode after = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(after.Code, Is.EqualTo(StatusCodes.BadCertificateRevocationUnknown),
                "A CRL removed after the cache was warmed must no longer be observed.");
        }

        [Test]
        public async Task IsRevokedAsyncReflectsCrlAddedAndRemovedViaFileSystemAsync()
        {
            // Part C: the CRL cache must also detect CRLs added / removed
            // directly on the file system (out of band — NOT via
            // AddCRLAsync / DeleteCRLAsync), via the per-file freshness
            // signature rather than the explicit cache invalidation.
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(m_tempDir);

            using Certificate issuer = CertificateBuilder
                .Create("CN=CrlFsIssuer")
                .SetCAConstraint()
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate leaf = CertificateBuilder
                .Create("CN=CrlFsLeaf")
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            await store.AddAsync(issuer).ConfigureAwait(false);

            // Warm the cache with no CRL present.
            StatusCode before = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(before.Code, Is.EqualTo(StatusCodes.BadCertificateRevocationUnknown));

            // Write a revoking CRL straight onto the file system, bypassing the
            // store's AddCRLAsync cache invalidation.
            var crl = new X509CRL(CrlBuilder
                .Create(issuer.SubjectName)
                .AddRevokedCertificate(leaf)
                .CreateForRSA(issuer));
            string crlDir = Path.Combine(m_tempDir, "crl");
            Directory.CreateDirectory(crlDir);
            string crlFile = Path.Combine(crlDir, "external.crl");
            File.WriteAllBytes(crlFile, crl.RawData);

            StatusCode afterAdd = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(afterAdd.Code, Is.EqualTo(StatusCodes.BadCertificateRevoked),
                "A CRL written directly to the file system must be observed.");

            // Remove the CRL file directly.
            File.Delete(crlFile);

            StatusCode afterRemove = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(afterRemove.Code, Is.EqualTo(StatusCodes.BadCertificateRevocationUnknown),
                "A CRL removed from the file system must no longer be observed.");
        }

        [Test]
        public async Task IsRevokedAsyncCrlCacheIsBoundedByMaxAgeAsync()
        {
            // Security (F2): even when the CRL file's (name, length, last-write-
            // time) signature is unchanged, the cache must re-read from disk
            // once the snapshot exceeds its max age, so an out-of-band, same-
            // signature in-place CRL replacement cannot keep serving a stale
            // revocation result indefinitely.
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
            using var store = new DirectoryCertificateStore(noSubDirs: false, m_telemetry, time);
            store.Open(m_tempDir);

            using Certificate issuer = CertificateBuilder
                .Create("CN=CrlTtlIssuer")
                .SetCAConstraint()
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate leaf = CertificateBuilder
                .Create("CN=CrlTtlLeaf")
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            await store.AddAsync(issuer).ConfigureAwait(false);

            // Write a CRL that revokes the leaf, directly on disk.
            var crl = new X509CRL(CrlBuilder
                .Create(issuer.SubjectName)
                .AddRevokedCertificate(leaf)
                .CreateForRSA(issuer));
            string crlDir = Path.Combine(m_tempDir, "crl");
            Directory.CreateDirectory(crlDir);
            string crlFile = Path.Combine(crlDir, "ttl.crl");
            File.WriteAllBytes(crlFile, crl.RawData);
            var fileInfo = new FileInfo(crlFile);
            long length = fileInfo.Length;
            DateTime writeTimeUtc = fileInfo.LastWriteTimeUtc;

            // Warm the cache: the leaf is revoked.
            StatusCode warm = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(warm.Code, Is.EqualTo(StatusCodes.BadCertificateRevoked));

            // Replace the CRL content in place with same-length bytes and reset
            // the last-write-time so the (name, length, mtime) signature is
            // unchanged. The new content is not a valid CRL.
            byte[] sameLengthGarbage = new byte[length];
            sameLengthGarbage.AsSpan().Fill(0xEE);
            File.WriteAllBytes(crlFile, sameLengthGarbage);
            File.SetLastWriteTimeUtc(crlFile, writeTimeUtc);

            // Within the max age the unchanged signature keeps serving the
            // cached (stale) CRL.
            StatusCode stale = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(stale.Code, Is.EqualTo(StatusCodes.BadCertificateRevoked),
                "within the max age, the unchanged signature serves the cached CRL");

            // After the max age the cache re-reads: the now-invalid CRL no
            // longer revokes the leaf.
            time.Advance(TimeSpan.FromSeconds(31));
            StatusCode refreshed = await store.IsRevokedAsync(issuer, leaf).ConfigureAwait(false);
            Assert.That(refreshed.Code, Is.EqualTo(StatusCodes.BadCertificateRevocationUnknown),
                "after the max age the cache must re-read the CRL from disk");
        }
    }
}
