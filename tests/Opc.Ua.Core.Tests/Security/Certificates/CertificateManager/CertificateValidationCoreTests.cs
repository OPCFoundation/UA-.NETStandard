// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;
using X509AuthorityKeyIdentifierExtension = Opc.Ua.Security.Certificates.X509AuthorityKeyIdentifierExtension;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// Coverage tests for the internal certificate chain validation engine
    /// <see cref="CertificateValidationCore"/>. Small deterministic RSA chains
    /// are built with fixed validity dates and driven through the public
    /// surface to exercise the chain loop, key-usage, trust/issuer resolution
    /// and revocation mapping branches.
    /// </summary>
    [TestFixture]
    [Category("CertificateValidationCore")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class CertificateValidationCoreTests
    {
        /// <summary>
        /// An omitted peer-only issuer cannot borrow a prior complete path, including after its expiration.
        /// </summary>
        [TestCase(-1, false)]
        [TestCase(0, false)]
        [TestCase(1, false)]
        [TestCase(-1, true)]
        [TestCase(0, true)]
        [TestCase(1, true)]
        [Category("SecurityRegression")]
        public async Task SecurityR15CachedLeafCannotOmitExpiredPeerIntermediateAsync(
            int secondsFromExpiry, bool includeIssuer)
        {
            DateTime expiry = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            using Certificate issuer = CertificateBuilder.Create("CN=Peer Only R15 Issuer")
                .SetCAConstraint(0).SetNotBefore(s_leafFrom).SetNotAfter(expiry)
                .SetIssuer(m_rootCa).SetRSAKeySize(2048).CreateForRSA();
            using Certificate leaf = CreateUnclippedLeaf(issuer, expiry.AddYears(1));
            var clock = new FakeTimeProvider(new DateTimeOffset(expiry.AddHours(-1)));
            int nativeCopies = 0;
            using var core = new CertificateValidationCore(
                m_telemetry, static _ => null, certificate =>
                {
                    nativeCopies++;
                    return certificate.AsX509Certificate2();
                }, clock);
            core.Update(null, new CertificateTrustList
            {
                TrustedCertificates = [new CertificateIdentifier { RawData = m_rootCa.RawData }]
            }, null);
            core.UseValidatedCertificates = true;
            using (CertificateCollection complete = Chain(leaf, issuer))
            {
                CertificateValidationResult initial = await core.ValidateAsync(
                    complete, null, null, CancellationToken.None).ConfigureAwait(false);
                Assert.That(initial.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
            }
            int initialCopies = nativeCopies;
            clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(secondsFromExpiry));
            using CertificateCollection presented = includeIssuer ? Chain(leaf, issuer) : Chain(leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                presented, null, null, CancellationToken.None).ConfigureAwait(false);

            if (includeIssuer && secondsFromExpiry < 0)
            {
                Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(nativeCopies, Is.EqualTo(initialCopies), "A complete current path may use the cache.");
            }
            else
            {
                Assert.That(result.IsValid, Is.False);
                Assert.That(ContainsStatusCode(result, includeIssuer
                    ? StatusCodes.BadCertificateIssuerTimeInvalid
                    : StatusCodes.BadCertificateChainIncomplete), Is.True);
                Assert.That(nativeCopies, Is.GreaterThan(initialCopies), "Invalid evidence requires native validation.");
            }
            using RSA sourceKey = issuer.GetRSAPublicKey()!;
            Assert.That(sourceKey.KeySize, Is.EqualTo(2048), "Cache entries cannot dispose borrowed certificates.");
        }

        /// <summary>
        /// Trusted self-signed leaves retain a fast path only strictly before their own expiry.
        /// </summary>
        [TestCase(-1)]
        [TestCase(0)]
        [TestCase(1)]
        [Category("SecurityRegression")]
        public async Task SecurityR15CachedCompleteValidPathAndTrustedLeafRemainUsableAsync(int secondsFromExpiry)
        {
            DateTime expiry = new(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            using Certificate leaf = CertificateBuilder.Create("CN=Trusted R15 Leaf")
                .SetNotBefore(s_leafFrom).SetNotAfter(expiry).SetRSAKeySize(2048).CreateForRSA();
            var clock = new FakeTimeProvider(new DateTimeOffset(expiry.AddHours(-1)));
            int copies = 0;
            using var core = new CertificateValidationCore(m_telemetry, static _ => null, certificate =>
            {
                copies++;
                return certificate.AsX509Certificate2();
            }, clock);
            core.Update(null, new CertificateTrustList
            {
                TrustedCertificates = [new CertificateIdentifier { RawData = leaf.RawData }]
            }, null);
            core.UseValidatedCertificates = true;
            using CertificateCollection chain = Chain(leaf);
            Assert.That((await core.ValidateAsync(chain, null, null, CancellationToken.None)
                .ConfigureAwait(false)).IsValid, Is.True);
            int initialCopies = copies;
            clock.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(secondsFromExpiry));

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.EqualTo(secondsFromExpiry < 0));
            if (secondsFromExpiry < 0)
            {
                Assert.That(copies, Is.EqualTo(initialCopies));
                core.ResetValidatedCertificates();
                Assert.That((await core.ValidateAsync(chain, null, null, CancellationToken.None)
                    .ConfigureAwait(false)).IsValid, Is.True);
                Assert.That(copies, Is.GreaterThan(initialCopies), "Reset must retire the cached path.");
            }
            else
            {
                Assert.That(ContainsStatusCode(result, StatusCodes.BadCertificateTimeInvalid), Is.True);
            }
        }

        /// <summary>
        /// Constructs a signed leaf whose lifetime does not hide its issuer's independent expiration.
        /// </summary>
        private static Certificate CreateUnclippedLeaf(Certificate issuer, DateTime notAfter)
        {
            using var publicKey = RSA.Create(2048);
            using RSA issuerKey = issuer.GetRSAPrivateKey()!;
            var request = new CertificateRequest(
                "CN=R15 Leaf", publicKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature |
                X509KeyUsageFlags.KeyEncipherment |
                X509KeyUsageFlags.DataEncipherment, true));
            request.CertificateExtensions.Add(issuer.BuildAuthorityKeyIdentifier());
            using X509Certificate2 native = request.Create(
                issuer.SubjectName, X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                s_leafFrom, notAfter, new byte[] { 1, 5 });
            return Certificate.FromRawData(native.RawData);
        }

        private static readonly DateTime s_rootFrom = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime s_rootTo = new(2099, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime s_leafFrom = new(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime s_leafTo = new(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime s_pastFrom = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime s_pastTo = new(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime s_futureFrom = new(2090, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime s_futureTo = new(2095, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private const string kInMemoryStorePath = "InMemory:cvc";

        private ITelemetryContext m_telemetry;
        private readonly List<string> m_tempDirs = [];
        private readonly List<CertificateValidationCore> m_cores = [];

        private Certificate m_rootCa;
        private Certificate m_leaf;
        private Certificate m_intermediateCa;
        private Certificate m_leafUnderIntermediate;
        private Certificate m_selfSignedApp;
        private Certificate m_expiredLeaf;
        private Certificate m_notYetValidLeaf;
        private Certificate m_expiredRootCa;
        private Certificate m_leafUnderExpiredRoot;
        private Certificate m_leafDigitalSignatureOnly;
        private Certificate m_weakIssuerCa;
        private Certificate m_leafUnderWeakIssuer;
        private Certificate m_ecdsaTrustedLeaf;
        private Certificate m_ecdsaWeakHashLeaf;
        private Certificate m_ecdsaNoDigitalSignatureLeaf;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();

            m_rootCa = CertificateBuilder
                .Create("CN=CVC Root CA, O=OPC Foundation")
                .SetNotBefore(s_rootFrom)
                .SetNotAfter(s_rootTo)
                .SetCAConstraint(-1)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            m_leaf = CreateLeaf("CN=CVC Leaf", m_rootCa, s_leafFrom, s_leafTo);

            m_intermediateCa = CertificateBuilder
                .Create("CN=CVC Intermediate CA, O=OPC Foundation")
                .SetNotBefore(s_rootFrom)
                .SetNotAfter(s_rootTo)
                .SetCAConstraint(0)
                .SetIssuer(m_rootCa)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            m_leafUnderIntermediate = CreateLeaf(
                "CN=CVC Leaf Under Intermediate", m_intermediateCa, s_leafFrom, s_leafTo);

            m_selfSignedApp = CertificateBuilder
                .Create("CN=CVC Self Signed App")
                .SetNotBefore(s_leafFrom)
                .SetNotAfter(s_leafTo)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            m_expiredLeaf = CreateLeaf("CN=CVC Expired Leaf", m_rootCa, s_pastFrom, s_pastTo);

            m_notYetValidLeaf = CreateLeaf(
                "CN=CVC Future Leaf", m_rootCa, s_futureFrom, s_futureTo);

            m_expiredRootCa = CertificateBuilder
                .Create("CN=CVC Expired Root CA, O=OPC Foundation")
                .SetNotBefore(s_pastFrom)
                .SetNotAfter(s_pastTo)
                .SetCAConstraint(-1)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            m_leafUnderExpiredRoot = CreateLeaf(
                "CN=CVC Leaf Under Expired Root", m_expiredRootCa, s_pastFrom, s_pastTo);

            m_leafDigitalSignatureOnly = CertificateBuilder
                .Create("CN=CVC Leaf DigitalSignature Only")
                .SetNotBefore(s_leafFrom)
                .SetNotAfter(s_leafTo)
                .AddExtension(
                    new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true))
                .SetIssuer(m_rootCa)
                .SetRSAKeySize(2048)
                .CreateForRSA();

            m_weakIssuerCa = CertificateBuilder
                .Create("CN=CVC Weak Issuer CA, O=OPC Foundation")
                .SetNotBefore(s_rootFrom)
                .SetNotAfter(s_rootTo)
                .SetCAConstraint(-1)
                .AddExtension(
                    new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true))
                .SetRSAKeySize(2048)
                .CreateForRSA();

            m_leafUnderWeakIssuer = CreateLeaf(
                "CN=CVC Leaf Under Weak Issuer", m_weakIssuerCa, s_leafFrom, s_leafTo);

            m_ecdsaTrustedLeaf = CertificateBuilder
                .Create("CN=CVC ECDSA Leaf")
                .SetNotBefore(s_leafFrom)
                .SetNotAfter(s_leafTo)
                .SetECCurve(ECCurve.NamedCurves.nistP256)
                .CreateForECDsa();

            m_ecdsaWeakHashLeaf = CertificateBuilder
                .Create("CN=CVC ECDSA Weak Hash")
                .SetNotBefore(s_leafFrom)
                .SetNotAfter(s_leafTo)
                .SetHashAlgorithm(HashAlgorithmName.SHA512)
                .SetECCurve(ECCurve.NamedCurves.nistP256)
                .CreateForECDsa();

            m_ecdsaNoDigitalSignatureLeaf = CertificateBuilder
                .Create("CN=CVC ECDSA No DigitalSignature")
                .SetNotBefore(s_leafFrom)
                .SetNotAfter(s_leafTo)
                .AddExtension(
                    new X509KeyUsageExtension(X509KeyUsageFlags.NonRepudiation, critical: true))
                .SetECCurve(ECCurve.NamedCurves.nistP256)
                .CreateForECDsa();
        }

        [OneTimeTearDown]
        public void OneTimeTearDown()
        {
            m_rootCa?.Dispose();
            m_leaf?.Dispose();
            m_intermediateCa?.Dispose();
            m_leafUnderIntermediate?.Dispose();
            m_selfSignedApp?.Dispose();
            m_expiredLeaf?.Dispose();
            m_notYetValidLeaf?.Dispose();
            m_expiredRootCa?.Dispose();
            m_leafUnderExpiredRoot?.Dispose();
            m_leafDigitalSignatureOnly?.Dispose();
            m_weakIssuerCa?.Dispose();
            m_leafUnderWeakIssuer?.Dispose();
            m_ecdsaTrustedLeaf?.Dispose();
            m_ecdsaWeakHashLeaf?.Dispose();
            m_ecdsaNoDigitalSignatureLeaf?.Dispose();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (CertificateValidationCore core in m_cores)
            {
                core.Dispose();
            }
            m_cores.Clear();

            foreach (string dir in m_tempDirs)
            {
                try
                {
                    if (Directory.Exists(dir))
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch (IOException)
                {
                    // best effort cleanup; the OS releases the handles shortly after.
                }
            }
            m_tempDirs.Clear();
        }

        [Test]
        public async Task ValidateAsyncNullChainThrowsArgumentNullException()
        {
            CertificateValidationCore core = NewCore();

            ArgumentNullException ex = await Assert.ThrowsAsync<ArgumentNullException>(
                () => core.ValidateAsync(null!, null, null, CancellationToken.None));

            Assert.That(ex.ParamName, Is.EqualTo("chain"));
        }

        [Test]
        public async Task ValidateAsyncEmptyChainReturnsBadCertificateInvalidAsync()
        {
            CertificateValidationCore core = NewCore();
            using var chain = new CertificateCollection();

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(result.IsSuppressible, Is.False);
        }

        [Test]
        public async Task UpdateAsyncNullConfigurationThrowsArgumentNullException()
        {
            CertificateValidationCore core = NewCore();

            ArgumentNullException ex = await Assert.ThrowsAsync<ArgumentNullException>(
                () => core.UpdateAsync(null!));

            Assert.That(ex.ParamName, Is.EqualTo("configuration"));
        }

        [Test]
        public async Task ValidateAsyncUntrustedSelfSignedReturnsBadCertificateUntrustedAsync()
        {
            CertificateValidationCore core = NewCore();
            using CertificateCollection chain = Chain(m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
            Assert.That(result.IsSuppressible, Is.True);
        }

        [Test]
        public async Task ValidateAsyncUnknownIssuerReturnsBadCertificateChainIncompleteAsync()
        {
            CertificateValidationCore core = NewCore();
            using CertificateCollection chain = Chain(m_leafUnderIntermediate);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
            // OPC 10000-4 Table 100: "An error during the chain creation may
            // not be suppressed."
            Assert.That(result.IsSuppressible, Is.False);
        }

        [Test]
        public async Task ValidateAsyncUnknownIssuerIsNotSuppressedByAcceptErrorAsync()
        {
            CertificateValidationCore core = NewCore();
            using CertificateCollection chain = Chain(m_leafUnderIntermediate);
            int callbackCount = 0;

            CertificateValidationResult result = await core.ValidateAsync(
                chain,
                (_, _) =>
                {
                    callbackCount++;
                    return true;
                },
                null,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
            Assert.That(callbackCount, Is.Zero);
        }

        [Test]
        public async Task ValidateAsyncTrustedRootChainReturnsSuccessAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// A broken signature is Bad_CertificateInvalid (OPC 10000-4 6.1.3 Table 100),
        /// also with a chain engine that reports a missing issuer instead.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task ValidateAsyncBrokenSignatureReturnsBadCertificateInvalidAsync(
            bool ecdsa,
            bool engineFindsNoIssuer)
        {
            using Certificate root = CreateRoot(ecdsa);
            using Certificate valid = CreateSignedBy(root, ecdsa);
            using Certificate broken = BreakSignature(valid);
            CertificateValidationCore core = NewCoreTrusting(root, engineFindsNoIssuer);
            using CertificateCollection chain = Chain(broken);
            int callbackCount = 0;

            CertificateValidationResult result = await core.ValidateAsync(
                chain,
                (_, _) =>
                {
                    callbackCount++;
                    return true;
                },
                null,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(result.IsSuppressible, Is.False);
            Assert.That(callbackCount, Is.Zero);
        }

        [Test]
        public async Task ValidateAsyncBrokenIntermediateSignatureReturnsBadCertificateInvalidAsync()
        {
            using Certificate broken = BreakSignature(m_intermediateCa);
            CertificateValidationCore core = NewCoreTrusting(m_rootCa, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(m_leafUnderIntermediate, broken);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(result.IsSuppressible, Is.False);
        }

        [Test]
        public async Task ValidateAsyncBrokenSignatureWithOtherEnginePathReturnsBadCertificateInvalidAsync()
        {
            // The engine reports the signature, but uses another certificate of the same root.
            using var key = RSA.Create(2048);
            using Certificate root = CreateRootWithKey(key, s_rootTo);
            using Certificate otherRoot = CreateRootWithKey(key, s_rootTo.AddDays(-1));
            using Certificate valid = CreateSignedBy(root, ecdsa: false);
            using Certificate broken = BreakSignature(valid);
            CertificateValidationCore core = NewCoreTrusting(root, otherRoot);
            using CertificateCollection chain = Chain(broken);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(result.IsSuppressible, Is.False);
        }

        [Test]
        public async Task ValidateAsyncValidSignatureWithIncompleteEngineChainStaysChainIncompleteAsync()
        {
            CertificateValidationCore core = NewCoreTrusting(m_rootCa, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(m_leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
            Assert.That(ContainsStatusCode(result, StatusCodes.BadCertificateInvalid), Is.False);
        }

        [Test]
        public async Task ValidateAsyncBrokenSignatureWithoutRootStaysChainIncompleteAsync()
        {
            // The chain is built before the signatures are checked.
            using Certificate broken = BreakSignature(m_leafUnderIntermediate);
            CertificateValidationCore core = NewCoreTrusting(m_intermediateCa, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(broken);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        public void SignatureThatCannotBeCheckedIsNotReportedAsInvalid()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=CVC PSS", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            using X509Certificate2 native = request.CreateSelfSigned(s_leafFrom, s_leafTo);
            using var pss = Certificate.FromRawData(native.RawData);

            Assert.That(CertificateValidationHelpers.CheckSignature(pss, pss), Is.Null);
        }

        /// <summary>
        /// A certificate loads with any signature value, also one that is no valid
        /// encoding of an ECDSA signature.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateAsyncMalformedECDsaSignatureReturnsBadCertificateInvalidAsync(bool negative)
        {
            using Certificate root = CreateRoot(ecdsa: true);
            using Certificate malformed = CreateMalformedECDsaSignature(root, negative);
            CertificateValidationCore core = NewCoreTrusting(root, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(malformed);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(CertificateValidationHelpers.CheckSignature(malformed, root), Is.False);
        }

        [Test]
        public async Task ValidateAsyncBrokenRootSignatureReturnsBadCertificateInvalidAsync()
        {
            using Certificate root = CreateRoot(ecdsa: false);
            using Certificate leaf = CreateSignedBy(root, ecdsa: false);
            using Certificate broken = BreakSignature(root);
            CertificateValidationCore core = NewCoreTrusting(broken, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateInvalid));
            Assert.That(result.IsSuppressible, Is.False);
        }

        [Test]
        public async Task ValidateAsyncBrokenSignatureBelowRolloverCaStaysChainIncompleteAsync()
        {
            // The new CA has the name of the old one, which signed it and is missing.
            using Certificate oldRoot = CreateRoot(ecdsa: false);
            using Certificate rollover = CertificateBuilder
                .Create(oldRoot.SubjectName)
                .SetNotBefore(s_rootFrom)
                .SetNotAfter(s_rootTo)
                .SetCAConstraint(-1)
                .SetIssuer(oldRoot)
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate valid = CreateSignedBy(rollover, ecdsa: false);
            using Certificate broken = BreakSignature(valid);
            CertificateValidationCore core = NewCoreTrusting(rollover, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(broken);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(X509Utils.IsSelfSigned(rollover), Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        public async Task ValidateAsyncBrokenSignatureBelowCaWithKeyOfMissingRootStaysChainIncompleteAsync()
        {
            // The signature of the CA verifies with its own key, but it is not a root.
            using var key = RSA.Create(2048);
            var generator = X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1);
            var request = new CertificateRequest(
                "CN=CVC Cross Signed CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            using X509Certificate2 publicOnly = request.Create(
                new X500DistinguishedName("CN=CVC Missing Root"), generator, s_rootFrom, s_rootTo, [1, 2, 3, 4]);
            using X509Certificate2 native = publicOnly.CopyWithPrivateKey(key);
            using var crossSigned = Certificate.From(native);
            using Certificate valid = CreateSignedBy(crossSigned, ecdsa: false);
            using Certificate broken = BreakSignature(valid);
            CertificateValidationCore core = NewCoreTrusting(crossSigned, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(broken);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(CertificateValidationHelpers.CheckSignature(crossSigned, crossSigned), Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        public async Task ValidateAsyncIssuerWithSameNameAndSerialNumberStaysChainIncompleteAsync()
        {
            // The known and the missing CA differ only in their own issuer.
            byte[] serialNumber = [1, 2, 3, 4, 5, 6, 7, 8];
            using Certificate otherRoot = CreateRoot(ecdsa: false);
            using Certificate known = CreateIntermediate(m_rootCa, serialNumber);
            using Certificate missing = CreateIntermediate(otherRoot, serialNumber);
            using Certificate leaf = CreateSignedBy(missing, null, missing.IssuerName, serialNumber);
            CertificateValidationCore core = NewCoreTrusting(m_rootCa, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(leaf, known);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(CertificateValidationHelpers.CheckSignature(leaf, known), Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        public async Task ValidateAsyncBrokenSignatureBelowRolloverCaWithSameKeyStaysChainIncompleteAsync()
        {
            // The new CA verifies with its own key, but names the old one, which is missing.
            using var key = RSA.Create(2048);
            using Certificate rollover = CreateRootWithKey(key, s_rootTo, missingSerialNumber: [5, 6, 7, 8]);
            using Certificate valid = CreateSignedBy(rollover, ecdsa: false);
            using Certificate broken = BreakSignature(valid);
            CertificateValidationCore core = NewCoreTrusting(rollover, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(broken);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(CertificateValidationHelpers.CheckSignature(rollover, rollover), Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        public async Task ValidateAsyncIssuerWithKeyOfMissingCaStaysChainIncompleteAsync()
        {
            // The key of the known CA verifies the leaf, which names a CA with another issuer.
            byte[] serialNumber = [1, 2, 3, 4, 5, 6, 7, 8];
            using Certificate known = CreateIntermediate(m_rootCa, serialNumber);
            using Certificate leaf = CreateSignedBy(
                known, null, new X500DistinguishedName("CN=CVC Missing Root"), serialNumber);
            using Certificate broken = BreakSignature(known);
            CertificateValidationCore core = NewCoreTrusting(m_rootCa, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(leaf, broken);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(CertificateValidationHelpers.CheckSignature(leaf, broken), Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        /// <summary>
        /// The leaf names its signer by a key identifier, which the root does not have, or only
        /// by a serial number, which another issuer can use too.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ValidateAsyncIssuerNotFullyNamedStaysChainIncompleteAsync(bool withKeyIdentifier)
        {
            using var key = RSA.Create(2048);
            using Certificate root = CreateRootWithKey(key, s_rootTo, withKeyIdentifier: false);
            using Certificate valid = withKeyIdentifier
                ? CreateSignedBy(root, [1, 2, 3], root.IssuerName, root.GetSerialNumber())
                : CreateSignedBy(root, null, null, root.GetSerialNumber());
            using Certificate broken = BreakSignature(valid);
            CertificateValidationCore core = NewCoreTrusting(root, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(broken);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        public async Task ValidateAsyncBrokenRootWithMalformedAuthorityStaysChainIncompleteAsync()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(
                "CN=CVC Malformed Authority", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            request.CertificateExtensions.Add(new X509Extension("2.5.29.35", [0x05, 0x00], false));
            using X509Certificate2 native = request.CreateSelfSigned(s_rootFrom, s_rootTo);
            using var root = Certificate.From(native);
            using Certificate leaf = CreateSignedBy(root, ecdsa: false);
            using Certificate broken = BreakSignature(root);
            CertificateValidationCore core = NewCoreTrusting(broken, engineFindsNoIssuer: true);
            using CertificateCollection chain = Chain(leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
        }

        [Test]
        public async Task ValidateAsyncIntermediateChainReturnsSuccessAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            string issuerDir = await WriteStoreAsync([m_intermediateCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir, issuerDir);
            using CertificateCollection chain = Chain(m_leafUnderIntermediate);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ValidateAsyncSelfSignedInTrustedStoreReturnsSuccessAsync()
        {
            string trustedDir = await WriteStoreAsync([m_selfSignedApp]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ValidateAsyncTrustedLeafWithPeerSuppliedIssuerReturnsSuccessAsync()
        {
            // OPC 10000-4 §6.1.3: the chain certificates "may be stored locally
            // or they may be provided with the application Certificate". A leaf
            // trusted directly is valid when the peer sends its CA, even though
            // the CA is installed in neither list.
            string trustedDir = await WriteStoreAsync([m_leaf]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_leaf, m_rootCa);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True, result.StatusCode.ToString());
        }

        [Test]
        public async Task ValidateAsyncTrustedLeafWithoutAnyIssuerIsNotSuppressibleAsync()
        {
            // OPC 10000-4 §6.1.3: "Processing fails with Bad_SecurityChecksFailed
            // if an element in the chain cannot be found"; trusting the leaf
            // itself does not make the missing issuer optional.
            string trustedDir = await WriteStoreAsync([m_leaf]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, static (_, _) => true, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateChainIncomplete));
            Assert.That(result.IsSuppressible, Is.False);
        }

        [Test]
        public async Task ValidateAsyncExpiredLeafReturnsBadCertificateTimeInvalidAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_expiredLeaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateTimeInvalid));
            Assert.That(result.IsSuppressible, Is.True);
        }

        [Test]
        public async Task OpenSecureChannelReportsTheTimeErrorOfATrustedExpiredLeafAsync()
        {
            // UaSCBinaryChannel throws the validation result with ThrowIfInvalid; the server
            // channel may report a validity period error to the client (Part 4 §6.1.3).
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_expiredLeaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);
            ServiceResultException thrown = Assert.Throws<ServiceResultException>(result.ThrowIfInvalid);

            Assert.That(
                Bindings.TcpServerChannel.TryGetReportableCertificateError(
                    thrown, out ServiceResultException? reportable),
                Is.True,
                thrown.Result.ToLongString());
            Assert.That(reportable!.StatusCode, Is.EqualTo(StatusCodes.BadCertificateTimeInvalid));
        }

        [Test]
        public async Task OpenSecureChannelHidesTheTimeErrorOfAnUntrustedExpiredLeafAsync()
        {
            // the expired leaf is also untrusted: the validator nests the validity period error
            // with the chain and trust list errors, which must hide it as Bad_SecurityChecksFailed.
            CertificateValidationCore core = NewCore();
            using CertificateCollection chain = Chain(m_expiredLeaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);
            ServiceResultException thrown = Assert.Throws<ServiceResultException>(result.ThrowIfInvalid);

            Assert.That(
                ContainsStatusCode(result, StatusCodes.BadCertificateUntrusted) ||
                ContainsStatusCode(result, StatusCodes.BadCertificateChainIncomplete),
                Is.True,
                thrown.Result.ToLongString());
            Assert.That(
                Bindings.TcpServerChannel.TryGetReportableCertificateError(thrown, out _),
                Is.False,
                thrown.Result.ToLongString());
        }

        [Test]
        public async Task ValidateAsyncNotYetValidLeafReturnsBadCertificateTimeInvalidAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_notYetValidLeaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateTimeInvalid));
            Assert.That(result.IsSuppressible, Is.True);
        }

        [Test]
        public async Task ValidateAsyncExpiredIssuerReturnsBadCertificateIssuerTimeInvalidAsync()
        {
            string trustedDir = await WriteStoreAsync([m_expiredRootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_leafUnderExpiredRoot);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                ContainsStatusCode(result, StatusCodes.BadCertificateIssuerTimeInvalid), Is.True);
        }

        [Test]
        public async Task ValidateAsyncLeafWithoutDataEnciphermentReturnsBadCertificateUseNotAllowedAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_leafDigitalSignatureOnly);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUseNotAllowed));
            Assert.That(result.IsSuppressible, Is.True);
        }

        [Test]
        public async Task ValidateAsyncWeakIssuerKeyUsageReturnsBadCertificateIssuerUseNotAllowedAsync()
        {
            string trustedDir = await WriteStoreAsync([m_weakIssuerCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_leafUnderWeakIssuer);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                ContainsStatusCode(result, StatusCodes.BadCertificateIssuerUseNotAllowed), Is.True);
        }

        [Test]
        public async Task ValidateAsyncKeySizeBelowMinimumReturnsBadCertificatePolicyCheckFailedAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.MinimumCertificateKeySize = 3072;
            using CertificateCollection chain = Chain(m_leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                result.StatusCode, Is.EqualTo(StatusCodes.BadCertificatePolicyCheckFailed));
            Assert.That(result.IsSuppressible, Is.True);
        }

        [Test]
        public async Task ValidateAsyncRevokedLeafReturnsBadCertificateRevokedAsync()
        {
            var crl = new X509CRL(CrlBuilder
                .Create(m_rootCa.SubjectName)
                .AddRevokedCertificate(m_leaf)
                .CreateForRSA(m_rootCa));
            string trustedDir = await WriteStoreAsync([m_rootCa], [crl]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateRevoked));
            Assert.That(result.IsSuppressible, Is.False);
        }

        /// <summary>
        /// A revocation list that cannot be verified revokes nothing, so the check of its
        /// signature stays lenient about an integer that lacks the leading zero.
        /// </summary>
        [Test]
        public async Task ValidateAsyncLeafRevokedByCrlWithNegativeIntegerReturnsBadCertificateRevokedAsync()
        {
            using Certificate root = CreateRoot(ecdsa: true);
            using Certificate leaf = CreateSignedBy(root, ecdsa: true);
            byte[]? malformed = null;
            while (malformed == null)
            {
                malformed = WithNegativeInteger(CrlBuilder
                    .Create(root.SubjectName)
                    .AddRevokedCertificate(leaf)
                    .CreateForECDsa(root)
                    .RawData);
            }
            string trustedDir = await WriteStoreAsync([root], [new X509CRL(malformed)]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateRevoked));
        }

        [Test]
        public async Task ValidateAsyncUnknownRevocationRejectedReturnsBadCertificateRevocationUnknownAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.RejectUnknownRevocationStatus = true;
            using CertificateCollection chain = Chain(m_leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                ContainsStatusCode(result, StatusCodes.BadCertificateRevocationUnknown), Is.True);
            Assert.That(result.IsSuppressible, Is.True);
        }

        /// <summary>
        /// An intermediate CA supplied only in the peer's chain has no store behind
        /// it; the revocation status of the leaf it issued must still be checked
        /// (OPC 10000-4 6.1.3). Before the fix RejectUnknownRevocationStatus was
        /// silently bypassed for such a chain.
        /// </summary>
        [Test]
        public async Task ValidateAsyncChainSuppliedIssuerWithoutCrlReportsRevocationUnknownAsync()
        {
            var rootCrl = new X509CRL(CrlBuilder
                .Create(m_rootCa.SubjectName)
                .CreateForRSA(m_rootCa));
            string trustedDir = await WriteStoreAsync([m_rootCa], [rootCrl]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.RejectUnknownRevocationStatus = true;
            using CertificateCollection chain = Chain(m_leafUnderIntermediate, m_intermediateCa);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                ContainsStatusCode(result, StatusCodes.BadCertificateRevocationUnknown), Is.True);
        }

        /// <summary>
        /// A CRL of a chain-supplied intermediate held by the trusted store revokes
        /// the leaf it lists.
        /// </summary>
        [Test]
        public async Task ValidateAsyncChainSuppliedIssuerCrlRevokesLeafAsync()
        {
            var rootCrl = new X509CRL(CrlBuilder
                .Create(m_rootCa.SubjectName)
                .CreateForRSA(m_rootCa));
            string trustedDir = await WriteStoreAsync([m_rootCa], [rootCrl]).ConfigureAwait(false);
            var intermediateCrl = new X509CRL(CrlBuilder
                .Create(m_intermediateCa.SubjectName)
                .AddRevokedCertificate(m_leafUnderIntermediate)
                .CreateForRSA(m_intermediateCa));
            // The directory store only accepts a CRL whose issuer it holds, so
            // drop the intermediate's CRL into the crl folder directly.
            Directory.CreateDirectory(Path.Combine(trustedDir, "crl"));
            File.WriteAllBytes(
                Path.Combine(trustedDir, "crl", "intermediate.crl"),
                intermediateCrl.RawData);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_leafUnderIntermediate, m_intermediateCa);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(ContainsStatusCode(result, StatusCodes.BadCertificateRevoked), Is.True);
            Assert.That(result.IsSuppressible, Is.False);
        }

        /// <summary>
        /// A CA trusted only inline on a trust list without a store path is
        /// accepted without a CRL, but a CRL of that CA held by the issuer store
        /// still revokes the leaf it lists. Before the fix such an issuer got no
        /// revocation check at all and the revoked leaf validated.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ValidateAsyncInlineTrustedIssuerCrlInIssuerStoreRevokesLeafAsync(bool strict)
        {
            var crl = new X509CRL(CrlBuilder
                .Create(m_rootCa.SubjectName)
                .AddRevokedCertificate(m_leaf)
                .CreateForRSA(m_rootCa));
            string issuerDir = await WriteStoreAsync([]).ConfigureAwait(false);
            // The directory store only accepts a CRL whose issuer it holds, so
            // drop the root's CRL into the crl folder directly.
            Directory.CreateDirectory(Path.Combine(issuerDir, "crl"));
            File.WriteAllBytes(
                Path.Combine(issuerDir, "crl", "root.crl"),
                crl.RawData);
            CertificateValidationCore core = NewCore();
            core.Update(
                TrustList(issuerDir),
                new CertificateTrustList
                {
                    TrustedCertificates = [new CertificateIdentifier { RawData = m_rootCa.RawData }]
                },
                null);
            core.RejectUnknownRevocationStatus = strict;
            using CertificateCollection chain = Chain(m_leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(ContainsStatusCode(result, StatusCodes.BadCertificateRevoked), Is.True);
            Assert.That(result.IsSuppressible, Is.False);
        }

        /// <summary>
        /// A store that cannot hold CRLs (InMemory) gives no answer on the
        /// revocation of a chain-supplied intermediate, so the "no valid CRL"
        /// answer of the other store stands in either order. Before the fix the
        /// BadNotSupported of the InMemory store won and the unknown revocation
        /// status was accepted despite RejectUnknownRevocationStatus.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ValidateAsyncChainSuppliedIssuerMixedStoresReportsRevocationUnknownAsync(
            bool inMemoryTrustedStore)
        {
            var rootCrl = new X509CRL(CrlBuilder
                .Create(m_rootCa.SubjectName)
                .CreateForRSA(m_rootCa));
            var inMemory = new CertificateIdentifierCollectionStore(m_telemetry);
            string directory;
            if (inMemoryTrustedStore)
            {
                await inMemory.AddAsync(m_rootCa).ConfigureAwait(false);
                directory = NewTempDir();
            }
            else
            {
                directory = await WriteStoreAsync([m_rootCa], [rootCrl]).ConfigureAwait(false);
            }
            CertificateValidationCore core = NewCoreWithInMemoryStore(inMemory);
            CertificateTrustList inMemoryList = TrustList(kInMemoryStorePath);
            inMemoryList.StoreType = "InMemory";
            core.Update(
                inMemoryTrustedStore ? TrustList(directory) : inMemoryList,
                inMemoryTrustedStore ? inMemoryList : TrustList(directory),
                null);
            core.RejectUnknownRevocationStatus = true;
            using CertificateCollection chain = Chain(m_leafUnderIntermediate, m_intermediateCa);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                ContainsStatusCode(result, StatusCodes.BadCertificateRevocationUnknown), Is.True);
        }

        /// <summary>
        /// A chain whose root allows no intermediate CA (pathLenConstraint 0) but
        /// that runs through one violates the basic constraints (RFC 5280 6.1.4).
        /// Before the fix the platform's InvalidBasicConstraints status was dropped.
        /// </summary>
        [Test]
        public async Task ValidateAsyncPathLengthViolationIsRejectedAsync()
        {
            using Certificate constrainedRoot = CertificateBuilder
                .Create("CN=CVC PathLen0 Root CA, O=OPC Foundation")
                .SetNotBefore(s_rootFrom)
                .SetNotAfter(s_rootTo)
                .SetCAConstraint(0)
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate subCa = CertificateBuilder
                .Create("CN=CVC PathLen0 Sub CA, O=OPC Foundation")
                .SetNotBefore(s_rootFrom)
                .SetNotAfter(s_rootTo)
                .SetCAConstraint(-1)
                .SetIssuer(constrainedRoot)
                .SetRSAKeySize(2048)
                .CreateForRSA();
            using Certificate leaf = CreateLeaf("CN=CVC PathLen0 Leaf", subCa, s_leafFrom, s_leafTo);
            string trustedDir = await WriteStoreAsync([constrainedRoot]).ConfigureAwait(false);
            string issuerDir = await WriteStoreAsync([subCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir, issuerDir);
            using CertificateCollection chain = Chain(leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, (_, _) => true, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.IsSuppressible, Is.False);
        }

        /// <summary>
        /// CertificateValidationOptions.TreatAsInvalid ("never trust the
        /// certificate") on a trust list rejects a certificate or CA found there.
        /// Before the fix the option was never read.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ValidateAsyncTreatAsInvalidRejectsTrustedCertificateAsync(bool issuer)
        {
            string trustedDir = await WriteStoreAsync([issuer ? m_rootCa : m_selfSignedApp])
                .ConfigureAwait(false);
            CertificateValidationCore core = NewCore();
            CertificateTrustList trustList = TrustList(trustedDir);
            trustList.ValidationOptions = CertificateValidationOptions.TreatAsInvalid;
            core.Update(null, trustList, null);
            using CertificateCollection chain = Chain(issuer ? m_leaf : m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, (_, _) => true, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
            Assert.That(result.IsSuppressible, Is.False);
        }

        /// <summary>
        /// TreatAsInvalid set on an individual trust-list entry rejects the
        /// certificate or CA it names even when the store behind the list also
        /// holds it. Before the fix the store hit returned the store's options
        /// only and the entry's flag was ignored.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ValidateAsyncTreatAsInvalidEntryRejectsCertificateAlsoInStoreAsync(bool issuer)
        {
            Certificate trusted = issuer ? m_rootCa : m_selfSignedApp;
            string trustedDir = await WriteStoreAsync([trusted]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore();
            CertificateTrustList trustList = TrustList(trustedDir);
            trustList.TrustedCertificates =
            [
                new CertificateIdentifier
                {
                    RawData = trusted.RawData,
                    ValidationOptions = CertificateValidationOptions.TreatAsInvalid
                }
            ];
            core.Update(null, trustList, null);
            using CertificateCollection chain = Chain(issuer ? m_leaf : m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, (_, _) => true, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
            Assert.That(result.IsSuppressible, Is.False);
        }

        /// <summary>
        /// A certificate or CA the trust list marks TreatAsInvalid is reported as
        /// Bad_CertificateUntrusted (OPC 10000-4 6.1.3 Trust List Check), but the
        /// administrator's decision is final: AutoAcceptUntrustedCertificates must
        /// not accept it the way it accepts an unknown certificate.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ValidateAsyncAutoAcceptDoesNotAcceptTreatAsInvalidAsync(bool issuer)
        {
            string trustedDir = await WriteStoreAsync([issuer ? m_rootCa : m_selfSignedApp])
                .ConfigureAwait(false);
            CertificateValidationCore core = NewCore();
            CertificateTrustList trustList = TrustList(trustedDir);
            trustList.ValidationOptions = CertificateValidationOptions.TreatAsInvalid;
            core.Update(null, trustList, null);
            core.AutoAcceptUntrustedCertificates = true;
            using CertificateCollection chain = Chain(issuer ? m_leaf : m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
            Assert.That(result.IsSuppressible, Is.False);
        }

        [Test]
        public async Task ValidateAsyncAutoAcceptUntrustedReturnsSuccessAsync()
        {
            CertificateValidationCore core = NewCore();
            core.AutoAcceptUntrustedCertificates = true;
            using CertificateCollection chain = Chain(m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ValidateAsyncAcceptErrorCallbackAcceptsUntrustedAsync()
        {
            CertificateValidationCore core = NewCore();
            StatusCode observed = default;
            using CertificateCollection chain = Chain(m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain,
                (_, error) =>
                {
                    observed = error.StatusCode;
                    return true;
                },
                null,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True);
            Assert.That(observed, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
        }

        [Test]
        public async Task ValidateAsyncThrowingAcceptErrorIsRejectedAsync()
        {
            CertificateValidationCore core = NewCore();
            using CertificateCollection chain = Chain(m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain,
                (_, _) => throw new InvalidOperationException("callback failure"),
                null,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadCertificateUntrusted));
            Assert.That(result.IsSuppressible, Is.True);
        }

        [Test]
        [Category("SecurityRegression")]
        public async Task ValidateAsyncUsesValidatedCertificateFastPathAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.UseValidatedCertificates = true;

            using (CertificateCollection first = Chain(m_leaf))
            {
                CertificateValidationResult firstResult = await core.ValidateAsync(
                    first, null, null, CancellationToken.None).ConfigureAwait(false);
                Assert.That(firstResult.IsValid, Is.True);
            }

            using CertificateCollection second = Chain(m_leaf);
            CertificateValidationResult secondResult = await core.ValidateAsync(
                second, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(secondResult.IsValid, Is.True);
            Assert.That(secondResult.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// Cached acceptance cannot suppress subsequent validity errors without the current caller's approval.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [Category("SecurityRegression")]
        public async Task SecurityF37CachedCertificatesStillRequireCurrentValidityAsync(bool expiredIssuer)
        {
            string trustedDir = await WriteStoreAsync(
                [expiredIssuer ? m_expiredRootCa : m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.UseValidatedCertificates = true;
            using CertificateCollection chain = Chain(expiredIssuer ? m_leafUnderExpiredRoot : m_expiredLeaf);

            CertificateValidationResult accepted = await core.ValidateAsync(
                chain, static (_, _) => true, null, CancellationToken.None).ConfigureAwait(false);
            Assert.That(accepted.IsValid, Is.True);

            int callbacks = 0;
            CertificateValidationResult rejected = await core.ValidateAsync(
                chain,
                (_, _) =>
                {
                    callbacks++;
                    return false;
                },
                null,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(rejected.IsValid, Is.False);
            Assert.That(
                ContainsStatusCode(
                    rejected,
                    expiredIssuer
                        ? StatusCodes.BadCertificateIssuerTimeInvalid
                        : StatusCodes.BadCertificateTimeInvalid),
                Is.True);
            Assert.That(callbacks, Is.GreaterThan(0));

            CertificateValidationResult explicitlyAccepted = await core.ValidateAsync(
                chain, static (_, _) => true, null, CancellationToken.None).ConfigureAwait(false);
            Assert.That(explicitlyAccepted.IsValid, Is.True);
        }

        /// <summary>
        /// A currently valid leaf cannot hide an expired issuer behind cached acceptance.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The test issuer has no RSA private key.
        /// </exception>
        [Test]
        [Category("SecurityRegression")]
        public async Task SecurityF37CachedValidLeafDoesNotHideExpiredIssuerAsync()
        {
            // The normal builder clips the leaf lifetime to its issuer, hiding this independent validity boundary.
            using var publicKey = RSA.Create(2048);
            using RSA issuerKey = m_expiredRootCa.GetRSAPrivateKey() ??
                throw new InvalidOperationException("The test issuer requires an RSA private key.");
            var request = new CertificateRequest(
                "CN=CVC Valid Leaf Under Expired Root",
                publicKey,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature |
                X509KeyUsageFlags.KeyEncipherment |
                X509KeyUsageFlags.DataEncipherment,
                true));
            request.CertificateExtensions.Add(m_expiredRootCa.BuildAuthorityKeyIdentifier());
            using X509Certificate2 nativeLeaf = request.Create(
                m_expiredRootCa.SubjectName,
                X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                s_leafFrom,
                s_leafTo,
                Guid.NewGuid().ToByteArray());
            using var leaf = Certificate.FromRawData(nativeLeaf.RawData);
            DateTime now = DateTime.UtcNow;
            Assert.That(leaf.NotBefore.ToUniversalTime(), Is.LessThan(now));
            Assert.That(leaf.NotAfter.ToUniversalTime(), Is.GreaterThan(now));
            Assert.That(m_expiredRootCa.NotAfter.ToUniversalTime(), Is.LessThan(now));
            string trustedDir = await WriteStoreAsync([m_expiredRootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.UseValidatedCertificates = true;
            using CertificateCollection chain = Chain(leaf);

            CertificateValidationResult accepted = await core.ValidateAsync(
                chain, static (_, _) => true, null, CancellationToken.None).ConfigureAwait(false);
            Assert.That(accepted.IsValid, Is.True);

            CertificateValidationResult rejected = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);
            Assert.That(rejected.IsValid, Is.False);
            Assert.That(ContainsStatusCode(rejected, StatusCodes.BadCertificateIssuerTimeInvalid), Is.True);
        }

        /// <summary>
        /// Explicit acceptance cannot turn a future-dated certificate into continuing cached authority.
        /// </summary>
        [Test]
        [Category("SecurityRegression")]
        public async Task SecurityF37CachedFutureCertificateStillRequiresNotBeforeAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.UseValidatedCertificates = true;
            using CertificateCollection chain = Chain(m_notYetValidLeaf);

            CertificateValidationResult accepted = await core.ValidateAsync(
                chain, static (_, _) => true, null, CancellationToken.None).ConfigureAwait(false);
            Assert.That(accepted.IsValid, Is.True);

            CertificateValidationResult rejected = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);
            Assert.That(rejected.IsValid, Is.False);
            Assert.That(ContainsStatusCode(rejected, StatusCodes.BadCertificateTimeInvalid), Is.True);
        }

        /// <summary>
        /// Cached chain trust cannot replace validation against the current destination hostname.
        /// </summary>
        [Test]
        [Category("SecurityRegression")]
        public async Task SecurityF37CachedTrustDoesNotSkipEndpointHostnameAsync()
        {
            string trustedDir = await WriteStoreAsync([m_selfSignedApp]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.UseValidatedCertificates = true;
            using CertificateCollection chain = Chain(m_selfSignedApp);
            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);
            Assert.That(result.IsValid, Is.True);

            ConfiguredEndpoint endpoint = CreateEndpoint("opc.tcp://wrong-host.example:4840", "urn:wrong-host");
            ServiceResultException error = Assert.Throws<ServiceResultException>(
                () => core.ValidateDomains(m_selfSignedApp, endpoint, serverValidation: false, null));
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadCertificateHostNameInvalid));

            int callbacks = 0;
            core.ValidateDomains(m_selfSignedApp, endpoint, serverValidation: false, (_, failure) =>
            {
                callbacks++;
                Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadCertificateHostNameInvalid));
                return true;
            });
            Assert.That(callbacks, Is.EqualTo(1));
        }

        [Test]
        [Category("SecurityRegression")]
        public async Task ValidatedCertificateFastPathDoesNotSkipRevocationAsync()
        {
            // Regression: the UseValidatedCertificates fast path must never
            // bypass the CRL check. A certificate cached as valid that is
            // subsequently revoked (e.g. by a freshly pushed CRL) must fail
            // its next validation with BadCertificateRevoked, not be waved
            // through on the cached thumbprint.
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            core.UseValidatedCertificates = true;

            using (CertificateCollection first = Chain(m_leaf))
            {
                CertificateValidationResult firstResult = await core.ValidateAsync(
                    first, null, null, CancellationToken.None).ConfigureAwait(false);
                Assert.That(firstResult.IsValid, Is.True, "pre-revocation validation must succeed");
            }

            // Revoke the leaf with a CRL issued by the trusted root and add
            // it to the trusted store the core validates against.
            using var revoked = new CertificateCollection { m_leaf };
            X509CRL crl = DefaultCertificateIssuer.Instance.RevokeCertificates(
                m_rootCa,
                null!,
                revoked);
            using (var store = new DirectoryCertificateStore(m_telemetry))
            {
                store.Open(trustedDir, noPrivateKeys: true);
                await store.AddCRLAsync(crl).ConfigureAwait(false);
            }

            using CertificateCollection second = Chain(m_leaf);
            CertificateValidationResult secondResult = await core.ValidateAsync(
                second, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(secondResult.IsValid, Is.False, "revoked certificate must not validate");
            Assert.That(secondResult.StatusCode, Is.EqualTo(StatusCodes.BadCertificateRevoked));
        }

        [Test]
        public async Task GetIssuersAsyncWithTrustedRootReturnsTrueAsync()
        {
            string trustedDir = await WriteStoreAsync([m_rootCa]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            var issuers = new List<CertificateIssuerReference>();

            using var leaf = Certificate.FromRawData(m_leaf.RawData);
            bool trusted = await core.GetIssuersAsync(leaf, issuers, CancellationToken.None).ConfigureAwait(false);

            try
            {
                Assert.That(trusted, Is.True);
                Assert.That(issuers, Has.Count.EqualTo(1));
                Assert.That(issuers[0].Certificate.Subject, Is.EqualTo(m_rootCa.Subject));
            }
            finally
            {
                foreach (CertificateIssuerReference issuer in issuers)
                {
                    issuer.Certificate.Dispose();
                }
            }
        }

        [Test]
        public async Task GetIssuersAsyncWithSelfSignedReturnsFalseAsync()
        {
            CertificateValidationCore core = NewCore();
            var issuers = new List<CertificateIssuerReference>();

            using var app = Certificate.FromRawData(m_selfSignedApp.RawData);
            bool trusted = await core.GetIssuersAsync(app, issuers, CancellationToken.None).ConfigureAwait(false);

            Assert.That(trusted, Is.False);
            Assert.That(issuers, Is.Empty);
        }

        [Test]
        public void ValidateDomainsMismatchThrowsBadCertificateHostNameInvalid()
        {
            CertificateValidationCore core = NewCore();
            ConfiguredEndpoint endpoint = CreateEndpoint(
                "opc.tcp://cvc-mismatch-host.invalid:4840", "urn:cvc:test:server");

            Assert.That(
                () => core.ValidateDomains(m_leaf, endpoint, serverValidation: false, null),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadCertificateHostNameInvalid));
        }

        [Test]
        public void ValidateDomainsAcceptErrorSuppressesHostNameError()
        {
            CertificateValidationCore core = NewCore();
            ConfiguredEndpoint endpoint = CreateEndpoint(
                "opc.tcp://cvc-mismatch-host.invalid:4840", "urn:cvc:test:server");
            StatusCode observed = default;

            Assert.That(
                () => core.ValidateDomains(
                    m_leaf,
                    endpoint,
                    serverValidation: false,
                    (_, error) =>
                    {
                        observed = error.StatusCode;
                        return true;
                    }),
                Throws.Nothing);

            Assert.That(observed, Is.EqualTo(StatusCodes.BadCertificateHostNameInvalid));
        }

        [Test]
        public void ValidateApplicationUriMissingUriThrowsBadCertificateUriInvalid()
        {
            CertificateValidationCore core = NewCore();
            ConfiguredEndpoint endpoint = CreateEndpoint(
                "opc.tcp://cvc-host:4840", "urn:cvc:test:server:appuri");

            Assert.That(
                () => core.ValidateApplicationUri(m_leaf, endpoint, null),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadCertificateUriInvalid));
        }

        [Test]
        public void ValidateApplicationUriAcceptErrorSuppressesUriError()
        {
            CertificateValidationCore core = NewCore();
            ConfiguredEndpoint endpoint = CreateEndpoint(
                "opc.tcp://cvc-host:4840", "urn:cvc:test:server:appuri");
            StatusCode observed = default;

            Assert.That(
                () => core.ValidateApplicationUri(
                    m_leaf,
                    endpoint,
                    (_, error) =>
                    {
                        observed = error.StatusCode;
                        return true;
                    }),
                Throws.Nothing);

            Assert.That(observed, Is.EqualTo(StatusCodes.BadCertificateUriInvalid));
        }

        [Test]
        public void PropertySettersRoundTripValues()
        {
            CertificateValidationCore core = NewCore();

            core.AutoAcceptUntrustedCertificates = true;
            core.RejectSHA1SignedCertificates = false;
            core.RejectUnknownRevocationStatus = true;
            core.MinimumCertificateKeySize = 3072;
            core.UseValidatedCertificates = true;

            Assert.That(core.AutoAcceptUntrustedCertificates, Is.True);
            Assert.That(core.RejectSHA1SignedCertificates, Is.False);
            Assert.That(core.RejectUnknownRevocationStatus, Is.True);
            Assert.That(core.MinimumCertificateKeySize, Is.EqualTo((ushort)3072));
            Assert.That(core.UseValidatedCertificates, Is.True);
        }

        [Test]
        public async Task ValidateAsyncEcdsaTrustedLeafReturnsSuccessAsync()
        {
            string trustedDir = await WriteStoreAsync([m_ecdsaTrustedLeaf]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_ecdsaTrustedLeaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ValidateAsyncEcdsaWeakHashReturnsBadCertificatePolicyCheckFailedAsync()
        {
            string trustedDir = await WriteStoreAsync([m_ecdsaWeakHashLeaf]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_ecdsaWeakHashLeaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                result.StatusCode, Is.EqualTo(StatusCodes.BadCertificatePolicyCheckFailed));
            Assert.That(result.IsSuppressible, Is.True);
        }

        [Test]
        public async Task ValidateAsyncEcdsaWithoutDigitalSignatureReturnsUseNotAllowedAsync()
        {
            string trustedDir = await WriteStoreAsync([m_ecdsaNoDigitalSignatureLeaf]).ConfigureAwait(false);
            CertificateValidationCore core = NewCore(trustedDir);
            using CertificateCollection chain = Chain(m_ecdsaNoDigitalSignatureLeaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                ContainsStatusCode(result, StatusCodes.BadCertificateUseNotAllowed), Is.True);
            Assert.That(result.IsSuppressible, Is.True);
        }

        /// <summary>
        /// A peer named by the trust list's own TrustedCertificates element - the
        /// &lt;TrustedCertificates&gt; configuration list, or
        /// SecurityConfiguration.AddTrustedPeer - is trusted even though the
        /// store behind the trust list is empty. Before the fix that list never
        /// reached the validator and such a peer was rejected with
        /// BadCertificateUntrusted.
        /// </summary>
        [Test]
        public async Task ValidateAsyncTrustsCertificateListedOnTrustListOnlyAsync()
        {
            CertificateValidationCore core = NewCore();
            core.Update(null, TrustListWith(NewTempDir(), m_selfSignedApp), null);
            using CertificateCollection chain = Chain(m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True);
        }

        /// <summary>
        /// The same for a CA: a leaf issued by an authority listed only on the
        /// trust list chains to it.
        /// </summary>
        [Test]
        public async Task ValidateAsyncTrustsLeafOfIssuerListedOnTrustListOnlyAsync()
        {
            CertificateValidationCore core = NewCore();
            core.Update(null, TrustListWith(NewTempDir(), m_rootCa), null);
            using CertificateCollection chain = Chain(m_leaf);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.True);
        }

        /// <summary>
        /// A certificate the trust list does not name is still untrusted, so the
        /// list is consulted rather than trusted wholesale.
        /// </summary>
        [Test]
        public async Task ValidateAsyncRejectsCertificateMissingFromTrustListAsync()
        {
            CertificateValidationCore core = NewCore();
            core.Update(null, TrustListWith(NewTempDir(), m_rootCa), null);
            using CertificateCollection chain = Chain(m_selfSignedApp);

            CertificateValidationResult result = await core.ValidateAsync(
                chain, null, null, CancellationToken.None).ConfigureAwait(false);

            Assert.That(result.IsValid, Is.False);
            Assert.That(
                ContainsStatusCode(result, StatusCodes.BadCertificateUntrusted), Is.True);
        }

        [TestCase(0, false)]
        [TestCase(0, true)]
        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(3, false)]
        public async Task NativeCertificateCopiesAreReleasedAsync(int failOnCopy, bool expired)
        {
            var nativeCopies = new List<X509Certificate2>();
            int copyAttempts = 0;
            var copyFailure = new CryptographicException("Controlled native certificate copy failure.");
            using var core = new CertificateValidationCore(
                m_telemetry,
                openStore: static _ => null,
                copyNativeCertificate: certificate =>
                {
                    copyAttempts++;
                    if (copyAttempts == failOnCopy)
                    {
                        throw copyFailure;
                    }
                    X509Certificate2 copy = certificate.AsX509Certificate2();
                    nativeCopies.Add(copy);
                    return copy;
                });
            core.Update(null, new CertificateTrustList
            {
                TrustedCertificates = [new CertificateIdentifier { RawData = m_rootCa.RawData }]
            }, null);
            using CertificateCollection chain = expired
                ? Chain(m_expiredLeaf)
                : Chain(m_leafUnderIntermediate, m_intermediateCa);
            try
            {
                if (failOnCopy == 0)
                {
                    CertificateValidationResult result = await core.ValidateAsync(
                        chain, null, null, CancellationToken.None).ConfigureAwait(false);
                    Assert.That(result.IsValid, Is.EqualTo(!expired));
                    if (expired)
                    {
                        Assert.That(
                            ContainsStatusCode(result, StatusCodes.BadCertificateTimeInvalid), Is.True);
                    }
                }
                else
                {
                    CryptographicException exception = await Assert.ThrowsAsync<CryptographicException>(
                        async () => await core.ValidateAsync(
                            chain, null, null, CancellationToken.None).ConfigureAwait(false));
                    Assert.That(exception, Is.SameAs(copyFailure));
                }
                int expectedAttempts = failOnCopy == 0 ? expired ? 2 : 3 : failOnCopy;
                Assert.That(copyAttempts, Is.EqualTo(expectedAttempts));
                Assert.That(nativeCopies, Has.Count.EqualTo(
                    failOnCopy == 0 ? expectedAttempts : expectedAttempts - 1));
                foreach (X509Certificate2 copy in nativeCopies)
                {
                    Assert.That(copy.Handle, Is.EqualTo(IntPtr.Zero));
                }
                using RSA sourceKey = m_rootCa.GetRSAPublicKey()!;
                Assert.That(sourceKey!.KeySize, Is.EqualTo(2048));
            }
            finally
            {
                foreach (X509Certificate2 copy in nativeCopies)
                {
                    copy.Dispose();
                }
            }
        }

        [Test]
        public async Task NativeIssuerCopiesAreReleasedWhenChainBuildThrows()
        {
            var nativeCopies = new List<X509Certificate2>();
            bool issuerCopiesWereLive = false;
            using var core = new CertificateValidationCore(
                m_telemetry,
                openStore: static _ => null,
                copyNativeCertificate: certificate =>
                {
                    X509Certificate2 copy = certificate.AsX509Certificate2();
                    nativeCopies.Add(copy);
                    if (nativeCopies.Count == 3)
                    {
                        issuerCopiesWereLive =
                            nativeCopies[0].Handle != IntPtr.Zero &&
                            nativeCopies[1].Handle != IntPtr.Zero;
                        copy.Dispose();
                    }
                    return copy;
                });
            core.Update(null, new CertificateTrustList
            {
                TrustedCertificates = [new CertificateIdentifier { RawData = m_rootCa.RawData }]
            }, null);
            using CertificateCollection chain = Chain(m_leafUnderIntermediate, m_intermediateCa);
            try
            {
                ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(
                    async () => await core.ValidateAsync(
                        chain, null, null, CancellationToken.None).ConfigureAwait(false));
                Assert.That(exception.ParamName, Is.EqualTo("certificate"));
                Assert.That(issuerCopiesWereLive, Is.True);
                Assert.That(nativeCopies, Has.Count.EqualTo(3));
                foreach (X509Certificate2 copy in nativeCopies)
                {
                    Assert.That(copy.Handle, Is.EqualTo(IntPtr.Zero));
                }
                using RSA issuerKey = m_intermediateCa.GetRSAPublicKey()!;
                Assert.That(issuerKey!.KeySize, Is.EqualTo(2048));
                using RSA leafKey = m_leafUnderIntermediate.GetRSAPublicKey()!;
                Assert.That(leafKey!.KeySize, Is.EqualTo(2048));
            }
            finally
            {
                foreach (X509Certificate2 copy in nativeCopies)
                {
                    copy.Dispose();
                }
            }
        }

        /// <summary>
        /// A trust list whose store is empty and whose TrustedCertificates names
        /// the given certificates, which is the shape the configuration file
        /// produces for &lt;TrustedCertificates&gt;.
        /// </summary>
        private static CertificateTrustList TrustListWith(
            string dir,
            params Certificate[] trusted)
        {
            CertificateTrustList trustList = TrustList(dir);

            foreach (Certificate certificate in trusted)
            {
                trustList.TrustedCertificates = trustList.TrustedCertificates.AddItem(
                    new CertificateIdentifier { RawData = certificate.RawData });
            }

            return trustList;
        }

        private static Certificate CreateLeaf(
            string subjectName, Certificate issuer, DateTime notBefore, DateTime notAfter)
        {
            return CertificateBuilder
                .Create(subjectName)
                .SetNotBefore(notBefore)
                .SetNotAfter(notAfter)
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static ConfiguredEndpoint CreateEndpoint(string endpointUrl, string applicationUri)
        {
            var description = new EndpointDescription
            {
                EndpointUrl = endpointUrl,
                Server = new ApplicationDescription { ApplicationUri = applicationUri }
            };
            return new ConfiguredEndpoint(null!, description);
        }

        private static CertificateCollection Chain(params Certificate[] certificates)
        {
            var chain = new CertificateCollection();
            foreach (Certificate certificate in certificates)
            {
                chain.Add(certificate);
            }
            return chain;
        }

        private static bool ContainsStatusCode(CertificateValidationResult result, StatusCode code)
        {
            foreach (ServiceResult error in result.Errors)
            {
                ServiceResult current = error;
                while (current != null)
                {
                    if (current.StatusCode == code)
                    {
                        return true;
                    }
                    current = current.InnerResult!;
                }
            }
            return false;
        }

        /// <summary>
        /// A core that trusts <paramref name="root"/>. With <paramref name="engineFindsNoIssuer"/>
        /// the platform chain engine gets an unrelated certificate in place of the root, so it
        /// reports a partial chain like the one of macOS does for a broken signature.
        /// </summary>
        private CertificateValidationCore NewCoreTrusting(Certificate root, bool engineFindsNoIssuer)
        {
            return NewCoreTrusting(root, engineFindsNoIssuer ? m_selfSignedApp : root);
        }

        /// <summary>
        /// A core that trusts <paramref name="root"/>, but gives the platform chain engine
        /// <paramref name="engineRoot"/> in its place.
        /// </summary>
        private CertificateValidationCore NewCoreTrusting(Certificate root, Certificate engineRoot)
        {
            string thumbprint = root.Thumbprint;
            var core = new CertificateValidationCore(
                m_telemetry,
                static _ => null,
                certificate => certificate.Thumbprint == thumbprint
                    ? engineRoot.AsX509Certificate2()
                    : certificate.AsX509Certificate2(),
                TimeProvider.System);
            m_cores.Add(core);
            core.Update(null, new CertificateTrustList
            {
                TrustedCertificates = [new CertificateIdentifier { RawData = root.RawData }]
            }, null);
            return core;
        }

        private static Certificate CreateRoot(bool ecdsa)
        {
            ICertificateBuilder builder = CertificateBuilder
                .Create("CN=CVC Signature Root CA, O=OPC Foundation")
                .SetNotBefore(s_rootFrom)
                .SetNotAfter(s_rootTo)
                .SetCAConstraint(-1);
            return ecdsa
                ? builder.SetECCurve(ECCurve.NamedCurves.nistP256).CreateForECDsa()
                : builder.SetRSAKeySize(2048).CreateForRSA();
        }

        /// <summary>
        /// Roots with the same key differ only in the end of their validity. With
        /// <paramref name="missingSerialNumber"/> the certificate names a predecessor as its signer.
        /// </summary>
        private static Certificate CreateRootWithKey(
            RSA key,
            DateTime notAfter,
            bool withKeyIdentifier = true,
            byte[]? missingSerialNumber = null)
        {
            var name = new X500DistinguishedName("CN=CVC Reissued Root CA");
            var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            if (withKeyIdentifier)
            {
                request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            }
            if (missingSerialNumber != null)
            {
                request.CertificateExtensions.Add(
                    new X509AuthorityKeyIdentifierExtension(null!, name, missingSerialNumber));
            }
            using X509Certificate2 publicOnly = request.Create(
                name,
                X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1),
                s_rootFrom,
                notAfter,
                [1, 2, 3, 4]);
            return Certificate.From(publicOnly.CopyWithPrivateKey(key));
        }

        private static Certificate CreateSignedBy(Certificate issuer, bool ecdsa)
        {
            ICertificateBuilder builder = CertificateBuilder
                .Create("CN=CVC Signature Leaf")
                .SetNotBefore(s_leafFrom)
                .SetNotAfter(s_leafTo);
            return ecdsa
                ? builder.SetIssuer(issuer).SetECCurve(ECCurve.NamedCurves.nistP256).CreateForECDsa()
                : builder.SetIssuer(issuer).SetRSAKeySize(2048).CreateForRSA();
        }

        /// <summary>
        /// A certificate that names its signer by the given identifiers only.
        /// </summary>
        private static Certificate CreateSignedBy(
            Certificate issuer,
            byte[]? keyIdentifier,
            X500DistinguishedName? authorityIssuer,
            byte[] authoritySerialNumber)
        {
            return CertificateBuilder
                .Create("CN=CVC Signature Leaf")
                .SetNotBefore(s_leafFrom)
                .SetNotAfter(s_leafTo)
                .AddExtension(new X509AuthorityKeyIdentifierExtension(
                    keyIdentifier!, authorityIssuer!, authoritySerialNumber))
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        private static Certificate CreateIntermediate(Certificate issuer, byte[] serialNumber)
        {
            return CertificateBuilder
                .Create("CN=CVC Same Name CA")
                .SetSerialNumber(serialNumber)
                .SetNotBefore(s_rootFrom)
                .SetNotAfter(s_rootTo)
                .SetCAConstraint(0)
                .SetIssuer(issuer)
                .SetRSAKeySize(2048)
                .CreateForRSA();
        }

        /// <summary>
        /// A certificate signed by <paramref name="issuer"/> whose signature either has a negative
        /// integer or is not an encoded ECDSA signature at all.
        /// </summary>
        private static Certificate CreateMalformedECDsaSignature(Certificate issuer, bool negative)
        {
            while (true)
            {
                using Certificate valid = CreateSignedBy(issuer, ecdsa: true);
                byte[]? malformed = negative
                    ? WithNegativeInteger(valid.RawData)
                    : WithSignature(new X509Signature(valid.RawData), [0xFF, 0xFF, 0xFF]);
                if (malformed != null)
                {
                    return Certificate.FromRawData(malformed);
                }
            }
        }

        /// <summary>
        /// A copy of a certificate or revocation list whose ECDSA signature has a negative r, because
        /// the leading zero is missing. Null if r has none, as in half of all signatures, or if the
        /// rest is not the shortest encoding of an integer.
        /// </summary>
        private static byte[]? WithNegativeInteger(byte[] signed)
        {
            var parts = new X509Signature(signed);
            AsnReader reader = new AsnReader(parts.Signature, AsnEncodingRules.DER).ReadSequence();
            byte[] r = reader.ReadIntegerBytes().ToArray();
            if (r[0] != 0 || (r[1] & 0x80) == 0 || (r[1] == 0xFF && (r[2] & 0x80) != 0))
            {
                return null;
            }
            var signature = new AsnWriter(AsnEncodingRules.DER);
            signature.PushSequence();
            signature.WriteInteger(r.AsSpan(1));
            signature.WriteEncodedValue(reader.ReadEncodedValue().Span);
            signature.PopSequence();
            return WithSignature(parts, signature.Encode());
        }

        private static byte[] WithSignature(X509Signature parts, byte[] signature)
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            writer.PushSequence();
            writer.WriteEncodedValue(parts.Tbs);
            writer.PushSequence();
            writer.WriteObjectIdentifier(parts.SignatureAlgorithm);
            writer.PopSequence();
            writer.WriteBitString(signature);
            writer.PopSequence();
            return writer.Encode();
        }

        /// <summary>
        /// A copy whose signature, at the end of the DER encoding, is changed.
        /// </summary>
        private static Certificate BreakSignature(Certificate certificate)
        {
            byte[] der = [.. certificate.RawData];
            der[^5] ^= 0xFF;
            return Certificate.FromRawData(der);
        }

        private CertificateValidationCore NewCore()
        {
            var core = new CertificateValidationCore(m_telemetry);
            m_cores.Add(core);
            return core;
        }

        /// <summary>
        /// A core that opens <paramref name="inMemory"/> for the store path
        /// <see cref="kInMemoryStorePath"/> and every other store as usual. The
        /// core owns and disposes the in-memory store.
        /// </summary>
        private CertificateValidationCore NewCoreWithInMemoryStore(ICertificateStore inMemory)
        {
            ITelemetryContext telemetry = m_telemetry;
            var core = new CertificateValidationCore(
                telemetry,
                identifier => identifier.StorePath == kInMemoryStorePath
                    ? inMemory
                    : identifier.OpenStore(telemetry));
            m_cores.Add(core);
            return core;
        }

        private CertificateValidationCore NewCore(string trustedDir, string? issuerDir = null)
        {
            CertificateValidationCore core = NewCore();
            core.Update(
                issuerDir == null ? null : TrustList(issuerDir),
                trustedDir == null ? null : TrustList(trustedDir),
                null);
            return core;
        }

        private static CertificateTrustList TrustList(string dir)
        {
            return new CertificateTrustList
            {
                StoreType = CertificateStoreType.Directory,
                StorePath = dir
            };
        }

        private string NewTempDir()
        {
            string dir = Path.Combine(
                Path.GetTempPath(),
                "opcua-cvc-" + Guid.NewGuid().ToString("N")[..12]);
            Directory.CreateDirectory(dir);
            m_tempDirs.Add(dir);
            return dir;
        }

        private async Task<string> WriteStoreAsync(
            IEnumerable<Certificate> certificates,
            IEnumerable<X509CRL>? crls = null)
        {
            string dir = NewTempDir();
            using var store = new DirectoryCertificateStore(m_telemetry);
            store.Open(dir, noPrivateKeys: true);
            foreach (Certificate certificate in certificates)
            {
                await store.AddAsync(certificate).ConfigureAwait(false);
            }
            if (crls != null)
            {
                foreach (X509CRL crl in crls)
                {
                    await store.AddCRLAsync(crl).ConfigureAwait(false);
                }
            }
            return dir;
        }
    }
}
