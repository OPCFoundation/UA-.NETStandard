// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Reflection;
using NUnit.Framework;
#if OPCUA_CRYPTOTRACE
using System;
using System.IO;
using Opc.Ua.Bindings;
#endif

namespace Opc.Ua.Core.Tests.Security.Crypto
{
    /// <summary>
    /// Covers the interoperability trace of the secure channel key material.
    /// </summary>
    /// <remarks>
    /// The property that matters in a normal build is absence: the code that
    /// formats and prints secrets must not be in the assembly. The remaining
    /// tests only compile and run in a build with <c>-p:OpcUaCryptoTrace=true</c>.
    /// </remarks>
    [TestFixture]
    [Category("Security")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class CryptoTraceTests
    {
        [Test]
        public void ThePrintingCodeIsOnlyPresentInATraceBuild()
        {
            const BindingFlags flags =
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            bool hasWriter = typeof(CryptoTrace).GetProperty("Writer", flags) != null;
            bool hasFormatter = typeof(CryptoTrace).GetMethod("FormatMessage", flags) != null;

#if OPCUA_CRYPTOTRACE
            Assert.Multiple(() =>
            {
                Assert.That(hasWriter, Is.True);
                Assert.That(hasFormatter, Is.True);
            });
#else
            Assert.Multiple(() =>
            {
                Assert.That(hasWriter, Is.False);
                Assert.That(hasFormatter, Is.False);
            });
#endif
        }

#if OPCUA_CRYPTOTRACE
        private StringWriter m_output = null!;
        private bool m_writeToConsole;
        private bool m_fullValues;
        private bool m_enabled;
        private int m_messagesPerToken;
        private TextWriter? m_writer;

        [SetUp]
        public void SetUp()
        {
            m_writeToConsole = CryptoTrace.WriteToConsole;
            m_fullValues = CryptoTrace.FullValues;
            m_enabled = CryptoTrace.Enabled;
            m_messagesPerToken = CryptoTrace.MessagesPerToken;
            m_writer = CryptoTrace.Writer;

            m_output = new StringWriter();
            CryptoTrace.Reset();
            CryptoTrace.WriteToConsole = false;
            CryptoTrace.FullValues = false;
            CryptoTrace.Enabled = true;
            CryptoTrace.MessagesPerToken = 2;
            CryptoTrace.Writer = m_output;
        }

        [TearDown]
        public void TearDown()
        {
            CryptoTrace.Reset();
            CryptoTrace.WriteToConsole = m_writeToConsole;
            CryptoTrace.FullValues = m_fullValues;
            CryptoTrace.Enabled = m_enabled;
            CryptoTrace.MessagesPerToken = m_messagesPerToken;
            CryptoTrace.Writer = m_writer;
            m_output.Dispose();
        }

        [Test]
        public void AShortValueIsPrintedInFull()
        {
            Assert.That(
                CryptoTrace.Format([0x01, 0xAB, 0xFF]),
                Is.EqualTo("Len=3:01ABFF #16872390"));
        }

        [Test]
        public void ALongValueIsShortenedToItsEdgesAndAHash()
        {
            byte[] value = new byte[32];
            for (int ii = 0; ii < value.Length; ii++)
            {
                value[ii] = (byte)ii;
            }

            Assert.That(
                CryptoTrace.Format(value),
                Is.EqualTo("Len=32:00010203...1C1D1E1F #630dcd29"));
        }

        [Test]
        public void TheHashExposesASwapThatAnXorChecksumMisses()
        {
            byte[] value = new byte[32];
            for (int ii = 0; ii < value.Length; ii++)
            {
                value[ii] = (byte)ii;
            }

            byte[] swapped = (byte[])value.Clone();
            (swapped[10], swapped[11]) = (swapped[11], swapped[10]);

            Assert.That(CryptoTrace.Format(swapped), Is.Not.EqualTo(CryptoTrace.Format(value)));
        }

        [Test]
        public void AnEmptyValueIsMarked()
        {
            Assert.That(CryptoTrace.Format(default), Is.EqualTo("Len=0:---"));
        }

        [Test]
        public void ABlockIsWrittenInOnePieceWhenItEnds()
        {
            CryptoTrace.Begin("Channel 7 Token 1 ComputeKeys");
            CryptoTrace.Note("KeyDerivationAlgorithm=HKDFSha256");
            CryptoTrace.Value("ClientNonce", [1, 2, 3]);

            Assert.That(m_output.ToString(), Is.Empty);

            CryptoTrace.End();

            string[] lines = m_output.ToString().Split(
                Environment.NewLine,
                StringSplitOptions.RemoveEmptyEntries);

            Assert.That(lines, Has.Length.EqualTo(4));
            Assert.Multiple(() =>
            {
                Assert.That(lines[0], Is.EqualTo("============ Channel 7 Token 1 ComputeKeys ============"));
                Assert.That(lines[1], Is.EqualTo("  KeyDerivationAlgorithm=HKDFSha256"));
                Assert.That(lines[2], Does.StartWith("  ClientNonce "));
                Assert.That(lines[2], Does.EndWith("Len=3:010203 #039058c6"));
                Assert.That(
                    lines[3],
                    Is.EqualTo("============ Channel 7 Token 1 ComputeKeys Finished ============"));
            });
        }

        [Test]
        public void AValueOutsideABlockIsIgnored()
        {
            CryptoTrace.Value("PRK", [1, 2, 3]);
            CryptoTrace.End();

            Assert.That(m_output.ToString(), Is.Empty);
        }

        [Test]
        public void ABlockThatWasNotFinishedIsReportedByTheNextOne()
        {
            CryptoTrace.Begin("First");
            CryptoTrace.Value("IKM", [1]);
            CryptoTrace.Begin("Second");
            CryptoTrace.End();

            Assert.That(m_output.ToString(), Does.Contain("============ First INCOMPLETE ============"));
        }

        [Test]
        public void NothingIsWrittenWhilePaused()
        {
            CryptoTrace.Enabled = false;

            CryptoTrace.Begin("Paused");
            CryptoTrace.Value("IKM", [1]);
            CryptoTrace.End();

            Assert.That(m_output.ToString(), Is.Empty);
        }

        [Test]
        public void OnlyTheFirstMessagesOfATokenArePrinted()
        {
            using ChannelToken token = CreateAeadToken(out byte[] chunk);
            var body = new ArraySegment<byte>(chunk, 24, chunk.Length - 24 - 16);
            var secured = new ArraySegment<byte>(chunk);

            for (int ii = 0; ii < 5; ii++)
            {
                CryptoTrace.SymmetricSent(
                    9, token, true, MessageSecurityMode.SignAndEncrypt, (uint)ii, body, secured);
            }

            string text = m_output.ToString();
            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("Channel 9 Token 3 Encrypt Request LastSequenceNumber=0 "));
                Assert.That(text, Does.Contain("Channel 9 Token 3 Encrypt Request LastSequenceNumber=1 "));
                Assert.That(text, Does.Not.Contain("LastSequenceNumber=2"));
            });
        }

        [Test]
        public void AnAeadMessageShowsTheMaskedIvTheAdditionalDataAndTheTag()
        {
            using ChannelToken token = CreateAeadToken(out byte[] chunk);
            var body = new ArraySegment<byte>(chunk, 24, chunk.Length - 24 - 16);

            CryptoTrace.SymmetricSent(
                9,
                token,
                true,
                MessageSecurityMode.SignAndEncrypt,
                0x01020304,
                body,
                new ArraySegment<byte>(chunk));

            string text = m_output.ToString();
            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("ClientEncryptingKey"));
                Assert.That(text, Does.Not.Contain("ServerEncryptingKey"));

                // IV of zeros masked with token id 3 and sequence number 0x01020304.
                Assert.That(text, Does.Match(@"MaskedIV\s+Len=12:030000000403020100000000 "));
                Assert.That(text, Does.Match(@"AdditionalData\s+Len=24:"));
                Assert.That(text, Does.Match(@"Ciphertext\s+Len=8:"));
                Assert.That(text, Does.Match(@"Tag\s+Len=16:"));
            });
        }

        [Test]
        public void AMessageBeyondTheFirstOnesIsOnlyPrintedWhenItFails()
        {
            CryptoTrace.MessagesPerToken = 0;
            using ChannelToken token = CreateAeadToken(out byte[] chunk);
            var body = new ArraySegment<byte>(chunk, 24, chunk.Length - 24);

            CryptoTrace.SymmetricReceived(9, token, false, MessageSecurityMode.SignAndEncrypt, 5, body);
            CryptoTrace.SymmetricVerified();

            Assert.That(m_output.ToString(), Is.Empty);

            CryptoTrace.SymmetricReceived(9, token, false, MessageSecurityMode.SignAndEncrypt, 6, body);
            CryptoTrace.SymmetricFailed(new InvalidOperationException("tag mismatch"));

            string text = m_output.ToString();
            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("Channel 9 Token 3 Decrypt Response LastSequenceNumber=6 "));
                Assert.That(text, Does.Contain("ServerEncryptingKey"));
                Assert.That(text, Does.Contain("Decrypt FAILED: InvalidOperationException: tag mismatch"));
                Assert.That(text, Does.Not.Contain("LastSequenceNumber=5"));
            });
        }

        /// <summary>
        /// A token of an AEAD policy and a 48 byte chunk: 24 bytes of headers,
        /// 8 bytes of ciphertext and a 16 byte tag.
        /// </summary>
        private static ChannelToken CreateAeadToken(out byte[] chunk)
        {
            using var registry = new SecurityPolicies();
            SecurityPolicyInfo? policy = null;

            foreach (SecurityPolicyInfo candidate in registry.Policies)
            {
                if (candidate.SymmetricEncryptionAlgorithm is
                    SymmetricEncryptionAlgorithm.Aes128Gcm or
                    SymmetricEncryptionAlgorithm.Aes256Gcm or
                    SymmetricEncryptionAlgorithm.ChaCha20Poly1305)
                {
                    policy = candidate;
                    break;
                }
            }

            Assert.That(policy, Is.Not.Null);

            chunk = new byte[48];
            for (int ii = 0; ii < chunk.Length; ii++)
            {
                chunk[ii] = (byte)ii;
            }

            return new ChannelToken
            {
                ChannelId = 9,
                TokenId = 3,
                SecurityPolicy = policy!,
                ClientEncryptingKey = new byte[32],
                ClientInitializationVector = new byte[12],
                ServerEncryptingKey = new byte[32],
                ServerInitializationVector = new byte[12]
            };
        }
#endif
    }
}
