// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Core.Security.Tests
{
    /// <summary>
    /// The test CAs, CRLs and client certificates of
    /// <see cref="CertificateRejectionAuditComplianceTests"/>. Every certificate is
    /// built so that exactly one check of Part 4 §6.1.3 Table 100 fails.
    /// The instance owns all certificates.
    /// </summary>
    internal sealed class CertificateAuditPki : IDisposable
    {
        private readonly List<Certificate> m_owned = [];
#pragma warning disable CA2213 // disposed through m_owned
        private readonly Certificate m_ca;
        private readonly Certificate m_issuerOnlyCa;
        private readonly Certificate m_root;
        private readonly Certificate m_revokedCa;
        private readonly Certificate m_weakCa;
        private readonly Certificate m_missingRoot;
        private readonly Certificate m_middleCa;
        private readonly Certificate m_lowerCa;
        private readonly Certificate m_weakUserCa;
#pragma warning restore CA2213

        public CertificateAuditPki()
        {
            Trusted = Own(TestCertificateFactory.CreateValidAppInstanceCert(Name("Trusted"), Uri("Trusted")));
            Untrusted = Own(TestCertificateFactory.CreateValidAppInstanceCert(Name("Untrusted"), Uri("Untrusted")));

            m_ca = CreateCa("CA");
            Revoked = CreateLeaf("Revoked", m_ca);
            BrokenSignature = CreateBrokenSignature("BrokenSignature", m_ca);

            m_issuerOnlyCa = CreateCa("IssuerOnlyCA");
            UntrustedIssuer = CreateLeaf("UntrustedIssuer", m_issuerOnlyCa);

            m_root = CreateCa("Root");
            m_revokedCa = CreateCa("RevokedCA", m_root);
            RevokedIssuer = CreateLeaf("RevokedIssuer", m_revokedCa);

            const X509KeyUsageFlags noKeyCertSign = X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.CrlSign;
            m_weakCa = CreateCa("NoKeyCertSignCA", null, noKeyCertSign);
            IssuerWithoutKeyCertSign = CreateLeaf("IssuerUse", m_weakCa);
            m_weakUserCa = CreateCa("NoKeyCertSignUserCA", null, noKeyCertSign);
            UserIssuerWithoutKeyCertSign = CreateLeaf("UserIssuerUse", m_weakUserCa);

            m_missingRoot = CreateCa("MissingRoot");
            m_middleCa = CreateCa("MiddleCA", m_missingRoot);
            m_lowerCa = CreateCa("LowerCA", m_middleCa);
            RootMissing = CreateLeaf("RootMissing", m_lowerCa);

            // neither one of the keyUsage values of the test case nor client/server
            // authentication (1.3.6.1.5.5.7.3.3 is code signing).
            WrongKeyUsage = Own(CertificateBuilder.Create(Name("WrongKeyUsage"))
                .AddExtension(new X509SubjectAltNameExtension(Uri("WrongKeyUsage"), ["localhost"]))
                .AddExtension(new X509KeyUsageExtension(X509KeyUsageFlags.CrlSign, true))
                .AddExtension(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3")], true))
                .SetRSAKeySize(TestCertificateFactory.DefaultRsaKeySize)
                .CreateForRSA());

            // SubjectAltName ::= SEQUENCE OF GeneralName without any entry.
            // macOS cannot load such a certificate ("Unknown format in import").
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                EmptyNames = Own(CertificateBuilder.Create(new X500DistinguishedName(string.Empty))
                    .AddExtension(new X509Extension(
                        X509SubjectAltNameExtension.SubjectAltName2Oid, [0x30, 0x00], true))
                    .SetRSAKeySize(TestCertificateFactory.DefaultRsaKeySize)
                    .CreateForRSA());
            }

            MalformedUri = Own(CertificateBuilder.Create(Name("MalformedUri"))
                .AddExtension(BuildUriSubjectAltName(MalformedUriText))
                .SetRSAKeySize(TestCertificateFactory.DefaultRsaKeySize)
                .CreateForRSA());
        }

        /// <summary>The URI in the SubjectAltName of <see cref="MalformedUri"/>.</summary>
        public const string MalformedUriText = "http//:not a uri%zz";

        /// <summary>Self-signed and in the trust list of the server.</summary>
        public Certificate Trusted { get; }

        /// <summary>Self-signed and unknown to the server.</summary>
        public Certificate Untrusted { get; }

        /// <summary>Issued by a trusted CA whose CRL lists it.</summary>
        public Certificate Revoked { get; }

        /// <summary>Issued by a trusted CA, with a changed signature.</summary>
        public Certificate BrokenSignature { get; }

        /// <summary>Issued by a CA that is only in the issuer list, which grants no trust.</summary>
        public Certificate UntrustedIssuer { get; }

        /// <summary>Issued by a trusted CA that the CRL of its root lists.</summary>
        public Certificate RevokedIssuer { get; }

        /// <summary>Trusted, but its keyUsage does not allow application authentication.</summary>
        public Certificate WrongKeyUsage { get; }

        /// <summary>Issued by a trusted CA whose keyUsage lacks keyCertSign.</summary>
        public Certificate IssuerWithoutKeyCertSign { get; }

        /// <summary>A user certificate issued by a trusted user CA whose keyUsage lacks keyCertSign.</summary>
        public Certificate UserIssuerWithoutKeyCertSign { get; }

        /// <summary>Issued by the third CA of a chain whose root CA the server does not have.</summary>
        public Certificate RootMissing { get; }

        /// <summary>
        /// Trusted by thumbprint, with an empty Subject and an empty SubjectAltName.
        /// Null on macOS, which cannot load such a certificate.
        /// </summary>
        public Certificate? EmptyNames { get; }

        /// <summary>Trusted, with <see cref="MalformedUriText"/> as application URI.</summary>
        public Certificate MalformedUri { get; }

        /// <summary>
        /// Returns the application URI in the certificates of this class.
        /// </summary>
        public static string Uri(string name)
        {
            return "urn:localhost:opcfoundation.org:CertificateAudit:" + name;
        }

        /// <summary>
        /// Adds the CAs, CRLs and trusted certificates to the stores of the server.
        /// </summary>
        public async Task InstallAsync(SecurityConfiguration security, ITelemetryContext telemetry)
        {
            using (ICertificateStore trusted = security.TrustedPeerCertificates!.OpenStore(telemetry))
            {
                await AddAsync(trusted, Trusted).ConfigureAwait(false);
                await AddAsync(trusted, WrongKeyUsage).ConfigureAwait(false);
                if (EmptyNames != null)
                {
                    await AddAsync(trusted, EmptyNames).ConfigureAwait(false);
                }
                await AddAsync(trusted, MalformedUri).ConfigureAwait(false);
                await AddCaAsync(trusted, m_ca, Revoked).ConfigureAwait(false);
                await AddCaAsync(trusted, m_revokedCa).ConfigureAwait(false);
                await AddCaAsync(trusted, m_weakCa).ConfigureAwait(false);
                await AddCaAsync(trusted, m_middleCa).ConfigureAwait(false);
                await AddCaAsync(trusted, m_lowerCa).ConfigureAwait(false);
            }
            using (ICertificateStore issuers = security.TrustedIssuerCertificates!.OpenStore(telemetry))
            {
                await AddCaAsync(issuers, m_root, m_revokedCa).ConfigureAwait(false);
                await AddCaAsync(issuers, m_issuerOnlyCa).ConfigureAwait(false);
            }
            using ICertificateStore users = security.TrustedUserCertificates!.OpenStore(telemetry);
            await AddCaAsync(users, m_weakUserCa).ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a certificate without its private key.
        /// </summary>
        public static async Task AddAsync(ICertificateStore store, Certificate certificate)
        {
            using var publicKey = Certificate.FromRawData(certificate.RawData);
            await store.AddAsync(publicKey).ConfigureAwait(false);
        }

        public void Dispose()
        {
            foreach (Certificate certificate in m_owned)
            {
                certificate.Dispose();
            }
            m_owned.Clear();
        }

        private static async Task AddCaAsync(ICertificateStore store, Certificate ca, params Certificate[] revoked)
        {
            await AddAsync(store, ca).ConfigureAwait(false);
            CrlBuilder builder = CrlBuilder.Create(ca.SubjectName)
                .SetThisUpdate(DateTime.UtcNow.AddHours(-1))
                .SetNextUpdate(DateTime.UtcNow.AddDays(30));
            foreach (Certificate certificate in revoked)
            {
                builder.AddRevokedCertificate(certificate, CRLReason.KeyCompromise);
            }
            await store.AddCRLAsync(new X509CRL(builder.CreateForRSA(ca))).ConfigureAwait(false);
        }

        private Certificate CreateCa(
            string name,
            Certificate? issuer = null,
            X509KeyUsageFlags? keyUsage = null)
        {
            ICertificateBuilder builder = CertificateBuilder.Create(Name(name))
                .SetLifeTime(TimeSpan.FromDays(2 * 365))
                .SetCAConstraint();
            if (keyUsage is { } usage)
            {
                builder = builder.AddExtension(new X509KeyUsageExtension(usage, true));
            }
            return Own(issuer == null
                ? builder.SetRSAKeySize(TestCertificateFactory.DefaultRsaKeySize).CreateForRSA()
                : builder.SetIssuer(issuer).SetRSAKeySize(TestCertificateFactory.DefaultRsaKeySize).CreateForRSA());
        }

        private Certificate CreateLeaf(string name, Certificate issuer)
        {
            return Own(TestCertificateFactory.CreateCaIssuedAppInstanceCert(Name(name), Uri(name), issuer));
        }

        /// <summary>
        /// Creates a certificate with a changed signature. Only the changed certificate gets
        /// the private key: macOS keeps a certificate in the keychain of its private key, and
        /// a keychain cannot hold two certificates with the same issuer and serial number.
        /// </summary>
        private Certificate CreateBrokenSignature(string name, Certificate issuer)
        {
            using var privateKey = RSA.Create(TestCertificateFactory.DefaultRsaKeySize);
            using Certificate valid = CertificateBuilder.Create(Name(name))
                .SetLifeTime(TestCertificateFactory.DefaultLifetime)
                .AddExtension(new X509SubjectAltNameExtension(Uri(name), ["localhost"]))
                .SetIssuer(issuer)
                .SetRSAPublicKey(privateKey)
                .CreateForRSA();
            using Certificate broken = TestCertificateFactory.CorruptCertSignature(valid);
            using X509Certificate2 publicKey = broken.AsX509Certificate2();
            return Own(Certificate.From(publicKey.CopyWithPrivateKey(privateKey)));
        }

        private Certificate Own(Certificate certificate)
        {
            m_owned.Add(certificate);
            return certificate;
        }

        private static string Name(string name)
        {
            return $"CN=CertificateAudit {name}, O=OPC Foundation";
        }

        /// <summary>
        /// Encodes a SubjectAltName with one uniformResourceIdentifier ([6] IA5String).
        /// X509SubjectAltNameExtension only accepts a well-formed URI.
        /// </summary>
        private static X509Extension BuildUriSubjectAltName(string uri)
        {
            byte[] text = Encoding.ASCII.GetBytes(uri);
            byte[] der = new byte[text.Length + 4];
            der[0] = 0x30;
            der[1] = (byte)(text.Length + 2);
            der[2] = 0x86;
            der[3] = (byte)text.Length;
            text.CopyTo(der, 4);
            return new X509Extension(X509SubjectAltNameExtension.SubjectAltName2Oid, der, false);
        }
    }
}
