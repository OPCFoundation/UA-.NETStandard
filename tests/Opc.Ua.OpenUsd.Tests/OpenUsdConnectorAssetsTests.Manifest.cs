// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Tests;
using Opc.Ua.XRegistry;
using Opc.Ua.XRegistry.Server;
using Ua = Opc.Ua;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    public sealed partial class OpenUsdConnectorAssetsTests
    {
        [TestCase("collision")]
        [TestCase("corrupt")]
        [Category("Integration")]
        [NonParallelizable]
        public async Task RejectedReplacementPreservesPreviouslyVerifiedLayerAsync(string failure)
        {
            ServedAsset prior = Layer("layout.usda", "# installed");
            string path;
            await using (var original = new StagedOpenUsdHost([new HostedStage(prior.Identifier, [prior])]))
            {
                await using var wire = new SignedStageSession(original);
                await using ISession session = await wire.ConnectAsync();
                await original.PublishAsync(0);
                await using var connector = new OpenUsdConnector(session, new MockUsdSink());
                var installed = (await connector.FetchServedAssetsAsync(m_cacheDir, default)).Single();
                Assert.That(installed.DigestVerified, Is.True);
                path = installed.LocalPath;
            }
            byte[] accepted = File.ReadAllBytes(path);
            Assert.That(accepted, Is.EqualTo(prior.Bytes.ToArray()));

            ServedAsset next = Layer(prior.Identifier, "# replacement");
            var first = new HostedStage(next.Identifier, [next]);
            ServedAsset other = Layer(prior.Identifier, "# unrelated");
            await using var candidate = new StagedOpenUsdHost(
                failure == "collision" ? [first, new HostedStage(other.Identifier, [other])] : [first])
            {
                ConfigureRepresentation = failure == "corrupt" ? AddRotor : null
            };
            await using var connection = new SignedStageSession(candidate);
            await using ISession peer = await connection.ConnectAsync();
            await candidate.PublishAsync(0);
            OpenUsdAssetState exact = await candidate.FindAssetAsync(0, next);
            Func<int> closes = TrackCloses(exact);
            var sink = new MockUsdSink();
            await using var replacement = new OpenUsdConnector(peer, sink);
            if (failure == "collision")
            {
                await candidate.PublishAsync(1);
                Func<int> otherCloses = TrackCloses(await candidate.FindAssetAsync(1, other));
                ServiceResultException? refused = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await replacement.FetchServedAssetsAsync(m_cacheDir, default));
                Assert.That(refused!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConfigurationError));
                Assert.That(refused.Message, Does.Contain("conflicts at its cache path"));
                Assert.That(otherCloses(), Is.EqualTo(1));
                Assert.That(closes(), Is.EqualTo(1));
            }
            else
            {
                var read = (MethodState)exact.Read!;
                MethodCallHandler originalRead = read.OnCall!;
                read.OnCall = async (context, call) =>
                {
                    ServiceResult status = await originalRead(context, call).ConfigureAwait(false);
                    if (ServiceResult.IsGood(status) &&
                        call.OutputArguments[0].TryGetValue(out ByteString chunk) &&
                        !chunk.IsEmpty)
                    {
                        byte[] changed = chunk.ToArray()!;
                        changed[^1] ^= 1;
                        call.OutputArguments[0] = Variant.From(ByteString.From(changed.AsSpan()));
                    }
                    return status;
                };
                InvalidOperationException? error = await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await replacement.FetchServedAssetsAsync(m_cacheDir, default));
                Assert.That(error!.Message, Does.Contain("failed digest verification"));
                error = await Assert.ThrowsAsync<InvalidOperationException>(
                    async () => await replacement.StartAsync(default));
                Assert.That(error!.Message, Does.Contain("failed digest verification"));
                Assert.That(sink.ComposedPrimCount, Is.Zero);
                Assert.That(sink.TotalWrites, Is.Zero);
                Assert.That(closes(), Is.EqualTo(2));
            }
            Assert.That(Directory.GetFiles(m_cacheDir, "*", SearchOption.AllDirectories), Is.EqualTo(new[] { path }));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(accepted));
        }

        [TestCase(false)]
        [TestCase(true)]
        [Category("Integration")]
        [NonParallelizable]
        public async Task InvalidRootDigestPreventsCompositionUntilRepairedAsync(bool truncate)
        {
            HostedStage definition = AssemblyStage();
            await using var host = new StagedOpenUsdHost([definition]) { ConfigureRepresentation = AddRotor };
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            OpenUsdStageState stage = await PublishAssemblyAsync(host, definition);
            ByteString correct = stage.RootLayerDigest!.Value;
            stage.RootLayerDigest.Value = truncate
                ? ByteString.From(correct.Span[..^1])
                : Sha256Of(definition.Assets[1].Bytes.ToArray()!);
            var sink = new MockUsdSink();
            await using var connector = new OpenUsdConnector(session, sink);
            InvalidOperationException? error = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await connector.StartAsync(default));
            Assert.That(error!.Message, Does.Contain("RootLayerDigest verification failed"));
            Assert.That(sink.ComposedPrimCount, Is.Zero);
            Assert.That(session.Subscriptions, Is.Empty);
            stage.RootLayerDigest.Value = correct;
            await connector.StartAsync(default);
            Assert.That(sink.IsPrimActive("/Fixture/Rotor"), Is.True);
        }

        /// <summary>
        /// Both cache delivery and the startup integrity gate must reject the same bad graph.
        /// Repairing just that graph must allow the intended component to be composed.
        /// </summary>
        [TestCase("duplicate")]
        [TestCase("missing")]
        [TestCase("unpaired")]
        [TestCase("outside")]
        [TestCase("misdirected")]
        [TestCase("algorithm")]
        [TestCase("length")]
        [Category("Integration")]
        [Category("CTT-OU-AssetDelivery-14")]
        [NonParallelizable]
        public async Task InvalidManifestCannotReplaceCacheOrComposeAsync(string defect)
        {
            HostedStage definition = AssemblyStage();
            await using var host = new StagedOpenUsdHost([definition]) { ConfigureRepresentation = AddRotor };
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            OpenUsdStageState stage = await PublishAssemblyAsync(host, definition);
            OpenUsdClosureManifestState manifest = stage.ClosureManifest!;
            var children = new List<BaseInstanceState>();
            manifest.GetChildren(host.Owner.SystemContext, children);
            var entries = children.OfType<OpenUsdClosureEntryState>().ToList();
            OpenUsdClosureEntryState root = entries.Single(e => e.DependsOn!.Value.Count == 1);
            OpenUsdClosureEntryState leaf = entries.Single(e => e.DependsOn!.Value.IsEmpty);
            OpenUsdAssetState rootFile = await host.FindAssetAsync(0, definition.Assets[0]);
            OpenUsdAssetState leafFile = await host.FindAssetAsync(0, definition.Assets[1]);
            Func<int> rootClosed = TrackCloses(rootFile);
            Func<int> leafClosed = TrackCloses(leafFile);
            var sink = new MockUsdSink();
            await using var connector = new OpenUsdConnector(session, sink);
            Directory.CreateDirectory(m_cacheDir);
            string cached = Path.Combine(m_cacheDir, definition.Root!);
            byte[] prior = Layer(definition.Root!, "# preceding revision").Bytes.ToArray()!;
            File.WriteAllBytes(cached, prior);

            string marker = await ReadMarkerAsync(session, stage);
            (string reason, Action restore) = BreakEntry(defect, manifest, root, leaf, stage.NodeId);
            try
            {
                await ExpectRefusalAsync(() => connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None));
                await ExpectRefusalAsync(() => connector.StartAsync(CancellationToken.None));
                Assert.That(await ReadMarkerAsync(session, stage), Is.EqualTo(marker));
                Assert.That(
                    Directory.GetFiles(m_cacheDir, "*", SearchOption.AllDirectories),
                    Is.EqualTo(new[] { cached }));
                Assert.That(File.ReadAllBytes(cached), Is.EqualTo(prior));
                Assert.That(sink.ComposedPrimCount, Is.Zero);
                Assert.That(sink.TotalWrites, Is.Zero);
                Assert.That(sink.TimeSampleWrites, Is.Zero);
                Assert.That(session.Subscriptions, Is.Empty);
                Assert.That(rootClosed(), Is.Zero);
                Assert.That(leafClosed(), Is.Zero);
                Assert.That(await ValueAsync(session, rootFile.OpenCount!.NodeId), Is.EqualTo(Variant.From((ushort)0)));
                Assert.That(await ValueAsync(session, leafFile.OpenCount!.NodeId), Is.EqualTo(Variant.From((ushort)0)));
            }
            finally
            {
                restore();
            }

            List<OpenUsdConnector.FetchedAsset> files =
                await connector.FetchServedAssetsAsync(m_cacheDir, CancellationToken.None);
            Assert.That(files, Has.Count.EqualTo(2));
            foreach (ServedAsset asset in definition.Assets)
            {
                Assert.That(File.ReadAllBytes(Path.Combine(m_cacheDir, asset.Identifier)),
                    Is.EqualTo(asset.Bytes.ToArray()));
            }
            await connector.StartAsync(CancellationToken.None);
            Assert.That(sink.ComposedPrimCount, Is.EqualTo(1));
            Assert.That(sink.IsPrimActive("/Fixture/Rotor"), Is.True);
            Assert.That(rootClosed(), Is.EqualTo(2));
            Assert.That(leafClosed(), Is.EqualTo(1));
            Assert.That(await ReadMarkerAsync(session, stage), Is.EqualTo(marker));

            async Task ExpectRefusalAsync(Func<Task> operation)
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await operation());
                Assert.That(error!.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadConfigurationError));
                Assert.That(error.Message, Does.Contain(reason));
            }
        }

        private static (string Reason, Action Restore) BreakEntry(
            string defect, OpenUsdClosureManifestState manifest, OpenUsdClosureEntryState root,
            OpenUsdClosureEntryState leaf, NodeId outside)
        {
            ArrayOf<NodeId> targets = root.DependencyTargets!.Value;
            switch (defect)
            {
                case "duplicate":
                    // Duplicate a complete selection, not just a NodeId with another file's digest.
                    NodeId id = root.AssetNodeId!.Value;
                    string version = root.VersionId!.Value;
                    ByteString digest = root.Digest!.Value;
                    ArrayOf<string> paths = root.DependsOn!.Value;
                    root.AssetNodeId.Value = leaf.AssetNodeId!.Value;
                    root.VersionId.Value = leaf.VersionId!.Value;
                    root.Digest.Value = leaf.Digest!.Value;
                    root.DependsOn.Value = [];
                    root.DependencyTargets.Value = [];
                    return ("duplicate logical target", () =>
                    {
                        root.AssetNodeId.Value = id;
                        root.VersionId.Value = version;
                        root.Digest.Value = digest;
                        root.DependsOn.Value = paths;
                        root.DependencyTargets.Value = targets;
                    }
                    );
                case "missing":
                    manifest.RemoveChild(leaf);
                    return ("one manifest entry", () => manifest.AddChild(leaf));
                case "unpaired":
                    root.DependencyTargets.Value = [];
                    return ("unmatched dependency arrays", () => root.DependencyTargets.Value = targets);
                case "outside":
                case "misdirected":
                    root.DependencyTargets.Value = [defect == "outside" ? outside : root.AssetNodeId!.Value];
                    return ("anchored Assets target", () => root.DependencyTargets.Value = targets);
                case "algorithm":
                    var algorithm = leaf.DigestAlgorithm!.Value;
                    leaf.DigestAlgorithm.Value = (OpenUsdDigestAlgorithmEnum)99;
                    return ("unsupported digest algorithm", () => leaf.DigestAlgorithm.Value = algorithm);
                case "length":
                    ByteString original = leaf.Digest!.Value;
                    leaf.Digest.Value = ByteString.From(original.Span[..^1]);
                    return ("wrong length", () => leaf.Digest.Value = original);
                default:
                    throw new ArgumentOutOfRangeException(nameof(defect));
            }
        }

        private static HostedStage AssemblyStage()
        {
            var root = new ServedAsset("assembly.usda", OpenUsdAssetKindEnum.RootLayer,
                ByteString.From(Encoding.UTF8.GetBytes(
                    "#usda 1.0\n(\n subLayers = [@./parts/rotor.usda@]\n)\ndef Xform \"Fixture\" {}\n")));
            var leaf = new ServedAsset("parts/rotor.usda", OpenUsdAssetKindEnum.SubLayer,
                ByteString.From(Encoding.UTF8.GetBytes("#usda 1.0\nover \"Fixture\" {\n def Xform \"Rotor\" {}\n}\n")));
            return new HostedStage(root.Identifier, [root, leaf]);
        }

        private static async Task<OpenUsdStageState> PublishAssemblyAsync(
            StagedOpenUsdHost host, HostedStage definition)
        {
            OpenUsdStageState stage = host.Stages.Single();
            var facility = (OpenUsdRootState)((FolderState)stage.Parent!).Parent!;
            XRegistryEntityKey registry = XRegistryEntityKey.CreateRegistry(facility.Artifacts!.RegistryId!.Value);
            var groups = XRegistryCollectionKey.ForGroups(registry, "usdassetgroups");
            var mount =
                new OpenUsdHostedStageMount(host.Owner, stage, new XRegistryLocalGroupRequest(groups, "fixture-0"));
            await OpenUsdHostedStageBootstrap.PublishAsync(mount, definition.Root!, definition.Assets,
                [(definition.Root!, ["./parts/rotor.usda"])]);
            return stage;
        }

        private static void AddRotor(ISystemContext context, OpenUsdRepresentationState rep, OpenUsdStageState stage)
        {
            ushort ns = stage.BrowseName.NamespaceIndex;
            var component = new BaseObjectState(rep.Parent)
            {
                BrowseName = new QualifiedName("Rotor", ns),
                SymbolicName = "Rotor",
                TypeDefinitionId = Ua.ObjectTypeIds.BaseObjectType,
                ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent
            };
            rep.Parent!.AddChild(component);
            OpenUsdRepresentationState child =
                context.CreateRepresentation(component, stage.NodeId, "/Fixture/Rotor", ns);
            context.AssignInstanceNodeId(component);
            context.AssignInstanceChildNodeIds(component);
            rep.AddComponentBinding(context, ns, "RotorBinding", Guid.NewGuid(), OpenUsdCardinalityEnum.One,
                OpenUsdCompositionArcEnum.Child, "Rotor", child.NodeId);
        }

        private static async Task<string> ReadMarkerAsync(ISession session, OpenUsdStageState stage)
        {
            Variant value = await ValueAsync(session, stage.ClosureId!.NodeId);
            Assert.That(value.TryGetValue(out string marker), Is.True);
            Assert.That(marker, Is.Not.Empty);
            return marker;
        }

        internal static async Task<Variant> ValueAsync(ISession session, NodeId id)
        {
            DataValue data = await session.ReadValueAsync(id);
            Assert.That(data.StatusCode, Is.EqualTo(StatusCodes.Good), id.ToString());
            return data.WrappedValue;
        }
    }
}
