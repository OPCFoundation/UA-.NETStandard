// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// The types of a raw provider, which the type tree does not know, in the address space of the
    /// other node managers.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// A node in memory can have references of a type a provider owns, and of an own type that
        /// derives from it. Browse and TranslateBrowsePathsToNodeIds follow both through all supertypes.
        /// The type tree knows the types of the provider as long as a type in memory derives from them.
        /// </summary>
        [Test]
        public async Task InMemoryNodesUseTheReferenceTypesOfAProviderAsync(
            [Values] bool derives,
            [Values] bool hasHooks)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider raw = m_server.RawProvider;
            TypeTable typeTree = m_server.CurrentInstance.TypeTree;
            NodeId feeds = raw.Id("Feeds");
            NodeId flows = raw.Id("Flows");
            NodeId station = InMemoryId("Plant.Line.Station");
            NodeId line = InMemoryId("Plant.Line");
            NodeId pump = default;
            Assert.That(typeTree.IsKnown(flows), Is.False);
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Add(CreatePumpFactory(derives, hasHooks, fails: false, id => pump = id))],
                timeout.Token).ConfigureAwait(false);
            NodeId supplies = new("Supplies", pump.NamespaceIndex);
            try
            {
                NodeId[] both = derives ? [line, station] : [line];
                await ExpectAsync(feeds, includeSubtypes: false, line).ConfigureAwait(false);
                await ExpectAsync(feeds, includeSubtypes: true, both).ConfigureAwait(false);
                await ExpectAsync(flows, includeSubtypes: false).ConfigureAwait(false);
                await ExpectAsync(flows, includeSubtypes: true, both).ConfigureAwait(false);
                await ExpectAsync(ReferenceTypeIds.NonHierarchicalReferences, includeSubtypes: true, both)
                    .ConfigureAwait(false);
                await ExpectAsync(ReferenceTypeIds.References, includeSubtypes: true, both).ConfigureAwait(false);
                await ExpectAsync(ReferenceTypeIds.HierarchicalReferences, includeSubtypes: true)
                    .ConfigureAwait(false);

                Assert.That(typeTree.IsKnown(flows), Is.EqualTo(derives));
                if (derives)
                {
                    await ExpectAsync(supplies, includeSubtypes: true, station).ConfigureAwait(false);
                    Assert.That(typeTree.FindReferenceTypeName(feeds).Name, Is.EqualTo("Feeds"));
                    Assert.That(
                        typeTree.IsTypeOf(new NodeId("PumpType", pump.NamespaceIndex), ObjectTypeIds.FileType),
                        Is.True);

                    // the other direction: a node of the provider with a type in memory.
                    raw.Refer("Tools", supplies, station);
                    List<ReferenceDescription> references = await BrowseTypeAsync(
                        raw.Id("Tools"), flows, includeSubtypes: true).ConfigureAwait(false);
                    Assert.That(references.ConvertAll(reference => reference.NodeId), Is.EqualTo(new[] { station }));
                }
            }
            finally
            {
                raw.ForgetReferences("Tools", supplies);
                await RemovePumpAsync(added, pump, timeout.Token).ConfigureAwait(false);
            }
            Assert.That(typeTree.IsKnown(supplies), Is.False);
            Assert.That(typeTree.IsKnown(feeds), Is.False);
            Assert.That(typeTree.IsKnown(flows), Is.False);
            Assert.That(typeTree.IsKnown(raw.Id("ToolsType")), Is.False);

            Task ExpectAsync(NodeId typeId, bool includeSubtypes, params NodeId[] targets)
            {
                return ExpectTargetsAsync(pump, typeId, includeSubtypes, targets);
            }
        }

        /// <summary>
        /// The type tree keeps the types of a provider that a type in memory derives from. A replacement of
        /// the provider can have another supertype for them, and the services follow it at once.
        /// </summary>
        [Test]
        public async Task ReferenceTypesFollowTheReplacementOfTheirProviderAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            NodeId station = InMemoryId("Plant.Line.Station");
            NodeId line = InMemoryId("Plant.Line");
            NodeId pump = default;
            var provider = new DictionaryNodeProvider(ReloadNamespaceUri);
            NodeManagerSlot slot = await AddProviderAsync(() => provider, timeout.Token).ConfigureAwait(false);
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(CreatePumpFactory(
                        derives: true, hasHooks: false, fails: false, id => pump = id, provider))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                await ExpectAsync(ReferenceTypeIds.NonHierarchicalReferences, ReferenceTypeIds.HierarchicalReferences)
                    .ConfigureAwait(false);

                await ReplaceProviderAsync(
                    slot,
                    () => provider = new DictionaryNodeProvider(ReloadNamespaceUri)
                    {
                        FlowsSuperType = ReferenceTypeIds.Organizes
                    },
                    timeout.Token).ConfigureAwait(false);

                await ExpectAsync(ReferenceTypeIds.HierarchicalReferences, ReferenceTypeIds.NonHierarchicalReferences)
                    .ConfigureAwait(false);
            }
            finally
            {
                await RemovePumpAsync(added, pump, timeout.Token).ConfigureAwait(false);
                await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
            }

            async Task ExpectAsync(NodeId superType, NodeId otherType)
            {
                await ExpectTargetsAsync(pump, provider.Id("Flows"), true, line, station).ConfigureAwait(false);
                await ExpectTargetsAsync(pump, superType, true, line, station).ConfigureAwait(false);
                await ExpectTargetsAsync(pump, ReferenceTypeIds.References, true, line, station)
                    .ConfigureAwait(false);
                await ExpectTargetsAsync(pump, otherType, true).ConfigureAwait(false);

                // the other direction: a node of the provider with a type in memory.
                provider.Refer("Tools", new NodeId("Supplies", pump.NamespaceIndex), station);
                foreach (NodeId typeId in new[] { superType, otherType })
                {
                    List<ReferenceDescription> references = await BrowseTypeAsync(
                        provider.Id("Tools"), typeId, includeSubtypes: true).ConfigureAwait(false);
                    Assert.That(
                        references.Exists(reference => reference.NodeId == station),
                        Is.EqualTo(typeId == superType),
                        typeId.ToString());
                }
            }
        }

        /// <summary>
        /// Checks which of the station and the line Browse and TranslateBrowsePathsToNodeIds find with the
        /// references of a type.
        /// </summary>
        private async Task ExpectTargetsAsync(
            NodeId pump, NodeId typeId, bool includeSubtypes, params NodeId[] targets)
        {
            NodeId station = InMemoryId("Plant.Line.Station");
            NodeId line = InMemoryId("Plant.Line");
            List<ReferenceDescription> references = await BrowseTypeAsync(pump, typeId, includeSubtypes)
                .ConfigureAwait(false);
            references.RemoveAll(reference => reference.NodeId != line && reference.NodeId != station);
            Assert.That(
                references.ConvertAll(reference => ExpandedNodeId.ToNodeId(
                    reference.NodeId, m_server.CurrentInstance.NamespaceUris)),
                Is.EquivalentTo(targets),
                typeId.ToString());
            foreach ((string name, NodeId target) in new[] { ("Line", line), ("Station", station) })
            {
                RelativePathElement element = Element(typeId, name, line.NamespaceIndex);
                element.IncludeSubtypes = includeSubtypes;
                BrowsePathResult translated = await TranslateAsync(pump, element).ConfigureAwait(false);
                Assert.That(
                    translated.StatusCode,
                    Is.EqualTo(targets.Contains(target) ? StatusCodes.Good : StatusCodes.BadNoMatch),
                    typeId + " " + name);
            }
        }

        /// <summary>
        /// Removes the node manager of <see cref="CreatePumpFactory"/>. The types of a node manager that is
        /// removed at runtime stay, so they go before it.
        /// </summary>
        private async Task RemovePumpAsync(LifecycleResult added, NodeId pump, CancellationToken cancellationToken)
        {
            Assert.That(added.Registrations[0].TryGetNodeManager(out IAsyncNodeManager? owner), Is.True);
            IAddressSpaceEditor addressSpace = ((AsyncCustomNodeManager)owner!).AddressSpace;
            await addressSpace.RemoveNodeAsync(new NodeId("Supplies", pump.NamespaceIndex), cancellationToken)
                .ConfigureAwait(false);
            await addressSpace.RemoveNodeAsync(new NodeId("PumpType", pump.NamespaceIndex), cancellationToken)
                .ConfigureAwait(false);
            await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The types of an in-memory node manager can derive from those of a provider that is added with it, when
        /// the provider comes first.
        /// </summary>
        [Test]
        public async Task TypeCanDeriveFromAProviderOfTheSameChangeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var provider = new DictionaryNodeProvider(SourceNamespaceUri);
            TypeTable typeTree = m_server.CurrentInstance.TypeTree;

            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync(
                    CreateDerivingFactories(provider).ToList().ConvertAll(LifecycleChange.Add).ToArrayOf(),
                    timeout.Token)
                .ConfigureAwait(false);

            NodeId derived = DerivedTypeId(m_server);
            Assert.That(typeTree.IsTypeOf(derived, provider.Id("Flows")), Is.True);
            Assert.That(
                typeTree.FindReferenceTypeName(provider.Id("Feeds")),
                Is.EqualTo(new QualifiedName("Feeds", provider.NamespaceIndex)));
            foreach (NodeManagerRegistrationSnapshot registration in added.Registrations.ToList())
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(registration.Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The same holds for the node managers a server starts with.
        /// </summary>
        [Test]
        public async Task TypeCanDeriveFromAProviderTheServerStartsWithAsync()
        {
            var provider = new DictionaryNodeProvider(SourceNamespaceUri);
            var fixture = new ServerFixture<StandardServer>(telemetry =>
            {
                var server = new StandardServer(telemetry);
                foreach (IAsyncNodeManagerFactory factory in CreateDerivingFactories(provider).ToList())
                {
                    server.AddNodeManager(factory);
                }
                return server;
            })
            {
                SecurityNone = true
            };
            await fixture.LoadConfigurationAsync().ConfigureAwait(false);
            StandardServer started = await fixture.StartAsync().ConfigureAwait(false);
            try
            {
                Assert.That(
                    started.CurrentInstance.TypeTree.IsTypeOf(DerivedTypeId(started), provider.Id("Flows")), Is.True);
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private const string SourceNamespaceUri = "urn:opcfoundation.org:tests:providers:source";
        private const string DerivedNamespaceUri = "urn:opcfoundation.org:tests:providers:derived";

        /// <summary>
        /// The factory of a provider, and the one of a node manager whose reference type derives from the type
        /// "Feeds" of that provider.
        /// </summary>
        private static ArrayOf<IAsyncNodeManagerFactory> CreateDerivingFactories(DictionaryNodeProvider provider)
        {
            return
            [
                NodeProviders.CreateFactory((_, _) => provider, SourceNamespaceUri),
                new FluentNodeManagerFactory(
                    definition => definition.AddNodes(context =>
                    {
                        ushort ns = (ushort)context.NamespaceUris.GetIndexOrAppend(DerivedNamespaceUri);
                        return
                        [
                            new ReferenceTypeState
                            {
                                NodeId = new NodeId("Supplies", ns),
                                BrowseName = new QualifiedName("Supplies", ns),
                                DisplayName = LocalizedText.From("Supplies"),
                                SuperTypeId = provider.Id("Feeds")
                            }
                        ];
                    }),
                    DerivedNamespaceUri)
            ];
        }

        private static NodeId DerivedTypeId(StandardServer server)
        {
            return new NodeId("Supplies", (ushort)server.CurrentInstance.NamespaceUris.GetIndex(DerivedNamespaceUri));
        }

        /// <summary>
        /// An activation that fails leaves no type of the provider in the type tree.
        /// </summary>
        [Test]
        public void FailedActivationForgetsTheTypesOfTheProvider([Values] bool hasHooks)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId pump = default;

            Assert.That(
                async () => await m_server.NodeManagerLifecycle.ApplyAsync(
                    [LifecycleChange.Add(CreatePumpFactory(derives: true, hasHooks, fails: true, id => pump = id))],
                    timeout.Token).ConfigureAwait(false),
                Throws.InvalidOperationException.With.Message.EqualTo("The configuration fails."));

            Assert.That(pump.IsNull, Is.False);
            foreach (NodeId typeId in new[] { new NodeId("Supplies", pump.NamespaceIndex), raw.Id("Feeds"), raw.Id("Flows") })
            {
                Assert.That(m_server.CurrentInstance.TypeTree.IsKnown(typeId), Is.False, typeId.ToString());
            }
        }

        /// <summary>
        /// Every reference type the host asks the provider about counts towards the work of a
        /// translation, in addition to the references, also when no reference matches.
        /// </summary>
        [Test]
        public async Task TranslateOfTooManyReferenceTypesIsTooComplexAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            for (int ii = 0; ii < NodeManagerServiceDispatcher.MaxTranslateBrowsePathWork * 3 / 4; ii++)
            {
                raw.Refer("Tools", raw.Id("Unknown" + ii), raw.Id("Plant.Line.Station"));
            }
            try
            {
                RelativePathElement element = Element(ReferenceTypeIds.HasEffect, "Station", raw.NamespaceIndex);
                element.IncludeSubtypes = true;
                BrowsePathResult result = await TranslateAsync(raw.Id("Tools"), element).ConfigureAwait(false);

                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadQueryTooComplex));
                Assert.That(result.Targets.Count, Is.Zero);

                // the limit is that of the translation, not of what follows it with the same context.
                using OperationContext context = CreateContext(RequestType.TranslateBrowsePathsToNodeIds);
                (ArrayOf<BrowsePathResult> results, _) = await m_server.CurrentInstance.NodeManager
                    .TranslateBrowsePathsToNodeIdsAsync(
                        context,
                        [
                            new BrowsePath
                            {
                                StartingNode = raw.Id("Tools"),
                                RelativePath = new RelativePath { Elements = [element] }
                            }
                        ]).ConfigureAwait(false);
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadQueryTooComplex));
                Assert.That(context.Execution.TranslateBudget, Is.Null);
            }
            finally
            {
                raw.ForgetReferences("Tools", typeId => typeId.IdentifierAsString.StartsWith("Unknown", StringComparison.Ordinal));
            }
        }

        /// <summary>
        /// A provider can tell from the form of an id that it owns the node, and only later that there
        /// is none. As a reference type it is invalid then. Another failure is reported as it is.
        /// </summary>
        [Test]
        public async Task ReferenceTypeTheProviderDoesNotHaveIsInvalidAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            try
            {
                Assert.That(
                    await BrowseStatusAsync(raw.Id("Remote.Type")).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadReferenceTypeIdInvalid));

                raw.Overlays["Flows"] = _ => throw new ServiceResultException(StatusCodes.BadDeviceFailure);
                Assert.That(
                    await BrowseStatusAsync(raw.Id("Flows")).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadDeviceFailure));
            }
            finally
            {
                raw.Overlays.Clear();
            }

            async Task<StatusCode> BrowseStatusAsync(NodeId typeId)
            {
                BrowseDescription description = Describe(raw.Id("Tools"), BrowseDirection.Forward);
                description.ReferenceTypeId = typeId;
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                BrowseResponse response = await m_server.BrowseAsync(
                    m_secureChannelContext, m_requestHeader, null, 0, [description], RequestLifetime.None)
                    .ConfigureAwait(false);
                return response.Results[0].StatusCode;
            }
        }

        /// <summary>
        /// Reads the forward references of a type one at a time, so every one but the first comes from a
        /// continuation point.
        /// </summary>
        private async Task<List<ReferenceDescription>> BrowseTypeAsync(
            NodeId nodeId, NodeId typeId, bool includeSubtypes)
        {
            BrowseDescription description = Describe(nodeId, BrowseDirection.Forward);
            description.ReferenceTypeId = typeId;
            description.IncludeSubtypes = includeSubtypes;
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            BrowseResponse response = await m_server.BrowseAsync(
                m_secureChannelContext, m_requestHeader, null, 1, [description], RequestLifetime.None)
                .ConfigureAwait(false);
            BrowseResult result = response.Results[0];
            var references = new List<ReferenceDescription>();
            while (true)
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), typeId.ToString());
                Assert.That(result.References.Count, Is.LessThanOrEqualTo(1));
                references.AddRange(result.References.ToList());
                if (result.ContinuationPoint.IsEmpty)
                {
                    return references;
                }
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                BrowseNextResponse next = await m_server.BrowseNextAsync(
                    m_secureChannelContext, m_requestHeader, false, [result.ContinuationPoint], RequestLifetime.None)
                    .ConfigureAwait(false);
                result = next.Results[0];
            }
        }

        /// <summary>
        /// Creates the factory of a node manager with a pump that has a reference of the provider's type
        /// "Feeds" to the line.
        /// </summary>
        /// <param name="derives">
        /// Whether it also has the reference type "Supplies" that derives from it, which the pump uses for
        /// the station, and an ObjectType that derives from one of the provider.
        /// </param>
        /// <param name="hasHooks">Whether the types are registered before the nodes, for the hooks.</param>
        /// <param name="fails">Whether the activation fails after the nodes are registered.</param>
        /// <param name="created">Gets the id of the pump.</param>
        /// <param name="provider">The provider of the types, or null for the raw one of the server.</param>
        private FluentNodeManagerFactory CreatePumpFactory(
            bool derives,
            bool hasHooks,
            bool fails,
            Action<NodeId> created,
            DictionaryNodeProvider? provider = null)
        {
            const string namespaceUri = "urn:opcfoundation.org:tests:providers:pump";
            DictionaryNodeProvider raw = provider ?? m_server.RawProvider;
            NodeId station = InMemoryId("Plant.Line.Station");
            NodeId line = InMemoryId("Plant.Line");
            return new FluentNodeManagerFactory(
                definition =>
                {
                    definition.AddNodes(CreateNodes);
                    if (hasHooks)
                    {
                        definition.OnInstanceOf<BaseObjectState>(
                            ObjectTypeIds.BaseObjectType, (_, node) => node.Description = LocalizedText.From("Hooked"));
                    }
                    if (fails)
                    {
                        definition.Configure((_, _) => throw new InvalidOperationException("The configuration fails."));
                    }
                },
                namespaceUri);

            NodeStateCollection CreateNodes(ISystemContext context)
            {
                ushort ns = (ushort)context.NamespaceUris.GetIndexOrAppend(namespaceUri);
                var pump = new BaseObjectState(null)
                {
                    NodeId = new NodeId("Pump", ns),
                    BrowseName = new QualifiedName("Pump", ns),
                    DisplayName = LocalizedText.From("Pump"),
                    TypeDefinitionId = ObjectTypeIds.BaseObjectType
                };
                pump.AddReference(ReferenceTypeIds.Organizes, true, ObjectIds.ObjectsFolder);
                pump.AddReference(raw.Id("Feeds"), false, line);
                created(pump.NodeId);
                if (!derives)
                {
                    return [pump];
                }
                var supplies = new ReferenceTypeState
                {
                    NodeId = new NodeId("Supplies", ns),
                    BrowseName = new QualifiedName("Supplies", ns),
                    DisplayName = LocalizedText.From("Supplies"),
                    SuperTypeId = raw.Id("Feeds")
                };
                var pumpType = new BaseObjectTypeState
                {
                    NodeId = new NodeId("PumpType", ns),
                    BrowseName = new QualifiedName("PumpType", ns),
                    DisplayName = LocalizedText.From("PumpType"),
                    SuperTypeId = raw.Id("SpecialToolsType")
                };
                pump.AddReference(supplies.NodeId, false, station);
                return [pump, supplies, pumpType];
            }
        }
    }
}
