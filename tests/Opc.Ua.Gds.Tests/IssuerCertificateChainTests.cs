// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Gds.Server;
using Opc.Ua.Gds.Server.Database.Linq;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using CertificateRequest = System.Security.Cryptography.X509Certificates.CertificateRequest;
using X509AuthorityKeyIdentifierExtension = Opc.Ua.Security.Certificates.X509AuthorityKeyIdentifierExtension;

namespace Opc.Ua.Gds.Tests
{
    /// <summary>
    /// The issuer certificates returned with a certificate that a subordinate CA signed.
    /// </summary>
    [TestFixture]
    [Category("GDS")]
    public sealed class IssuerCertificateChainTests
    {
        private static readonly NodeId s_certificateType = Ua.ObjectTypeIds.RsaSha256ApplicationCertificateType;

        private ITelemetryContext m_telemetry = null!;
        private string m_path = null!;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_path = Path.Combine(Path.GetTempPath(), "gdschain-" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(m_path))
            {
                Directory.Delete(m_path, true);
            }
            (m_telemetry as IDisposable)?.Dispose();
        }

        [TestCase("authorities")]
        [TestCase("issuers")]
        [TestCase("group/trusted")]
        [TestCase("group/issuer")]
        public async Task ChainOfSubordinateCaIsCompletedFromLocalStoreAsync(string rootStore)
        {
            using Certificate root = CreateCa("Root");
            using Certificate ca = CreateCa("Subordinate", root);
            using Certificate leaf = CreateLeaf(ca);
            await AddAsync(rootStore, root).ConfigureAwait(false);

            ArrayOf<ByteString> chain = await BuildAsync(ca, leaf).ConfigureAwait(false);

            Assert.That(chain.ToArray(), Is.EqualTo(new[]
            {
                ByteString.From(ca.RawData),
                ByteString.From(root.RawData)
            }));
        }

        [Test]
        public async Task ChainOfCaSignedWithItsPreviousKeyContainsThePreviousCaAsync()
        {
            string subject = $"CN=Renewed, O={Guid.NewGuid():N}";
            using Certificate previous = CreateCaWithSubject(subject);
            using Certificate ca = CreateCaWithSubject(subject, previous);
            using Certificate leaf = CreateLeaf(ca);
            await AddAsync("issuers", previous).ConfigureAwait(false);

            ArrayOf<ByteString> chain = await BuildAsync(ca, leaf).ConfigureAwait(false);

            Assert.That(chain.ToArray(), Is.EqualTo(new[]
            {
                ByteString.From(ca.RawData),
                ByteString.From(previous.RawData)
            }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ChainOfSubordinateCaWithTheKeyOfItsRootContainsTheRootAsync(bool rootWasRenewed)
        {
            using Certificate root = CreateCa("Root");
            if (rootWasRenewed)
            {
                using Certificate renewed = RenewWithSameKey(root, DateTimeOffset.UtcNow.AddYears(1));
                await AddAsync("authorities", renewed).ConfigureAwait(false);
            }
            using RSA publicKey = root.GetRSAPublicKey()!;
            using RSA privateKey = CopyPrivateKey(root);
            using Certificate publicCa = CertificateBuilder
                .Create($"CN=Subordinate, O={Guid.NewGuid():N}")
                .SetCAConstraint()
                .SetIssuer(root)
                .SetRSAPublicKey(publicKey)
                .CreateForRSA();
            using Certificate ca = publicCa.CopyWithPrivateKey(privateKey);
            using Certificate leaf = CreateLeaf(ca);
            await AddAsync("issuers", root).ConfigureAwait(false);

            ArrayOf<ByteString> chain = await BuildAsync(ca, leaf).ConfigureAwait(false);

            Assert.That(chain.ToArray(), Is.EqualTo(new[]
            {
                ByteString.From(ca.RawData),
                ByteString.From(root.RawData)
            }));
        }

        [Test]
        public async Task ChainOfSubordinateCaWithTheKeyOfItsRootPrefersTheValidRootAsync()
        {
            using Certificate root = CreateCa("Root");
            using Certificate expired = RenewWithSameKey(root, DateTimeOffset.UtcNow.AddDays(-2));
            await AddAsync("authorities", expired).ConfigureAwait(false);
            await AddAsync("issuers", root).ConfigureAwait(false);
            using RSA publicKey = root.GetRSAPublicKey()!;
            using RSA privateKey = CopyPrivateKey(root);
            using Certificate publicCa = CertificateBuilder
                .Create($"CN=Subordinate, O={Guid.NewGuid():N}")
                // without a serial number both roots match.
                .AddExtension(new X509AuthorityKeyIdentifierExtension(GetKeyIdentifier(root)))
                .SetCAConstraint()
                .SetIssuer(root)
                .SetRSAPublicKey(publicKey)
                .CreateForRSA();
            using Certificate ca = publicCa.CopyWithPrivateKey(privateKey);
            using Certificate leaf = CreateLeaf(ca);

            ArrayOf<ByteString> chain = await BuildAsync(ca, leaf).ConfigureAwait(false);

            Assert.That(chain.ToArray(), Is.EqualTo(new[]
            {
                ByteString.From(ca.RawData),
                ByteString.From(root.RawData)
            }));
        }

        [Test]
        public async Task ChainOfSubordinateCaWithPssSignatureAndTheKeyOfItsRootContainsTheRootAsync()
        {
            using Certificate template = CreateCa("Root");
            using Certificate root = RenewWithSameKey(
                template, DateTimeOffset.UtcNow.AddYears(1), RSASignaturePadding.Pss);
            await AddAsync("issuers", root).ConfigureAwait(false);
            using RSA key = CopyPrivateKey(template);
            var request = new CertificateRequest(
                $"CN=Subordinate, O={Guid.NewGuid():N}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            foreach (X509Extension extension in root.Extensions)
            {
                request.CertificateExtensions.Add(extension);
            }
            request.CertificateExtensions.Add(
                new X509AuthorityKeyIdentifierExtension(GetKeyIdentifier(root)));
            using X509Certificate2 signedCa = request.Create(
                root.SubjectName,
                X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pss),
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddMonths(6),
                [1, 2, 3, 4]);
            using Certificate publicCa = Certificate.FromRawData(signedCa.RawData);
            using Certificate ca = publicCa.CopyWithPrivateKey(key);
            using Certificate leaf = CreateLeaf(ca);

            ArrayOf<ByteString> chain = await BuildAsync(ca, leaf).ConfigureAwait(false);

            Assert.That(chain.ToArray(), Is.EqualTo(new[]
            {
                ByteString.From(ca.RawData),
                ByteString.From(root.RawData)
            }));
        }

        [Test]
        public async Task ChainOfSubordinateCaWithoutLocalRootContainsTheIssuingCaAsync()
        {
            using Certificate root = CreateCa("Root");
            using Certificate ca = CreateCa("Subordinate", root);
            using Certificate leaf = CreateLeaf(ca);

            ArrayOf<ByteString> chain = await BuildAsync(ca, leaf).ConfigureAwait(false);

            Assert.That(chain.ToArray(), Is.EqualTo(new[] { ByteString.From(ca.RawData) }));
        }

        [Test]
        public async Task CancellationStopsReadingTheIssuerStoresAsync()
        {
            using Certificate root = CreateCa("Root");
            using Certificate ca = CreateCa("Subordinate", root);
            using Certificate leaf = CreateLeaf(ca);
            await AddAsync("issuers", root).ConfigureAwait(false);

            Assert.That(
                async () => await BuildAsync(ca, leaf, new CancellationToken(true)).ConfigureAwait(false),
                Throws.InstanceOf<OperationCanceledException>());
        }

        private async Task<ArrayOf<ByteString>> BuildAsync(
            Certificate ca,
            Certificate leaf,
            CancellationToken cancellationToken = default)
        {
            var messageContext = ServiceMessageContext.Create(m_telemetry);
            var server = new Mock<IServerInternal>();
            server.SetupGet(value => value.Telemetry).Returns(m_telemetry);
            server.SetupGet(value => value.NamespaceUris).Returns(messageContext.NamespaceUris);
            server.SetupGet(value => value.ServerUris).Returns(messageContext.ServerUris);
            server.SetupGet(value => value.Factory).Returns(messageContext.Factory);
            server.SetupGet(value => value.TypeTree).Returns(new TypeTable(messageContext.NamespaceUris));
            server.SetupGet(value => value.DefaultSystemContext).Returns(new ServerSystemContext(server.Object));

            var certificates = new ConcurrentDictionary<NodeId, Certificate?>();
            certificates[s_certificateType] = ca;
            var group = new Mock<ICertificateGroup>();
            group.SetupGet(value => value.Certificates).Returns(certificates);
            group.SetupGet(value => value.AuthoritiesStore)
                .Returns(new CertificateStoreIdentifier(StorePath("authorities"), false));
            group.SetupGet(value => value.IssuerCertificatesStore)
                .Returns(new CertificateStoreIdentifier(StorePath("issuers")));
            group.SetupGet(value => value.Configuration)
                .Returns(new CertificateGroupConfiguration { BaseStorePath = StorePath("group") });

            var database = new LinqApplicationsDatabase();
            var configuration = new ApplicationConfiguration(m_telemetry)
            {
                ApplicationName = nameof(IssuerCertificateChainTests),
                SecurityConfiguration = new SecurityConfiguration()
            };
            var nodeManager = new ApplicationsNodeManager(
                server.Object.AsNodeProviderContext(), configuration, database, database, group.Object);
            try
            {
                return await nodeManager.BuildIssuerCertificateChainAsync(
                    leaf, group.Object, s_certificateType, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await nodeManager.DisposeAsync().ConfigureAwait(false);
            }
        }

        private async Task AddAsync(string store, Certificate certificate)
        {
            using var publicKey = Certificate.FromRawData(certificate.RawData);
            using ICertificateStore target = new CertificateStoreIdentifier(StorePath(store))
                .OpenStore(m_telemetry);
            await target.AddAsync(publicKey).ConfigureAwait(false);
        }

        private string StorePath(string name)
        {
            return Path.Combine(m_path, name.Replace('/', Path.DirectorySeparatorChar));
        }

        private static Certificate CreateCa(string name, Certificate? issuer = null)
        {
            return CreateCaWithSubject($"CN={name}, O={Guid.NewGuid():N}", issuer);
        }

        private static Certificate CreateCaWithSubject(string subject, Certificate? issuer = null)
        {
            ICertificateBuilder builder = CertificateBuilder
                .Create(subject)
                .SetCAConstraint();
            return issuer == null
                ? builder.SetRSAKeySize(2048).CreateForRSA()
                : builder.SetIssuer(issuer).SetRSAKeySize(2048).CreateForRSA();
        }

        private static byte[] GetKeyIdentifier(Certificate certificate)
        {
            // the raw data starts with the tag and the length.
            return certificate.FindExtension<X509SubjectKeyIdentifierExtension>()!.RawData
                .AsSpan(2).ToArray();
        }

        /// <summary>
        /// Returns the private key for use with further certificates. macOS cannot combine the key
        /// of a certificate with another one, so it gets a copy that no certificate uses yet.
        /// </summary>
        private static RSA CopyPrivateKey(Certificate certificate)
        {
            RSA key = certificate.GetRSAPrivateKey()!;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return key;
            }
            using (key)
            {
                var copy = RSA.Create();
                copy.ImportParameters(key.ExportParameters(true));
                return copy;
            }
        }

        private static Certificate RenewWithSameKey(
            Certificate certificate,
            DateTimeOffset notAfter,
            RSASignaturePadding? padding = null)
        {
            using RSA key = CopyPrivateKey(certificate);
            var request = new CertificateRequest(
                certificate.SubjectName, key, HashAlgorithmName.SHA256, padding ?? RSASignaturePadding.Pkcs1);
            foreach (X509Extension extension in certificate.Extensions)
            {
                // the authority key identifier contains the previous serial number.
                if (extension.Oid?.Value != X509AuthorityKeyIdentifierExtension.AuthorityKeyIdentifier2Oid)
                {
                    request.CertificateExtensions.Add(extension);
                }
            }
            using X509Certificate2 renewed = request.CreateSelfSigned(notAfter.AddYears(-2), notAfter);
            return Certificate.FromRawData(renewed.RawData);
        }

        private static Certificate CreateLeaf(Certificate issuer)
        {
            return CertificateBuilder.Create($"CN=Leaf, O={Guid.NewGuid():N}")
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }
    }
}
