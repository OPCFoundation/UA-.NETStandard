// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.AI.Client;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.Client;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// Follows the repeating declaration and checks the actual type of both ends of each live relation.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AiModelManagement-ReferenceTypes-03")]
        public Task SignedModelRelationshipsUseTheDeclaredTargetTypesAsync()
        {
            return WithFallbackAsync(async (session, _, _, fixture, _, _, ct) =>
            {
                ushort ns = checked((ushort)session.NamespaceUris.GetIndex(Namespaces.AI));
                var modelType = new NodeId(61, ns);
                var deploymentType = new NodeId(85, ns);
                var evaluatedBy = new NodeId(54, ns);
                NodeId placeholder = await EvaluationChildAsync(
                    session, modelType, "<EvaluationRun>", Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                await AssertSingleTargetAsync(session, placeholder, Ua.ReferenceTypeIds.HasTypeDefinition,
                    new NodeId(151, ns), ct).ConfigureAwait(false);
                await AssertSingleTargetAsync(session, placeholder, Ua.ReferenceTypeIds.HasModellingRule,
                    Ua.ObjectIds.ModellingRule_OptionalPlaceholder, ct).ConfigureAwait(false);
                await AssertSingleTargetAsync(session, modelType, evaluatedBy, placeholder, ct).ConfigureAwait(false);

                NodeId root = await BrowseAiRootAsync(session, ct).ConfigureAwait(false);
                var pending = new Queue<NodeId>();
                var visited = new HashSet<NodeId> { root };
                pending.Enqueue(root);
                int fallbacks = 0;
                while (pending.TryDequeue(out NodeId current))
                {
                    await foreach (ReferenceDescription child in session.EnumerateReferencesAsync(
                        current, Ua.ReferenceTypeIds.HierarchicalReferences, nodeClassMask: (uint)NodeClass.Object,
                        ct: ct).ConfigureAwait(false))
                    {
                        NodeId id = LocalDiscoveryTarget(child.NodeId, session);
                        if (visited.Add(id))
                        {
                            pending.Enqueue(id);
                        }
                    }
                    foreach ((uint relation, uint targetType) in s_modelRelationships)
                    {
                        ArrayOf<ReferenceDescription> links = await BrowseDiscoveryReferencesAsync(
                            session, current, new NodeId(relation, ns), ct).ConfigureAwait(false);
                        for (int i = 0; i < links.Count; i++)
                        {
                            NodeId target = LocalDiscoveryTarget(links[i].NodeId, session);
                            await AssertSingleTargetAsync(session, current, Ua.ReferenceTypeIds.HasTypeDefinition,
                                relation == 52 ? deploymentType : modelType, ct).ConfigureAwait(false);
                            await AssertSingleTargetAsync(session, target, Ua.ReferenceTypeIds.HasTypeDefinition,
                                new NodeId(targetType, ns), ct).ConfigureAwait(false);
                            if (relation == 52)
                            {
                                Assert.That(current, Is.Not.EqualTo(target));
                                fallbacks++;
                            }
                            else
                            {
                                Assert.Fail($"Unexpected relation {relation} on a configured-only host: {current}.");
                            }
                        }
                    }
                }
                Assert.That(fallbacks, Is.EqualTo(1));
                Assert.That((await fixture.Client.DiscoverSourcesAsync(ct).ConfigureAwait(false)).Count, Is.EqualTo(1));
            }, optIn: true, configureServices: services =>
                services.Configure<AIOptions>(options => options.EnableCatalogue = true));
        }

        /// <summary>
        /// Checks both the source contract and the distinction between discovery and import provenance.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Federation-01")]
        public Task SignedSourceExposesMandatoryPropertiesWithoutClaimingAnImportAsync()
        {
            return WithCatalogueAsync(async (session, client, _, ct) =>
            {
                ushort ns = checked((ushort)session.NamespaceUris.GetIndex(Namespaces.AI));
                ArrayOf<ReferenceDescription> types = await BrowseDiscoveryReferencesAsync(
                    session, Ua.ObjectTypeIds.BaseObjectType, Ua.ReferenceTypeIds.HasSubtype, ct).ConfigureAwait(false);
                ReferenceDescription type = RequireDiscoveryChild(
                    types, new QualifiedName("ModelSourceType", ns), NodeClass.ObjectType);
                NodeId sourceType = LocalDiscoveryTarget(type.NodeId, session);
                Assert.That(sourceType, Is.EqualTo(new NodeId(133, ns)));
                ArrayOf<ReferenceDescription> declarations = await BrowseDiscoveryReferencesAsync(
                    session, sourceType, Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                foreach (string name in s_sourceProperties.Keys)
                {
                    ReferenceDescription declaration = RequireDiscoveryChild(
                        declarations, new QualifiedName(name, ns), NodeClass.Variable);
                    await AssertSingleTargetAsync(session, LocalDiscoveryTarget(declaration.NodeId, session),
                        Ua.ReferenceTypeIds.HasModellingRule, Ua.ObjectIds.ModellingRule_Mandatory, ct)
                        .ConfigureAwait(false);
                }

                NodeId root = await BrowseAiRootAsync(session, ct).ConfigureAwait(false);
                NodeId folder = await EvaluationChildAsync(
                    session, root, "Sources", Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                ArrayOf<ReferenceDescription> children = await client.Operations
                    .BrowseHierarchicalObjectsAsync(folder, ct).ConfigureAwait(false);
                Assert.That(children.Count, Is.EqualTo(1));
                NodeId source = LocalDiscoveryTarget(children[0].NodeId, session);
                await AssertSingleTargetAsync(session, source, Ua.ReferenceTypeIds.HasTypeDefinition, sourceType, ct)
                    .ConfigureAwait(false);
                foreach ((string name, Variant expected) in s_sourceProperties)
                {
                    NodeId id = await EvaluationChildAsync(session, source, name, Ua.ReferenceTypeIds.HasProperty, ct)
                        .ConfigureAwait(false);
                    DataValue value = await session.ReadValueAsync(id, ct).ConfigureAwait(false);
                    Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good), name);
                    Assert.That(value.WrappedValue, Is.EqualTo(expected), name);
                }
                ArrayOf<NodeId> models = await client.DiscoverModelsAsync(ct).ConfigureAwait(false);
                Assert.That(models.Count, Is.EqualTo(1));
                AIModelSnapshot model = await client.Model(models[0]).ReadAsync(ct).ConfigureAwait(false);
                Assert.That(model.Name, Is.EqualTo("configured"));
                Assert.That(model.Publisher, Is.EqualTo("test"));
                Assert.That(model.ImportedVersionId.IsNull, Is.True);
                ArrayOf<ReferenceDescription> imports = await BrowseDiscoveryReferencesAsync(
                    session, models[0], new NodeId(53, ns), ct).ConfigureAwait(false);
                Assert.That(imports.IsEmpty, Is.True);
            });
        }

        /// <summary>
        /// Probes the controlled backend on both paths before reading the entire inventory one item at a time.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Federation-02")]
        [Category("CTT-AI-Federation-13")]
        public Task SourceProbeAndPagedNameFiltersReflectTheBackendAsync()
        {
            return WithCatalogueAsync(async (session, client, backend, ct) =>
            {
                AIModelSourceClient source = await FindSourceAsync(client, ct).ConfigureAwait(false);
                NodeId status = await EvaluationChildAsync(session, source.SourceNodeId, "Reachability",
                    Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                foreach (bool reachable in s_probeSequence)
                {
                    backend.Reachable = reachable;
                    AISourceConnectionResult probe = await source.TestConnectionAsync(ct).ConfigureAwait(false);
                    Assert.That(probe.Reachable, Is.EqualTo(reachable));
                    DataValue read = await session.ReadValueAsync(status, ct).ConfigureAwait(false);
                    Assert.That(read.StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(read.WrappedValue, Is.EqualTo(Variant.From(reachable ? 1 : 2)));
                }
                string[] all = await NamesAsync(string.Empty).ConfigureAwait(false);
                Assert.That(all, Is.EquivalentTo(backend.Models.Select(model => model.Name)));
                foreach (string filter in s_nameFilters)
                {
                    string[] actual = await NamesAsync(filter).ConfigureAwait(false);
                    Assert.That(actual, Is.EquivalentTo(all.Where(name =>
                        name.Contains(filter, StringComparison.Ordinal))), filter);
                }

                async Task<string[]> NamesAsync(string filter)
                {
                    var names = new List<string>();
                    ByteString next = ByteString.Empty;
                    do
                    {
                        AISourceModelListResult page = await source.ListModelsAsync(filter, 1, next, ct)
                            .ConfigureAwait(false);
                        next = page.ContinuationPoint;
                        Assert.That(page.Models.Count, Is.LessThanOrEqualTo(1));
                        if (page.Models.Count == 0)
                        {
                            Assert.That(next.IsEmpty, Is.True);
                            break;
                        }
                        Assert.That(page.Models[0].Name, Is.Not.Null);
                        names.Add(page.Models[0].Name!);
                        Assert.That(names, Has.Count.LessThanOrEqualTo(backend.Models.Count));
                    }
                    while (!next.IsEmpty);
                    return [.. names];
                }
            });
        }

        /// <summary>
        /// Requires invalid continuation status and empty outputs on the actual Call service, not a proxy exception.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Federation-14")]
        public Task SourcePagesPinOrderedIdentityAcrossInventoryChangesAsync()
        {
            return WithCatalogueAsync(async (session, client, backend, ct) =>
            {
                AIModelSourceClient source = await FindSourceAsync(client, ct).ConfigureAwait(false);
                NodeId method = await client.Operations.ResolveChildAsync(source.SourceNodeId, "ListModels", ct)
                    .ConfigureAwait(false);
                ByteString next = await FirstPageAsync().ConfigureAwait(false);
                backend.Models.Add(new BackendModel { Publisher = "a", Name = "extra", Version = "1" });
                await RejectAsync(next).ConfigureAwait(false);
                next = await FirstPageAsync().ConfigureAwait(false);
                backend.Models.RemoveAt(backend.Models.Count - 1);
                await RejectAsync(next).ConfigureAwait(false);
                next = await FirstPageAsync().ConfigureAwait(false);
                await RejectAsync(next, "Pump").ConfigureAwait(false);
                await RejectAsync(ByteString.From([1, 0, 0, 0])).ConfigureAwait(false);
                next = ByteString.Empty;
                foreach ((string publisher, string name, string version) in s_orderedIdentities)
                {
                    AISourceModelListResult page = await source.ListModelsAsync(string.Empty, 1, next, ct)
                        .ConfigureAwait(false);
                    Assert.That(page.Models.Count, Is.EqualTo(1));
                    ModelReferenceDataType model = page.Models[0];
                    Assert.That((model.Publisher, model.Name, model.Version), Is.EqualTo((publisher, name, version)));
                    next = page.ContinuationPoint;
                    backend.Models.Reverse();
                }
                Assert.That(next.IsEmpty, Is.True);

                async Task<ByteString> FirstPageAsync()
                {
                    AISourceModelListResult first = await source.ListModelsAsync(string.Empty, 1, ByteString.Empty, ct)
                        .ConfigureAwait(false);
                    Assert.That(first.Models.Count, Is.EqualTo(1));
                    Assert.That(first.Models[0].Name, Is.EqualTo("Pump"));
                    Assert.That(first.ContinuationPoint.Length, Is.Positive);
                    return first.ContinuationPoint;
                }

                async Task RejectAsync(ByteString point, string filter = "")
                {
                    CallResponse response = await session.CallAsync(null,
                        [new CallMethodRequest
                        {
                            ObjectId = source.SourceNodeId,
                            MethodId = method,
                            InputArguments = [Variant.From(filter), Variant.From(1u), Variant.From(point)]
                        }], ct).ConfigureAwait(false);
                    Assert.That(response.Results.Count, Is.EqualTo(1));
                    Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
                    Assert.That(response.Results[0].OutputArguments.Count, Is.Zero);
                }
            });
        }

        private static async Task AssertSingleTargetAsync(
            ISession session, NodeId source, NodeId edge, NodeId target, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> refs = await BrowseDiscoveryReferencesAsync(session, source, edge, ct)
                .ConfigureAwait(false);
            Assert.That(refs.Count, Is.EqualTo(1));
            Assert.That(LocalDiscoveryTarget(refs[0].NodeId, session), Is.EqualTo(target));
        }

        private static async Task<AIModelSourceClient> FindSourceAsync(AIClient client, CancellationToken ct)
        {
            ArrayOf<NodeId> sources = await client.DiscoverSourcesAsync(ct).ConfigureAwait(false);
            Assert.That(sources.Count, Is.EqualTo(1));
            return client.Source(sources[0]);
        }

        private static Task WithCatalogueAsync(
            Func<ISession, AIClient, FakeInferenceBackend, CancellationToken, Task> run)
        {
            var backend = new FakeInferenceBackend("catalogue");
            foreach ((string publisher, string name, string version) in s_orderedIdentities.Reverse())
            {
                backend.Models.Add(new BackendModel { Publisher = publisher, Name = name, Version = version });
            }
            return RunSignedAiFixtureAsync((session, _, telemetry, ct) =>
                run(session, new AIClient(session, telemetry), backend, ct), configureServices: services =>
            {
                services.AddSingleton(new InferenceBackends(backend));
                services.Configure<AIOptions>(options =>
                {
                    options.EnableCatalogue = true;
                    options.SourceId = "local-catalogue";
                });
                services.Configure<InferenceBackendOptions>(options => options.EndpointUri = "http://localhost:5273/");
            });
        }

        private static readonly bool[] s_probeSequence = [true, false, true];

        private static readonly (uint Relation, uint TargetType)[] s_modelRelationships =
            [(51, 61), (52, 85), (53, 170), (54, 151)];

        private static readonly string[] s_nameFilters = ["Pump", "pump", "*", "ump", "absent", "publisher"];

        private static readonly Dictionary<string, Variant> s_sourceProperties = new(StringComparer.Ordinal)
        {
            ["SourceId"] = Variant.From("local-catalogue"),
            ["EndpointUri"] = Variant.From("http://localhost:5273/"),
            ["ApiDialect"] = Variant.From(1),
            ["AuthenticationKind"] = Variant.From(0),
            ["Reachability"] = Variant.From(0)
        };

        private static readonly (string Publisher, string Name, string Version)[] s_orderedIdentities =
        [
            ("a", "Pump", "1"),
            ("a", "Pump", "2"),
            ("a", "X*Pump", "1"),
            ("a", "pump", "1"),
            ("a", "\uE000", "1"),
            ("a", "\U00010000", "1"),
            ("publisher", "Pump", "1")
        ];
    }
}
