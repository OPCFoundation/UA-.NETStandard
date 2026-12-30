// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;
using Microsoft.Extensions.Logging;

using System.Runtime.InteropServices;

using System.Security.AccessControl;
using System.Security.Principal;

namespace Opc.Ua
{
    /// <summary>
    /// Provides access to a simple file based certificate store.
    /// </summary>
    public class DirectoryCertificateStore : ICertificateStore
    {
        /// <summary>
        /// the sub directories and extensions used in a directory store
        /// </summary>
        private const string kCertsPath = "certs";
        private const string kPrivateKeyPath = "private";
        private const string kCrlPath = "crl";
        private const string kCertExtension = ".der";
        private const string kCrlExtension = ".crl";
        private const string kPemExtension = ".pem";
        private const string kPfxExtension = ".pfx";
        private const string kCertSearchString = "*.der";
        private const string kPemCertSearchString = "*.pem";

        /// <summary>
        /// Initializes a store for a directory path.
        /// </summary>
        public DirectoryCertificateStore(ITelemetryContext telemetry)
            : this(false, telemetry, timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes a store with a directory path.
        /// </summary>
        public DirectoryCertificateStore(bool noSubDirs, ITelemetryContext telemetry)
            : this(noSubDirs, telemetry, timeProvider: null)
        {
        }

        /// <summary>
        /// Initializes a store with a directory path.
        /// </summary>
        /// <param name="noSubDirs">Whether the store uses the legacy flat layout.</param>
        /// <param name="telemetry">Telemetry context used for logging.</param>
        /// <param name="timeProvider">Optional <see cref="TimeProvider"/> used for
        /// retry delays and the in-memory directory-cache timestamps. Defaults to
        /// <see cref="TimeProvider.System"/> when <c>null</c>.</param>
        public DirectoryCertificateStore(
            bool noSubDirs,
            ITelemetryContext telemetry,
            TimeProvider? timeProvider = null)
        {
            m_logger = telemetry.CreateLogger<DirectoryCertificateStore>();
            m_cache = new CertificateCache(telemetry);
            m_noSubDirs = noSubDirs;
            m_certificates = [];
            m_timeProvider = timeProvider ?? TimeProvider.System;
            RestrictPrivateKeyAccess = !KeepPrivateKeyPermissionsByDefault;
        }

        /// <summary>
        /// Name of the <see cref="AppContext"/> switch that, when set to
        /// <c>true</c>, makes new stores keep the existing permissions of
        /// the private key folder and key files: <see cref="RestrictPrivateKeyAccess"/>
        /// then defaults to <c>false</c>.
        /// </summary>
        /// <remarks>
        /// Set it in the application project
        /// (<c>&lt;RuntimeHostConfigurationOption Include="Opc.Ua.DirectoryCertificateStore.KeepPrivateKeyPermissions" Value="true" /&gt;</c>),
        /// in <c>runtimeconfig.json</c>, or with
        /// <see cref="AppContext.SetSwitch(string, bool)"/> before the first store is created.
        /// </remarks>
        public const string KeepPrivateKeyPermissionsSwitchName =
            "Opc.Ua.DirectoryCertificateStore.KeepPrivateKeyPermissions";

        /// <summary>
        /// Whether the store restricts the private key folder and every
        /// private key file it writes to the current user, SYSTEM and
        /// Administrators (Windows) or to the owner (0700/0600, Unix).
        /// </summary>
        /// <remarks>
        /// The default is <c>true</c>, unless the
        /// <see cref="KeepPrivateKeyPermissionsSwitchName"/> switch is set.
        /// Set it to <c>false</c> only when an administrator manages the
        /// permissions of the store folder, for example to give a service
        /// account that shares the application certificate read access.
        /// The store then neither changes the permissions of the folder or
        /// the key files nor removes inherited ones: a new key file gets the
        /// permissions it inherits from the folder (Windows) or the process
        /// umask (Unix), so the folder must already be protected.
        /// </remarks>
        public bool RestrictPrivateKeyAccess { get; set; }

        private static bool KeepPrivateKeyPermissionsByDefault =>
            AppContext.TryGetSwitch(KeepPrivateKeyPermissionsSwitchName, out bool keep) && keep;

        /// <summary>
        /// May be called by the application to clean up resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Cleans up all resources held by the object.
        /// </summary>
        protected virtual void Dispose(bool disposing)
        {
            // clean up managed resources.
            if (disposing)
            {
                m_lock.Wait();
                try
                {
                    ClearCertificates();
                    m_lastDirectoryCheck = DateTime.MinValue;
                }
                finally
                {
                    m_lock.Release();
                    // m_lock.Dispose(); // CA2213 acknowledged: store may be re-opened by tests/long-lived apps; disposing the lock would break that pattern. Tracked for follow-up.
                }

                m_cache.Dispose();
            }
            Close();
        }

        /// <summary>
        /// The directory containing the certificate store.
        /// </summary>
        public DirectoryInfo? Directory { get; private set; }

        /// <inheritdoc/>
        public void Open(string location, bool noPrivateKeys = false)
        {
            m_lock.Wait();
            try
            {
                string? trimmedLocation = Utils.ReplaceSpecialFolderNames(location);
                DirectoryInfo? directory = !string.IsNullOrEmpty(trimmedLocation)
                    ? new DirectoryInfo(trimmedLocation)
                    : null;
                if (directory == null ||
                    Directory?.FullName
                        .Equals(directory.FullName, StringComparison.Ordinal) != true ||
                    NoPrivateKeys != noPrivateKeys)
                {
                    NoPrivateKeys = noPrivateKeys;
                    StorePath = location;
                    Directory = directory;
                    if (m_noSubDirs || directory == null)
                    {
                        m_certificateSubdir = directory;
                        m_crlSubdir = directory;
                        m_privateKeySubdir = !noPrivateKeys ? directory : null;
                    }
                    else
                    {
                        m_certificateSubdir = new DirectoryInfo(
                            Path.Combine(directory.FullName, kCertsPath));
                        m_crlSubdir = new DirectoryInfo(Path.Combine(directory.FullName, kCrlPath));
                        m_privateKeySubdir = !noPrivateKeys
                            ? new DirectoryInfo(Path.Combine(directory.FullName, kPrivateKeyPath))
                            : null;
                    }

                    // force load
                    ClearCertificates();
                    m_lastDirectoryCheck = DateTime.MinValue;
                    m_crlCache = null;
                }
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <inheritdoc/>
        public void Close()
        {
            m_cache.Clear();
            m_crlCache = null;
        }

        /// <inheritdoc/>
        public string StoreType => CertificateStoreType.Directory;

        /// <inheritdoc/>
        public string StorePath { get; private set; } = string.Empty;

        /// <inheritdoc/>
        public bool NoPrivateKeys { get; private set; }

        /// <inheritdoc/>
        public async Task<CertificateCollection> EnumerateAsync(CancellationToken ct = default)
        {
            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                IDictionary<string, Entry> certificatesInStore = Load(thumbprint: null);
                var certificates = new CertificateCollection();

                foreach (Entry entry in certificatesInStore.Values)
                {
                    if (entry.CertificateWithPrivateKey != null)
                    {
                        certificates.Add(entry.CertificateWithPrivateKey);
                    }
                    else if (entry.Certificate != null)
                    {
                        certificates.Add(entry.Certificate);
                    }
                }

                return certificates;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <inheritdoc/>
        public async Task AddAsync(
            Certificate certificate,
            char[]? password = null,
            CancellationToken ct = default)
        {
            if (certificate == null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // check for certificate file.
                Entry? entry = Find(certificate.Thumbprint);

                if (entry != null)
                {
                    throw new ArgumentException(
                        "A certificate with the same thumbprint is already in the store.");
                }

                bool writePrivateKey = !NoPrivateKeys && certificate.HasPrivateKey;

                byte[] data;
                if (writePrivateKey)
                {
                    try
                    {
                        if (password == null || password.Length == 0)
                        {
                            data = certificate.Export(X509ContentType.Pkcs12);
                        }
                        else
                        {
                            data = certificate.Export(X509ContentType.Pkcs12, password);
                        }
                    }
                    catch (CryptographicException)
                    {
                        // The private key is not extractable because it lives in a
                        // TPM, an HSM, a PKCS#11 token or a remote key service. Such
                        // a key must never be written to disk, and cannot be, so the
                        // public certificate is stored on its own. The key stays
                        // where it is and remains reachable through its own store.
                        m_logger.PrivateKeyNotExportableStoringPublicOnly(certificate.Thumbprint);
                        writePrivateKey = false;
                        data = certificate.RawData;
                    }
                }
                else
                {
                    data = certificate.RawData;
                }

                // build file name.
                string fileName = GetFileName(certificate);

                try
                {
                    // write the private and public key.
                    WriteFile(data, fileName, writePrivateKey);

                    if (writePrivateKey)
                    {
                        WriteFile(certificate.RawData, fileName, false);
                    }
                }
                finally
                {
                    if (writePrivateKey)
                    {
                        CryptoUtils.ZeroMemory(data);
                    }
                }

                m_lastDirectoryCheck = DateTime.MinValue;
                m_logger.DirectoryStoreLog0(certificate.Thumbprint);
            }
            catch (Exception ex)
            {
                if (m_logger.IsEnabled(LogLevel.Error))
                {
                    m_logger.DirectoryStoreLog1(
                        ex,
                        certificate.Thumbprint,
                        StorePath);
                }
                throw;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <inheritdoc/>
        public async Task AddRejectedAsync(
            CertificateCollection certificates,
            int maxCertificates,
            CancellationToken ct = default)
        {
            if (certificates == null)
            {
                throw new ArgumentNullException(nameof(certificates));
            }

            var deleteEntryList = new List<Entry>();
            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // sync cache if necessary.
                Load(thumbprint: null);

                DateTime now = m_timeProvider.GetUtcNow().UtcDateTime;
                int entries = 0;

                foreach (Certificate certificate in certificates)
                {
                    // Limit the number of certificates added per call; zero is unlimited.
                    if (maxCertificates != 0 && entries >= maxCertificates)
                    {
                        break;
                    }

                    if (m_certificates.TryGetValue(certificate.Thumbprint, out Entry? entry))
                    {
                        entry.LastWriteTimeUtc = now;
                    }
                    else
                    {
                        // build file name.
                        string fileName = GetFileName(certificate);

                        // store is created if it does not exist
                        FileInfo? fileInfo = WriteFile(certificate.RawData, fileName, false, true);
                        if (fileInfo == null)
                        {
                            continue;
                        }

                        // add entry (own the reference for the store)
                        entry = new Entry
                        {
                            Certificate = certificate.AddRef(),
                            CertificateFile = fileInfo,
                            PrivateKeyFile = null,
                            CertificateWithPrivateKey = null,
                            LastWriteTimeUtc = now
                        };

                        m_certificates[certificate.Thumbprint] = entry;
                    }

                    entries++;
                }

                // Preserve unlimited history at zero and the existing negative-cap pruning contract.
                entries = 0;
                foreach (Entry entry in m_certificates.Values
                    .OrderByDescending(e => e.LastWriteTimeUtc))
                {
                    if (maxCertificates != 0 && ++entries > maxCertificates)
                    {
                        m_certificates.Remove(entry.Certificate.Thumbprint);
                        deleteEntryList.Add(entry);
                    }
                }

                bool reload = false;
                foreach (Entry entry in deleteEntryList)
                {
                    try
                    {
                        // try to delete
                        entry.CertificateFile.Delete();
                    }
                    catch (IOException ex)
                    {
                        // file to delete may still be in use, force reload
                        if (m_logger.IsEnabled(LogLevel.Debug))
                        {
                            m_logger.DirectoryStoreLog2(
                                ex,
                                entry.CertificateFile.FullName);
                        }
                        reload = true;
                    }
                    finally
                    {
                        entry.Certificate?.Dispose();
                        entry.CertificateWithPrivateKey?.Dispose();
                    }
                }

                m_lastDirectoryCheck = reload ? DateTime.MinValue : m_timeProvider.GetUtcNow().UtcDateTime;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <inheritdoc/>
        public async Task<bool> DeleteAsync(string thumbprint, CancellationToken ct = default)
        {
            const int kRetries = 5;
            const int kRetryDelay = 100;

            int retry = kRetries;
            bool found = false;

            do
            {
                await m_lock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    Entry? entry = Find(thumbprint);
                    try
                    {
                        if (entry != null)
                        {
                            // private key for PEM certificates is handled separately
                            if (entry.PrivateKeyFile != null &&
                                entry.PrivateKeyFile.Exists &&
                                entry.CertificateFile?.Extension != kPemExtension)
                            {
                                entry.PrivateKeyFile.Delete();
                                found = true;
                            }

                            if (entry.CertificateFile != null && entry.CertificateFile.Exists)
                            {
                                // if the certificate is a PEM file, remove the public key from it
                                if (entry.CertificateFile.Extension.Equals(
                                        kPemExtension,
                                        StringComparison.OrdinalIgnoreCase))
                                {
                                    byte[] contents = File.ReadAllBytes(entry.CertificateFile.FullName);
                                    byte[]? newContent = null;
                                    try
                                    {
                                        if (PEMWriter.TryRemovePublicKeyFromPEM(
                                                entry.Certificate.Thumbprint, contents, out newContent) &&
                                            newContent != null)
                                        {
                                            using var remaining = CertificateCollection.From(
                                                PEMReader.ImportPublicKeysFromPEM(newContent));
                                            if (remaining.Count == 0)
                                            {
                                                entry.CertificateFile.Delete();
                                                if (entry.PrivateKeyFile != null &&
                                                    entry.PrivateKeyFile.Exists)
                                                {
                                                    entry.PrivateKeyFile.Delete();
                                                }
                                            }
                                            else
                                            {
                                                await ReplacePemFileAsync(
                                                    entry.CertificateFile.FullName, newContent, ct).ConfigureAwait(false);
                                            }
                                        }
                                        else
                                        {
                                            entry.CertificateFile.Delete();
                                        }
                                        found = true;
                                    }
                                    finally
                                    {
                                        CryptoUtils.ZeroMemory(contents);
                                        if (newContent != null)
                                        {
                                            CryptoUtils.ZeroMemory(newContent);
                                        }
                                    }
                                }
                                // no PEM file, just delete the certificate file
                                else
                                {
                                    entry.CertificateFile.Delete();
                                    found = true;
                                }
                            }
                        }
                        retry = 0;
                    }
                    catch (IOException)
                    {
                        // file to delete may still be in use, retry
                        m_logger.DirectoryStoreLog3(thumbprint);
                        retry--;
                    }

                    if (found)
                    {
                        m_lastDirectoryCheck = DateTime.MinValue;
                        m_logger.DirectoryStoreLog4(thumbprint);
                    }
                }
                finally
                {
                    m_lock.Release();
                }

                if (retry > 0)
                {
                    await m_timeProvider.Delay(TimeSpan.FromMilliseconds(kRetryDelay), ct).ConfigureAwait(false);
                }
            } while (retry > 0);

            return found;
        }

        /// <inheritdoc/>
        public async Task<CertificateCollection> FindByThumbprintAsync(
            string thumbprint,
            CancellationToken ct = default)
        {
            var certificates = new CertificateCollection();

            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                Entry? entry = Find(thumbprint);

                if (entry != null)
                {
                    if (entry.CertificateWithPrivateKey != null)
                    {
                        certificates.Add(entry.CertificateWithPrivateKey);
                    }
                    else
                    {
                        certificates.Add(entry.Certificate);
                    }
                }

                return certificates;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Returns the path to the public key file.
        /// </summary>
        /// <param name="thumbprint">The thumbprint of the certificate.</param>
        /// <returns>The path.</returns>
        public string? GetPublicKeyFilePath(string thumbprint)
        {
            m_lock.Wait();
            try
            {
                Entry? entry = Find(thumbprint);

                if (entry == null)
                {
                    return null;
                }

                if (entry.CertificateFile == null || !entry.CertificateFile.Exists)
                {
                    return null;
                }

                return entry.CertificateFile.FullName;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Returns the path to the private key file.
        /// </summary>
        /// <param name="thumbprint">The thumbprint of the certificate.</param>
        /// <returns>The path.</returns>
        public string? GetPrivateKeyFilePath(string thumbprint)
        {
            m_lock.Wait();
            try
            {
                Entry? entry = Find(thumbprint);

                if (entry == null)
                {
                    return null;
                }

                if (entry.PrivateKeyFile == null || !entry.PrivateKeyFile.Exists)
                {
                    return null;
                }

                return entry.PrivateKeyFile.FullName;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <inheritdoc/>
        public bool SupportsLoadPrivateKey => true;

        /// <summary>
        /// Loads the private key from a PFX file in the certificate store.
        /// </summary>
        public async Task<Certificate?> LoadPrivateKeyAsync(
            string thumbprint,
            string? subjectName,
            string? applicationUri,
            NodeId certificateType,
            char[]? password,
            CancellationToken ct = default)
        {
            DirectoryInfo? privateKeySubdir = m_privateKeySubdir;
            DirectoryInfo? certificateSubdir = m_certificateSubdir;
            if (NoPrivateKeys ||
                privateKeySubdir == null ||
                certificateSubdir == null ||
                !certificateSubdir.Exists)
            {
                return null;
            }

            if (string.IsNullOrEmpty(thumbprint) &&
                string.IsNullOrEmpty(subjectName) &&
                string.IsNullOrEmpty(applicationUri))
            {
                return null;
            }

            for (int i = 0; ; i++)
            {
                bool certificateFound = false;
                Exception? importException = null;

                // Match against the certificates the store already parsed and
                // caches (re-read when the directory changes, and on every
                // retry). A store that is not cached yet is parsed only up to
                // the first match with a key file, so a lookup reads as many
                // certificate files as before and only the matching key file;
                // the rest of the store is read when that key cannot be loaded.
                var tried = new HashSet<string>(StringComparer.Ordinal);
                (List<(Certificate Certificate, FileInfo File)> candidates, bool complete) =
                    await FindPrivateKeyCandidatesAsync(
                        thumbprint,
                        subjectName,
                        applicationUri,
                        certificateType,
                        forceReload: i > 0,
                        stopAtFirstKey: true,
                        tried,
                        ct).ConfigureAwait(false);
                Certificate? loaded = TryLoadPrivateKey(
                    candidates,
                    privateKeySubdir,
                    password,
                    thumbprint,
                    tried,
                    ref certificateFound,
                    ref importException);
                if (loaded == null && !complete)
                {
                    (candidates, _) = await FindPrivateKeyCandidatesAsync(
                        thumbprint,
                        subjectName,
                        applicationUri,
                        certificateType,
                        forceReload: false,
                        stopAtFirstKey: false,
                        tried,
                        ct).ConfigureAwait(false);
                    loaded = TryLoadPrivateKey(
                        candidates,
                        privateKeySubdir,
                        password,
                        thumbprint,
                        tried,
                        ref certificateFound,
                        ref importException);
                }
                if (loaded != null)
                {
                    return loaded;
                }

                // found a certificate, but some error occurred
                if (certificateFound)
                {
                    if (importException != null)
                    {
                        if (m_logger.IsEnabled(LogLevel.Error))
                        {
                            m_logger.DirectoryStoreLog16(
                                importException,
                                thumbprint ?? "Unknown");
                        }
                    }
                    else if (m_logger.IsEnabled(LogLevel.Error))
                    {
                        m_logger.DirectoryStoreLog17(thumbprint ?? "Unknown");
                    }
                }
                else
                {
                    if (m_logger.IsEnabled(LogLevel.Debug))
                    {
                        m_logger.DirectoryStoreLog18(thumbprint ?? "Unknown");
                    }
                    // if no private key was found, no need to retry
                    break;
                }

                const int maxAttempts = 3;
                if (i >= maxAttempts)
                {
                    break;
                }
                // retry within a few ms
                const int retryDelay = 100;
                if (m_logger.IsEnabled(LogLevel.Information))
                {
                    m_logger.DirectoryStoreLog19(thumbprint ?? "Unknown", retryDelay);
                }
                await m_timeProvider.Delay(TimeSpan.FromMilliseconds(retryDelay), ct).ConfigureAwait(false);
            }

            return null;
        }

        /// <summary>
        /// Loads the private key of the first candidate whose key file can be
        /// imported and verified, trying the candidates in order. Disposes
        /// the candidates and records each tried certificate file.
        /// </summary>
        private Certificate? TryLoadPrivateKey(
            List<(Certificate Certificate, FileInfo File)> candidates,
            DirectoryInfo privateKeySubdir,
            char[]? password,
            string? thumbprint,
            HashSet<string> tried,
            ref bool certificateFound,
            ref Exception? importException)
        {
            try
            {
                foreach ((Certificate candidate, FileInfo file) in candidates)
                {
                    tried.Add(file.FullName);
                    try
                    {
                        string fileRoot = file.Name[..^file.Extension.Length];

                        StringBuilder filePath = new StringBuilder()
                            .Append(privateKeySubdir.FullName)
                            .Append(Path.DirectorySeparatorChar)
                            .Append(fileRoot);

                        X509KeyStorageFlags defaultStorageSet
                            = X509KeyStorageFlags.DefaultKeySet;
                        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                        {
                            defaultStorageSet |= X509KeyStorageFlags.EphemeralKeySet;
                        }
                        // By default keys are not persisted
                        defaultStorageSet |= X509KeyStorageFlags.Exportable;

                        X509KeyStorageFlags[] storageFlags =
                        [
                            defaultStorageSet | X509KeyStorageFlags.MachineKeySet,
                            defaultStorageSet | X509KeyStorageFlags.UserKeySet
                        ];

                        var privateKeyFilePfx = new FileInfo(filePath + kPfxExtension);
                        var privateKeyFilePem = new FileInfo(filePath + kPemExtension);
                        if (privateKeyFilePfx.Exists)
                        {
                            certificateFound = true;
                            foreach (X509KeyStorageFlags flag in storageFlags)
                            {
                                Certificate? certificate = null;
                                try
                                {
                                    certificate = Certificate.From(
                                        X509CertificateLoader.LoadPkcs12(
                                            File.ReadAllBytes(
                                                privateKeyFilePfx.FullName),
                                            password,
                                            flag));
                                    // The PFX must hold the certificate that was
                                    // matched: a cached entry can be older than a
                                    // PFX replaced in place, which then fails here
                                    // and the retry rereads the directory.
                                    if (string.Equals(
                                            certificate.Thumbprint,
                                            candidate.Thumbprint,
                                            StringComparison.OrdinalIgnoreCase) &&
                                        X509PfxUtils.VerifyKeyPair(
                                            certificate, certificate, true))
                                    {
                                        m_logger
                                            .DirectoryStoreLog5(
                                                certificate);
                                        return certificate;
                                    }
                                    m_logger
                                        .DirectoryStoreLog6(
                                            certificate);
                                    certificate.Dispose();
                                }
                                catch (Exception ex)
                                {
                                    m_logger
                                        .DirectoryStoreLog7(
                                            ex,
                                            certificate ?? candidate);
                                    importException = ex;
                                    certificate?.Dispose();
                                }
                            }
                        }
                        // if PFX file doesn't exist, check for PEM file.
                        else if (privateKeyFilePem.Exists)
                        {
                            certificateFound = true;
                            Certificate? certificate = null;
                            try
                            {
                                byte[] pemDataBlob = File.ReadAllBytes(
                                    privateKeyFilePem.FullName);
                                certificate = DefaultCertificateFactory.Instance
                                    .CreateWithPEMPrivateKey(
                                        candidate,
                                        pemDataBlob,
                                        password);
                                if (X509PfxUtils.VerifyKeyPair(
                                    certificate, certificate, true))
                                {
                                    m_logger
                                        .DirectoryStoreLog8(
                                            certificate);
                                    return certificate;
                                }
                                m_logger
                                    .DirectoryStoreLog9(
                                        certificate);
                                certificate.Dispose();
                            }
                            catch (Exception exception)
                            {
                                m_logger
                                    .DirectoryStoreLog10(
                                        exception,
                                        certificate ?? candidate);
                                certificate?.Dispose();
                                importException = exception;
                            }
                        }
                        else if (file.Extension
                                .Equals(kPemExtension, StringComparison.OrdinalIgnoreCase) &&
                            PEMReader.ContainsPrivateKey(File.ReadAllBytes(file.FullName)))
                        {
                            certificateFound = true;
                            Certificate? certificate = null;
                            try
                            {
                                byte[] pemDataBlob = File.ReadAllBytes(file.FullName);
                                certificate = DefaultCertificateFactory.Instance
                                    .CreateWithPEMPrivateKey(
                                        candidate,
                                        pemDataBlob,
                                        password);
                                if (X509PfxUtils.VerifyKeyPair(
                                    certificate, certificate, true))
                                {
                                    m_logger
                                        .DirectoryStoreLog11(
                                            certificate);
                                    return certificate;
                                }
                                m_logger
                                    .DirectoryStoreLog12(
                                        certificate);
                                certificate.Dispose();
                            }
                            catch (Exception exception)
                            {
                                m_logger
                                    .DirectoryStoreLog13(
                                        exception,
                                        certificate ?? candidate);
                                certificate?.Dispose();
                                importException = exception;
                            }
                        }
                        else
                        {
                            m_logger
                                .DirectoryStoreLog14(
                                    candidate);
                        }
                    }
                    catch (Exception e)
                    {
                        if (m_logger.IsEnabled(LogLevel.Error))
                        {
                            m_logger.DirectoryStoreLog15(e, thumbprint ?? "Unknown");
                        }
                    }
                }
            }
            finally
            {
                DisposeCandidates(candidates);
            }

            return null;
        }

        /// <summary>
        /// Releases the candidates of a private key search.
        /// </summary>
        /// <remarks>
        /// Kept out of the finally and catch blocks of the callers: a loop inside a handler makes the
        /// JIT compile the whole method with full optimization on its first call.
        /// </remarks>
        private static void DisposeCandidates(List<(Certificate Certificate, FileInfo File)> candidates)
        {
            foreach ((Certificate candidate, FileInfo _) in candidates)
            {
                candidate.Dispose();
            }
        }

        /// <summary>
        /// Releases the certificates of a file that were not transferred to an entry. Kept out of the
        /// finally block of the caller, see <see cref="DisposeCandidates"/>.
        /// </summary>
        private static void DisposeLeftovers(List<Certificate> loaded)
        {
            foreach (Certificate? leftover in loaded)
            {
                leftover?.Dispose();
            }
        }

        /// <summary>
        /// Returns whether every cached entry was read by the last directory
        /// scan and the directory still holds exactly the certificate files
        /// that scan read, each with the same size and last write time. This
        /// includes files that could not be parsed.
        /// </summary>
        private bool AreScannedFilesUnchanged(Dictionary<string, Entry> entries)
        {
            foreach (Entry entry in entries.Values)
            {
                if (entry.FileIndex < 0)
                {
                    return false;
                }
            }
            DirectoryInfo? certSubdir = m_certificateSubdir;
            if (certSubdir == null)
            {
                return false;
            }
            try
            {
                FileInfo[] current = [
                    .. certSubdir.GetFiles(kCertSearchString),
                    .. certSubdir.GetFiles(kPemCertSearchString)];
                if (current.Length != m_scannedFiles.Count)
                {
                    return false;
                }
                for (int i = 0; i < current.Length; i++)
                {
                    (string path, long length, DateTime lastWriteTimeUtc) = m_scannedFiles[i];
                    if (!string.Equals(current[i].FullName, path, StringComparison.Ordinal) ||
                        current[i].Length != length ||
                        current[i].LastWriteTimeUtc != lastWriteTimeUtc)
                    {
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        /// Returns the store certificates that match the private-key lookup,
        /// once per file it was read from, in store order, skipping the
        /// files in <paramref name="skip"/>.
        /// </summary>
        /// <remarks>
        /// The caller owns the returned certificate references. The store's
        /// cached entries are reused when the directory is unchanged; with
        /// <paramref name="forceReload"/> they are read from disk again. When
        /// the entries are read from disk and <paramref name="stopAtFirstKey"/>
        /// is set, reading stops after the first match that has a key file,
        /// and the result is reported as not complete.
        /// </remarks>
        private async Task<(List<(Certificate Certificate, FileInfo File)> Candidates, bool Complete)>
            FindPrivateKeyCandidatesAsync(
                string? thumbprint,
                string? subjectName,
                string? applicationUri,
                NodeId certificateType,
                bool forceReload,
                bool stopAtFirstKey,
                HashSet<string> skip,
                CancellationToken ct)
        {
            var candidates = new List<(Certificate Certificate, FileInfo File)>();
            await m_lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (forceReload)
                {
                    m_lastDirectoryCheck = DateTime.MinValue;
                }

                Func<Entry, bool>? stopAfter = null;
                if (stopAtFirstKey)
                {
                    stopAfter = entry =>
                        (entry.PrivateKeyFile != null ||
                            entry.CertificateFile.Extension.Equals(kPemExtension, StringComparison.OrdinalIgnoreCase)) &&
                        IsPrivateKeyMatch(entry, thumbprint, subjectName, applicationUri, certificateType);
                }

                int scans = m_scanCount;
                Dictionary<string, Entry> entries = Load(thumbprint: null, stopAfter, out bool complete);
                if (scans == m_scanCount && !AreScannedFilesUnchanged(entries))
                {
                    // The entries came from the cache, but a certificate file
                    // was rewritten in place (same name and file count), which
                    // the directory checks in Load do not detect, or an entry
                    // was not read from the directory: read the store again.
                    m_lastDirectoryCheck = DateTime.MinValue;
                    entries = Load(thumbprint: null, stopAfter, out complete);
                }

                // Every file a matching certificate was read from is a
                // candidate, in the order the files were read, so the result
                // is the same as trying each file in turn.
                var matches = new List<(int FileIndex, int IndexInFile, FileInfo File, Entry Entry)>();
                foreach (Entry entry in entries.Values)
                {
                    if (entry.Certificate == null ||
                        entry.CertificateFile == null ||
                        !IsPrivateKeyMatch(entry, thumbprint, subjectName, applicationUri, certificateType))
                    {
                        continue;
                    }

                    if (entry.DuplicateFiles != null)
                    {
                        foreach ((FileInfo duplicate, int duplicateIndex, int duplicateIndexInFile) in entry.DuplicateFiles)
                        {
                            if (!skip.Contains(duplicate.FullName))
                            {
                                matches.Add((duplicateIndex, duplicateIndexInFile, duplicate, entry));
                            }
                        }
                    }
                    if (!skip.Contains(entry.CertificateFile.FullName))
                    {
                        matches.Add((entry.FileIndex, entry.IndexInFile, entry.CertificateFile, entry));
                    }
                }
                foreach ((int _, int _, FileInfo file, Entry entry) in matches
                    .OrderBy(m => m.FileIndex)
                    .ThenBy(m => m.IndexInFile))
                {
                    candidates.Add((entry.Certificate.AddRef(), file));
                }

                return (candidates, complete);
            }
            catch
            {
                DisposeCandidates(candidates);
                throw;
            }
            finally
            {
                m_lock.Release();
            }
        }

        /// <summary>
        /// Whether a store entry matches a private-key lookup; a certificate
        /// that cannot be matched is logged and skipped.
        /// </summary>
        private bool IsPrivateKeyMatch(
            Entry entry,
            string? thumbprint,
            string? subjectName,
            string? applicationUri,
            NodeId certificateType)
        {
            try
            {
                return MatchesPrivateKeyLookup(
                    entry.Certificate,
                    thumbprint,
                    subjectName,
                    applicationUri,
                    certificateType);
            }
            catch (Exception e)
            {
                if (m_logger.IsEnabled(LogLevel.Error))
                {
                    m_logger.DirectoryStoreLog15(e, thumbprint ?? "Unknown");
                }
                return false;
            }
        }

        /// <summary>
        /// Whether a store certificate matches a private-key lookup by
        /// thumbprint, subject (distinguished name or common name),
        /// application URI and certificate type.
        /// </summary>
        internal static bool MatchesPrivateKeyLookup(
            Certificate certificate,
            string? thumbprint,
            string? subjectName,
            string? applicationUri,
            NodeId certificateType)
        {
            if (!string.IsNullOrEmpty(thumbprint) &&
                !string.Equals(
                    certificate.Thumbprint,
                    thumbprint,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(subjectName) &&
                !X509Utils.CompareDistinguishedName(
                    subjectName!,
                    certificate.Subject))
            {
                if (subjectName!.Contains('=', StringComparison.Ordinal))
                {
                    return false;
                }

                if (!X509Utils
                        .ParseDistinguishedName(certificate.Subject)
                        .Any(s => s.Equals(
                            "CN=" + subjectName,
                            StringComparison.Ordinal)))
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(applicationUri) &&
                !X509Utils.CompareApplicationUriWithCertificate(
                    certificate, applicationUri!))
            {
                return false;
            }

            return CertificateIdentifier.ValidateCertificateType(
                certificate,
                certificateType);
        }

        /// <inheritdoc/>
        public Task<StatusCode> IsRevokedAsync(
            Certificate issuer,
            Certificate certificate,
            CancellationToken ct = default)
        {
            if (issuer == null)
            {
                throw new ArgumentNullException(nameof(issuer));
            }

            if (certificate == null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            return Task.FromResult(X509Utils.GetRevocationStatus(
                GetCachedCrls(), issuer, certificate, m_timeProvider.GetUtcNow().UtcDateTime));
        }

        /// <summary>
        /// Returns the parsed CRLs for this store, caching them so the CRL
        /// files are re-read and re-parsed only when the CRL directory changes
        /// (detected via a per-file name/length/last-write-time signature).
        /// The parsed <see cref="X509CRL"/> instances are immutable and are
        /// safe to share across concurrent revocation checks. The read path is
        /// lock-free; only a (rare) rebuild takes a lock.
        /// </summary>
        private X509CRL[] GetCachedCrls()
        {
            DirectoryInfo? crlSubdir = m_crlSubdir;
            if (crlSubdir == null)
            {
                return [];
            }

            // Use a fresh DirectoryInfo so the shared m_crlSubdir is not
            // mutated (Refresh) by parallel revocation checks.
            var directory = new DirectoryInfo(crlSubdir.FullName);
            if (!directory.Exists)
            {
                return [];
            }

            FileInfo[] files = directory.GetFiles("*" + kCrlExtension);

            // GetFiles does not guarantee a stable order; sort by name so the
            // cache signature comparison is order-independent.
            Array.Sort(files, static (a, b) => string.CompareOrdinal(a.Name, b.Name));

            // Bound the staleness window: even when the (name, length, mtime)
            // signature is unchanged, re-read from disk once the snapshot is
            // older than kCrlCacheMaxAge. This defends revocation freshness
            // against an out-of-band CRL replacement that preserves all three
            // signature fields (e.g. a timestamp-preserving sync).
            long nowTicks = m_timeProvider.GetUtcNow().UtcTicks;
            long maxAgeTicks = kCacheMaxAge.Ticks;

            // Lock-free fast path: reuse the cache when the files are unchanged
            // and the snapshot is still within its max age.
            CrlCacheEntry? cache = m_crlCache;
            if (cache != null &&
                nowTicks - cache.BuiltTicks <= maxAgeTicks &&
                cache.Matches(files))
            {
                return cache.Crls;
            }

            lock (m_crlCacheLock)
            {
                // Re-check under the lock in case another thread just rebuilt.
                cache = m_crlCache;
                if (cache != null &&
                    nowTicks - cache.BuiltTicks <= maxAgeTicks &&
                    cache.Matches(files))
                {
                    return cache.Crls;
                }

                var crls = new List<X509CRL>(files.Length);
                string[] names = new string[files.Length];
                long[] lengths = new long[files.Length];
                long[] ticks = new long[files.Length];

                for (int i = 0; i < files.Length; i++)
                {
                    FileInfo file = files[i];
                    names[i] = file.Name;
                    lengths[i] = file.Length;
                    ticks[i] = file.LastWriteTimeUtc.Ticks;

                    try
                    {
                        crls.Add(new X509CRL(file.FullName));
                    }
                    catch (Exception e)
                    {
                        if (m_logger.IsEnabled(LogLevel.Error))
                        {
                            m_logger.DirectoryStoreLog20(e, file.FullName, StorePath);
                        }
                    }
                }

                var entry = new CrlCacheEntry([.. crls], names, lengths, ticks, nowTicks);
                m_crlCache = entry;
                return entry.Crls;
            }
        }

        /// <inheritdoc/>
        public bool SupportsCRLs => true;

        /// <inheritdoc/>
        public Task<X509CRLCollection> EnumerateCRLsAsync(CancellationToken ct = default)
        {
            var crls = new X509CRLCollection();

            // check for CRL.
            DirectoryInfo? crlSubdir = m_crlSubdir;
            crlSubdir?.Refresh();
            if (crlSubdir is { Exists: true })
            {
                foreach (FileInfo file in crlSubdir.GetFiles("*" + kCrlExtension))
                {
                    try
                    {
                        var crl = new X509CRL(file.FullName);
                        crls.Add(crl);
                    }
                    catch (Exception e)
                    {
                        if (m_logger.IsEnabled(LogLevel.Error))
                        {
                            m_logger.DirectoryStoreLog21(e, file.FullName, StorePath);
                        }
                    }
                }
            }

            return Task.FromResult(crls);
        }

        /// <inheritdoc/>
        public async Task<X509CRLCollection> EnumerateCRLsAsync(
            Certificate issuer,
            bool validateUpdateTime = true,
            CancellationToken ct = default)
        {
            if (issuer == null)
            {
                throw new ArgumentNullException(nameof(issuer));
            }

            var crls = new X509CRLCollection();
            foreach (X509CRL crl in await EnumerateCRLsAsync(ct).ConfigureAwait(false))
            {
                if (!X509Utils.CompareDistinguishedName(crl.IssuerName, issuer.SubjectName))
                {
                    continue;
                }

                if (!crl.VerifySignature(issuer, false))
                {
                    continue;
                }

                if (!validateUpdateTime ||
                    (
                        crl.ThisUpdate <= DateTime.UtcNow &&
                        (crl.NextUpdate == DateTime.MinValue || crl.NextUpdate >= DateTime.UtcNow)))
                {
                    crls.Add(crl);
                }
            }

            return crls;
        }

        /// <inheritdoc/>
        public async Task AddCRLAsync(X509CRL crl, CancellationToken ct = default)
        {
            if (crl == null)
            {
                throw new ArgumentNullException(nameof(crl));
            }

            Certificate? issuer = null;
            using CertificateCollection certificates = await EnumerateAsync(ct).ConfigureAwait(
                false);
            foreach (Certificate certificate in certificates)
            {
                if (X509Utils.CompareDistinguishedName(certificate.SubjectName, crl.IssuerName) &&
                    crl.VerifySignature(certificate, false))
                {
                    issuer = certificate;
                    break;
                }
            }

            if (issuer == null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadCertificateInvalid,
                    "Could not find issuer of the CRL.");
            }

            DirectoryInfo crlSubdir = m_crlSubdir ?? throw new InvalidOperationException("Store is not open.");
            var builder = new StringBuilder();
            builder.Append(crlSubdir.FullName).Append(Path.DirectorySeparatorChar)
                .Append(GetFileName(issuer))
                .Append(kCrlExtension);

            var fileInfo = new FileInfo(builder.ToString());

            if (fileInfo.Directory is { Exists: false } parentDir)
            {
                parentDir.Create();
            }

            File.WriteAllBytes(fileInfo.FullName, crl.RawData);

            // Invalidate the CRL cache so the next revocation check re-parses.
            m_crlCache = null;
        }

        /// <inheritdoc/>
        public Task<bool> DeleteCRLAsync(X509CRL crl, CancellationToken ct = default)
        {
            if (crl == null)
            {
                throw new ArgumentNullException(nameof(crl));
            }

            DirectoryInfo? crlSubdir = m_crlSubdir;
            crlSubdir?.Refresh();
            if (crlSubdir is { Exists: true })
            {
                foreach (FileInfo fileInfo in crlSubdir.GetFiles("*" + kCrlExtension))
                {
                    if (fileInfo.Length == crl.RawData.Length)
                    {
                        byte[] bytes = File.ReadAllBytes(fileInfo.FullName);

                        if (Utils.IsEqual(bytes, crl.RawData))
                        {
                            fileInfo.Delete();

                            // Invalidate the CRL cache so the next revocation
                            // check re-parses.
                            m_crlCache = null;
                            return Task.FromResult(true);
                        }
                    }
                }
            }

            return Task.FromResult(false);
        }

        /// <summary>
        /// Reads the current contents of the directory from disk.
        /// </summary>
        private Dictionary<string, Entry> Load(string? thumbprint)
        {
            return Load(thumbprint, stopAfter: null, out _);
        }

        /// <summary>
        /// Reads the current contents of the directory from disk, stopping
        /// after the file with the certificate <paramref name="thumbprint"/>
        /// or with the first entry for which <paramref name="stopAfter"/>
        /// returns true. Then <paramref name="complete"/> is false and the
        /// next load reads the directory again.
        /// </summary>
        private Dictionary<string, Entry> Load(string? thumbprint, Func<Entry, bool>? stopAfter, out bool complete)
        {
            complete = true;
            DateTime now = m_timeProvider.GetUtcNow().UtcDateTime;

            // refresh the directories.
            DirectoryInfo? certSubdir = m_certificateSubdir;
            certSubdir?.Refresh();

            if (!NoPrivateKeys)
            {
                m_privateKeySubdir?.Refresh();
            }

            // check if store exists.
            if (certSubdir == null || !certSubdir.Exists)
            {
                ClearCertificates();
                return m_certificates;
            }

            // check if cache is still good.
            if ((certSubdir.LastWriteTimeUtc < m_lastDirectoryCheck) &&
                (now - m_lastDirectoryCheck) <= kCacheMaxAge &&
                (
                    NoPrivateKeys ||
                    m_privateKeySubdir == null ||
                    !m_privateKeySubdir.Exists ||
                    m_privateKeySubdir.LastWriteTimeUtc < m_lastDirectoryCheck))
            {
                // Cross-validate cache using actual file count. The directory
                // LastWriteTimeUtc on Windows can be stale across DirectoryInfo
                // instances (and across processes) when another handle modifies
                // the directory, so a successful Refresh() does not guarantee a
                // current value. Comparing the cached entry count to the
                // current file count detects external changes without re-parsing
                // every certificate file in the common (unchanged) case. The
                // kCacheMaxAge bound above additionally caps how long a stale
                // same-count snapshot can be served against an in-place edit.
                int onDiskCount = certSubdir.GetFiles(kCertSearchString).Length +
                    certSubdir.GetFiles(kPemCertSearchString).Length;
                if (onDiskCount == m_certificates.Count)
                {
                    return m_certificates;
                }
            }

            ClearCertificates();
            m_lastDirectoryCheck = now;
            bool incompleteSearch = false;

            IEnumerable<FileInfo> files = certSubdir
                .GetFiles(kCertSearchString)
                .Concat(certSubdir.GetFiles(kPemCertSearchString));

            m_scanCount++;
            int fileIndex = -1;
            foreach (FileInfo file in files)
            {
                fileIndex++;
                // Every file is recorded, also one that fails to parse, so a
                // later in-place repair is noticed (see AreScannedFilesUnchanged).
                try
                {
                    m_scannedFiles.Add((file.FullName, file.Length, file.LastWriteTimeUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    m_scannedFiles.Add((file.FullName, -1, DateTime.MinValue));
                }
                // Each Certificate.From(...) handle below is owned directly by
                // the Entry it is placed into (no intermediate collection that
                // would AddRef and orphan the original handle). Any handle not
                // yet transferred to an Entry is disposed on failure.
                var loaded = new List<Certificate>();
                try
                {
                    if (file.Extension
                        .Equals(kPemExtension, StringComparison.OrdinalIgnoreCase))
                    {
                        X509Certificate2Collection pemCerts =
                            PEMReader.ImportPublicKeysFromPEM(
                                File.ReadAllBytes(file.FullName));
                        foreach (X509Certificate2 pemCert in pemCerts)
                        {
                            loaded.Add(Certificate.From(pemCert));
                        }
                    }
                    else
                    {
                        loaded.Add(
                            Certificate.From(
                                X509CertificateLoader.LoadCertificate(
                                    File.ReadAllBytes(file.FullName))));
                    }

                    for (int ii = 0; ii < loaded.Count; ii++)
                    {
                        Certificate certificate = loaded[ii];
                        var entry = new Entry
                        {
                            // Entry takes sole ownership of this handle.
                            Certificate = certificate,
                            CertificateFile = file,
                            FileIndex = fileIndex,
                            IndexInFile = ii,
                            PrivateKeyFile = null!,
                            CertificateWithPrivateKey = null!,
                            LastWriteTimeUtc = file.LastWriteTimeUtc
                        };
                        // Ownership transferred to the entry; clear the slot so
                        // the finally-block does not also dispose it.
                        loaded[ii] = null!;

                        if (!NoPrivateKeys && m_privateKeySubdir is { } pkSubdir)
                        {
                            string fileRoot = file.Name[
                                ..(entry.CertificateFile.Name.Length -
                                    entry.CertificateFile.Extension.Length)
                            ];

                            StringBuilder filePath = new StringBuilder()
                                .Append(pkSubdir.FullName)
                                .Append(Path.DirectorySeparatorChar)
                                .Append(fileRoot);

                            // check for PFX file.
                            entry.PrivateKeyFile = new FileInfo(filePath + kPfxExtension);

                            // note: only obtain the filenames for delete, loading the private keys
                            // without authorization causes false negatives (LogErrors)
                            if (!entry.PrivateKeyFile.Exists)
                            {
                                // check for PEM file.
                                entry.PrivateKeyFile = new FileInfo(filePath + kPemExtension);

                                if (!entry.PrivateKeyFile.Exists)
                                {
                                    entry.PrivateKeyFile = null;
                                }
                            }
                        }

                        // If an entry with this thumbprint already exists in
                        // the dictionary (e.g., the cert file contains a
                        // duplicate thumbprint), dispose the previous entry
                        // before overwriting it to avoid leaking the
                        // Certificate reference.
                        if (m_certificates.TryGetValue(
                                entry.Certificate.Thumbprint,
                                out Entry? existing) &&
                            existing != null)
                        {
                            // Remember the earlier files of the certificate:
                            // the private-key lookup tries each of them.
                            if (existing.CertificateFile != null &&
                                !string.Equals(
                                    existing.CertificateFile.FullName,
                                    file.FullName,
                                    StringComparison.Ordinal))
                            {
                                entry.DuplicateFiles = existing.DuplicateFiles ?? [];
                                entry.DuplicateFiles.Add(
                                    (existing.CertificateFile, existing.FileIndex, existing.IndexInFile));
                            }
                            else
                            {
                                // Repeated in the same file: the earliest
                                // position counts, as in a per-certificate scan.
                                entry.DuplicateFiles = existing.DuplicateFiles;
                                entry.IndexInFile = existing.IndexInFile;
                            }
                            existing.Certificate?.Dispose();
                            existing.CertificateWithPrivateKey?.Dispose();
                        }

                        m_certificates[entry.Certificate.Thumbprint] = entry;

                        if (!incompleteSearch &&
                            ((!string.IsNullOrEmpty(thumbprint) &&
                                thumbprint!.Equals(
                                    entry.Certificate.Thumbprint,
                                    StringComparison.OrdinalIgnoreCase)) ||
                            (stopAfter != null && stopAfter(entry))))
                        {
                            incompleteSearch = true;
                        }
                    }

                    if (incompleteSearch)
                    {
                        break;
                    }
                }
                catch (Exception e)
                {
                    if (m_logger.IsEnabled(LogLevel.Error))
                    {
                        m_logger.DirectoryStoreLog22(e, file.FullName);
                    }
                }
                finally
                {
                    // Dispose any loaded handle that was not transferred to an
                    // Entry (e.g. an exception occurred mid-iteration).
                    DisposeLeftovers(loaded);
                }
            }

            if (incompleteSearch)
            {
                complete = false;
                m_lastDirectoryCheck = DateTime.MinValue;
            }

            if (m_logger.IsEnabled(LogLevel.Information))
            {
                m_logger.DirectoryStoreLog23(
                    StorePath,
                    m_certificates.Count);
            }

            return m_certificates;
        }

        /// <summary>
        /// Finds the public key for the certificate.
        /// </summary>
        private Entry? Find(string thumbprint)
        {
            IDictionary<string, Entry> certificates = Load(thumbprint);

            Entry? entry = null;

            if (!string.IsNullOrEmpty(thumbprint) &&
                !certificates.TryGetValue(thumbprint, out entry))
            {
                return null;
            }

            return entry;
        }

        /// <summary>
        /// Clear the certificate cache.
        /// </summary>
        private void ClearCertificates()
        {
            foreach (Entry entry in m_certificates.Values)
            {
                entry.Certificate?.Dispose();
                entry.CertificateWithPrivateKey?.Dispose();
            }
            m_certificates.Clear();
            m_scannedFiles.Clear();
        }

        /// <summary>
        /// Returns the file name to use for the certificate.
        /// </summary>
        private static string GetFileName(Certificate certificate)
        {
            // build file name.
            string commonName = certificate.FriendlyName;

            List<string> names = X509Utils.ParseDistinguishedName(certificate.Subject);

            for (int ii = 0; ii < names.Count; ii++)
            {
                if (names[ii].StartsWith("CN=", StringComparison.Ordinal))
                {
                    commonName = names[ii][3..].Trim();
                    break;
                }
            }

            var fileName = new StringBuilder();

            // remove any special characters.
            for (int ii = 0; ii < commonName.Length; ii++)
            {
                char ch = commonName[ii];

                if ("<>:\"/\\|?*".Contains(ch, StringComparison.Ordinal))
                {
                    ch = '+';
                }

                fileName.Append(ch);
            }

            string signatureQualifier = X509Utils.GetECDsaQualifier(certificate);
            if (!string.IsNullOrEmpty(signatureQualifier))
            {
                fileName.Append(" [")
                    .Append(signatureQualifier)
                    .Append(']');
            }

            fileName.Append(" [")
                .Append(certificate.Thumbprint)
                .Append(']');

            return fileName.ToString();
        }

        /// <summary>
        /// Writes the data to a file.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        private FileInfo? WriteFile(
            byte[] data,
            string fileName,
            bool includePrivateKey,
            bool allowOverride = false)
        {
            var filePath = new StringBuilder();
            bool storeDirectoryExisted = Directory?.Exists == true;

            if (Directory is { Exists: false } storeDir)
            {
                storeDir.Create();
            }

            if (includePrivateKey)
            {
                if (m_privateKeySubdir == null)
                {
                    // nothing to do
                    return null!;
                }
                filePath.Append(m_privateKeySubdir.FullName);
            }
            else
            {
                DirectoryInfo certSubdir = m_certificateSubdir
                    ?? throw new InvalidOperationException("Store is not open.");
                filePath.Append(certSubdir.FullName);
            }

            filePath.Append(Path.DirectorySeparatorChar)
                .Append(fileName);

            if (includePrivateKey)
            {
                filePath.Append(kPfxExtension);
            }
            else
            {
                filePath.Append(kCertExtension);
            }

            // create the directory.
            var fileInfo = new FileInfo(filePath.ToString());
            bool directoryExisted = fileInfo.Directory?.Exists == true && (!m_noSubDirs || storeDirectoryExisted);
            bool fileExisted = fileInfo.Exists;
            if (fileInfo.Directory is { Exists: false } parentDir)
            {
                parentDir.Create();
            }

            bool restrictPrivateKey = includePrivateKey && RestrictPrivateKeyAccess;
            if (restrictPrivateKey)
            {
                RestrictPrivateDirectory(fileInfo.Directory, directoryExisted);
                if (fileExisted)
                {
                    // An existing file keeps its own explicit permissions, which the
                    // directory change does not alter. Restrict it before the new key
                    // material is written so the bytes are never briefly world-readable.
                    RestrictPrivateFile(fileInfo, existed: true);
                }
            }

            // write file.
            FileMode fileMode = allowOverride ? FileMode.OpenOrCreate : FileMode.Create;
            var writer = new BinaryWriter(fileInfo.Open(fileMode, FileAccess.Write));
            try
            {
                writer.Write(data);
            }
            finally
            {
                writer.Flush();
                writer.Dispose();
            }

            if (restrictPrivateKey)
            {
                RestrictPrivateFile(fileInfo, fileExisted);
            }

            m_certificateSubdir?.Refresh();
            m_privateKeySubdir?.Refresh();

            return fileInfo;
        }

        private void RestrictPrivateDirectory(DirectoryInfo? directory, bool existed)
        {
            if (directory == null)
            {
                return;
            }

            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    RestrictPrivateWindowsDirectory(directory);
                }
#if NET8_0_OR_GREATER
                else
                {
                    File.SetUnixFileMode(
                        directory.FullName,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
#endif
            }
            catch (UnauthorizedAccessException ex) when (existed && HasPrivateAccess(directory))
            {
                m_logger.PrivatePermissionsUnchanged(ex, directory.FullName);
            }
        }

        private void RestrictPrivateFile(FileInfo file, bool existed)
        {
            try
            {
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    RestrictPrivateWindowsFile(file);
                }
#if NET8_0_OR_GREATER
                else
                {
                    File.SetUnixFileMode(file.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
#endif
            }
            catch (UnauthorizedAccessException ex) when (existed && HasPrivateAccess(file))
            {
                m_logger.PrivatePermissionsUnchanged(ex, file.FullName);
            }
        }

        private static bool HasPrivateAccess(FileSystemInfo path)
        {
#if NET8_0_OR_GREATER
            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode required = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if (path is DirectoryInfo)
                {
                    required |= UnixFileMode.UserExecute;
                }
                return File.GetUnixFileMode(path.FullName) == required;
            }
#endif
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return path is DirectoryInfo directory
                    ? HasPrivateWindowsAccess(directory.GetAccessControl(), isDirectory: true)
                    : HasPrivateWindowsAccess(((FileInfo)path).GetAccessControl(), isDirectory: false);
            }
            // .NET Framework cannot read Unix modes portably (the stat layout is platform
            // specific), so it fails closed. chmod only fails for a caller that neither owns
            // the path nor is root, and such a caller could not use a 0700 path anyway.
            return false;
        }

#pragma warning disable CA1416 // These helpers are reached only after a Windows platform check.
        private static void RestrictPrivateWindowsDirectory(DirectoryInfo directory)
        {
            DirectorySecurity security = directory.GetAccessControl();
            SetPrivateAccessRules(security, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            directory.SetAccessControl(security);
        }

        private static void RestrictPrivateWindowsFile(FileInfo file)
        {
            FileSecurity security = file.GetAccessControl();
            SetPrivateAccessRules(security, InheritanceFlags.None);
            file.SetAccessControl(security);
        }

        private static void SetPrivateAccessRules(FileSystemSecurity security, InheritanceFlags inheritance)
        {
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule rule in security.GetAccessRules(
                includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)))
            {
                security.RemoveAccessRuleSpecific(rule);
            }
            using var identity = WindowsIdentity.GetCurrent();
            security.AddAccessRule(new FileSystemAccessRule(
                identity.User!, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
        }

        private static bool HasPrivateWindowsAccess(FileSystemSecurity security, bool isDirectory)
        {
            var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            if (descriptor.DiscretionaryAcl == null)
            {
                return false;
            }
            using var identity = WindowsIdentity.GetCurrent();
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            FileSystemRights granted = 0;
            FileSystemRights denied = 0;
            const FileSystemRights metadataOnlyRights =
                FileSystemRights.ReadPermissions | FileSystemRights.Synchronize;
            foreach (FileSystemAccessRule rule in security.GetAccessRules(
                includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
            {
                bool currentUser = rule.IdentityReference == identity.User;
                if (rule.AccessControlType == AccessControlType.Allow &&
                    (rule.FileSystemRights & ~metadataOnlyRights) != 0 &&
                    !currentUser &&
                    rule.IdentityReference != system &&
                    rule.IdentityReference != administrators)
                {
                    return false;
                }
                if (currentUser && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0)
                {
                    if (rule.AccessControlType == AccessControlType.Allow)
                    {
                        granted |= rule.FileSystemRights;
                    }
                    else
                    {
                        denied |= rule.FileSystemRights;
                    }
                }
            }
            FileSystemRights required = (isDirectory ? FileSystemRights.ReadAndExecute : FileSystemRights.Read) |
                FileSystemRights.Write;
            return (granted & ~denied & required) == required;
        }
#pragma warning restore CA1416

        /// <summary>
        /// Writes replacement PEM contents to a temporary file and atomically replaces the existing file.
        /// </summary>
        private static async Task ReplacePemFileAsync(string fileName, byte[] contents, CancellationToken ct)
        {
            string temporaryFile = fileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
#if NET5_0_OR_GREATER
                    await stream.WriteAsync(contents.AsMemory(), ct).ConfigureAwait(false);
#else
                    await stream.WriteAsync(contents, 0, contents.Length, ct).ConfigureAwait(false);
#endif
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                File.Replace(temporaryFile, fileName, null);
            }
            finally
            {
                if (File.Exists(temporaryFile))
                {
                    File.Delete(temporaryFile);
                }
            }
        }

        private class Entry
        {
            public FileInfo CertificateFile = null!;
            public Certificate Certificate = null!;
            public FileInfo? PrivateKeyFile;
            public Certificate? CertificateWithPrivateKey;
            public DateTime LastWriteTimeUtc;

            /// <summary>
            /// The position of <see cref="CertificateFile"/> in the directory
            /// scan that read it, or -1 when the entry was not read by a scan.
            /// </summary>
            public int FileIndex = -1;

            /// <summary>
            /// The position of the certificate within <see cref="CertificateFile"/>
            /// (a PEM file can hold several).
            /// </summary>
            public int IndexInFile;

            /// <summary>
            /// Earlier files of the store that hold the same certificate, with
            /// their scan positions, or <see langword="null"/>.
            /// </summary>
            public List<(FileInfo File, int FileIndex, int IndexInFile)>? DuplicateFiles;
        }

        /// <summary>
        /// Immutable snapshot of the parsed CRLs together with a signature of
        /// the CRL files they were parsed from (file name, length and last
        /// write time). Used to avoid re-parsing the CRL files on every
        /// revocation check while still detecting changes on disk.
        /// </summary>
        private sealed class CrlCacheEntry
        {
            public CrlCacheEntry(
                X509CRL[] crls,
                string[] names,
                long[] lengths,
                long[] ticks,
                long builtTicks)
            {
                Crls = crls;
                BuiltTicks = builtTicks;
                m_names = names;
                m_lengths = lengths;
                m_ticks = ticks;
            }

            public X509CRL[] Crls { get; }

            /// <summary>
            /// UTC tick count (from the store's TimeProvider) at which this
            /// snapshot was built; used to bound the cache max age.
            /// </summary>
            public long BuiltTicks { get; }

            /// <summary>
            /// Returns true when the supplied (name-sorted) CRL files match the
            /// files this entry was parsed from.
            /// </summary>
            public bool Matches(FileInfo[] files)
            {
                if (files.Length != m_names.Length)
                {
                    return false;
                }

                for (int i = 0; i < files.Length; i++)
                {
                    if (!string.Equals(files[i].Name, m_names[i], StringComparison.Ordinal) ||
                        files[i].Length != m_lengths[i] ||
                        files[i].LastWriteTimeUtc.Ticks != m_ticks[i])
                    {
                        return false;
                    }
                }

                return true;
            }

            private readonly string[] m_names;
            private readonly long[] m_lengths;
            private readonly long[] m_ticks;
        }

        // CA2213: m_lock SemaphoreSlim cannot be disposed because the
        // store supports being re-opened (Open/Close lifecycle); disposing
        // the lock would break that pattern. m_cache.Dispose() IS called in
        // Dispose(bool) at line 116 but the analyzer's flow analysis misses
        // it because it sits inside ``if (disposing)``.
#pragma warning disable CA2213
        private readonly SemaphoreSlim m_lock = new(1, 1);
        private readonly ILogger m_logger;
        private readonly CertificateCache m_cache;
        private readonly TimeProvider m_timeProvider;
#pragma warning restore CA2213
        private readonly bool m_noSubDirs;
        private DirectoryInfo? m_certificateSubdir;
        private DirectoryInfo? m_crlSubdir;
        private DirectoryInfo? m_privateKeySubdir;
        private readonly Dictionary<string, Entry> m_certificates;

        /// <summary>
        /// Path, size and last write time of every certificate file read by
        /// the directory scan that filled <see cref="m_certificates"/>.
        /// </summary>
        private readonly List<(string Path, long Length, DateTime LastWriteTimeUtc)> m_scannedFiles = [];

        /// <summary>
        /// Number of directory scans, to tell a cached load from a scan.
        /// </summary>
        private int m_scanCount;
        private DateTime m_lastDirectoryCheck;

        /// <summary>
        /// Upper bound on how long a cached certificate or CRL snapshot is
        /// served before it is re-read from disk, even when the directory /
        /// per-file freshness signature is unchanged. Bounds the staleness
        /// window against an out-of-band, same-signature in-place replacement
        /// of a trusted certificate or CRL (e.g. a timestamp-preserving sync).
        /// </summary>
        private static readonly TimeSpan kCacheMaxAge = TimeSpan.FromSeconds(30);
        private readonly Lock m_crlCacheLock = new();
        private volatile CrlCacheEntry? m_crlCache;
    }

    /// <summary>
    /// Source-generated log messages for DirectoryCertificateStore.
    /// </summary>
    internal static partial class DirectoryCertificateStoreLog
    {
        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 0, Level = LogLevel.Debug,
            Message = "Certificate {Thumbprint} added to store.")]
        public static partial void DirectoryStoreLog0(this ILogger logger, [ApplicationIdentity] string? thumbprint);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 1, Level = LogLevel.Error,
            Message = "Failed to add certificate with thumbprint {Thumbprint} to store {StorePath}.")]
        public static partial void DirectoryStoreLog1(
            this ILogger logger,
            Exception? exception,
            [ApplicationIdentity] string? thumbprint,
            [FilePath] string? storePath);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 2, Level = LogLevel.Debug,
            Message = "Failed to delete {FileName} - force reload.")]
        public static partial void DirectoryStoreLog2(
            this ILogger logger,
            Exception? exception,
            [FilePath] string? fileName);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 3, Level = LogLevel.Warning,
            Message = "Failed to delete cert [{Thumbprint}], retry.")]
        public static partial void DirectoryStoreLog3(this ILogger logger, [ApplicationIdentity] string thumbprint);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 4, Level = LogLevel.Debug,
            Message = "Certificate {Thumbprint} removed from store.")]
        public static partial void DirectoryStoreLog4(this ILogger logger, [ApplicationIdentity] string thumbprint);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 5, Level = LogLevel.Information,
            Message = "Imported the PFX private key for {Certificate}.")]
        public static partial void DirectoryStoreLog5(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 6, Level = LogLevel.Debug,
            Message = "PFX Private key could not be verified for {Certificate}.")]
        public static partial void DirectoryStoreLog6(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 7, Level = LogLevel.Debug,
            Message = "Failed to import the PFX private for {Certificate}.")]
        public static partial void DirectoryStoreLog7(
            this ILogger logger,
            Exception? exception,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 8, Level = LogLevel.Information,
            Message = "Imported the PEM private key for {Certificate}.")]
        public static partial void DirectoryStoreLog8(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 9, Level = LogLevel.Debug,
            Message = "PEM Private key could not be verified for {Certificate}.")]
        public static partial void DirectoryStoreLog9(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 10, Level = LogLevel.Debug,
            Message = "Failed to import the PEM private for {Certificate}.")]
        public static partial void DirectoryStoreLog10(
            this ILogger logger,
            Exception? exception,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 11, Level = LogLevel.Information,
            Message = "Imported the PEM private key for {Certificate}.")]
        public static partial void DirectoryStoreLog11(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 12, Level = LogLevel.Debug,
            Message = "PEM Private key could not be verified for {Certificate}.")]
        public static partial void DirectoryStoreLog12(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 13, Level = LogLevel.Debug,
            Message = "Failed to import the PEM private for {Certificate}.")]
        public static partial void DirectoryStoreLog13(
            this ILogger logger,
            Exception? exception,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 14, Level = LogLevel.Error,
            Message = "A private key for the certificate {Certificate} does not exist.")]
        public static partial void DirectoryStoreLog14(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 15, Level = LogLevel.Error,
            Message = "Could not load private key for certificate with thumbprint [{Thumbprint}]")]
        public static partial void DirectoryStoreLog15(
            this ILogger logger,
            Exception? exception,
            [ApplicationIdentity] string? thumbprint);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 16, Level = LogLevel.Error,
            Message = "The private key for the certificate with thumbprint [{Thumbprint}] failed to import.")]
        public static partial void DirectoryStoreLog16(
            this ILogger logger,
            Exception? exception,
            [ApplicationIdentity] string? thumbprint);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 17, Level = LogLevel.Error,
            Message = "The private key for the certificate with thumbprint [{Thumbprint}] failed to import.")]
        public static partial void DirectoryStoreLog17(this ILogger logger, [ApplicationIdentity] string? thumbprint);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 18, Level = LogLevel.Debug,
            Message = "A Private key for the certificate with thumbprint [{Thumbprint}] was not found.")]
        public static partial void DirectoryStoreLog18(this ILogger logger, [ApplicationIdentity] string? thumbprint);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 19, Level = LogLevel.Information,
            Message = "Retry to import private key for certificate with thumbprint [{Thumbprint}] after " +
                "{Duration} ms.")]
        public static partial void DirectoryStoreLog19(
            this ILogger logger,
            [ApplicationIdentity] string? thumbprint,
            int duration);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 20, Level = LogLevel.Error,
            Message = "Failed to parse CRL {Crl} in store {StorePath}.")]
        public static partial void DirectoryStoreLog20(
            this ILogger logger,
            Exception? exception,
            [FilePath] string? crl,
            [FilePath] string storePath);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 21, Level = LogLevel.Error,
            Message = "Failed to parse CRL {Crl} in store {StorePath}.")]
        public static partial void DirectoryStoreLog21(
            this ILogger logger,
            Exception? exception,
            [FilePath] string? crl,
            [FilePath] string storePath);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 22, Level = LogLevel.Error,
            Message = "Could not load certificate from file: {FilePath}")]
        public static partial void DirectoryStoreLog22(
            this ILogger logger,
            Exception? exception,
            [FilePath] string? filePath);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 23, Level = LogLevel.Information,
            Message = "Certificate store reloaded from {Path}, {Count} entries.")]
        public static partial void DirectoryStoreLog23(
            this ILogger logger,
            [FilePath] string? path,
            int count);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 24, Level = LogLevel.Warning,
            Message = "The private key of certificate {Thumbprint} is not exportable and was " +
                "not written to the store. Only the public certificate was stored; the key " +
                "remains where it resides.")]
        public static partial void PrivateKeyNotExportableStoringPublicOnly(
            this ILogger logger,
            [ApplicationIdentity] string? thumbprint);

        [LoggerMessage(EventId = CoreEventIds.DirectoryCertificateStore + 25, Level = LogLevel.Warning,
            Message = "Could not update private-key permissions for {Path}; " +
                "existing private permissions were verified.")]
        public static partial void PrivatePermissionsUnchanged(
            this ILogger logger,
            Exception exception,
            [FilePath] string path);
    }
}
