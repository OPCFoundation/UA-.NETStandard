// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Server;

namespace Opc.Ua.OpenUsd.Tests.Generator
{
    /// <summary>
    /// Hosts the generator server and asks a real client what it can see.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This fixture exists because of a defect no other test could catch. The
    /// plant-level aggregation was created as a child of <c>DeviceSet</c> after that
    /// subtree had already been registered, so it existed only as a C# object
    /// hanging off a registered parent: every unit test that inspected the node
    /// objects passed, and the server answered reads on everything else, but no
    /// client could resolve or browse the aggregation. A connector therefore never
    /// composed any generator geometry, and the sample rendered live values on prims
    /// with nothing behind them - an empty powerhouse reporting 250 kW - for its
    /// entire existence.
    /// </para>
    /// <para>
    /// The only way to catch that class of defect is to ask a client, over the wire,
    /// what the address space actually exposes.
    /// </para>
    /// </remarks>
    [TestFixture]
    [Category("Generators")]
    [NonParallelizable]
    public sealed class GeneratorOpenUsdE2eTests
    {
        private const int GeneratorCount = 2;

        private ISession? m_session;
        private StagedOpenUsdHost? m_stagedHost;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_stagedHost = new StagedOpenUsdHost([new HostedStage("Powerhouse.usda",
                [
                    LoadEmbeddedAsset("Powerhouse.usda", OpenUsdAssetKindEnum.RootLayer),
                    LoadEmbeddedAsset("generator.usda", OpenUsdAssetKindEnum.Reference)
                ])], "generators");
            m_stagedHost.SampleFactory = new global::Generators.GeneratorNodeManagerFactory(null,
                Options.Create(new global::Generators.GeneratorDeviceIntegrationOptions
                {
                    GeneratorCount = GeneratorCount,
                    InjectFaults = false
                }), m_stagedHost);
            await m_stagedHost.StartAsync().ConfigureAwait(false);
            m_session = m_stagedHost.Session;
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_stagedHost is not null)
            {
                await m_stagedHost.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A client discovers the plant aggregation, not just the per-set twins.
        /// </summary>
        /// <remarks>
        /// The aggregation is what carries the component binding that composes
        /// generator geometry. When it was unregistered, discovery returned only the
        /// per-set twins - which is why live values arrived while nothing rendered.
        /// </remarks>
        [Test]
        public async Task AClientDiscoversThePlantAggregationAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink(), enableCommands: false);
            await using (connector.ConfigureAwait(false))
            {
                List<OpenUsdConnector.RepresentationInfo> reps = await connector
                    .DiscoverAllRepresentationsAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                OpenUsdConnector.RepresentationInfo? aggregation = reps.Find(
                    r => string.Equals(r.PrimPath, "/Powerhouse/Generators", StringComparison.Ordinal));

                Assert.That(
                    aggregation,
                    Is.Not.Null,
                    "No client-visible representation at /Powerhouse/Generators. The plant " +
                    "aggregation exists as a node object but was never registered, so nothing " +
                    "composes generator geometry.");
                Assert.That(
                    aggregation!.Components,
                    Is.Not.Empty,
                    "The aggregation carries no component binding, so it composes nothing.");
            }
        }

        /// <summary>
        /// The aggregation binding names the asset a connector has to reference.
        /// </summary>
        [Test]
        public async Task TheAggregationNamesTheGeneratorAssetAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink(), enableCommands: false);
            await using (connector.ConfigureAwait(false))
            {
                List<OpenUsdConnector.RepresentationInfo> reps = await connector
                    .DiscoverAllRepresentationsAsync(CancellationToken.None)
                    .ConfigureAwait(false);
                OpenUsdConnector.RepresentationInfo? aggregation = reps.Find(
                    r => string.Equals(r.PrimPath, "/Powerhouse/Generators", StringComparison.Ordinal));
                Assert.That(aggregation, Is.Not.Null);

                OpenUsdConnector.ComponentInfo binding = aggregation!.Components[0];

                Assert.Multiple(
                    () =>
                    {
                        Assert.That(binding.Enabled, Is.True);
                        Assert.That(
                            binding.ComponentAssetReference,
                            Does.Contain("generator.usda"),
                            "The binding must name the asset the composed prims reference.");
                        Assert.That(
                            binding.TargetPrimPath,
                            Is.EqualTo("/Powerhouse/Generators"));
                    });
            }
        }

        /// <summary>
        /// Every configured set is discoverable in its own right.
        /// </summary>
        /// <remarks>
        /// Guards the sibling failure: registering the aggregation but losing the
        /// per-set twins would render geometry that never moves.
        /// </remarks>
        [Test]
        public async Task EverySetIsDiscoverableAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink(), enableCommands: false);
            await using (connector.ConfigureAwait(false))
            {
                List<OpenUsdConnector.RepresentationInfo> reps = await connector
                    .DiscoverAllRepresentationsAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                var setPaths = new List<string>();
                foreach (OpenUsdConnector.RepresentationInfo rep in reps)
                {
                    if (rep.PrimPath != null &&
                        rep.PrimPath.StartsWith("/Powerhouse/Generators/", StringComparison.Ordinal))
                    {
                        setPaths.Add(rep.PrimPath);
                    }
                }

                Assert.That(
                    setPaths,
                    Has.Count.EqualTo(GeneratorCount),
                    "Each configured set publishes its own twin representation.");
            }
        }

        [Test]
        public async Task AllRepresentationsAreMountedAsAddInsAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink(), enableCommands: false);
            await using (connector.ConfigureAwait(false))
            {
                List<OpenUsdConnector.RepresentationInfo> representations = await connector
                    .DiscoverAllRepresentationsAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                await OpenUsdRepresentationMountAssert.AllAreAddInsAsync(
                    m_session!,
                    representations,
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task PublishedRootLayerMatchesTheServedBytesAndDigestAsync()
        {
            var connector = new OpenUsdConnector(m_session!, new MockUsdSink(), enableCommands: false);
            await using (connector.ConfigureAwait(false))
            {
                List<OpenUsdConnector.RepresentationInfo> representations = await connector
                    .DiscoverAllRepresentationsAsync(CancellationToken.None).ConfigureAwait(false);
                string directory = Path.Combine(Path.GetTempPath(), "generator-root-" + Guid.NewGuid().ToString("N"));
                try
                {
                    List<OpenUsdConnector.FetchedAsset> assets = await connector
                        .FetchServedAssetsAsync(directory, CancellationToken.None).ConfigureAwait(false);
                    OpenUsdConnector.FetchedAsset root = assets.Find(asset => asset.Identifier == "Powerhouse.usda") ??
                        throw new AssertionException("The advertised root asset is not served.");
                    Assert.That(root.DigestVerified, Is.True);
                    using var stream = new FileStream(
                        root.LocalPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        4096,
                        useAsync: true);
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer).ConfigureAwait(false);
                    byte[] bytes = buffer.ToArray();
                    Assert.That(bytes, Is.Not.Empty);
                    foreach (OpenUsdConnector.RepresentationInfo representation in representations)
                    {
                        Assert.That(representation.RootLayerIdentifier, Is.EqualTo(root.Identifier));
                        Assert.That(representation.DigestAlgorithm, Is.EqualTo(OpenUsdDigestAlgorithm.Sha256));
                        Assert.That(representation.RootLayerDigest, Has.Length.EqualTo(32));
                        Assert.That(OpenUsdConnector.VerifyStageDigest(representation, bytes), Is.True);
                    }
                }
                finally
                {
                    if (Directory.Exists(directory))
                    {
                        Directory.Delete(directory, recursive: true);
                    }
                }
            }
        }

        private static ServedAsset LoadEmbeddedAsset(string name, OpenUsdAssetKindEnum kind)
        {
            using Stream layer = typeof(global::Generators.GeneratorNodeManager)
                .Assembly.GetManifestResourceStream(name)
                ?? throw new AssertionException($"The Generator sample does not embed '{name}'.");
            using var bytes = new MemoryStream();
            layer.CopyTo(bytes);
            return new ServedAsset(name, kind, ByteString.From(bytes.ToArray()));
        }
    }
}
