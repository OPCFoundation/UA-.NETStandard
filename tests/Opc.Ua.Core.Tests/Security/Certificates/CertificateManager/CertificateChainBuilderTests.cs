// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
#if NETFRAMEWORK
using System.Threading;
using System.Threading.Tasks;
#endif
using NUnit.Framework;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Core.Tests.Security.Certificates
{
    /// <summary>
    /// The offline chain of <see cref="CertificateChainBuilder"/> has the result, status
    /// and elements of <see cref="X509Chain.Build(X509Certificate2)"/>.
    /// </summary>
    [TestFixture]
    [Category("CertificateValidationCore")]
    public sealed class CertificateChainBuilderTests
    {
        private const string kServerAuthentication = "1.3.6.1.5.5.7.3.1";

        [TestCase("Complete")]
        [TestCase("SelfSigned")]
        [TestCase("MissingIssuer")]
        [TestCase("MissingRoot")]
        [TestCase("ExpiredLeaf")]
        [TestCase("ExpiredIssuer")]
        [TestCase("BrokenSignature")]
        [TestCase("PathLengthExceeded")]
        [TestCase("IssuerIsNoCa")]
        [TestCase("UnknownCriticalExtension")]
        [TestCase("NameConstraintViolated")]
        [TestCase("ClientUsageOnly")]
        public void OfflineChainEqualsPlatformChain(string scenario)
        {
            using var pki = new Pki(scenario);
            foreach (X509VerificationFlags flags in new[]
            {
                X509VerificationFlags.NoFlag,
                X509VerificationFlags.AllowUnknownCertificateAuthority,
                X509VerificationFlags.IgnoreNotTimeValid
            })
            {
                foreach (bool serverUsage in new[] { false, true })
                {
                    using var expected = new X509Chain { ChainPolicy = CreatePolicy(pki, flags, serverUsage) };
                    bool expectedResult = expected.Build(pki.Leaf);

                    using X509Chain actual = CertificateChainBuilder.Build(
                        pki.Leaf, CreatePolicy(pki, flags, serverUsage), allowDownload: false, out bool result);

                    string context = $"{scenario}, {flags}, serverUsage={serverUsage}";
                    TestContext.Out.WriteLine($"{context}: {expectedResult} {Describe(expected)}");
                    Assert.That(result, Is.EqualTo(expectedResult), context);
                    Assert.That(Describe(actual), Is.EqualTo(Describe(expected)), context);
                }
            }
        }

        [Test]
        public void RevocationCheckIsRejected()
        {
            using var pki = new Pki("Complete");
            var policy = new X509ChainPolicy { RevocationMode = X509RevocationMode.Offline };

            Assert.That(
                () => CertificateChainBuilder.Build(pki.Leaf, policy, allowDownload: false, out _),
                Throws.ArgumentException);
        }

        [Test]
        public void DisposedCertificatesAreRejected()
        {
            using var pki = new Pki("Complete");
            X509ChainPolicy policy = CreatePolicy(pki, X509VerificationFlags.NoFlag, false);
            pki.Leaf.Dispose();

            Assert.That(
                () => CertificateChainBuilder.Build(pki.Leaf, policy, allowDownload: false, out _),
                Throws.InstanceOf<ArgumentException>());
        }

#if NETFRAMEWORK
        /// <summary>
        /// A certificate that is disposed while the chain is built either still
        /// contributes to the chain or is rejected.
        /// </summary>
        [Test]
        public async Task ConcurrentDisposeDoesNotAffectNativeCallsAsync()
        {
            using var pki = new Pki("Complete");
            byte[] leaf = pki.Leaf.RawData;
            byte[][] issuers = [.. pki.Issuers.Select(i => i.RawData)];

            for (int ii = 0; ii < 500; ii++)
            {
                using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(leaf);
                var policy = new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck };
                foreach (byte[] issuer in issuers)
                {
                    policy.ExtraStore.Add(X509CertificateLoader.LoadCertificate(issuer));
                }
                using var start = new Barrier(2);
                int delay = ii % 50 * 20;
                Task dispose = Task.Run(() =>
                {
                    start.SignalAndWait();
                    Thread.SpinWait(delay);
                    certificate.Dispose();
                    foreach (X509Certificate2 extra in policy.ExtraStore)
                    {
                        extra.Dispose();
                    }
                });

                start.SignalAndWait();
                try
                {
                    using X509Chain chain = CertificateChainBuilder.Build(
                        certificate, policy, allowDownload: false, out _);
                    Assert.That(chain.ChainElements, Is.Not.Empty);
                }
                catch (ArgumentException)
                {
                    // disposed before it was read
                }
                finally
                {
                    await dispose.ConfigureAwait(false);
                }
            }
        }
#endif

        private static X509ChainPolicy CreatePolicy(Pki pki, X509VerificationFlags flags, bool serverUsage)
        {
            var policy = new X509ChainPolicy
            {
                RevocationMode = X509RevocationMode.NoCheck,
                VerificationFlags = flags,
                VerificationTime = DateTime.UtcNow
            };
            if (serverUsage)
            {
                policy.ApplicationPolicy.Add(new Oid(kServerAuthentication));
            }
            foreach (X509Certificate2 issuer in pki.Issuers)
            {
                policy.ExtraStore.Add(issuer);
            }
            return policy;
        }

        private static string Describe(X509Chain chain)
        {
            return string.Join(",", chain.ChainStatus.Select(s => s.Status)) +
                " | " +
                string.Join(
                    " <- ",
                    chain.ChainElements.Cast<X509ChainElement>().Select(e =>
                        e.Certificate.Thumbprint +
                    ":" +
                        string.Join(",", e.ChainElementStatus.Select(s => s.Status))));
        }

        /// <summary>
        /// A root, an intermediate and a leaf, of which one has the defect of the scenario.
        /// </summary>
        private sealed class Pki : IDisposable
        {
            public Pki(string scenario)
            {
                DateTime now = DateTime.UtcNow;
                DateTime from = now.AddYears(-3);

                ICertificateBuilder rootBuilder = Create("Root", from, now.AddYears(3))
                    .SetCAConstraint(scenario == "PathLengthExceeded" ? 0 : -1);
                using Certificate root = rootBuilder.SetRSAKeySize(2048).CreateForRSA();

                ICertificateBuilder caBuilder = Create(
                    "Issuer", from, scenario == "ExpiredIssuer" ? now.AddDays(-1) : now.AddYears(2));
                if (scenario != "IssuerIsNoCa")
                {
                    caBuilder = caBuilder.SetCAConstraint();
                }
                if (scenario == "NameConstraintViolated")
                {
                    // permittedSubtrees { dNSName "permitted.test" }
                    byte[] name = System.Text.Encoding.ASCII.GetBytes("permitted.test");
                    byte[] der =
                    [
                        0x30, (byte)(name.Length + 6), 0xA0, (byte)(name.Length + 4),
                        0x30, (byte)(name.Length + 2), 0x82, (byte)name.Length, .. name
                    ];
                    caBuilder = caBuilder.AddExtension(new X509Extension("2.5.29.30", der, true));
                }
                using Certificate ca = caBuilder.SetIssuer(root).SetRSAKeySize(2048).CreateForRSA();

                ICertificateBuilder leafBuilder = Create(
                    "Leaf", from, scenario == "ExpiredLeaf" ? now.AddDays(-2) : now.AddYears(1))
                    .AddExtension(new X509SubjectAltNameExtension("urn:localhost:Leaf", ["other.test"]));
                if (scenario == "UnknownCriticalExtension")
                {
                    leafBuilder = leafBuilder.AddExtension(
                        new X509Extension("1.3.6.1.4.1.99999.1", [0x05, 0x00], true));
                }
                if (scenario == "ClientUsageOnly")
                {
                    leafBuilder = leafBuilder.AddExtension(
                        new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], true));
                }
                using Certificate leaf = scenario == "SelfSigned"
                    ? leafBuilder.SetRSAKeySize(2048).CreateForRSA()
                    : leafBuilder.SetIssuer(ca).SetRSAKeySize(2048).CreateForRSA();

                byte[] raw = leaf.RawData;
                if (scenario == "BrokenSignature")
                {
                    raw = (byte[])raw.Clone();
                    raw[^1] ^= 0x01;
                }
                Leaf = X509CertificateLoader.LoadCertificate(raw);
                if (scenario is not ("SelfSigned" or "MissingIssuer"))
                {
                    Issuers.Add(X509CertificateLoader.LoadCertificate(ca.RawData));
                    if (scenario != "MissingRoot")
                    {
                        Issuers.Add(X509CertificateLoader.LoadCertificate(root.RawData));
                    }
                }
            }

            public X509Certificate2 Leaf { get; }

            public List<X509Certificate2> Issuers { get; } = [];

            public void Dispose()
            {
                Leaf.Dispose();
                foreach (X509Certificate2 issuer in Issuers)
                {
                    issuer.Dispose();
                }
            }

            private static ICertificateBuilder Create(string name, DateTime from, DateTime to)
            {
                return CertificateBuilder.Create($"CN={name}, O={Guid.NewGuid():N}")
                    .SetNotBefore(from)
                    .SetNotAfter(to);
            }
        }
    }
}
