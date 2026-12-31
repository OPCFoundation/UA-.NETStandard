// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Tests;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    public sealed partial class OpenUsdConnectorAssetsTests
    {
        /// <summary>
        /// No closed Stage is inferred from an incomplete representation, or from absent assets.
        /// </summary>
        [TestCase(null, false)]
        [TestCase("robot.usda", false)]
        [TestCase("robot.usda", true)]
        public async Task HostedAssetDiscoveryDistinguishesMissingStageAssetsAndManifestAsync(
            string? stage, bool advertisesAssets)
        {
            await using var host = new StagedOpenUsdHost([new HostedStage(stage, [], advertisesAssets)]);
            await host.StartAsync();
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            if (stage is not null && !advertisesAssets)
            {
                Assert.That(await connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None), Is.Empty);
            }
            else
            {
                await AssertConfigurationRefusalAsync(connector, stage is null ? "Stage" : "ClosureManifest");
            }
        }

        /// <summary>
        /// An exact file is streamed, verified and closed, including across chunk boundaries.
        /// </summary>
        [TestCase(0)]
        [TestCase(8192 + 137)]
        public async Task HostedExactAssetStreamsAndClosesAsync(int commentLength)
        {
            ServedAsset asset = Layer("layers/robot.usda", "# " + new string('a', commentLength));
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            OpenUsdAssetState exact = await host.FindAssetAsync(0, asset);
            OpenUsdAssetState logical = await host.FindAssetAsync(0, asset, logical: true);
            logical.Open!.Executable = false;
            Func<int> count = TrackCloses(exact);
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            List<OpenUsdConnector.FetchedAsset> files =
                await connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None);
            Assert.That(files, Has.Count.EqualTo(1));
            Assert.That(files[0].Identifier, Is.EqualTo(asset.Identifier));
            Assert.That(files[0].Kind, Is.EqualTo(OpenUsdAssetKind.RootLayer));
            Assert.That(files[0].Length, Is.EqualTo(asset.Bytes.Length));
            Assert.That(files[0].DigestVerified, Is.True);
            Assert.That(File.ReadAllBytes(files[0].LocalPath), Is.EqualTo(asset.Bytes.ToArray()));
            Assert.That(count(), Is.EqualTo(1));
        }

        /// <summary>
        /// Two separately committed Versions sharing a cache path are both read and verified.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public async Task HostedClosuresShareACachePathOnlyForIdenticalDefinitionsAsync(
            bool differentBytes, bool differentKind)
        {
            ServedAsset left = Layer("shared.usda");
            ServedAsset right = differentKind
                ? new ServedAsset(left.Identifier, OpenUsdAssetKindEnum.SubLayer, left.Bytes)
                : Layer(left.Identifier, differentBytes ? "# different" : string.Empty);
            await using var host = new StagedOpenUsdHost(
                [new HostedStage(left.Identifier, [left]), new HostedStage(right.Identifier, [right])]);
            await host.StartAsync();
            await host.PublishAsync(0);
            await host.PublishAsync(1);
            Func<int> leftCloses = TrackCloses(await host.FindAssetAsync(0, left));
            Func<int> rightCloses = TrackCloses(await host.FindAssetAsync(1, right));
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            if (differentBytes || differentKind)
            {
                await AssertConfigurationRefusalAsync(connector, "conflicts at its cache path");
            }
            else
            {
                List<OpenUsdConnector.FetchedAsset> files =
                    await connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None);
                Assert.That(files, Has.Count.EqualTo(1));
                Assert.That(File.ReadAllBytes(files[0].LocalPath), Is.EqualTo(left.Bytes.ToArray()));
            }
            Assert.That(leftCloses(), Is.EqualTo(1));
            Assert.That(rightCloses(), Is.EqualTo(1));
        }

        /// <summary>
        /// Staged snapshots refuse noncanonical remote identity data instead of rewriting it for cache.
        /// </summary>
        [TestCase("")]
        [TestCase("./robot.usda")]
        [TestCase("scene/./robot.usda")]
        [TestCase("robot.usda</World>")]
        public async Task HostedClosureRefusesNoncanonicalAssetIdentifiersAsync(string identifier)
        {
            ServedAsset asset = Layer("robot.usda");
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            (await host.FindAssetAsync(0, asset)).AssetIdentifier!.Value = identifier;
            (await host.FindAssetAsync(0, asset, logical: true)).AssetIdentifier!.Value = identifier;
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            await AssertConfigurationRefusalAsync(connector, identifier.Length == 0 ? "AssetIdentifier" : "identity");
        }

        /// <summary>
        /// An Assets directory cannot silently omit a foreign object from a staged closure.
        /// </summary>
        [Test]
        public async Task HostedClosureRefusesAnUnlistedForeignAssetsTargetAsync()
        {
            ServedAsset asset = Layer("robot.usda");
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            OpenUsdStageState stage = host.Stages[0];
            await host.Owner.AddressSpace.AddReferenceAsync(stage.Assets!.NodeId, ReferenceTypeIds.Organizes,
                false, stage.NodeId);
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            await AssertConfigurationRefusalAsync(connector, "non-hosted target");
        }

        /// <summary>
        /// The exact File's bytes must agree with the digest, independently of native ownership.
        /// </summary>
        [Test]
        public async Task HostedClosureRejectsBytesThatDoNotMatchTheDeclaredDigestAsync()
        {
            ServedAsset asset = Layer("robot.usda");
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            OpenUsdAssetState file = await host.FindAssetAsync(0, asset);
            CorruptDelivery(file);
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            InvalidOperationException? error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None));
            Assert.That(error!.Message, Does.Contain("failed digest verification"));
            Assert.That(Directory.Exists(m_cacheDir), Is.False);
        }

        /// <summary>
        /// Returns different bytes over the wire while leaving the served file's metadata intact.
        /// </summary>
        internal static void CorruptDelivery(OpenUsdAssetState file)
        {
            var read = (MethodState)file.Read!;
            MethodCallHandler original = read.OnCall!;
            read.OnCall = async (context, call) =>
            {
                ServiceResult status = await original(context, call).ConfigureAwait(false);
                if (ServiceResult.IsGood(status) &&
                    call.OutputArguments[0].TryGetValue(out ByteString bytes) &&
                    !bytes.IsEmpty)
                {
                    call.OutputArguments[0] = Variant.From(ByteString.From(42));
                }
                return status;
            };
        }

        /// <summary>
        /// Digest verification is mandatory for a hosted closure.
        /// </summary>
        [Test]
        public async Task HostedClosureRejectsAMissingDigestAsync()
        {
            ServedAsset asset = Layer("robot.usda");
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            (await host.FindAssetAsync(0, asset)).Digest!.Value = default;
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            await AssertConfigurationRefusalAsync(connector, "Digest");
        }

        /// <summary>
        /// Each size budget refuses the download and still closes the exact File.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task HostedClosureRejectsOversizeExactFilesAndClosesThemAsync(bool totalLimit)
        {
            ServedAsset asset = Layer("robot.usda");
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            Func<int> count = TrackCloses(await host.FindAssetAsync(0, asset));
            var options = new OpenUsdConnectorOptions();
            if (totalLimit)
            {
                options.MaxTotalAssetBytes = 2;
            }
            else
            {
                options.MaxAssetBytes = 2;
            }
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink(), options);
            await AssertConfigurationRefusalAsync(connector, "oversized chunk");
            Assert.That(count(), Is.EqualTo(1));
        }

        /// <summary>
        /// A staged read may not fall back to another File when the selected Version cannot be opened.
        /// </summary>
        [TestCase("disabled")]
        [TestCase("null")]
        [TestCase("text")]
        public async Task HostedClosureRefusesAnUnavailableOrInvalidFileHandleAsync(string response)
        {
            ServedAsset asset = Layer("robot.usda");
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            OpenUsdAssetState file = await host.FindAssetAsync(0, asset);
            var open = (MethodState)file.Open!;
            if (response == "disabled")
            {
                open.Executable = false;
            }
            else
            {
                open.OnCall = (_, call) =>
                {
                    call.OutputArguments[0] = response == "text" ? Variant.From("not a handle") : Variant.Null;
                    return new ValueTask<ServiceResult>(ServiceResult.Good);
                };
            }
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            if (response == "text")
            {
                MethodOutputException? error = await Assert.ThrowsAsync<MethodOutputException>(async () =>
                    await connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None));
                Assert.That(error!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadUnexpectedError));
                Assert.That(error.Response.Results[0].StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(error.Response.Results[0].OutputArguments[0], Is.EqualTo(Variant.From("not a handle")));
            }
            else
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None));
                Assert.That(StatusCode.IsBad(error!.StatusCode), Is.True);
            }
            Assert.That(Directory.Exists(m_cacheDir), Is.False);
        }

        /// <summary>
        /// Root selection follows a valid exact manifest entry, not its asset kind.
        /// </summary>
        [TestCase(OpenUsdAssetKindEnum.RootLayer)]
        [TestCase(OpenUsdAssetKindEnum.SubLayer)]
        public async Task HostedRootReadUsesTheExactManifestEntryAsync(OpenUsdAssetKindEnum kind)
        {
            ServedAsset asset = Layer("robot.usda", kind: kind);
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            (await host.FindAssetAsync(0, asset, logical: true)).Open!.Executable = false;
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            OpenUsdConnector.RepresentationInfo rep =
                (await connector.DiscoverRepresentationAsync(CancellationToken.None))!;
            Assert.That(await connector.TryReadRootLayerBytesAsync(rep, CancellationToken.None),
                Is.EqualTo(asset.Bytes.ToArray()));
        }

        /// <summary>
        /// A claimed staged root must be selected by the manifest; no default or kind fallback is permitted.
        /// </summary>
        [Test]
        public async Task HostedRootReadRefusesAStageIdentifierMissingFromTheClosureAsync()
        {
            ServedAsset asset = Layer("robot.usda");
            await using StagedOpenUsdHost host = await PublishOneAsync(asset);
            host.Stages[0].RootLayerIdentifier!.Value = "different.usda";
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            OpenUsdConnector.RepresentationInfo rep =
                (await connector.DiscoverRepresentationAsync(CancellationToken.None))!;
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await connector.TryReadRootLayerBytesAsync(rep, CancellationToken.None));
            Assert.That(error!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConfigurationError));
            Assert.That(error.Message, Does.Contain("root identifier"));
        }

        /// <summary>
        /// The direct root read still returns no bytes when a Stage or its entire Assets service is absent.
        /// </summary>
        [TestCase(null)]
        [TestCase("robot.usda")]
        public async Task HostedRootReadReturnsNullWithoutAnAssetsServiceAsync(string? root)
        {
            await using var host = new StagedOpenUsdHost([new HostedStage(root, [], HasAssets: false)]);
            await host.StartAsync();
            await using var connector = new OpenUsdConnector(host.Session, new MockUsdSink());
            OpenUsdConnector.RepresentationInfo rep =
                (await connector.DiscoverRepresentationAsync(CancellationToken.None))!;
            Assert.That(await connector.TryReadRootLayerBytesAsync(rep, CancellationToken.None), Is.Null);
        }

        private static Func<int> TrackCloses(OpenUsdAssetState asset)
        {
            int closes = 0;
            var close = (MethodState)asset.Close!;
            MethodCallHandler original = close.OnCall!;
            close.OnCall = (context, call) =>
            {
                Interlocked.Increment(ref closes);
                return original(context, call);
            };
            return () => Volatile.Read(ref closes);
        }

        private static ServedAsset Layer(
            string identifier, string comment = "", OpenUsdAssetKindEnum kind = OpenUsdAssetKindEnum.RootLayer)
        {
            return new(identifier, kind, ByteString.From(
                Encoding.UTF8.GetBytes("#usda 1.0\n" + comment + "\ndef Xform \"Robot\" {}\n")));
        }

        private static async Task<StagedOpenUsdHost> PublishOneAsync(ServedAsset asset)
        {
            var host = new StagedOpenUsdHost([new HostedStage(asset.Identifier, [asset])]);
            try
            {
                await host.StartAsync();
                await host.PublishAsync(0);
                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        private async Task AssertConfigurationRefusalAsync(OpenUsdConnector connector, string message)
        {
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None));
            Assert.That(error!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConfigurationError));
            Assert.That(error.Message, Does.Contain(message));
            Assert.That(Directory.Exists(m_cacheDir), Is.False);
        }
    }
}
