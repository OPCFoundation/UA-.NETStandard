// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    /// <summary>
    /// Covers §5.15 served-asset delivery: streaming layers through the Part 5
    /// FileType, digest verification, cache writing and the root-layer fallback.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    public sealed partial class OpenUsdConnectorAssetsTests
    {
        private string m_cacheDir = null!;

        [SetUp]
        public void SetUp()
        {
            m_cacheDir = Path.Combine(Path.GetTempPath(), "usdassets-" + Guid.NewGuid().ToString("N"));
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(m_cacheDir))
            {
                Directory.Delete(m_cacheDir, recursive: true);
            }
        }

        private static ByteString Sha256Of(byte[] bytes)
        {
            return new ByteString(Hash(bytes, OpenUsdDigestAlgorithm.Sha256));
        }

        private static byte[] Hash(byte[] bytes, OpenUsdDigestAlgorithm algorithm)
        {
#pragma warning disable CA1850 // Prefer static HashData (net48 compatibility)
            using HashAlgorithm hash = algorithm switch
            {
                OpenUsdDigestAlgorithm.Sha384 => SHA384.Create(),
                OpenUsdDigestAlgorithm.Sha512 => SHA512.Create(),
                _ => SHA256.Create()
            };
            return hash.ComputeHash(bytes);
#pragma warning restore CA1850
        }

        [Test]
        public void VerifyDeliveredAssetAcceptsAMatchingDigest()
        {
            byte[] bytes = Encoding.UTF8.GetBytes("payload");

            Assert.That(
                () => OpenUsdConnector.VerifyDeliveredAsset("a.usda", bytes, Sha256Of(bytes),
                    OpenUsdDigestAlgorithm.Sha256),
                Throws.Nothing);
        }

        [Test]
        public void VerifyDeliveredAssetRejectsADigestOfTheWrongAlgorithm()
        {
            byte[] bytes = Encoding.UTF8.GetBytes("payload");

            Assert.That(
                () => OpenUsdConnector.VerifyDeliveredAsset(
                    "a.usda", bytes, Sha256Of(bytes), OpenUsdDigestAlgorithm.Sha384),
                Throws.InstanceOf<InvalidOperationException>());
        }

        [TestCase(OpenUsdDigestAlgorithm.Sha384)]
        [TestCase(OpenUsdDigestAlgorithm.Sha512)]
        public void VerifyDeliveredAssetSupportsTheStrongerDigestAlgorithms(
            OpenUsdDigestAlgorithm algorithm)
        {
            byte[] bytes = Encoding.UTF8.GetBytes("payload");

            Assert.That(
                () => OpenUsdConnector.VerifyDeliveredAsset("a.usda", bytes,
                    new ByteString(Hash(bytes, algorithm)), algorithm),
                Throws.Nothing);
        }

        [Test]
        public void VerifyDeliveredAssetRejectsADigestOfTheSameLengthButDifferentContent()
        {
            byte[] bytes = Encoding.UTF8.GetBytes("payload");
            byte[] wrong = Sha256Of(Encoding.UTF8.GetBytes("other")).ToArray();

            Assert.That(
                () => OpenUsdConnector.VerifyDeliveredAsset(
                    "a.usda", bytes, new ByteString(wrong), OpenUsdDigestAlgorithm.Sha256),
                Throws.InstanceOf<InvalidOperationException>());
        }

        [TestCase(true)]
        [TestCase(false)]
        public void VerifyDeliveredAssetRejectsAnAbsentDigest(bool empty)
        {
            byte[] bytes = Encoding.UTF8.GetBytes("payload");

            ByteString digest = empty ? new ByteString(Array.Empty<byte>()) : default;
            Assert.That(
                () => OpenUsdConnector.VerifyDeliveredAsset("a.usda", bytes, digest, OpenUsdDigestAlgorithm.Sha256),
                Throws.InvalidOperationException.With.Message.Contains("without a digest"));
        }
    }
}
