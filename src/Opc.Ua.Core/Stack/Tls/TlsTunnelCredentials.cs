// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Prepares the certificates the OPC UA TLS tunnel authenticates with.
    /// </summary>
    internal static class TlsTunnelCredentials
    {
        /// <summary>
        /// Limits the cipher suites the platform offers to the ones of the
        /// profile, where the platform lets an application do so. Elsewhere
        /// the outcome of the handshake is checked instead.
        /// </summary>
        public static void RestrictCipherSuites(SslClientAuthenticationOptions options, TlsTunnelProfile profile)
        {
            options.CipherSuitesPolicy = CreateCipherSuitesPolicy(profile);
        }

        /// <inheritdoc cref="RestrictCipherSuites(SslClientAuthenticationOptions, TlsTunnelProfile)"/>
        public static void RestrictCipherSuites(SslServerAuthenticationOptions options, TlsTunnelProfile profile)
        {
            options.CipherSuitesPolicy = CreateCipherSuitesPolicy(profile);
        }

        /// <summary>
        /// Returns a certificate, owned by the caller, the platform can
        /// present as the TLS client certificate, or <c>null</c> when
        /// <paramref name="certificate"/> cannot be used. The server requests
        /// a client certificate but does not require one.
        /// </summary>
        public static async ValueTask<X509Certificate2?> PrepareClientCertificateAsync(
            Certificate? certificate,
            TlsTunnelProfile profile,
            ILogger logger)
        {
            if (certificate == null)
            {
                return null;
            }
            X509Certificate2? prepared = LoadWithPrivateKey(certificate);
            try
            {
                if (prepared == null ||
                    !profile.PermitsCertificate(prepared) ||
                    !await CanAuthenticateAsync(prepared, logger).ConfigureAwait(false))
                {
                    return null;
                }
                X509Certificate2 result = prepared;
                prepared = null;
                return result;
            }
            finally
            {
                prepared?.Dispose();
            }
        }

        /// <summary>
        /// Returns a platform certificate, owned by the caller, whose private
        /// key the TLS implementation of the platform can use, or <c>null</c>
        /// when the certificate has no private key.
        /// </summary>
        public static X509Certificate2? LoadWithPrivateKey(Certificate certificate)
        {
            if (!certificate.HasPrivateKey)
            {
                return null;
            }
            // Windows cannot authenticate with a key that only exists in memory.
            using Certificate copy = X509Utils.CreateCopyWithPrivateKey(certificate, false);
            X509Certificate2 result = copy.AsX509Certificate2();
            if (!result.HasPrivateKey)
            {
                result.Dispose();
                return null;
            }
            return result;
        }

        /// <summary>
        /// Whether the TLS implementation of the platform completes a TLS 1.3
        /// handshake that is authenticated with <paramref name="certificate"/>.
        /// </summary>
        /// <remarks>
        /// A platform may hold a certificate it cannot use for TLS: a
        /// certificate with an ML-DSA key, for instance, where the TLS
        /// implementation does not support ML-DSA signatures yet. Offering it
        /// fails every handshake, so each certificate is tried once in a
        /// handshake over the loopback interface. The result is kept for the
        /// lifetime of the process.
        /// </remarks>
        public static ValueTask<bool> CanAuthenticateAsync(X509Certificate2 certificate, ILogger logger)
        {
            string thumbprint = certificate.Thumbprint;
            if (s_usable.TryGetValue(thumbprint, out bool usable))
            {
                return new ValueTask<bool>(usable);
            }
            return ProbeAndRememberAsync(thumbprint, certificate, logger);
        }

        private static async ValueTask<bool> ProbeAndRememberAsync(
            string thumbprint,
            X509Certificate2 certificate,
            ILogger logger)
        {
            bool usable = await ProbeAsync(certificate, logger).ConfigureAwait(false);
            if (s_usable.Count >= kMaxRememberedCertificates)
            {
                s_usable.Clear();
            }
            s_usable[thumbprint] = usable;
            return usable;
        }

        private static async Task<bool> ProbeAsync(X509Certificate2 certificate, ILogger logger)
        {
            try
            {
                using var cts = new CancellationTokenSource(kProbeTimeout);
                using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                listener.Listen(1);
                using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                Task<Socket> accept = listener.AcceptAsync(cts.Token).AsTask();
                await client.ConnectAsync(listener.LocalEndPoint!, cts.Token).ConfigureAwait(false);
                using Socket server = await accept.ConfigureAwait(false);

                byte[] expected = certificate.GetCertHash();
                bool IsProbeCertificate(
                    object sender,
                    X509Certificate? presented,
                    X509Chain? chain,
                    SslPolicyErrors errors)
                {
                    return presented != null && presented.GetCertHash().AsSpan().SequenceEqual(expected);
                }

                var serverStream = new SslStream(new NetworkStream(server, ownsSocket: false));
                var clientStream = new SslStream(new NetworkStream(client, ownsSocket: false));
                await using (serverStream.ConfigureAwait(false))
                await using (clientStream.ConfigureAwait(false))
                {
                    Task serverHandshake = serverStream.AuthenticateAsServerAsync(
                        new SslServerAuthenticationOptions
                        {
                            ServerCertificate = certificate,
                            ClientCertificateRequired = true,
                            EnabledSslProtocols = SslProtocols.Tls13,
                            AllowTlsResume = false,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                            RemoteCertificateValidationCallback = IsProbeCertificate
                        },
                        cts.Token);
                    Task clientHandshake = clientStream.AuthenticateAsClientAsync(
                        new SslClientAuthenticationOptions
                        {
                            TargetHost = "localhost",
                            ClientCertificates = [certificate],
                            EnabledSslProtocols = SslProtocols.Tls13,
                            AllowTlsResume = false,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                            RemoteCertificateValidationCallback = IsProbeCertificate
                        },
                        cts.Token);
                    await Task.WhenAll(serverHandshake, clientHandshake).ConfigureAwait(false);
                }
                return true;
            }
            catch (Exception ex)
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    // an expected outcome of the probe: the reason, not the stack trace.
                    logger.TlsCertificateNotUsable(
                        certificate.Subject,
                        certificate.GetKeyAlgorithm(),
                        ex.GetBaseException().Message);
                }
                return false;
            }
        }

        private static CipherSuitesPolicy? CreateCipherSuitesPolicy(TlsTunnelProfile profile)
        {
            if (OperatingSystem.IsWindows() || OperatingSystem.IsAndroid())
            {
                // The cipher suites are machine wide configuration there.
                return null;
            }
            try
            {
                return new CipherSuitesPolicy(profile.CipherSuites);
            }
            catch (PlatformNotSupportedException)
            {
                return null;
            }
        }

        private const int kMaxRememberedCertificates = 256;
        private static readonly TimeSpan kProbeTimeout = TimeSpan.FromSeconds(10);
        private static readonly ConcurrentDictionary<string, bool> s_usable = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// The certificate a TLS tunnel listener authenticates with, chosen from
    /// the certificates of the application.
    /// </summary>
    /// <remarks>
    /// The certificates of the tunnel are usually not the ones of the UA
    /// SecureChannel, whose public key algorithm is fixed by the
    /// <c>SecurityPolicy</c>. The listener takes the first certificate of the
    /// application that the profile permits and the platform can use for TLS,
    /// preferring ML-DSA over ECC over RSA.
    /// </remarks>
    internal sealed class TlsTunnelServerCredentials : IDisposable
    {
        public TlsTunnelServerCredentials(
            ICertificateRegistry serverCertificates,
            ICertificateValidatorEx? certificateValidator,
            TlsTunnelProfile profile,
            Uri endpointUrl,
            ILogger logger)
        {
            if (serverCertificates == null)
            {
                throw new ArgumentNullException(nameof(serverCertificates));
            }
            CertificateValidator = certificateValidator;
            m_profile = profile;
            m_endpointUrl = endpointUrl;
            m_logger = logger;
            m_selection = Task.Run(() => SelectAsync(serverCertificates));
        }

        /// <summary>
        /// Validates the certificate a TLS client presents.
        /// </summary>
        public ICertificateValidatorEx? CertificateValidator { get; }

        /// <summary>
        /// Creates the options for one handshake.
        /// </summary>
        /// <exception cref="ServiceResultException">The application has no
        /// certificate the tunnel can use.</exception>
        public async ValueTask<SslServerAuthenticationOptions> CreateOptionsAsync(
            RemoteCertificateValidationCallback validateClientCertificate)
        {
            SslStreamCertificateContext context = await m_selection.ConfigureAwait(false) ??
                throw ServiceResultException.Create(
                    StatusCodes.BadConfigurationError,
                    "The application has no certificate that the transport profile {0} permits and the " +
                    "platform can use for TLS.",
                    m_profile.TransportProfileUri);
            var options = new SslServerAuthenticationOptions
            {
                ServerCertificateContext = context,
                // requested so the client can identify itself; not required.
                ClientCertificateRequired = true,
                EnabledSslProtocols = SslProtocols.Tls13,
                AllowRenegotiation = false,
                AllowTlsResume = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = validateClientCertificate
            };
            TlsTunnelCredentials.RestrictCipherSuites(options, m_profile);
            return options;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (m_lock)
            {
                if (m_disposed)
                {
                    return;
                }
                m_disposed = true;
                DisposeCertificates();
            }
        }

        private async Task<SslStreamCertificateContext?> SelectAsync(ICertificateRegistry serverCertificates)
        {
            try
            {
                using CertificateEntryCollection entries = serverCertificates.SnapshotApplicationCertificates();
                var candidates = new List<(X509Certificate2 Certificate, CertificateEntry Entry)>();
                try
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (CertificateEntry entry in entries)
                    {
                        X509Certificate2? certificate = TlsTunnelCredentials.LoadWithPrivateKey(entry.Certificate);
                        if (certificate == null)
                        {
                            continue;
                        }
                        if (!seen.Add(certificate.Thumbprint) || !m_profile.PermitsCertificate(certificate))
                        {
                            certificate.Dispose();
                            continue;
                        }
                        candidates.Add((certificate, entry));
                    }

                    foreach ((X509Certificate2 certificate, CertificateEntry entry) in candidates
                        .OrderBy(candidate => GetPreference(candidate.Certificate)))
                    {
                        if (!await TlsTunnelCredentials.CanAuthenticateAsync(certificate, m_logger)
                            .ConfigureAwait(false))
                        {
                            continue;
                        }
                        var issuers = new X509Certificate2Collection();
                        foreach (Certificate issuer in entry.IssuerChain)
                        {
                            issuers.Add(issuer.AsX509Certificate2());
                        }
                        var context = SslStreamCertificateContext.Create(certificate, issuers, offline: true);
                        lock (m_lock)
                        {
                            if (m_disposed)
                            {
                                foreach (X509Certificate2 issuer in issuers)
                                {
                                    issuer.Dispose();
                                }
                                return null;
                            }
                            m_certificates.Add(certificate);
                            m_certificates.AddRange(issuers);
                        }
                        candidates.RemoveAll(candidate => ReferenceEquals(candidate.Certificate, certificate));
                        if (m_logger.IsEnabled(LogLevel.Information))
                        {
                            m_logger.TlsListenerCertificateSelected(
                                m_endpointUrl,
                                certificate.Subject,
                                certificate.GetKeyAlgorithm());
                        }
                        return context;
                    }
                }
                finally
                {
                    foreach ((X509Certificate2 certificate, CertificateEntry _) in candidates)
                    {
                        certificate.Dispose();
                    }
                }
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or NotSupportedException)
            {
                m_logger.TlsListenerCertificateSelectionFailed(ex, m_endpointUrl);
                return null;
            }
            m_logger.TlsListenerCertificateSelectionFailed(null, m_endpointUrl);
            return null;
        }

        /// <summary>
        /// Orders the certificates by the strength of their public key
        /// algorithm against a quantum computer, then classical preference.
        /// </summary>
        private static int GetPreference(X509Certificate2 certificate)
        {
            return certificate.GetKeyAlgorithm() switch
            {
                // id-ml-dsa-87, id-ml-dsa-65, id-ml-dsa-44
                "2.16.840.1.101.3.4.3.19" => 0,
                "2.16.840.1.101.3.4.3.18" => 1,
                "2.16.840.1.101.3.4.3.17" => 2,
                // id-ecPublicKey, id-Ed25519, id-Ed448
                "1.2.840.10045.2.1" or "1.3.101.112" or "1.3.101.113" => 3,
                // rsaEncryption
                "1.2.840.113549.1.1.1" => 4,
                _ => 5
            };
        }

        private void DisposeCertificates()
        {
            foreach (X509Certificate2 certificate in m_certificates)
            {
                certificate.Dispose();
            }
            m_certificates.Clear();
        }

        private readonly TlsTunnelProfile m_profile;
        private readonly Uri m_endpointUrl;
        private readonly ILogger m_logger;
        private readonly Lock m_lock = new();
        private readonly Task<SslStreamCertificateContext?> m_selection;
        private readonly List<X509Certificate2> m_certificates = [];
        private bool m_disposed;
    }
}
#endif
