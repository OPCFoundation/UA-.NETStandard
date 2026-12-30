// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// The TLS key exchange groups (the <c>NamedGroup</c> registry of
    /// RFC 8446 §4.2.7) the OPC UA TLS tunnel knows by name.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design",
        "CA1028:Enum Storage should be Int32",
        Justification = "The values are the 16 bit code points of the TLS NamedGroup registry.")]
    public enum TlsNamedGroup : ushort
    {
        /// <summary>
        /// No group was negotiated or the group could not be determined.
        /// </summary>
        None = 0,

        /// <summary>
        /// ECDH over NIST P-256.
        /// </summary>
        Secp256r1 = 0x0017,

        /// <summary>
        /// ECDH over NIST P-384.
        /// </summary>
        Secp384r1 = 0x0018,

        /// <summary>
        /// ECDH over NIST P-521.
        /// </summary>
        Secp521r1 = 0x0019,

        /// <summary>
        /// ECDH over Curve25519.
        /// </summary>
        X25519 = 0x001D,

        /// <summary>
        /// ECDH over Curve448.
        /// </summary>
        X448 = 0x001E,

        /// <summary>
        /// ML-KEM-512 (FIPS 203).
        /// </summary>
        MLKem512 = 0x0200,

        /// <summary>
        /// ML-KEM-768 (FIPS 203).
        /// </summary>
        MLKem768 = 0x0201,

        /// <summary>
        /// ML-KEM-1024 (FIPS 203).
        /// </summary>
        MLKem1024 = 0x0202,

        /// <summary>
        /// Hybrid of ECDH over NIST P-256 and ML-KEM-768.
        /// </summary>
        Secp256r1MLKem768 = 0x11EB,

        /// <summary>
        /// Hybrid of ECDH over Curve25519 and ML-KEM-768.
        /// </summary>
        X25519MLKem768 = 0x11EC,

        /// <summary>
        /// Hybrid of ECDH over NIST P-384 and ML-KEM-1024.
        /// </summary>
        Secp384r1MLKem1024 = 0x11ED
    }

    /// <summary>
    /// What a TLS handshake negotiated, as far as the OPC UA TLS tunnel
    /// checks it against a <see cref="TlsTunnelProfile"/>.
    /// </summary>
    /// <param name="ProtocolVersion">The TLS version as it appears on the wire,
    /// <c>0x0304</c> for TLS 1.3. Zero when it could not be determined.</param>
    /// <param name="CipherSuite">The negotiated cipher suite.</param>
    /// <param name="KeyExchangeGroup">The group the key exchange used, or
    /// <see cref="TlsNamedGroup.None"/> when it could not be determined.</param>
    public readonly record struct TlsHandshakeInfo(
        int ProtocolVersion,
        TlsCipherSuite CipherSuite,
        TlsNamedGroup KeyExchangeGroup)
    {
        /// <summary>
        /// The wire value of TLS 1.3.
        /// </summary>
        public const int Tls13 = 0x0304;

        /// <inheritdoc/>
        public override string ToString()
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "TLS 0x{0:X4}, {1}, {2}",
                ProtocolVersion,
                CipherSuite,
                Enum.IsDefined(KeyExchangeGroup)
                    ? KeyExchangeGroup.ToString()
                    : string.Format(CultureInfo.InvariantCulture, "group 0x{0:X4}", (ushort)KeyExchangeGroup));
        }
    }

    /// <summary>
    /// The algorithms a <c>TransportProfileUri</c> of the OPC UA TLS tunnel
    /// (OPC 10000-6, OPC UA TLS Tunnel) permits: TLS 1.3 or later and a fixed
    /// list of key exchange groups, cipher suites and, optionally, certificate
    /// public key algorithms.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The TLS implementation of the platform decides which algorithms it
    /// offers and selects; on most platforms that is machine wide
    /// configuration the application cannot change. The tunnel therefore
    /// restricts what it can (the protocol version and, where the platform
    /// allows it, the cipher suites) and checks the outcome of every
    /// handshake against the profile. A connection that negotiated anything
    /// the profile does not list is closed before a UA message is exchanged.
    /// </para>
    /// <para>
    /// OPC 10000-7 has not published the algorithm list of the profile yet.
    /// <see cref="Default"/> is the working assumption and the one place to
    /// change when it is.
    /// </para>
    /// </remarks>
    public sealed class TlsTunnelProfile
    {
        /// <summary>
        /// Creates a profile.
        /// </summary>
        /// <param name="transportProfileUri">The <c>TransportProfileUri</c> that
        /// selects the profile.</param>
        /// <param name="keyExchangeGroups">The key exchange groups the profile
        /// permits.</param>
        /// <param name="cipherSuites">The TLS 1.3 cipher suites the profile
        /// permits.</param>
        /// <param name="certificateKeyAlgorithms">The object identifiers of the
        /// public key algorithms the profile permits for the certificates that
        /// authenticate the TLS handshake, or <c>null</c> to leave the choice to
        /// the certificate validation of the application.</param>
        /// <exception cref="ArgumentNullException">A required argument is <c>null</c>.</exception>
        /// <exception cref="ArgumentException">A required list is empty.</exception>
        public TlsTunnelProfile(
            string transportProfileUri,
            IEnumerable<TlsNamedGroup> keyExchangeGroups,
            IEnumerable<TlsCipherSuite> cipherSuites,
            IEnumerable<string>? certificateKeyAlgorithms = null)
        {
            if (string.IsNullOrEmpty(transportProfileUri))
            {
                throw new ArgumentNullException(nameof(transportProfileUri));
            }
            if (keyExchangeGroups == null)
            {
                throw new ArgumentNullException(nameof(keyExchangeGroups));
            }
            if (cipherSuites == null)
            {
                throw new ArgumentNullException(nameof(cipherSuites));
            }
            TransportProfileUri = transportProfileUri;
            KeyExchangeGroups = [.. keyExchangeGroups.Where(group => group != TlsNamedGroup.None).Distinct()];
            CipherSuites = [.. cipherSuites.Distinct()];
            CertificateKeyAlgorithms = certificateKeyAlgorithms == null
                ? null
                : [.. certificateKeyAlgorithms.Distinct(StringComparer.Ordinal)];
            if (KeyExchangeGroups.Count == 0)
            {
                throw new ArgumentException(
                    "The profile must permit at least one key exchange group.",
                    nameof(keyExchangeGroups));
            }
            if (CipherSuites.Count == 0)
            {
                throw new ArgumentException(
                    "The profile must permit at least one cipher suite.",
                    nameof(cipherSuites));
            }
        }

        /// <summary>
        /// The profile of <see cref="Profiles.UaTlsTransport"/>: TLS 1.3 or
        /// later, a key exchange that includes ML-KEM at NIST security
        /// category 3 or above (alone or as a hybrid with ECDH), and an AEAD
        /// cipher with a 256 bit key. The certificate algorithms are not
        /// restricted.
        /// </summary>
        public static TlsTunnelProfile Default { get; } = new(
            Profiles.UaTlsTransport,
            [
                TlsNamedGroup.X25519MLKem768,
                TlsNamedGroup.Secp256r1MLKem768,
                TlsNamedGroup.Secp384r1MLKem1024,
                TlsNamedGroup.MLKem768,
                TlsNamedGroup.MLKem1024
            ],
            [
                TlsCipherSuite.TLS_AES_256_GCM_SHA384,
                TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256
            ]);

        /// <summary>
        /// The <c>TransportProfileUri</c> that selects the profile.
        /// </summary>
        public string TransportProfileUri { get; }

        /// <summary>
        /// The key exchange groups the profile permits.
        /// </summary>
        public IReadOnlyList<TlsNamedGroup> KeyExchangeGroups { get; }

        /// <summary>
        /// The TLS 1.3 cipher suites the profile permits.
        /// </summary>
        public IReadOnlyList<TlsCipherSuite> CipherSuites { get; }

        /// <summary>
        /// The object identifiers of the public key algorithms the profile
        /// permits for the certificates that authenticate the handshake, or
        /// <c>null</c> when the profile does not restrict them.
        /// </summary>
        public IReadOnlyList<string>? CertificateKeyAlgorithms { get; }

        /// <summary>
        /// Returns the profile a <c>TransportProfileUri</c> selects, or
        /// <c>null</c> when the URI is not a TLS tunnel profile.
        /// </summary>
        /// <param name="transportProfileUri">The transport profile URI.</param>
        public static TlsTunnelProfile? Find(string? transportProfileUri)
        {
            return string.Equals(transportProfileUri, Default.TransportProfileUri, StringComparison.Ordinal)
                ? Default
                : null;
        }

        /// <summary>
        /// Checks what a handshake negotiated against the profile.
        /// </summary>
        /// <param name="handshake">What the handshake negotiated.</param>
        /// <param name="localCertificate">The certificate this side presented, if any.</param>
        /// <param name="remoteCertificate">The certificate the peer presented, if any.</param>
        /// <returns><c>null</c> when the handshake complies with the profile,
        /// otherwise the reason it does not.</returns>
        public string? GetViolation(
            TlsHandshakeInfo handshake,
            X509Certificate? localCertificate = null,
            X509Certificate? remoteCertificate = null)
        {
            if (handshake.ProtocolVersion < TlsHandshakeInfo.Tls13)
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "TLS 1.3 or later is required but the handshake negotiated version 0x{0:X4}.",
                    handshake.ProtocolVersion);
            }
            if (!CipherSuites.Contains(handshake.CipherSuite))
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "The cipher suite {0} is not permitted by the transport profile.",
                    handshake.CipherSuite);
            }
            if (handshake.KeyExchangeGroup == TlsNamedGroup.None)
            {
                return "The key exchange group of the handshake could not be determined.";
            }
            if (!KeyExchangeGroups.Contains(handshake.KeyExchangeGroup))
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "The key exchange group {0} is not permitted by the transport profile.",
                    Enum.IsDefined(handshake.KeyExchangeGroup)
                        ? handshake.KeyExchangeGroup.ToString()
                        : string.Format(
                            CultureInfo.InvariantCulture,
                            "0x{0:X4}",
                            (ushort)handshake.KeyExchangeGroup));
            }
            return GetCertificateViolation(localCertificate) ?? GetCertificateViolation(remoteCertificate);
        }

        /// <summary>
        /// Whether the profile permits a certificate with the public key
        /// algorithm of <paramref name="certificate"/> to authenticate a
        /// handshake.
        /// </summary>
        /// <param name="certificate">The certificate to check.</param>
        public bool PermitsCertificate(X509Certificate certificate)
        {
            return GetCertificateViolation(certificate) == null;
        }

        private string? GetCertificateViolation(X509Certificate? certificate)
        {
            if (certificate == null || CertificateKeyAlgorithms == null)
            {
                return null;
            }
            string algorithm = certificate.GetKeyAlgorithm();
            return CertificateKeyAlgorithms.Contains(algorithm, StringComparer.Ordinal)
                ? null
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "The certificate public key algorithm {0} is not permitted by the transport profile.",
                    algorithm);
        }
    }
}
#endif
