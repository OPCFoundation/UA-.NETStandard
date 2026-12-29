// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.Security.Certificates;

namespace Pqc.Samples
{
    /// <summary>
    /// Creates the certificates of one PKI variant and lays them out as the OPC UA
    /// directory certificate stores of the PQC server and client.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The layout below <c>&lt;pkiRoot&gt;/&lt;variant&gt;</c> is:
    /// </para>
    /// <para>
    /// <c>server/own</c> and <c>client/own</c>: the application certificate with its private key.<br/>
    /// <c>server/trusted</c> and <c>client/trusted</c>: the application certificate of the peer.<br/>
    /// <c>server/issuer</c> and <c>client/issuer</c>: the CA certificates of the own chain and
    /// the CRLs of all CAs.<br/>
    /// <c>server/trustedUser</c>: the user certificate.<br/>
    /// <c>server/issuerUser</c>: the CA certificates of the user certificate and their CRLs.<br/>
    /// <c>client/user</c>: the user certificate with its private key.<br/>
    /// <c>ca</c>: the CA certificates with their private keys.
    /// </para>
    /// <para>
    /// Only the certificate of the peer is in a trusted store. A CA is in the issuer
    /// stores, so it completes and validates the chain of the trusted certificate
    /// without making every other certificate it issued trusted.
    /// </para>
    /// <para>
    /// With two authority levels the server and the client have different intermediate
    /// CAs below the same root CA. An application has the root CA and its own intermediate
    /// CA, which it needs to send the chain of its certificate. It does not have the
    /// intermediate CA of the peer: the peer sends it in the OpenSecureChannel messages,
    /// and the application builds the chain to the root CA with the certificate from the
    /// wire. Only the CRL of the intermediate CA of the peer is in the issuer store,
    /// because the revocation check of the certificate of the peer needs it. The user
    /// certificate is issued by the intermediate CA of the client; a user identity token
    /// carries no chain, so <c>server/issuerUser</c> has that CA.
    /// </para>
    /// </remarks>
    internal sealed class PkiGenerator
    {
        /// <summary>
        /// Creates the generator.
        /// </summary>
        /// <param name="telemetry">The telemetry context for the certificate stores.</param>
        /// <param name="output">Receives a line for every certificate and CRL written.</param>
        public PkiGenerator(ITelemetryContext telemetry, TextWriter output)
        {
            m_telemetry = telemetry;
            m_output = output;
        }

        /// <summary>
        /// Creates the certificate stores of a PKI variant.
        /// </summary>
        /// <param name="pkiRoot">The directory that contains the PKI variants.</param>
        /// <param name="variant">The name of the PKI variant, the directory to create.</param>
        /// <param name="authorityLevels">The number of CA certificates between the trust
        /// anchor and the application and user certificates: 0 for self-signed certificates,
        /// 1 for a root CA, 2 for a root CA and one intermediate CA each for the server and
        /// the client.</param>
        /// <param name="algorithms">The key algorithms to create a set of certificates for.</param>
        /// <param name="ct">The cancellation token.</param>
        public async Task GenerateAsync(
            string pkiRoot,
            string variant,
            int authorityLevels,
            IReadOnlyList<KeyAlgorithm> algorithms,
            CancellationToken ct)
        {
            string variantRoot = Path.GetFullPath(Path.Combine(pkiRoot, variant));
            string serverRoot = Path.Combine(variantRoot, "server");
            string clientRoot = Path.Combine(variantRoot, "client");
            if (authorityLevels is < 0 or > 2)
            {
                throw new ArgumentOutOfRangeException(nameof(authorityLevels));
            }

            string serverIssuerStore = Path.Combine(serverRoot, "issuer");
            string clientIssuerStore = Path.Combine(clientRoot, "issuer");
            string userIssuerStore = Path.Combine(serverRoot, "issuerUser");

            // every store a configuration refers to exists, also if it stays empty.
            foreach (string applicationRoot in new[] { serverRoot, clientRoot })
            {
                foreach (string store in s_applicationStores)
                {
                    Directory.CreateDirectory(Path.Combine(applicationRoot, store));
                }
            }

            string[] domainNames = GetDomainNames();
            m_output.WriteLine($"PKI variant '{variant}' in {variantRoot}");
            m_output.WriteLine($"  DNS names: {string.Join(", ", domainNames)}");

            foreach (KeyAlgorithm algorithm in algorithms)
            {
                var authorities = new List<Certificate>();
                try
                {
                    // the CA that issues the certificates of the server, and the one of the
                    // client and the user: the root CA, or an intermediate CA of their own.
                    Certificate? root = null;
                    Certificate? serverIssuer = null;
                    Certificate? clientIssuer = null;
                    if (authorityLevels > 0)
                    {
                        root = CreateAuthority(algorithm, "Root", null, authorityLevels - 1);
                        authorities.Add(root);
                        serverIssuer = root;
                        clientIssuer = root;
                    }
                    if (authorityLevels > 1)
                    {
                        serverIssuer = CreateAuthority(algorithm, "Server Intermediate", root, 0);
                        authorities.Add(serverIssuer);
                        clientIssuer = CreateAuthority(algorithm, "Client Intermediate", root, 0);
                        authorities.Add(clientIssuer);
                    }

                    using Certificate server = algorithm.CreateCertificate(
                        CreateApplicationBuilder(
                            PqcSampleDefaults.ServerSubjectName,
                            PqcSampleDefaults.ServerApplicationUri,
                            domainNames),
                        serverIssuer);
                    using Certificate client = algorithm.CreateCertificate(
                        CreateApplicationBuilder(
                            PqcSampleDefaults.ClientSubjectName,
                            PqcSampleDefaults.ClientApplicationUri,
                            domainNames),
                        clientIssuer);
                    using Certificate user = algorithm.CreateCertificate(
                        CertificateBuilder
                            .Create(PqcSampleDefaults.GetUserSubjectName(algorithm.Name))
                            .SetLifeTime(kCertificateLifetimeInMonths),
                        clientIssuer);

                    await AddAsync(Path.Combine(serverRoot, "own"), server, true, ct).ConfigureAwait(false);
                    await AddAsync(Path.Combine(serverRoot, "trusted"), client, false, ct).ConfigureAwait(false);
                    await AddAsync(Path.Combine(serverRoot, "trustedUser"), user, false, ct).ConfigureAwait(false);

                    await AddAsync(Path.Combine(clientRoot, "own"), client, true, ct).ConfigureAwait(false);
                    await AddAsync(Path.Combine(clientRoot, "trusted"), server, false, ct).ConfigureAwait(false);
                    await AddAsync(
                        Path.Combine(clientRoot, PqcSampleDefaults.ClientUserStore),
                        user,
                        true,
                        ct).ConfigureAwait(false);

                    foreach (Certificate authority in authorities)
                    {
                        // an empty CRL: without one the revocation status of the certificates
                        // the CA issued is unknown and the configurations reject them.
                        X509CRL crl = algorithm.CreateCrl(
                            CrlBuilder
                                .Create(authority.SubjectName)
                                .SetThisUpdate(DateTime.UtcNow.AddDays(-1).Date)
                                .SetNextUpdate(authority.NotAfter.ToUniversalTime())
                                .AddCRLExtension(authority.BuildAuthorityKeyIdentifier())
                                .AddCRLExtension(X509Extensions.BuildCRLNumber(BigInteger.One)),
                            authority);

                        await AddAsync(Path.Combine(variantRoot, "ca"), authority, true, ct).ConfigureAwait(false);

                        // an application has the CAs of its own chain. Of the intermediate CA
                        // of the peer it only has the CRL: the peer sends the certificate.
                        bool isRoot = ReferenceEquals(authority, root);
                        if (isRoot || ReferenceEquals(authority, serverIssuer))
                        {
                            await AddAsync(serverIssuerStore, authority, false, ct, crl).ConfigureAwait(false);
                        }
                        else
                        {
                            AddCrl(serverIssuerStore, crl, authority);
                        }

                        if (isRoot || ReferenceEquals(authority, clientIssuer))
                        {
                            await AddAsync(clientIssuerStore, authority, false, ct, crl).ConfigureAwait(false);

                            // the user certificate is issued by the CA of the client.
                            await AddAsync(userIssuerStore, authority, false, ct, crl).ConfigureAwait(false);
                        }
                        else
                        {
                            AddCrl(clientIssuerStore, crl, authority);
                        }
                    }
                }
                finally
                {
                    foreach (Certificate authority in authorities)
                    {
                        authority.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// Creates a CA certificate.
        /// </summary>
        /// <param name="algorithm">The key algorithm.</param>
        /// <param name="name">The name of the CA in its subject name.</param>
        /// <param name="issuer">The CA that issues it, <c>null</c> for a root CA.</param>
        /// <param name="pathLength">The number of CA levels allowed below it.</param>
        private static Certificate CreateAuthority(
            KeyAlgorithm algorithm,
            string name,
            Certificate? issuer,
            int pathLength)
        {
            ICertificateBuilder builder = CertificateBuilder
                .Create($"CN=PQC Sample {name} CA {algorithm.Name}, O=OPC Foundation")
                .SetLifeTime(kAuthorityLifetimeInMonths)
                .SetCAConstraint(pathLength);
            return algorithm.CreateCertificate(builder, issuer);
        }

        /// <summary>
        /// Returns the builder of an application instance certificate: the subject
        /// alternative name has the application URI and the DNS names of this machine.
        /// </summary>
        private static ICertificateBuilder CreateApplicationBuilder(
            string subjectName,
            string applicationUri,
            string[] domainNames)
        {
            // the stack replaces localhost in the application URI of a configuration
            // by the host name; the certificate has to carry the same URI.
            applicationUri = Utils.ReplaceLocalhost(applicationUri) ?? applicationUri;
            return CertificateBuilder
                .Create(subjectName)
                .SetLifeTime(kCertificateLifetimeInMonths)
                .AddExtension(new X509SubjectAltNameExtension(applicationUri, domainNames));
        }

        /// <summary>
        /// Returns the DNS names for the application certificates: localhost and the machine name.
        /// </summary>
        private static string[] GetDomainNames()
        {
            string hostName = Utils.GetHostName();
            return string.Equals(hostName, "localhost", StringComparison.OrdinalIgnoreCase)
                ? ["localhost"]
                : ["localhost", hostName];
        }

        /// <summary>
        /// Adds a certificate, with or without its private key, and optionally a CRL to a directory store.
        /// </summary>
        private async Task AddAsync(
            string storePath,
            Certificate certificate,
            bool withPrivateKey,
            CancellationToken ct,
            X509CRL? crl = null)
        {
            var identifier = new CertificateStoreIdentifier(
                storePath,
                CertificateStoreType.Directory,
                noPrivateKeys: !withPrivateKey);
            using ICertificateStore store = identifier.OpenStore(m_telemetry);
            await store.AddAsync(certificate, null, ct).ConfigureAwait(false);
            m_output.WriteLine(
                $"  {(withPrivateKey ? "key+cert" : "cert    ")} {certificate.Subject} -> {storePath}");
            if (crl != null)
            {
                await store.AddCRLAsync(crl, ct).ConfigureAwait(false);
                m_output.WriteLine($"  crl      {crl.Issuer} -> {storePath}");
            }
        }

        /// <summary>
        /// Adds a CRL to a directory store that does not have the certificate of its issuer.
        /// </summary>
        /// <remarks>
        /// The store itself only adds a CRL of a CA certificate it holds, so the file is
        /// written to the CRL directory of the store.
        /// </remarks>
        private void AddCrl(string storePath, X509CRL crl, Certificate issuer)
        {
            string directory = Path.Combine(storePath, "crl");
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(
                Path.Combine(directory, $"Peer CA [{issuer.Thumbprint}].crl"),
                crl.RawData);
            m_output.WriteLine($"  crl      {crl.Issuer} -> {storePath}");
        }

        private const ushort kAuthorityLifetimeInMonths = 120;
        private const ushort kCertificateLifetimeInMonths = 24;

        /// <summary>
        /// The stores of an application, as the configurations of the server and client name them.
        /// </summary>
        private static readonly string[] s_applicationStores =
        [
            "own",
            "trusted",
            "issuer",
            "trustedUser",
            "issuerUser",
            "rejected"
        ];

        private readonly ITelemetryContext m_telemetry;
        private readonly TextWriter m_output;
    }
}
