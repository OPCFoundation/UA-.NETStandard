// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Redaction;
using Opc.Ua.Security.Certificates;
using X509AuthorityKeyIdentifierExtension = Opc.Ua.Security.Certificates.X509AuthorityKeyIdentifierExtension;

namespace Opc.Ua
{
    /// <summary>
    /// Internal core that performs OPC UA certificate chain validation.
    /// Encapsulates the per-trust-list state and the chain-walk pipeline
    /// previously contained in the legacy <c>CertificateValidator</c>
    /// class. Rejected-store writes and the global per-error accept
    /// callback are owned by the caller (typically
    /// <see cref="CertificateManager"/>).
    /// </summary>
    internal sealed class CertificateValidationCore : IDisposable
    {
        private readonly SemaphoreSlim m_semaphore = new(1, 1);
        private readonly ILogger m_logger;
        private readonly ITelemetryContext m_telemetry;

        /// <summary>
        /// Opens trust stores through the owning manager's provider resolution or the default resolver.
        /// </summary>
        private readonly Func<CertificateStoreIdentifier, ICertificateStore?> m_openStore;
        private readonly Func<Certificate, X509Certificate2> m_copyNativeCertificate;
        private readonly ConcurrentDictionary<string, ValidatedPath> m_validatedCertificates;
        private readonly TimeProvider m_timeProvider;

        /// <summary>
        /// Trust-list store instances, cached and reused across validations so
        /// that the on-disk trust material (and CRLs) is parsed only once per
        /// change rather than re-read on every validation. Keyed by the
        /// (immutable, write-once) store identifier held in m_state. Disposed
        /// when the core is disposed.
        /// </summary>
        private readonly ConcurrentDictionary<CertificateStoreIdentifier, ICertificateStore> m_stores;

        /// <summary>
        /// Immutable trust-list state. It is published once at construction
        /// (the owning CertificateManager re-creates the core rather than
        /// mutating it when the trust list changes) and is read lock-free on
        /// the validation hot path, so concurrent validations no longer
        /// serialize on a shared lock. See the TrustListState record at the
        /// end of the class. The m_semaphore now only serializes the rare
        /// writer paths (Update / UpdateAsync / ResetValidatedCertificates).
        /// </summary>
        private volatile TrustListState m_state;

        /// <summary>
        /// Initializes a new instance of the
        /// <see cref="CertificateValidationCore"/> class.
        /// </summary>
        public CertificateValidationCore(
            ITelemetryContext telemetry,
            Func<CertificateStoreIdentifier, ICertificateStore?>? openStore = null)
            : this(telemetry, openStore, static certificate => certificate.AsX509Certificate2())
        {
        }

        internal CertificateValidationCore(
            ITelemetryContext telemetry,
            Func<CertificateStoreIdentifier, ICertificateStore?>? openStore,
            Func<Certificate, X509Certificate2> copyNativeCertificate)
            : this(telemetry, openStore, copyNativeCertificate, TimeProvider.System)
        {
        }

        /// <summary>
        /// Creates a validation engine using one clock for native validation and cached path validity.
        /// </summary>
        internal CertificateValidationCore(
            ITelemetryContext telemetry,
            Func<CertificateStoreIdentifier, ICertificateStore?>? openStore,
            Func<Certificate, X509Certificate2> copyNativeCertificate,
            TimeProvider timeProvider)
        {
            m_telemetry = telemetry;
            m_openStore = openStore ?? (store => store.OpenStore(telemetry));
            m_copyNativeCertificate = copyNativeCertificate ??
                throw new ArgumentNullException(nameof(copyNativeCertificate));
            m_timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
            m_logger = telemetry.CreateLogger<CertificateValidationCore>();
            m_validatedCertificates = [];
            m_stores = [];
            m_state = new TrustListState(null, null, default);
            AutoAcceptUntrustedCertificates = false;
            RejectSHA1SignedCertificates = CertificateFactory.DefaultHashSize >= 256;
            RejectUnknownRevocationStatus = false;
            MinimumCertificateKeySize = CertificateFactory.DefaultKeySize;
            UseValidatedCertificates = false;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Releases the owner's reference once. An evicted core retains its
        /// stores and application certificates until every in-flight borrow
        /// has been released.
        /// </remarks>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref m_ownerReleased, 1) == 0)
            {
                ReleaseReference();
            }
        }

        /// <summary>
        /// Gets the completion of resource disposal after both the owner and all borrowers release the core.
        /// </summary>
        internal Task Disposal => m_disposal.Task;

        /// <summary>
        /// Keeps the core alive for an operation that may overlap cache eviction.
        /// </summary>
        internal Borrow AcquireBorrow()
        {
            int count = Volatile.Read(ref m_references);
            while (count > 0)
            {
                int observed = Interlocked.CompareExchange(ref m_references, count + 1, count);
                if (observed == count)
                {
                    return new Borrow(this);
                }
                count = observed;
            }
            throw new ObjectDisposedException(nameof(CertificateValidationCore));
        }

        /// <summary>
        /// Releases one lifetime reference and completes disposal when the final reference is gone.
        /// </summary>
        private void ReleaseReference()
        {
            if (Interlocked.Decrement(ref m_references) != 0)
            {
                return;
            }
            try
            {
                DisposeResources();
                m_disposal.TrySetResult(true);
            }
            catch (Exception ex)
            {
                m_disposal.TrySetException(ex);
                throw;
            }
        }

        /// <summary>
        /// Releases cached certificates, open trust stores, and synchronization resources after all borrows end.
        /// </summary>
        private void DisposeResources()
        {
            InternalResetValidatedCertificates();

            TrustListState state = m_state;
            foreach (Certificate cert in state.ApplicationCertificates)
            {
                cert?.Dispose();
            }

            // Dispose the cached trust-list store instances.
            foreach (ICertificateStore store in m_stores.Values)
            {
                store?.Dispose();
            }
            m_stores.Clear();

            m_state = new TrustListState(null, null, default);
            m_semaphore.Dispose();
        }

        /// <summary>
        /// Keeps a validation core available to one operation even if its owner evicts it from the cache.
        /// </summary>
        internal sealed class Borrow : IDisposable
        {
            /// <summary>
            /// Takes responsibility for a reference already acquired from the validation core.
            /// </summary>
            public Borrow(CertificateValidationCore core)
            {
                m_core = core;
            }

            /// <summary>
            /// Gets the retained core, rejecting access after this borrow is released.
            /// </summary>
            public CertificateValidationCore Core =>
                m_core ?? throw new ObjectDisposedException(nameof(Borrow));

            /// <summary>
            /// Releases this borrow's reference exactly once.
            /// </summary>
            public void Dispose()
            {
                Interlocked.Exchange(ref m_core, null)?.ReleaseReference();
            }

            /// <summary>
            /// Holds the borrowed core until disposal atomically removes the reference.
            /// </summary>
            private CertificateValidationCore? m_core;
        }

        /// <summary>
        /// Reports successful resource disposal or the error raised while releasing the final reference.
        /// </summary>
        private readonly TaskCompletionSource<bool> m_disposal =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Counts the owner's reference and all outstanding operation borrows.
        /// </summary>
        private int m_references = 1;

        /// <summary>
        /// Ensures repeated disposal releases the owner's lifetime reference only once.
        /// </summary>
        private int m_ownerReleased;

        /// <summary>
        /// If untrusted certificates should be accepted.
        /// </summary>
        public bool AutoAcceptUntrustedCertificates
        {
            get => m_autoAcceptUntrustedCertificates;
            set
            {
                if (m_autoAcceptUntrustedCertificates != value)
                {
                    m_autoAcceptUntrustedCertificates = value;
                    ResetValidatedCertificates();
                }
            }
        }

        private bool m_autoAcceptUntrustedCertificates;

        /// <summary>
        /// If certificates using a SHA1 signature should be trusted.
        /// </summary>
        public bool RejectSHA1SignedCertificates
        {
            get => m_rejectSHA1SignedCertificates;
            set
            {
                if (m_rejectSHA1SignedCertificates != value)
                {
                    m_rejectSHA1SignedCertificates = value;
                    ResetValidatedCertificates();
                }
            }
        }

        private bool m_rejectSHA1SignedCertificates;

        /// <summary>
        /// if certificates with unknown revocation status should be rejected.
        /// </summary>
        public bool RejectUnknownRevocationStatus
        {
            get => m_rejectUnknownRevocationStatus;
            set
            {
                if (m_rejectUnknownRevocationStatus != value)
                {
                    m_rejectUnknownRevocationStatus = value;
                    ResetValidatedCertificates();
                }
            }
        }

        private bool m_rejectUnknownRevocationStatus;

        /// <summary>
        /// The minimum size of an RSA certificate key to be trusted.
        /// </summary>
        public ushort MinimumCertificateKeySize
        {
            get => m_minimumCertificateKeySize;
            set
            {
                if (m_minimumCertificateKeySize != value)
                {
                    m_minimumCertificateKeySize = value;
                    ResetValidatedCertificates();
                }
            }
        }

        private ushort m_minimumCertificateKeySize;

        /// <summary>
        /// Opt-In to use the already validated certificates for validation.
        /// </summary>
        public bool UseValidatedCertificates
        {
            get => m_useValidatedCertificates;
            set
            {
                if (m_useValidatedCertificates != value)
                {
                    m_useValidatedCertificates = value;
                    ResetValidatedCertificates();
                }
            }
        }

        private bool m_useValidatedCertificates;

        /// <summary>
        /// Updates the validator with a new set of trust lists.
        /// </summary>
        public void Update(
            CertificateTrustList? issuerStore,
            CertificateTrustList? trustedStore,
            CertificateStoreIdentifier? rejectedCertificateStore)
        {
            m_semaphore.Wait();

            try
            {
                InternalUpdate(issuerStore, trustedStore, rejectedCertificateStore);
            }
            finally
            {
                m_semaphore.Release();
            }
        }

        /// <summary>
        /// Updates the validator with the current state of the configuration.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is <c>null</c>.</exception>
        public async Task UpdateAsync(
            SecurityConfiguration configuration,
            string? applicationUri = null,
            CancellationToken ct = default)
        {
            if (configuration == null)
            {
                throw new ArgumentNullException(nameof(configuration));
            }

            await m_semaphore.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                InternalUpdate(
                    configuration.TrustedIssuerCertificates,
                    configuration.TrustedPeerCertificates,
                    configuration.RejectedCertificateStore);

                if (!configuration.ApplicationCertificates.IsEmpty)
                {
                    var applicationCertificates =
                        m_state.ApplicationCertificates.ToList();
                    ArrayOf<CertificateIdentifier> appCerts = configuration.ApplicationCertificates;
                    for (int i = 0; i < appCerts.Count; i++)
                    {
                        CertificateIdentifier applicationCertificate = appCerts[i];
                        Certificate? certificate = await CertificateIdentifierResolver
                            .ResolveAsync(
                                applicationCertificate,
                                registry: null,
                                needPrivateKey: true,
                                applicationUri,
                                m_telemetry,
                                ct)
                            .ConfigureAwait(false);
                        if (certificate == null)
                        {
                            if (m_logger.IsEnabled(LogLevel.Information))
                            {
                                m_logger.CertificateValidationLog0(applicationCertificate.ToString());
                            }
                            continue;
                        }
                        if (!applicationCertificates.Exists(
                            cert => Utils.IsEqual(cert.RawData, certificate.RawData)))
                        {
                            applicationCertificates.Add(certificate);
                        }
                        else
                        {
                            certificate.Dispose();
                        }
                    }

                    m_state = m_state with
                    {
                        ApplicationCertificates = applicationCertificates.ToArrayOf()
                    };
                }
            }
            finally
            {
                m_semaphore.Release();
            }
        }

        /// <summary>
        /// Updates the validator with a new set of trust lists.
        /// Caller must hold <see cref="m_semaphore"/>.
        /// </summary>
        private void InternalUpdate(
            CertificateTrustList? issuerStore,
            CertificateTrustList? trustedStore,
            CertificateStoreIdentifier? rejectedCertificateStore)
        {
            InternalResetValidatedCertificates();

            var trustedSnapshot = CertificateTrustList.CreateSnapshot(trustedStore);
            CertificateStoreIdentifier? trustedCertificateStore = null;

            // A trust list can name its certificates inline and have no store
            // behind it; building an identifier for an empty path would make
            // every validation try to open a store that does not exist.
            if (trustedSnapshot != null && !string.IsNullOrEmpty(trustedSnapshot.StorePath))
            {
                trustedCertificateStore = new CertificateStoreIdentifier(
                    trustedSnapshot.StorePath!,
                    trustedSnapshot.StoreType ?? CertificateStoreIdentifier.DetermineStoreType(trustedSnapshot.StorePath!))
                {
                    ValidationOptions = trustedSnapshot.ValidationOptions
                };
            }

            var issuerSnapshot = CertificateTrustList.CreateSnapshot(issuerStore);
            CertificateStoreIdentifier? issuerCertificateStore = null;
            if (issuerSnapshot != null && !string.IsNullOrEmpty(issuerSnapshot.StorePath))
            {
                issuerCertificateStore = new CertificateStoreIdentifier(
                    issuerSnapshot.StorePath!,
                    issuerSnapshot.StoreType ?? CertificateStoreIdentifier.DetermineStoreType(issuerSnapshot.StorePath!))
                {
                    ValidationOptions = issuerSnapshot.ValidationOptions
                };
            }

            // Note: the rejectedCertificateStore parameter is accepted for
            // signature compatibility with the legacy CertificateValidator but
            // is intentionally ignored — rejected-store writes are owned by
            // the caller (CertificateManager) via RejectedCertificateProcessor.
            _ = rejectedCertificateStore;

            // Publish the new immutable trust-list state. Application
            // certificates are carried forward; they are changed only by
            // UpdateAsync.
            //
            // The certificates listed on the trust list itself (the
            // <TrustedCertificates> configuration element, or
            // SecurityConfiguration.AddTrustedPeer) are trusted in addition to
            // whatever the store holds, so they travel with the state.
            m_state = new TrustListState(
                trustedCertificateStore,
                issuerCertificateStore,
                m_state.ApplicationCertificates,
                trustedSnapshot != null ? trustedSnapshot.TrustedCertificates : default,
                issuerSnapshot != null ? issuerSnapshot.TrustedCertificates : default);
        }

        /// <summary>
        /// Installs only the explicit material of one isolated per-call validation scope.
        /// </summary>
        internal void Update(Security.Certificates.CertificateValidationScope scope)
        {
            var trusted = new List<CertificateIdentifier>();
            foreach (ByteString certificate in scope.TrustedCertificates)
            {
                trusted.Add(new CertificateIdentifier { RawData = certificate.ToArray() });
            }
            var issuers = new List<CertificateIdentifier>();
            foreach (ByteString certificate in scope.IssuerCertificates)
            {
                issuers.Add(new CertificateIdentifier { RawData = certificate.ToArray() });
            }
            var crls = new List<X509CRL>();
            foreach (ByteString encoded in scope.CertificateRevocationLists)
            {
                crls.Add(new X509CRL(encoded.ToArray()));
            }
            m_state = new TrustListState(
                null, null, default, trusted.ToArrayOf(), issuers.ToArrayOf(), crls.ToArrayOf());
        }

        /// <summary>
        /// Reset the list of validated certificates.
        /// </summary>
        public void ResetValidatedCertificates()
        {
            m_semaphore.Wait();

            try
            {
                InternalResetValidatedCertificates();
            }
            finally
            {
                m_semaphore.Release();
            }
        }

        /// <summary>
        /// Reset the list of validated certificates.
        /// </summary>
        private void InternalResetValidatedCertificates()
        {
            m_validatedCertificates.Clear();
        }

        /// <summary>
        /// Validates a certificate chain.
        /// </summary>
        /// <param name="chain">The certificate chain to validate.</param>
        /// <param name="acceptError">
        /// Optional per-error callback. Called once for each suppressible
        /// validation error encountered during the walk. Returning
        /// <see langword="true"/> accepts the error; returning
        /// <see langword="false"/> (or omitting the callback) rejects it.
        /// </param>
        /// <param name="options">
        /// Optional per-call certificate validation overrides.
        /// </param>
        /// <param name="ct">A cancellation token.</param>
        /// <returns>
        /// A <see cref="CertificateValidationResult"/> describing the
        /// outcome. Throws no exceptions for ordinary validation failures.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="chain"/> is <c>null</c>.</exception>
        public async Task<CertificateValidationResult> ValidateAsync(
            CertificateCollection chain,
            Func<Certificate, ServiceResult, bool>? acceptError,
            Security.Certificates.CertificateValidationOptions? options,
            CancellationToken ct)
        {
            if (chain == null)
            {
                throw new ArgumentNullException(nameof(chain));
            }
            if (chain.Count == 0)
            {
                return new CertificateValidationResult(
                    isValid: false,
                    statusCode: StatusCodes.BadCertificateInvalid,
                    errors: [new ServiceResult(StatusCodes.BadCertificateInvalid)],
                    isSuppressible: false);
            }

            Certificate certificate = chain[0];
            ValidatedPath? validatedPath = null;
            CertificateValidationResult result;

            try
            {
                await InternalValidateAsync(
                    chain, endpoint: null, options, path => validatedPath = path, ct).ConfigureAwait(false);
                result = CertificateValidationResult.Success;
            }
            catch (ServiceResultException se)
            {
                result = HandleCertificateValidationException(se, certificate, acceptError);
            }
            if (result.IsValid &&
                validatedPath != null &&
                !m_state.UsesSharedKeyValueStore &&
                options?.ValidateForSigning != true)
            {
                m_validatedCertificates[certificate.Thumbprint] = validatedPath;
            }
            return result;
        }

        /// <summary>
        /// Returns the issuers for the certificate.
        /// </summary>
        public async Task<bool> GetIssuersAsync(
            Certificate certificate,
            IList<CertificateIssuerReference> issuers,
            CancellationToken ct = default)
        {
            using var chain = new CertificateCollection { certificate };
            return await GetIssuersAsync(chain, issuers, validationErrors: null, ct)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Returns the issuers for the certificates, optionally collecting
        /// per-cert revocation errors.
        /// </summary>
        public async Task<bool> GetIssuersAsync(
            CertificateCollection certificates,
            IList<CertificateIssuerReference> issuers,
            Dictionary<Certificate, ServiceResultException>? validationErrors,
            CancellationToken ct = default)
        {
            bool isTrusted = false;
            ServiceResultException? revocationStatus = null;
            Certificate? certificate = certificates[0];

            var untrustedList = new List<CertificateIdentifier>();
            for (int ii = 1; ii < certificates.Count; ii++)
            {
                untrustedList.Add(new CertificateIdentifier { RawData = certificates[ii].RawData });
            }
            var untrustedCollection = untrustedList.ToArrayOf();

            TrustListState state = m_state;

            CertificateIssuerReference? issuer;
            do
            {
                // check for root.
                if (certificate == null || X509Utils.IsSelfSigned(certificate))
                {
                    break;
                }

                // The certificates listed on the trust list itself count as
                // trusted issuers alongside the ones its store holds, so a CA
                // configured only through <TrustedCertificates> can complete the
                // chain of a peer presenting a leaf under it.
                if (validationErrors != null)
                {
                    (issuer, revocationStatus) = await GetIssuerNoExceptionAsync(
                            certificate,
                            state.TrustedCertificates,
                            state.TrustedStore,
                            true,
                            ct: ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    issuer = await GetIssuerAsync(
                            certificate,
                            state.TrustedCertificates,
                            state.TrustedStore,
                            true,
                            ct: ct)
                        .ConfigureAwait(false);
                }

                if (issuer == null)
                {
                    if (validationErrors != null)
                    {
                        (issuer, revocationStatus) = await GetIssuerNoExceptionAsync(
                                certificate,
                                state.IssuerCertificates,
                                state.IssuerStore,
                                true,
                                ct: ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        issuer = await GetIssuerAsync(
                                certificate,
                                state.IssuerCertificates,
                                state.IssuerStore,
                                true,
                                ct: ct)
                            .ConfigureAwait(false);
                    }

                    if (issuer == null)
                    {
                        // An issuer supplied only in the peer's chain has no store of
                        // its own; its CRL is looked up in the trusted and issuer
                        // stores (OPC 10000-4 6.1.3, Find Revocation List).
                        if (validationErrors != null)
                        {
                            (issuer, revocationStatus) = await GetIssuerNoExceptionAsync(
                                    certificate,
                                    untrustedCollection,
                                    null,
                                    true,
                                    ct: ct)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            issuer = await GetIssuerAsync(
                                certificate,
                                untrustedCollection,
                                null,
                                true,
                                ct: ct)
                                .ConfigureAwait(false);
                        }
                    }

                    // An issuer found in the issuer list only completes the
                    // chain; it is not a trust anchor. The walk continues so a
                    // CA further up that is on the trust list still makes the
                    // chain trusted (OPC 10000-4 6.1.3, Certificate trusted).
                }
                else
                {
                    isTrusted = true;
                }

                if (issuer != null)
                {
                    validationErrors?[certificate!] = revocationStatus!;

                    bool alreadyPresent = false;
                    foreach (CertificateIssuerReference existing in issuers)
                    {
                        if (string.Equals(
                            existing.Certificate.Thumbprint,
                            issuer.Certificate.Thumbprint,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyPresent = true;
                            break;
                        }
                    }

                    if (alreadyPresent)
                    {
                        issuer.Certificate.Dispose();
                        break;
                    }

                    issuers.Add(issuer);

                    // Advance the chain walk: the next iteration looks
                    // up the issuer of the current issuer cert, so the
                    // current `certificate` becomes the issuer cert
                    // we just resolved. The reference is owned by the
                    // `issuers` list (caller-owned via the returned
                    // collection), so we just borrow the cert here.
                    certificate = issuer.Certificate;
                }
            } while (issuer != null);

            return isTrusted;
        }

        /// <summary>
        /// Validate domains in a server certificate against endpoint used for connection.
        /// </summary>
        /// <remarks>
        /// The endpoint is checked independently of cached certificate-chain validation.
        /// </remarks>
        /// <exception cref="ServiceResultException">
        /// Thrown with <see cref="StatusCodes.BadCertificateHostNameInvalid"/>
        /// when the endpoint URL is not listed in the certificate.
        /// </exception>
        public void ValidateDomains(
            Certificate serverCertificate,
            ConfiguredEndpoint endpoint,
            bool serverValidation,
            Func<Certificate, ServiceResult, bool>? acceptError)
        {
            Uri? endpointUrl = endpoint?.EndpointUrl;
            if (endpointUrl != null && !CertificateValidationHelpers.FindDomain(serverCertificate, endpointUrl))
            {
                const string message = "The domain '{0}' is not listed in the server certificate.";
                var serviceResult = ServiceResultException.Create(
                    StatusCodes.BadCertificateHostNameInvalid,
                    message,
                    endpointUrl.IdnHost);

                bool accept = false;
                if (acceptError != null)
                {
                    try
                    {
                        accept = acceptError(serverCertificate, new ServiceResult(serviceResult));
                    }
                    catch (Exception ex)
                    {
                        m_logger.CertificateValidationLog1(ex);
                    }
                }

                if (!accept)
                {
                    if (serverValidation)
                    {
                        m_logger
                            .CertificateValidationLog2(
                                endpointUrl);
                    }
                    else
                    {
                        m_logger
                            .CertificateValidationLog3(
                                serverCertificate,
                                serviceResult.Message);
                    }

                    throw serviceResult;
                }
            }
        }

        /// <summary>
        /// Validate application Uri in a server certificate against endpoint used for connection.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// Thrown with <see cref="StatusCodes.BadCertificateUriInvalid"/>
        /// when the application URI cannot be found in the certificate.
        /// </exception>
        public void ValidateApplicationUri(
            Certificate serverCertificate,
            ConfiguredEndpoint endpoint,
            Func<Certificate, ServiceResult, bool>? acceptError)
        {
            ServiceResult serviceResult = CertificateValidationHelpers
                .ValidateServerCertificateApplicationUri(serverCertificate, endpoint);

            if (ServiceResult.IsBad(serviceResult))
            {
                bool accept = false;
                if (acceptError != null)
                {
                    try
                    {
                        accept = acceptError(serverCertificate, serviceResult);
                    }
                    catch (Exception ex)
                    {
                        m_logger.CertificateValidationLog4(ex);
                    }
                }

                if (!accept)
                {
                    m_logger
                        .CertificateValidationLog5(
                            serverCertificate,
                            serviceResult);

                    throw new ServiceResultException(serviceResult);
                }
            }
        }

        /// <summary>
        /// Validates a certificate chain. Throws on failure; the caller
        /// converts the thrown <see cref="ServiceResultException"/> into a
        /// <see cref="CertificateValidationResult"/> via
        /// <see cref="HandleCertificateValidationException(ServiceResultException, Certificate, Func{Certificate, ServiceResult, bool}?)"/>.
        /// </summary>
        /// <exception cref="ServiceResultException">If certificate[0] cannot be accepted</exception>
        private async Task InternalValidateAsync(
            CertificateCollection certificates,
            ConfiguredEndpoint? endpoint,
            Security.Certificates.CertificateValidationOptions? options,
            Action<ValidatedPath> capturePath,
            CancellationToken ct = default)
        {
            Certificate certificate = certificates[0];

            // Capture the immutable trust-list state once for this validation.
            TrustListState state = m_state;

            // A certificate whose subject or issuer is an empty distinguished name
            // identifies nothing: two unrelated issuers become indistinguishable, so
            // it can never take part in a trust decision. RFC 5280 §4.1.2.4 requires a
            // non-empty issuer, and §4.1.2.6 only permits an empty subject for an end
            // entity carrying a critical subjectAltName, which a CA may never do.
            // Rejected here, ahead of the trust-list lookup and the chain build, so
            // the outcome is the same on every target framework rather than depending
            // on whether the platform parser happens to accept such a certificate.
            // BadCertificateInvalid is deliberately not suppressible.
            foreach (Certificate toCheck in certificates)
            {
                if (DistinguishedNameUtils.HasEmptyDistinguishedName(toCheck))
                {
                    throw new ServiceResultException(new ServiceResult(
                        null,
                        StatusCodes.BadCertificateInvalid,
                        LocalizedText.From(
                            "Certificate contains an empty subject or issuer distinguished name."),
                        null,
                        (ServiceResult?)null));
                }
            }

            CertificateIssuerReference? trustedCertificate =
                await GetTrustedCertificateAsync(certificate, ct).ConfigureAwait(false);

            // get the issuers (checks the revocation lists if using directory stores).
            var issuers = new List<CertificateIssuerReference>();
            var extraStoreCerts = new List<X509Certificate2>();
            var validationErrors = new Dictionary<Certificate, ServiceResultException>();

            try
            {
                bool isIssuerTrusted = await GetIssuersAsync(
                    certificates,
                    issuers,
                    validationErrors,
                    ct)
                    .ConfigureAwait(false);

                ServiceResult? sresult = PopulateSresultWithValidationErrors(validationErrors);
                var currentPath = new ValidatedPath(certificate, issuers);
                if (issuers.Count == 0
                    ? X509Utils.IsSelfSigned(certificate)
                    : X509Utils.IsSelfSigned(issuers[^1].Certificate))
                {
                    capturePath(currentPath);
                }

                // Check for a previously validated certificate. Deliberately
                // placed AFTER the issuer walk: GetIssuersAsync is what
                // evaluates the revocation lists, so a cached certificate
                // that has been revoked since it was first validated (e.g.
                // by a freshly pushed CRL) is never waved through on the
                // thumbprint alone. Actual revocation or a validity-period
                // failure blocks the fast path. A certificate enters the cache after a
                // successful validation or an explicitly accepted
                // suppressible error (e.g. RevocationUnknown when the CA
                // publishes no CRL), and re-raising such an accepted error
                // on every validation would re-fire the accept callback per
                // connection and permanently defeat the cache for exactly
                // the certificates it was written for. Time validity must
                // still hold for the leaf and every resolved issuer. A current
                // cache hit skips the expensive chain-policy build below. For
                // shared stores, a committed trust removal can leave the same
                // issuer path (e.g. supplied by the peer); re-evaluate trust.
                if (UseValidatedCertificates &&
                    !state.UsesSharedKeyValueStore &&
                    options?.ValidateForSigning != true &&
                    !HasRevocationError(validationErrors) &&
                    m_validatedCertificates.TryGetValue(
                        certificate.Thumbprint,
                        out ValidatedPath? cachedPath) &&
                    cachedPath.Matches(currentPath, m_timeProvider.GetUtcNow().UtcDateTime))
                {
                    return;
                }

                // setup policy chain
                var policy = new X509ChainPolicy
                {
                    RevocationFlag = X509RevocationFlag.EntireChain,
                    RevocationMode = X509RevocationMode.NoCheck,
                    VerificationTime = m_timeProvider.GetUtcNow().UtcDateTime,
                    VerificationFlags = X509VerificationFlags.NoFlag,
#if NET5_0_OR_GREATER
                    DisableCertificateDownloads = !(options?.AllowCertificateDownload ?? false),
#endif
                    UrlRetrievalTimeout = options?.UrlRetrievalTimeout ?? TimeSpan.FromMilliseconds(1)
                };

                foreach (CertificateIssuerReference issuer in issuers)
                {
                    if ((issuer.Options &
                        CertificateValidationOptions.SuppressRevocationStatusUnknown) != 0)
                    {
                        policy.VerificationFlags
                            |= X509VerificationFlags.IgnoreCertificateAuthorityRevocationUnknown;
                        policy.VerificationFlags
                            |= X509VerificationFlags.IgnoreCtlSignerRevocationUnknown;
                        policy.VerificationFlags |= X509VerificationFlags.IgnoreEndRevocationUnknown;
                        policy.VerificationFlags |= X509VerificationFlags.IgnoreRootRevocationUnknown;
                    }

                    // we did the revocation check in the GetIssuers call. No need here.
                    policy.RevocationMode = X509RevocationMode.NoCheck;
                    extraStoreCerts.Add(m_copyNativeCertificate(issuer.Certificate));
                    policy.ExtraStore.Add(extraStoreCerts[^1]);
                }

                // build chain.
                bool chainIncomplete = false;
                using (var chain = new X509Chain())
                {
                    chain.ChainPolicy = policy;
                    using X509Certificate2 certX509 = m_copyNativeCertificate(certificate);
                    chain.Build(certX509);

                    // check the chain results.
                    // The fallback target wraps the leaf cert with default
                    // validation options when there's no trusted-list match.
                    // Records do not own the cert: the leaf cert is owned by
                    // the input `certificates` collection, so no extra
                    // disposal is needed for the fallback path.
                    CertificateIssuerReference target = trustedCertificate ??
                        new CertificateIssuerReference(
                            certificate,
                            CertificateValidationOptions.Default);

                    foreach (X509ChainStatus chainStatus in chain.ChainStatus ?? [])
                    {
                        switch (chainStatus.Status)
                        {
                            // status codes that are handled in CheckChainStatus
                            case X509ChainStatusFlags.RevocationStatusUnknown:
                            case X509ChainStatusFlags.Revoked:
                            case X509ChainStatusFlags.NotValidForUsage:
                            case X509ChainStatusFlags.OfflineRevocation:
                            case X509ChainStatusFlags.InvalidBasicConstraints:
                            case X509ChainStatusFlags.NotTimeValid:
                            case X509ChainStatusFlags.NotTimeNested:
                            case X509ChainStatusFlags.NoError:
                            // by design, the trust root is not in the default store
                            case X509ChainStatusFlags.UntrustedRoot:
                                break;
                            // mark incomplete, invalidate the issuer trust
                            case X509ChainStatusFlags.PartialChain:
                                chainIncomplete = true;
                                isIssuerTrusted = false;
                                break;
                            case X509ChainStatusFlags.NotSignatureValid:
                                sresult = new ServiceResult(ServiceResult.Create(
                                    StatusCodes.BadCertificateInvalid,
                                    "Certificate validation failed. {0}: {1}",
                                    chainStatus.Status,
                                    chainStatus.StatusInformation
                                ), sresult);
                                break;
                            // unexpected error status
                            default:
                                if (m_logger.IsEnabled(LogLevel.Error))
                                {
                                    m_logger.CertificateValidationLog6(chainStatus.Status.ToString());
                                }
                                sresult = new ServiceResult(ServiceResult.Create(
                                    StatusCodes.BadCertificateInvalid,
                                    "Certificate validation failed. {0}: {1}",
                                    chainStatus.Status,
                                    chainStatus.StatusInformation
                                ), sresult);
                                break;
                        }
                    }

                    if (issuers.Count + 1 != chain.ChainElements.Count)
                    {
                        // invalidate, unexpected result from X509Chain elements
                        chainIncomplete = true;
                        isIssuerTrusted = false;
                    }

                    for (int ii = 0; ii < chain.ChainElements.Count; ii++)
                    {
                        X509ChainElement element = chain.ChainElements[ii];

                        CertificateIssuerReference? issuer = null;

                        if (ii < issuers.Count)
                        {
                            issuer = issuers[ii];
                        }

                        // validate the issuer chain matches the chain elements
                        if (ii + 1 < chain.ChainElements.Count)
                        {
                            X509Certificate2 issuerCert = chain.ChainElements[ii + 1].Certificate;
                            if (issuer == null || !Utils.IsEqual(issuerCert.RawData, issuer.Certificate.RawData))
                            {
                                // the chain used for cert validation differs from the issuers provided
                                m_logger
                                    .CertificateValidationLog7(
                                        issuerCert.Subject);
                                chainIncomplete = true;
                                isIssuerTrusted = false;
                                break;
                            }
                        }

                        // check for chain status errors.
                        if (element.ChainElementStatus.Length > 0)
                        {
                            foreach (X509ChainStatus status in element.ChainElementStatus)
                            {
                                ServiceResult? result = CheckChainStatus(
                                    status,
                                    target,
                                    issuer,
                                    ii != 0);
                                if (ServiceResult.IsBad(result))
                                {
                                    sresult = new ServiceResult(result!, sresult);
                                }
                            }
                        }

                        if (issuer != null)
                        {
                            target = issuer;
                        }
                    }
                }

                // check whether the chain is complete (if there is a chain)
                bool issuedByCA = !X509Utils.IsSelfSigned(certificate);
                if (issuers.Count > 0)
                {
                    Certificate rootCertificate = issuers[^1].Certificate;
                    if (!X509Utils.IsSelfSigned(rootCertificate))
                    {
                        chainIncomplete = true;
                    }
                }
                else if (issuedByCA)
                {
                    // no issuer found at all
                    chainIncomplete = true;
                }

                // Apply the same exclusive expiry and clock to every path certificate,
                // independently of native chain-engine time handling.
                DateTime now = m_timeProvider.GetUtcNow().UtcDateTime;
                if ((now < certificate.NotBefore.ToUniversalTime() || now >= certificate.NotAfter.ToUniversalTime()) &&
                    (trustedCertificate == null ||
                        (trustedCertificate.Options & CertificateValidationOptions.SuppressCertificateExpired) == 0))
                {
                    sresult = new ServiceResult(
                        ServiceResult.Create(StatusCodes.BadCertificateTimeInvalid, "Certificate is not time valid."),
                        sresult);
                }
                foreach (CertificateIssuerReference issuer in issuers)
                {
                    if ((now < issuer.Certificate.NotBefore.ToUniversalTime() ||
                        now >= issuer.Certificate.NotAfter.ToUniversalTime()) &&
                        (issuer.Options & CertificateValidationOptions.SuppressCertificateExpired) == 0)
                    {
                        sresult = new ServiceResult(
                            ServiceResult.Create(
                                StatusCodes.BadCertificateIssuerTimeInvalid, "Issuer certificate is not time valid."),
                            sresult);
                    }
                }

                // A certificate or CA the trust list marks as "never trust"
                // (TreatAsInvalid) is rejected even though it was found there.
                // The administrator distrusted it, so OPC 10000-4 6.1.3 (Trust
                // List Check) reports Bad_CertificateUntrusted. Unlike a
                // certificate that is merely unknown, the rejection is final:
                // neither the accept callback nor AutoAccept may override it.
                bool treatAsInvalid = trustedCertificate != null &&
                    (trustedCertificate.Options & CertificateValidationOptions.TreatAsInvalid) != 0;
                foreach (CertificateIssuerReference issuer in issuers)
                {
                    treatAsInvalid |=
                        (issuer.Options & CertificateValidationOptions.TreatAsInvalid) != 0;
                }
                if (treatAsInvalid)
                {
                    sresult = new ServiceResult(
                        null,
                        StatusCodes.BadCertificateUntrusted,
                        LocalizedText.From("The trust list marks the certificate or an issuer as not trusted."),
                        null,
                        sresult);
                }

                // check if certificate issuer is trusted.
                if (issuedByCA && !isIssuerTrusted && trustedCertificate == null)
                {
                    string message = issuers.Count > 0 && !chainIncomplete
                        ? "Certificate Issuer is not trusted. The issuer chain was built, but none of its CAs " +
                            "is a trusted certificate; issuer certificates only complete the chain. Add the CA " +
                            "to the trusted certificates to trust the certificates it issues."
                        : "Certificate Issuer is not trusted.";
                    sresult = new ServiceResult(
                        null,
                        StatusCodes.BadCertificateUntrusted,
                        LocalizedText.From(message),
                        null,
                        sresult);
                }

                // check if certificate is trusted.
                if (trustedCertificate == null && !isIssuerTrusted)
                {
                    // If the certificate is not trusted, check if the certificate
                    // is amongst the application certificates.
                    bool isApplicationCertificate = false;
                    foreach (Certificate appCert in state.ApplicationCertificates)
                    {
                        if (Utils.IsEqual(appCert.RawData, certificate.RawData))
                        {
                            // certificate is the application certificate
                            isApplicationCertificate = true;
                            break;
                        }
                    }

                    if (!isApplicationCertificate)
                    {
                        const string message = "Certificate is not trusted.";
                        sresult = new ServiceResult(
                            null,
                            StatusCodes.BadCertificateUntrusted,
                            LocalizedText.From(message),
                            null,
                            sresult);
                    }
                }

                Uri? endpointUrl = endpoint?.EndpointUrl;
                if (endpointUrl != null && !CertificateValidationHelpers.FindDomain(certificate, endpointUrl))
                {
                    string message = Utils.Format(
                        "The domain '{0}' is not listed in the server certificate.",
                        endpointUrl.IdnHost);
                    sresult = new ServiceResult(
                        null,
                        StatusCodes.BadCertificateHostNameInvalid,
                        LocalizedText.From(message),
                        null,
                        sresult);
                }

                bool isECDsaSignature = X509PfxUtils.IsECDsaSignature(certificate);

                // check if certificate is valid for use as app/sw or user cert
                X509KeyUsageFlags certificateKeyUsage = X509Utils.GetKeyUsage(certificate);
                if (isECDsaSignature || options?.ValidateForSigning == true)
                {
                    if ((certificateKeyUsage & X509KeyUsageFlags.DigitalSignature) == 0)
                    {
                        sresult = new ServiceResult(
                            null,
                            StatusCodes.BadCertificateUseNotAllowed,
                            LocalizedText.From("Certificate does not permit digital signatures."),
                            null,
                            sresult);
                    }
                }
                else if ((certificateKeyUsage & X509KeyUsageFlags.DataEncipherment) == 0)
                {
                    sresult = new ServiceResult(
                        null,
                        StatusCodes.BadCertificateUseNotAllowed,
                        LocalizedText.From("Usage of RSA certificate is not allowed."),
                        null,
                        sresult);
                }

                // check that each Issuer/CA certificate in the chain asserts the
                // KeyUsage required for a CA (keyCertSign and cRLSign).
                // OPC 10000-6 (Mappings) §6.2.4 Table 52 (Issuer Certificate)
                // requires these bits; OPC 10000-4 (Services) §6.1.3 Table 100
                // ("Certificate Usage") maps a mismatch to the suppressible
                // Bad_CertificateIssuerUseNotAllowed. The platform X509Chain does
                // not reject a CA whose KeyUsage extension is absent (RFC 5280
                // §4.2.1.3), so this is verified explicitly here.
                foreach (CertificateIssuerReference issuer in issuers)
                {
                    if (!CertificateValidationHelpers.HasRequiredIssuerKeyUsage(issuer.Certificate))
                    {
                        sresult = new ServiceResult(
                            null,
                            StatusCodes.BadCertificateIssuerUseNotAllowed,
                            LocalizedText.From(Utils.Format(
                                "Issuer certificate '{0}' does not assert the KeyUsage " +
                                "(keyCertSign, cRLSign) required for a CA.",
                                issuer.Certificate.Subject)),
                            null,
                            sresult);
                    }
                }

                // check if minimum requirements are met
                if (RejectSHA1SignedCertificates &&
                    CertificateValidationHelpers.IsSHA1SignatureAlgorithm(certificate.SignatureAlgorithm))
                {
                    sresult = new ServiceResult(
                        null,
                        StatusCodes.BadCertificatePolicyCheckFailed,
                        LocalizedText.From("SHA1 signed certificates are not trusted."),
                        null,
                        sresult);
                }

                // Signing keys are independent of the issuer's certificate-signature algorithm.
                if (options?.ValidateForSigning == true)
                {
                    using ECDsa? signingKey = certificate.GetECDsaPublicKey();
                    int keySize = signingKey?.KeySize ?? X509Utils.GetRSAPublicKeySize(certificate);
                    int minimumKeySize = signingKey != null ? 256 : MinimumCertificateKeySize;
                    if (keySize < minimumKeySize)
                    {
                        sresult = new ServiceResult(
                            null,
                            StatusCodes.BadCertificatePolicyCheckFailed,
                            LocalizedText.From("Signing certificate does not meet the minimum public key length."),
                            null,
                            sresult);
                    }
                }
                else if (isECDsaSignature)
                {
                    int publicKeySize = X509Utils.GetPublicKeySize(certificate);
                    bool isInvalid =
                        (certificate.SignatureAlgorithm.Value == Oids.ECDsaWithSha256 &&
                            publicKeySize > 256) ||
                        (
                            certificate.SignatureAlgorithm.Value == Oids.ECDsaWithSha384 &&
                            (publicKeySize <= 256 || publicKeySize > 384)
                        ) ||
                        (certificate.SignatureAlgorithm.Value == Oids.ECDsaWithSha512 &&
                            publicKeySize <= 384);
                    if (isInvalid)
                    {
                        sresult = new ServiceResult(
                            null,
                            StatusCodes.BadCertificatePolicyCheckFailed,
                            LocalizedText.From("Certificate doesn't meet minimum signature algorithm length requirement."),
                            null,
                            sresult);
                    }
                }
                else // RSA
                {
                    int keySize = X509Utils.GetRSAPublicKeySize(certificate);
                    if (keySize < MinimumCertificateKeySize)
                    {
                        sresult = new ServiceResult(
                            null,
                            StatusCodes.BadCertificatePolicyCheckFailed,
                            LocalizedText.From("Certificate doesn't meet minimum key length requirement."),
                            null,
                            sresult);
                    }
                }

                if (issuedByCA && chainIncomplete)
                {
                    // The macOS chain engine finds no issuer for a certificate whose
                    // signature is broken and does not report the signature. When every
                    // issuer up to the root is known, the signature is the reason, which
                    // OPC 10000-4 6.1.3 Table 100 reports as Bad_CertificateInvalid.
                    bool signatureInvalid = issuers.Count > 0 &&
                        HasInvalidSignature(certificate, issuers);
                    sresult = new ServiceResult(
                        null,
                        signatureInvalid
                            ? StatusCodes.BadCertificateInvalid
                            : StatusCodes.BadCertificateChainIncomplete,
                        LocalizedText.From(signatureInvalid
                            ? "Certificate validation failed. The signature of a certificate in the chain is invalid."
                            : "Certificate chain validation incomplete."),
                        null,
                        sresult);
                }

                if (sresult != null)
                {
                    throw treatAsInvalid
                        ? new UnsuppressibleValidationException(sresult)
                        : new ServiceResultException(sresult);
                }
            }
            finally
            {
                foreach (X509Certificate2 extraCert in extraStoreCerts)
                {
                    extraCert.Dispose();
                }
                trustedCertificate?.Certificate.Dispose();
                foreach (CertificateIssuerReference issuer in issuers)
                {
                    issuer.Certificate.Dispose();
                }
            }
        }

        /// <summary>
        /// Translates a thrown <see cref="ServiceResultException"/> into a
        /// <see cref="CertificateValidationResult"/>, applying the per-error
        /// <paramref name="acceptError"/> callback to suppressible errors and
        /// the <see cref="AutoAcceptUntrustedCertificates"/> flag to
        /// <see cref="StatusCodes.BadCertificateUntrusted"/>.
        /// </summary>
        private CertificateValidationResult HandleCertificateValidationException(
            ServiceResultException se,
            Certificate certificate,
            Func<Certificate, ServiceResult, bool>? acceptError)
        {
            // check for errors that may be suppressed.
            if (se is UnsuppressibleValidationException || ContainsUnsuppressibleSC(se.Result))
            {
                m_logger.CertificateValidationLog8(certificate, se.Result);

                LogInnerServiceResults(LogLevel.Information, se.Result.InnerResult);

                var unsuppressible = new ServiceResultException(
                    se,
                    StatusCodes.BadCertificateInvalid);
                return new CertificateValidationResult(
                    isValid: false,
                    statusCode: unsuppressible.StatusCode,
                    errors: [unsuppressible.Result],
                    isSuppressible: false);
            }

            ServiceResult? serviceResult = se.Result;

            // invoke callback per inner-error.
            bool accept;
            do
            {
                accept = false;
                if (acceptError != null)
                {
                    try
                    {
                        accept = acceptError(certificate, serviceResult!);
                    }
                    catch (Exception ex)
                    {
                        m_logger.CertificateValidationLog9(ex);
                        accept = false;
                    }
                }
                else if (m_autoAcceptUntrustedCertificates &&
                    serviceResult!.StatusCode == StatusCodes.BadCertificateUntrusted)
                {
                    accept = true;
                    if (m_logger.IsEnabled(LogLevel.Information))
                    {
                        m_logger.CertificateValidationLog10(certificate);
                    }
                }

                if (accept)
                {
                    serviceResult = serviceResult!.InnerResult;
                }
                else
                {
                    // report the rejected service result
                    se = new ServiceResultException(serviceResult!);
                }
            } while (accept && serviceResult != null);

            if (!accept)
            {
                if (m_logger.IsEnabled(LogLevel.Error))
                {
                    m_logger.CertificateValidationLog11(
                        certificate,
                        se.Result.ToLongString());
                }
                LogInnerServiceResults(LogLevel.Error, se.Result.InnerResult);

                var suppressible = new ServiceResultException(
                    se,
                    StatusCodes.BadCertificateInvalid);
                return new CertificateValidationResult(
                    isValid: false,
                    statusCode: suppressible.StatusCode,
                    errors: [suppressible.Result],
                    isSuppressible: true);
            }

            return CertificateValidationResult.Success;
        }

        /// <summary>
        /// A validation failure that must not be suppressed although its status
        /// codes are otherwise suppressible, e.g. the Bad_CertificateUntrusted of a
        /// certificate the trust list marks as never to be trusted.
        /// </summary>
        private sealed class UnsuppressibleValidationException : ServiceResultException
        {
            public UnsuppressibleValidationException()
            {
            }

            public UnsuppressibleValidationException(string message)
                : base(message)
            {
            }

            public UnsuppressibleValidationException(string message, Exception innerException)
                : base(message, innerException)
            {
            }

            public UnsuppressibleValidationException(ServiceResult status)
                : base(status)
            {
            }
        }

        /// <summary>
        /// Recursively checks whether any of the service results or inner service results
        /// of the input sr must not be suppressed.
        /// </summary>
        private static bool ContainsUnsuppressibleSC(ServiceResult? sr)
        {
            while (sr != null)
            {
                if (!s_suppressibleStatusCodes.Contains(sr.StatusCode))
                {
                    return true;
                }
                sr = sr.InnerResult;
            }
            return false;
        }

        /// <summary>
        /// List all reasons for failing cert validation.
        /// </summary>
        private void LogInnerServiceResults(LogLevel logLevel, ServiceResult? result)
        {
            while (result != null)
            {
                if (logLevel == LogLevel.Information && m_logger.IsEnabled(LogLevel.Information))
                {
                    m_logger.CertificateValidationLog16(result.ToString());
                }
                else if (logLevel == LogLevel.Error && m_logger.IsEnabled(LogLevel.Error))
                {
                    m_logger.CertificateValidationLog17(result.ToString());
                }
                result = result.InnerResult;
            }
        }

        /// <summary>
        /// Opens the certificate store for the given identifier, caching and
        /// reusing the instance across validations. The store keeps its own
        /// parsed-certificate cache (refreshed when the backing directory
        /// changes), so reusing it avoids re-reading the trust material from
        /// disk on every validation. The cached stores are disposed when this
        /// core is disposed; the owning CertificateManager re-creates the core
        /// when the trust list changes.
        /// </summary>
        private ICertificateStore? OpenCachedStore(CertificateStoreIdentifier? storeIdentifier)
        {
            if (storeIdentifier == null)
            {
                return null;
            }

            if (m_stores.TryGetValue(storeIdentifier, out ICertificateStore? cached))
            {
                return cached;
            }

            // OpenStore creates a new caller-owned store instance; a racing
            // thread may have cached its own instance first, in which case
            // this one must be disposed.
            ICertificateStore? store = m_openStore(storeIdentifier);
            if (store == null)
            {
                if (storeIdentifier.StoreType == CertificateStoreType.SharedKeyValue)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecurityChecksFailed,
                        "The configured shared certificate store could not be opened.");
                }
                return null;
            }

            ICertificateStore added = m_stores.GetOrAdd(storeIdentifier, store);
            if (!ReferenceEquals(added, store))
            {
                store.Dispose();
            }
            return added;
        }

        /// <summary>
        /// Returns the certificate information for a trusted peer certificate.
        /// </summary>
        private async Task<CertificateIssuerReference?> GetTrustedCertificateAsync(
            Certificate certificate,
            CancellationToken ct = default)
        {
            TrustListState state = m_state;

            // check if in peer trust store.
            if (state.TrustedStore != null)
            {
                ICertificateStore? store = OpenCachedStore(state.TrustedStore);
                if (store != null)
                {
                    using CertificateCollection trusted = await store
                        .FindByThumbprintAsync(certificate.Thumbprint, ct)
                        .ConfigureAwait(false);

                    for (int ii = 0; ii < trusted.Count; ii++)
                    {
                        if (Utils.IsEqual(trusted[ii].RawData, certificate.RawData))
                        {
                            CertificateValidationOptions options =
                                state.TrustedStore.ValidationOptions |
                                await GetTreatAsInvalidAsync(
                                    state.TrustedCertificates,
                                    certificate,
                                    ct).ConfigureAwait(false);
                            return new CertificateIssuerReference(trusted[ii].AddRef(), options);
                        }
                    }
                }
            }

            // check the certificates listed on the trust list itself. These are
            // configured alongside the store, not inside it, so a peer trusted
            // only this way is not found above.
            for (int ii = 0; ii < state.TrustedCertificates.Count; ii++)
            {
                CertificateIdentifier trusted = state.TrustedCertificates[ii];

                // avoid the store I/O a resolve can cost when the identifier
                // already says which certificate it means.
                if (!string.IsNullOrEmpty(trusted.Thumbprint) &&
                    !string.Equals(
                        trusted.Thumbprint,
                        certificate.Thumbprint,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using Certificate? resolved = await CertificateIdentifierResolver
                    .ResolveAsync(
                        trusted,
                        registry: null,
                        needPrivateKey: false,
                        applicationUri: null,
                        m_telemetry,
                        ct)
                    .ConfigureAwait(false);

                if (resolved != null &&
                    Utils.IsEqual(resolved.RawData, certificate.RawData))
                {
                    return new CertificateIssuerReference(
                        resolved.AddRef(),
                        trusted.ValidationOptions);
                }
            }

            // not a trusted.
            return null;
        }

        /// <summary>
        /// Returns <see cref="CertificateValidationOptions.TreatAsInvalid"/> when an
        /// entry of <paramref name="explicitList"/> naming <paramref name="certificate"/>
        /// carries it. A certificate found in the store behind a trust list takes
        /// the store's options, but the restrictive "never trust" flag set on an
        /// individual entry for the same certificate must still apply.
        /// </summary>
        private async Task<CertificateValidationOptions> GetTreatAsInvalidAsync(
            ArrayOf<CertificateIdentifier> explicitList,
            Certificate certificate,
            CancellationToken ct)
        {
            for (int ii = 0; ii < explicitList.Count; ii++)
            {
                CertificateIdentifier entry = explicitList[ii];
                if ((entry.ValidationOptions & CertificateValidationOptions.TreatAsInvalid) == 0)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(entry.Thumbprint))
                {
                    if (string.Equals(
                        entry.Thumbprint,
                        certificate.Thumbprint,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        return CertificateValidationOptions.TreatAsInvalid;
                    }
                    continue;
                }

                using Certificate? resolved = await CertificateIdentifierResolver
                    .ResolveAsync(
                        entry,
                        registry: null,
                        needPrivateKey: false,
                        applicationUri: null,
                        m_telemetry,
                        ct)
                    .ConfigureAwait(false);

                if (resolved != null && Utils.IsEqual(resolved.RawData, certificate.RawData))
                {
                    return CertificateValidationOptions.TreatAsInvalid;
                }
            }

            return CertificateValidationOptions.Default;
        }

        /// <summary>
        /// Returns true if the certificate matches the criteria.
        /// </summary>
        private static bool Match(
            Certificate certificate,
            X500DistinguishedName subjectName,
            string? serialNumber,
            string? authorityKeyId)
        {
            bool check = false;

            // check for null.
            if (certificate == null)
            {
                return false;
            }

            // check for subject name match.
            if (!X509Utils.CompareDistinguishedName(certificate.SubjectName, subjectName))
            {
                return false;
            }

            // check for serial number match.
            if (!string.IsNullOrEmpty(serialNumber))
            {
                if (certificate.SerialNumber != serialNumber)
                {
                    return false;
                }
                check = true;
            }

            // check for authority key id match.
            if (!string.IsNullOrEmpty(authorityKeyId))
            {
                X509SubjectKeyIdentifierExtension? subjectKeyId =
                    certificate.FindExtension<X509SubjectKeyIdentifierExtension>();

                if (subjectKeyId != null)
                {
                    if (subjectKeyId.SubjectKeyIdentifier != authorityKeyId)
                    {
                        return false;
                    }
                    check = true;
                }
            }

            // found match if keyId or serial number was checked
            return check;
        }

        /// <summary>
        /// Returns the certificate information for a trusted issuer certificate.
        /// </summary>
        /// <param name="certificate">The certificate whose issuer is searched.</param>
        /// <param name="explicitList">The certificates named on the list itself.</param>
        /// <param name="certificateStore">The store behind the list, if any.</param>
        /// <param name="checkRecovationStatus">Whether to check the revocation status.</param>
        /// <param name="ct">The cancellation token.</param>
        private async Task<(CertificateIssuerReference?, ServiceResultException?)> GetIssuerNoExceptionAsync(
            Certificate certificate,
            ArrayOf<CertificateIdentifier> explicitList,
            CertificateStoreIdentifier? certificateStore,
            bool checkRecovationStatus,
            CancellationToken ct = default)
        {
            ServiceResultException? serviceResult = null;

#if DEBUG // check if not self-signed, tested in outer loop
            System.Diagnostics.Debug.Assert(!X509Utils.IsSelfSigned(certificate));
#endif

            X500DistinguishedName subjectName = certificate.IssuerName;
            string? keyId = null;
            string? serialNumber = null;

            // find the authority key identifier.
            X509AuthorityKeyIdentifierExtension? authority =
                certificate.FindExtension<X509AuthorityKeyIdentifierExtension>();
            if (authority != null)
            {
                keyId = authority.KeyIdentifier;
                serialNumber = authority.SerialNumber;
            }

            // Prefer the store's certificate and validation options when a CA is
            // configured both ways, so inline options cannot bypass its CRL policy.
            ICertificateStore? store = null;

            if (certificateStore != null)
            {
                store = OpenCachedStore(certificateStore);

                if (store == null && m_logger.IsEnabled(LogLevel.Warning))
                {
                    m_logger.CertificateValidationLog12(certificateStore);
                }
            }

            if (certificateStore != null && store != null)
            {
                using CertificateCollection certificates = await store.EnumerateAsync(ct)
                    .ConfigureAwait(false);

                for (int ii = 0; ii < certificates.Count; ii++)
                {
                    Certificate issuer = certificates[ii];

                    if (issuer != null)
                    {
                        if (!X509Utils.IsIssuerAllowed(issuer))
                        {
                            continue;
                        }

                        if (Match(issuer, subjectName, serialNumber, keyId))
                        {
                            CertificateValidationOptions options = certificateStore
                                .ValidationOptions;

                            // an entry on the list itself can still mark the
                            // CA as never to be trusted.
                            options |= await GetTreatAsInvalidAsync(explicitList, issuer, ct)
                                .ConfigureAwait(false);

                            if (checkRecovationStatus)
                            {
                                serviceResult = await CheckIssuerRevocationAsync(
                                    store, issuer, certificate, options, ct).ConfigureAwait(false);
                            }

                            // already checked revocation for file based stores. windows based stores always suppress.
                            options
                                |= CertificateValidationOptions.SuppressRevocationStatusUnknown;

                            return (new CertificateIssuerReference(issuer.AddRef(), options), serviceResult);
                        }
                    }
                }
            }

            // Then the certificates named on the list itself, which the store
            // above does not hold.
            if (!explicitList.IsEmpty)
            {
                for (int ii = 0; ii < explicitList.Count; ii++)
                {
                    using Certificate? issuer = await CertificateIdentifierResolver
                        .ResolveAsync(
                            explicitList[ii],
                            registry: null,
                            needPrivateKey: false,
                            applicationUri: null,
                            m_telemetry,
                            ct)
                        .ConfigureAwait(false);

                    if (issuer != null)
                    {
                        if (!X509Utils.IsIssuerAllowed(issuer))
                        {
                            continue;
                        }

                        if (Match(issuer, subjectName, serialNumber, keyId))
                        {
                            CertificateValidationOptions options = explicitList[ii].ValidationOptions |
                                (certificateStore?.ValidationOptions ?? CertificateValidationOptions.Default);
                            if (checkRecovationStatus && store != null)
                            {
                                serviceResult = await CheckIssuerRevocationAsync(
                                    store, issuer, certificate, options, ct).ConfigureAwait(false);
                            }
                            else if (checkRecovationStatus)
                            {
                                // An issuer with no store behind its list still
                                // needs its CRL checked (OPC 10000-4 6.1.3) against
                                // the CRLs of the trusted and issuer stores. A
                                // missing CRL follows RejectUnknownRevocationStatus
                                // unless the entry itself disables the check
                                // (SuppressRevocationStatusUnknown).
                                serviceResult = await CheckIssuerRevocationInTrustStoresAsync(
                                    issuer, certificate, options, ct).ConfigureAwait(false);
                            }
                            return (
                                new CertificateIssuerReference(
                                    issuer.AddRef(),
                                    options | CertificateValidationOptions.SuppressRevocationStatusUnknown),
                                serviceResult);
                        }
                    }
                }
            }

            // not a trusted issuer.
            return (null, null);
        }

        /// <summary>
        /// Applies revocation policy to a store result and distinguishes issuer failures from leaf-certificate
        /// failures.
        /// </summary>
        private async Task<ServiceResultException?> CheckIssuerRevocationAsync(
            ICertificateStore store,
            Certificate issuer,
            Certificate certificate,
            CertificateValidationOptions options,
            CancellationToken ct)
        {
            if (m_state.UsesSharedKeyValueStore)
            {
                return await CheckIssuerRevocationInTrustStoresAsync(issuer, certificate, options, ct)
                    .ConfigureAwait(false);
            }
            StatusCode status = await store.IsRevokedAsync(issuer, certificate, ct).ConfigureAwait(false);
            return ToRevocationError(status, certificate, options);
        }

        /// <summary>
        /// Checks the revocation status of <paramref name="certificate"/> across the
        /// trusted and issuer stores. A revocation in either store wins; with
        /// no valid CRL in either store the status is unknown. A store that
        /// cannot hold CRLs gives no answer; only when no opened store can hold
        /// CRLs is the check reported as not supported.
        /// </summary>
        private async Task<ServiceResultException?> CheckIssuerRevocationInTrustStoresAsync(
            Certificate issuer,
            Certificate certificate,
            CertificateValidationOptions options,
            CancellationToken ct)
        {
            TrustListState state = m_state;
            StatusCode status = X509Utils.GetRevocationStatus(
                state.CertificateRevocationLists.Span, issuer, certificate, m_timeProvider.GetUtcNow().UtcDateTime);
            if (status == StatusCodes.BadCertificateRevoked)
            {
                return ToRevocationError(status, certificate, options);
            }
            bool anyStoreOpened = false;
            bool anyStoreSupported = false;
            foreach (CertificateStoreIdentifier? storeIdentifier in
                new[] { state.TrustedStore, state.IssuerStore })
            {
                ICertificateStore? store = OpenCachedStore(storeIdentifier);
                if (store == null)
                {
                    continue;
                }

                anyStoreOpened = true;
                StatusCode storeStatus = await store.IsRevokedAsync(issuer, certificate, ct)
                    .ConfigureAwait(false);
                if (storeStatus == StatusCodes.BadNotSupported)
                {
                    // no information, must not override another store's answer.
                    continue;
                }

                anyStoreSupported = true;
                if (storeStatus == StatusCodes.BadCertificateRevoked)
                {
                    status = storeStatus;
                    break;
                }
                if (StatusCode.IsGood(storeStatus))
                {
                    status = storeStatus;
                }
            }
            if (anyStoreOpened && !anyStoreSupported)
            {
                status = StatusCodes.BadNotSupported;
            }
            return ToRevocationError(status, certificate, options);
        }

        /// <summary>
        /// Maps a store revocation status to the validation error to report, if
        /// any, applying the unknown-revocation policy and distinguishing issuer
        /// failures from leaf-certificate failures.
        /// </summary>
        private ServiceResultException? ToRevocationError(
            StatusCode status,
            Certificate certificate,
            CertificateValidationOptions options)
        {
            if (!StatusCode.IsBad(status) || status == StatusCodes.BadNotSupported)
            {
                return null;
            }
            if (status == StatusCodes.BadCertificateRevocationUnknown)
            {
                if (!m_rejectUnknownRevocationStatus ||
                    (options & CertificateValidationOptions.SuppressRevocationStatusUnknown) != 0)
                {
                    return null;
                }
                if (X509Utils.IsCertificateAuthority(certificate))
                {
                    status = StatusCodes.BadCertificateIssuerRevocationUnknown;
                }
            }
            else if (status == StatusCodes.BadCertificateRevoked && X509Utils.IsCertificateAuthority(certificate))
            {
                status = StatusCodes.BadCertificateIssuerRevoked;
            }
            return new ServiceResultException(status);
        }

        /// <summary>
        /// Returns the certificate information for a trusted issuer certificate.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private async Task<CertificateIssuerReference?> GetIssuerAsync(
            Certificate certificate,
            ArrayOf<CertificateIdentifier> explicitList,
            CertificateStoreIdentifier? certificateStore,
            bool checkRecovationStatus,
            CancellationToken ct = default)
        {
            // check for root.
            if (X509Utils.IsSelfSigned(certificate))
            {
                return null;
            }

            (CertificateIssuerReference? result, ServiceResultException? srex)
                = await GetIssuerNoExceptionAsync(
                    certificate,
                    explicitList,
                    certificateStore,
                    checkRecovationStatus,
                    ct)
                .ConfigureAwait(false);
            if (srex != null)
            {
                // GetIssuerNoExceptionAsync may return a resolved (AddRef'd)
                // issuer reference alongside a revocation error; dispose that
                // borrowed handle before propagating so it is not leaked.
                result?.Certificate.Dispose();
                throw srex;
            }
            return result;
        }

        /// <summary>
        /// Returns whether every signer up to the root is known and a signature in the
        /// chain, including the one of the root itself, does not match its signer.
        /// </summary>
        private static bool HasInvalidSignature(
            Certificate certificate,
            List<CertificateIssuerReference> issuers)
        {
            Certificate root = issuers[^1].Certificate;
            if (!X509Utils.IsSelfSigned(root))
            {
                // Its issuer is missing, even if that one uses the same key.
                return false;
            }
            bool isInvalid = false;
            for (int ii = 0; ii <= issuers.Count; ii++)
            {
                // The root is its own signer. Its signature proves that if it names no signer.
                // Otherwise the names decide: a missing CA can have the key of a known one.
                bool isRoot = ii == issuers.Count;
                Certificate signer = isRoot ? root : issuers[ii].Certificate;
                bool? isValid = CertificateValidationHelpers.CheckSignature(certificate, signer);
                bool? isNamedSigner = IsNamedSigner(certificate, signer);
                if (isNamedSigner == false || (isNamedSigner == null && !(isRoot && isValid == true)))
                {
                    // Another certificate signed this one, so an issuer is missing.
                    return false;
                }
                isInvalid |= isValid == false;
                certificate = signer;
            }
            return isInvalid;
        }

        /// <summary>
        /// Returns whether the authority key identifier of the certificate names the signer.
        /// Unlike <see cref="Match"/>, this checks a key identifier also if the signer has none,
        /// and the name of the signer's own issuer: a serial number is only unique for one issuer.
        /// </summary>
        /// <returns>Null if the certificate has no authority key identifier.</returns>
        private static bool? IsNamedSigner(Certificate certificate, Certificate signer)
        {
            try
            {
                X509AuthorityKeyIdentifierExtension? authority =
                    certificate.FindExtension<X509AuthorityKeyIdentifierExtension>();
                if (authority == null)
                {
                    return null;
                }
                if (!Match(signer, certificate.IssuerName, authority.SerialNumber, authority.KeyIdentifier))
                {
                    return false;
                }
                bool hasKeyIdentifier = !string.IsNullOrEmpty(authority.KeyIdentifier);
                if (hasKeyIdentifier && signer.FindExtension<X509SubjectKeyIdentifierExtension>() == null)
                {
                    return false;
                }
                return authority.Issuer == null
                    ? hasKeyIdentifier
                    : X509Utils.CompareDistinguishedName(authority.Issuer, signer.IssuerName);
            }
            catch (CryptographicException)
            {
                // The extension cannot be decoded.
                return false;
            }
        }

        /// <summary>
        /// Returns an error if the chain status elements indicate an error.
        /// </summary>
        private ServiceResult? CheckChainStatus(
            X509ChainStatus status,
            CertificateIssuerReference target,
            CertificateIssuerReference? issuer,
            bool isIssuer)
        {
            switch (status.Status)
            {
                case X509ChainStatusFlags.NotValidForUsage:
                    return ServiceResult.Create(
                        isIssuer
                            ? StatusCodes.BadCertificateIssuerUseNotAllowed
                            : StatusCodes.BadCertificateUseNotAllowed,
                        "Certificate is not valid for the requested usage. {0}: {1}",
                        status.Status,
                        status.StatusInformation);
                case X509ChainStatusFlags.NoError:
                case X509ChainStatusFlags.OfflineRevocation:
                    break;
                // A basic constraints violation (e.g. an exceeded pathLenConstraint,
                // RFC 5280 6.1.4) is a chain building error that may not be
                // suppressed (OPC 10000-4 6.1.3, OPC 10000-6 6.2.2).
                case X509ChainStatusFlags.InvalidBasicConstraints:
                    // OpenSSL reports a CA whose KeyUsage lacks keyCertSign as an
                    // invalid CA; that is the suppressible issuer use error
                    // (OPC 10000-4 6.1.3 Table 100), not a basic constraints violation.
                    if ((isIssuer &&
                            !CertificateValidationHelpers.HasRequiredIssuerKeyUsage(target.Certificate)) ||
                        (issuer != null &&
                            !CertificateValidationHelpers.HasRequiredIssuerKeyUsage(issuer.Certificate)))
                    {
                        return ServiceResult.Create(
                            StatusCodes.BadCertificateIssuerUseNotAllowed,
                            "Issuer certificate is not valid for the requested usage. {0}: {1}",
                            status.Status,
                            status.StatusInformation);
                    }
                    return ServiceResult.Create(
                        StatusCodes.BadCertificateInvalid,
                        "Certificate violates the basic constraints of its issuer. {0}: {1}",
                        status.Status,
                        status.StatusInformation);
                case X509ChainStatusFlags.PartialChain:
                    goto case X509ChainStatusFlags.UntrustedRoot;
                case X509ChainStatusFlags.UntrustedRoot:
                    if (issuer != null ||
                        !X509Utils.IsSelfSigned(target.Certificate))
                    {
                        return ServiceResult.Create(
                            StatusCodes.BadCertificateChainIncomplete,
                            "Certificate chain validation failed. {0}: {1}",
                            status.Status,
                            status.StatusInformation);
                    }
                    // self signed cert signature validation
                    // .NET Core ChainStatus returns NotSignatureValid only on Windows,
                    // so we have to do the extra cert signature check on all platforms
                    if (!CertificateValidationHelpers.IsSignatureValid(target.Certificate))
                    {
                        return ServiceResult.Create(
                            StatusCodes.BadCertificateInvalid,
                            "Certificate validation failed. {0}: {1}",
                            status.Status,
                            status.StatusInformation);
                    }
                    break;
                case X509ChainStatusFlags.RevocationStatusUnknown:
                    if (issuer != null &&
                        (issuer.Options &
                            CertificateValidationOptions.SuppressRevocationStatusUnknown) != 0)
                    {
                        if (m_logger.IsEnabled(LogLevel.Warning))
                        {
                            m_logger.CertificateValidationLog13(
                                status.Status.ToString(),
                                status.StatusInformation);
                        }
                        break;
                    }

                    // check for meaning less errors for self-signed certificates.
                    if (X509Utils.IsSelfSigned(target.Certificate))
                    {
                        break;
                    }

                    return ServiceResult.Create(
                        isIssuer
                            ? StatusCodes.BadCertificateIssuerRevocationUnknown
                            : StatusCodes.BadCertificateRevocationUnknown,
                        "Certificate revocation status cannot be verified. {0}: {1}",
                        status.Status,
                        status.StatusInformation);
                case X509ChainStatusFlags.Revoked:
                    return ServiceResult.Create(
                        isIssuer
                            ? StatusCodes.BadCertificateIssuerRevoked
                            : StatusCodes.BadCertificateRevoked,
                        "Certificate has been revoked. {0}: {1}",
                        status.Status,
                        status.StatusInformation);
                case X509ChainStatusFlags.NotTimeNested:
                    if ((target.Options &
                        CertificateValidationOptions.SuppressCertificateExpired) != 0)
                    {
                        if (m_logger.IsEnabled(LogLevel.Warning))
                        {
                            m_logger.CertificateValidationLog14(
                                status.Status.ToString(),
                                status.StatusInformation);
                        }
                        break;
                    }
                    return ServiceResult.Create(
                        StatusCodes.BadCertificateIssuerTimeInvalid,
                        "Issuer Certificate has expired or is not yet valid. {0}: {1}",
                        status.Status,
                        status.StatusInformation);
                case X509ChainStatusFlags.NotTimeValid:
                    if ((target.Options &
                        CertificateValidationOptions.SuppressCertificateExpired) != 0)
                    {
                        if (m_logger.IsEnabled(LogLevel.Warning))
                        {
                            m_logger.CertificateValidationLog15(
                                status.Status.ToString(),
                                status.StatusInformation);
                        }
                        break;
                    }
                    return ServiceResult.Create(
                        isIssuer
                            ? StatusCodes.BadCertificateIssuerTimeInvalid
                            : StatusCodes.BadCertificateTimeInvalid,
                        "Certificate has expired or is not yet valid. {0}: {1}",
                        status.Status,
                        status.StatusInformation);
                default:
                    return ServiceResult.Create(
                        StatusCodes.BadCertificateInvalid,
                        "Certificate validation failed. {0}: {1}",
                        status.Status,
                        status.StatusInformation);
            }

            return null;
        }

        /// <summary>
        /// Immutable certificate bytes and validity intersection of the accepted issuer path.
        /// Does not retain native certificate handles or borrow certificates from callers.
        /// </summary>
        private sealed class ValidatedPath
        {
            /// <summary>
            /// Captures the resolved path before its borrowed certificate handles are released.
            /// </summary>
            public ValidatedPath(Certificate certificate, List<CertificateIssuerReference> issuers)
            {
                m_certificates = new byte[issuers.Count + 1][];
                m_certificates[0] = certificate.RawData;
                m_notBefore = certificate.NotBefore.ToUniversalTime();
                m_notAfter = certificate.NotAfter.ToUniversalTime();
                for (int i = 0; i < issuers.Count; i++)
                {
                    Certificate issuer = issuers[i].Certificate;
                    m_certificates[i + 1] = issuer.RawData;
                    DateTime notBefore = issuer.NotBefore.ToUniversalTime();
                    DateTime notAfter = issuer.NotAfter.ToUniversalTime();
                    if (notBefore > m_notBefore)
                    {
                        m_notBefore = notBefore;
                    }
                    if (notAfter < m_notAfter)
                    {
                        m_notAfter = notAfter;
                    }
                }
            }

            /// <summary>
            /// Requires the entire previously accepted issuer path and its earliest validity deadline.
            /// </summary>
            public bool Matches(ValidatedPath current, DateTime now)
            {
                if (now < m_notBefore || now >= m_notAfter ||
                    m_certificates.Length != current.m_certificates.Length)
                {
                    return false;
                }
                for (int i = 0; i < m_certificates.Length; i++)
                {
                    if (!Utils.IsEqual(m_certificates[i], current.m_certificates[i]))
                    {
                        return false;
                    }
                }
                return true;
            }

            private readonly byte[][] m_certificates;
            private readonly DateTime m_notBefore;
            private readonly DateTime m_notAfter;
        }

        /// <summary>
        /// Reports whether the issuer walk found an actual revocation
        /// (<see cref="StatusCodes.BadCertificateRevoked"/> or
        /// <see cref="StatusCodes.BadCertificateIssuerRevoked"/>) for any
        /// certificate in the chain. Unknown-revocation statuses do not
        /// count: they are suppressible and, when previously accepted, must
        /// not defeat the validated-certificate fast path.
        /// </summary>
        private static bool HasRevocationError(
            Dictionary<Certificate, ServiceResultException> validationErrors)
        {
            foreach (ServiceResultException error in validationErrors.Values)
            {
                if (error != null &&
                    (error.StatusCode == StatusCodes.BadCertificateRevoked ||
                        error.StatusCode == StatusCodes.BadCertificateIssuerRevoked))
                {
                    return true;
                }
            }

            return false;
        }

        private static ServiceResult? PopulateSresultWithValidationErrors(
            Dictionary<Certificate, ServiceResultException> validationErrors)
        {
            var p1List = new Dictionary<Certificate, ServiceResultException>();
            var p2List = new Dictionary<Certificate, ServiceResultException>();
            var p3List = new Dictionary<Certificate, ServiceResultException>();

            ServiceResult? sresult = null;

            foreach (KeyValuePair<Certificate, ServiceResultException> kvp in validationErrors)
            {
                if (kvp.Value != null)
                {
                    if (kvp.Value.StatusCode == StatusCodes.BadCertificateRevoked)
                    {
                        p1List[kvp.Key] = kvp.Value;
                    }
                    else if (kvp.Value.StatusCode == StatusCodes.BadCertificateIssuerRevoked)
                    {
                        p2List[kvp.Key] = kvp.Value;
                    }
                    else if (kvp.Value.StatusCode == StatusCodes.BadCertificateRevocationUnknown)
                    {
                        p3List[kvp.Key] = kvp.Value;
                    }
                    else if (kvp.Value.StatusCode == StatusCodes
                        .BadCertificateIssuerRevocationUnknown)
                    {
                        LocalizedText message = CertificateMessage(
                            "Certificate issuer revocation list not found.",
                            kvp.Key);
                        sresult = new ServiceResult(
                            null,
                            StatusCodes.BadCertificateIssuerRevocationUnknown,
                            message,
                            null,
                            sresult);
                    }
                    else if (StatusCode.IsBad(kvp.Value.StatusCode))
                    {
                        LocalizedText message = CertificateMessage(
                            "Unknown error while trying to determine the revocation status.",
                            kvp.Key);
                        sresult = new ServiceResult(
                            null,
                            kvp.Value.StatusCode,
                            message,
                            null,
                            sresult);
                    }
                }
            }

            if (p3List.Count > 0)
            {
                foreach (KeyValuePair<Certificate, ServiceResultException> kvp in p3List)
                {
                    LocalizedText message = CertificateMessage(
                        "Certificate revocation list not found.",
                        kvp.Key);
                    sresult = new ServiceResult(
                        null,
                        StatusCodes.BadCertificateRevocationUnknown,
                        message,
                        null,
                        sresult);
                }
            }
            if (p2List.Count > 0)
            {
                foreach (KeyValuePair<Certificate, ServiceResultException> kvp in p2List)
                {
                    LocalizedText message = CertificateMessage("Certificate issuer is revoked.", kvp.Key);
                    sresult = new ServiceResult(
                        null,
                        StatusCodes.BadCertificateIssuerRevoked,
                        message,
                        null,
                        sresult);
                }
            }
            if (p1List.Count > 0)
            {
                foreach (KeyValuePair<Certificate, ServiceResultException> kvp in p1List)
                {
                    LocalizedText message = CertificateMessage("Certificate is revoked.", kvp.Key);
                    sresult = new ServiceResult(
                        null,
                        StatusCodes.BadCertificateRevoked,
                        message,
                        null,
                        sresult);
                }
            }

            return sresult;
        }

        /// <summary>
        /// Returns a certificate information message.
        /// </summary>
        private static LocalizedText CertificateMessage(string error, Certificate certificate)
        {
            StringBuilder message = new StringBuilder()
                .AppendLine(error)
                .AppendFormat(CultureInfo.InvariantCulture, "Subject: {0}", certificate.Subject)
                .AppendLine();
            if (!string.Equals(certificate.Subject, certificate.Issuer, StringComparison.Ordinal))
            {
                message.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "Issuer: {0}",
                    certificate.Issuer).AppendLine();
            }
            return new LocalizedText(message.ToString());
        }

        /// <summary>
        /// The list of suppressible status codes. Bad_CertificateChainIncomplete
        /// is not one of them: OPC 10000-4 Table 100 (Build Certificate Chain)
        /// "An error during the chain creation may not be suppressed."
        /// </summary>
        private static readonly HashSet<StatusCode> s_suppressibleStatusCodes = new(
            [
                StatusCodes.BadCertificateHostNameInvalid,
                StatusCodes.BadCertificateIssuerRevocationUnknown,
                StatusCodes.BadCertificateIssuerTimeInvalid,
                StatusCodes.BadCertificateIssuerUseNotAllowed,
                StatusCodes.BadCertificateRevocationUnknown,
                StatusCodes.BadCertificateTimeInvalid,
                StatusCodes.BadCertificatePolicyCheckFailed,
                StatusCodes.BadCertificateUseNotAllowed,
                StatusCodes.BadCertificateUntrusted
            ]);

        /// <summary>
        /// Immutable snapshot of the trust-list configuration and resolved
        /// application certificates. A new instance is published atomically
        /// (see <see cref="m_state"/>) whenever the validator is updated, so
        /// the validation hot path can read it without taking a lock.
        /// </summary>
        private sealed record TrustListState(
            CertificateStoreIdentifier? TrustedStore,
            CertificateStoreIdentifier? IssuerStore,
            ArrayOf<Certificate> ApplicationCertificates,
            ArrayOf<CertificateIdentifier> TrustedCertificates = default,
            ArrayOf<CertificateIdentifier> IssuerCertificates = default,
            ArrayOf<X509CRL> CertificateRevocationLists = default)
        {
            /// <summary>
            /// Gets whether trust or revocation policy depends on a shared certificate store.
            /// </summary>
            public bool UsesSharedKeyValueStore =>
                TrustedStore?.StoreType == CertificateStoreType.SharedKeyValue ||
                IssuerStore?.StoreType == CertificateStoreType.SharedKeyValue;
        }
    }

    /// <summary>
    /// Source-generated log messages for CertificateValidationCore.
    /// </summary>
    internal static partial class CertificateValidationCoreLog
    {
        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 0, Level = LogLevel.Information,
            Message = "Could not find application certificate: {ApplicationCert}")]
        public static partial void CertificateValidationLog0(
            this ILogger logger,
            [ApplicationIdentity] string? applicationCert);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 1, Level = LogLevel.Error,
            Message = "AcceptError callback threw; treating as reject.")]
        public static partial void CertificateValidationLog1(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 2, Level = LogLevel.Error,
            Message = "The domain '{Url}' is not listed in the server certificate.")]
        public static partial void CertificateValidationLog2(
            this ILogger logger,
            [NetworkAddress] Uri? url);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 3, Level = LogLevel.Error,
            Message = "Certificate {Certificate} rejected. Reason={ServiceResult}.")]
        public static partial void CertificateValidationLog3(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate,
            [SensitiveText] string serviceResult);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 4, Level = LogLevel.Error,
            Message = "AcceptError callback threw; treating as reject.")]
        public static partial void CertificateValidationLog4(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 5, Level = LogLevel.Error,
            Message = "Certificate {Certificate} rejected. Reason={ServiceResult}.")]
        public static partial void CertificateValidationLog5(
            this ILogger logger,
            [ApplicationIdentity] Certificate? certificate,
            [SensitiveText] ServiceResult serviceResult);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 6, Level = LogLevel.Error,
            Message = "Unexpected status {ChainStatus} processing certificate chain.")]
        public static partial void CertificateValidationLog6(this ILogger logger, string? chainStatus);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 7, Level = LogLevel.Information,
            Message = "An unexpected certificate {Subject} was used in the certificate chain.")]
        public static partial void CertificateValidationLog7(
            this ILogger logger,
            [ApplicationIdentity] string subject);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 8, Level = LogLevel.Error,
            Message = "Certificate {Certificate} rejected. Reason={ServiceResult}.")]
        public static partial void CertificateValidationLog8(
            this ILogger logger,
            [ApplicationIdentity] Certificate certificate,
            ServiceResult serviceResult);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 9, Level = LogLevel.Error,
            Message = "AcceptError callback threw; treating as reject.")]
        public static partial void CertificateValidationLog9(
            this ILogger logger,
            Exception? exception);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 10, Level = LogLevel.Information,
            Message = "Auto accepted certificate {Certificate}")]
        public static partial void CertificateValidationLog10(
            this ILogger logger,
            [ApplicationIdentity] Certificate certificate);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 11, Level = LogLevel.Error,
            Message = "Certificate {Certificate} validation failed with suppressible errors but was " +
                "rejected. Reason={ServiceResult}.")]
        public static partial void CertificateValidationLog11(
            this ILogger logger,
            [ApplicationIdentity] Certificate certificate,
            [SensitiveText] string serviceResult);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 12, Level = LogLevel.Warning,
            Message = "Failed to open issuer store: {CertificateStore}")]
        public static partial void CertificateValidationLog12(
            this ILogger logger,
            [FilePath] CertificateStoreIdentifier certificateStore);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 13, Level = LogLevel.Warning,
            Message = "Error suppressed: {Status}: {Information}")]
        public static partial void CertificateValidationLog13(
            this ILogger logger,
            string? status,
            string? information);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 14, Level = LogLevel.Warning,
            Message = "Error suppressed: {Status}: {Information}")]
        public static partial void CertificateValidationLog14(
            this ILogger logger,
            string? status,
            string? information);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 15, Level = LogLevel.Warning,
            Message = "Error suppressed: {Status}: {Information}")]
        public static partial void CertificateValidationLog15(
            this ILogger logger,
            string? status,
            string? information);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 16, Level = LogLevel.Information,
            Message = " -- {Result}")]
        public static partial void CertificateValidationLog16(this ILogger logger, [SensitiveText] string result);

        [LoggerMessage(EventId = CoreEventIds.CertificateValidationCore + 17, Level = LogLevel.Error,
            Message = " -- {Result}")]
        public static partial void CertificateValidationLog17(this ILogger logger, [SensitiveText] string result);
    }

}
