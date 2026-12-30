// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using TlsHashAlgorithm = Org.BouncyCastle.Tls.HashAlgorithm;
using UaCertificate = Opc.Ua.Security.Certificates.Certificate;

namespace Opc.Ua.Bindings.Https.WebApi.Tests
{
    /// <summary>
    /// A TLS 1.2 peer that presents an RSA certificate as it is. The TLS stack of the
    /// platform builds a chain for its own certificate as well, which a test cannot tell
    /// from the chain built by the validating side.
    /// </summary>
    internal static class BouncyCastleTlsPeer
    {
        /// <summary>
        /// Runs the client side of the handshake and presents <paramref name="certificate"/>.
        /// </summary>
        public static Stream Connect(Stream stream, UaCertificate certificate)
        {
            var protocol = new TlsClientProtocol(stream);
            protocol.Connect(new Client(new BcTlsCrypto(new SecureRandom()), certificate));
            return protocol.Stream;
        }

        /// <summary>
        /// Runs the server side of the handshake and presents <paramref name="certificate"/>.
        /// </summary>
        public static Stream Accept(Stream stream, UaCertificate certificate)
        {
            var protocol = new TlsServerProtocol(stream);
            protocol.Accept(new Server(new BcTlsCrypto(new SecureRandom()), certificate));
            return protocol.Stream;
        }

        private static BcDefaultTlsCredentialedSigner CreateSigner(
            BcTlsCrypto crypto,
            TlsContext context,
            UaCertificate certificate,
            IList<SignatureAndHashAlgorithm> peerAlgorithms)
        {
            // The TLS stack of macOS does not offer RSASSA-PSS for TLS 1.2.
            SignatureAndHashAlgorithm algorithm =
                peerAlgorithms.Contains(SignatureAndHashAlgorithm.rsa_pss_rsae_sha256)
                    ? SignatureAndHashAlgorithm.rsa_pss_rsae_sha256
                    : SignatureAndHashAlgorithm.GetInstance(TlsHashAlgorithm.sha256, SignatureAlgorithm.rsa);
            using RSA rsa = certificate.GetRSAPrivateKey()!;
            AsymmetricKeyParameter key = PrivateKeyFactory.CreateKey(rsa.ExportPkcs8PrivateKey());
            return new BcDefaultTlsCredentialedSigner(
                new TlsCryptoParameters(context),
                crypto,
                key,
                new Certificate([crypto.CreateCertificate(certificate.RawData)]),
                algorithm);
        }

        private sealed class Client : DefaultTlsClient
        {
            public Client(BcTlsCrypto crypto, UaCertificate certificate)
                : base(crypto)
            {
                m_crypto = crypto;
                m_certificate = certificate;
            }

            public override TlsAuthentication GetAuthentication()
            {
                return new Authentication(this);
            }

            protected override ProtocolVersion[] GetSupportedVersions()
            {
                return ProtocolVersion.TLSv12.Only();
            }

            private sealed class Authentication : TlsAuthentication
            {
                public Authentication(Client client)
                {
                    m_client = client;
                }

                public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
                {
                }

                public TlsCredentials GetClientCredentials(CertificateRequest certificateRequest)
                {
                    return CreateSigner(
                        m_client.m_crypto,
                        m_client.m_context,
                        m_client.m_certificate,
                        certificateRequest.SupportedSignatureAlgorithms);
                }

                private readonly Client m_client;
            }

            private readonly BcTlsCrypto m_crypto;
            private readonly UaCertificate m_certificate;
        }

        private sealed class Server : DefaultTlsServer
        {
            public Server(BcTlsCrypto crypto, UaCertificate certificate)
                : base(crypto)
            {
                m_crypto = crypto;
                m_certificate = certificate;
            }

            protected override ProtocolVersion[] GetSupportedVersions()
            {
                return ProtocolVersion.TLSv12.Only();
            }

            protected override TlsCredentialedSigner GetRsaSignerCredentials()
            {
                return CreateSigner(
                    m_crypto, m_context, m_certificate, m_context.SecurityParameters.ClientSigAlgs);
            }

            private readonly BcTlsCrypto m_crypto;
            private readonly UaCertificate m_certificate;
        }
    }
}
