// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.AI.Inference;
using Opc.Ua.Client;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// Follows the learning job's own Running declaration, not the state on its base type.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AI-Learning-Capture-01")]
        public Task SignedLearningJobDeclaresCollectionAndRunningSubmachineAsync()
        {
            return WithReadOnlyAiSessionAsync(async (session, ct) =>
            {
                ushort ns = await ReadSignedProfileContextAsync(session, ct).ConfigureAwait(false);
                NodeId stateMachine = await SubtypeAsync(Ua.ObjectTypeIds.BaseObjectType,
                    new QualifiedName("StateMachineType")).ConfigureAwait(false);
                NodeId finite = await SubtypeAsync(stateMachine, new QualifiedName("FiniteStateMachineType"))
                    .ConfigureAwait(false);
                NodeId job = await SubtypeAsync(finite, new QualifiedName("AiJobType", ns)).ConfigureAwait(false);
                NodeId learning = await SubtypeAsync(job, new QualifiedName("LearningJobType", ns))
                    .ConfigureAwait(false);

                ArrayOf<ReferenceDescription> members = await BrowseDiscoveryReferencesAsync(
                    session, learning, Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                NodeId start = Member(new QualifiedName("StartCollection", ns), NodeClass.Method);
                NodeId stop = Member(new QualifiedName("StopCollection", ns), NodeClass.Method);
                Assert.That(stop, Is.Not.EqualTo(start));
                NodeId phase = Member(new QualifiedName("LearningState", ns), NodeClass.Object);
                NodeId expectedType = await SubtypeAsync(finite, new QualifiedName("LearningStateMachineType", ns))
                    .ConfigureAwait(false);
                ArrayOf<ReferenceDescription> types = await BrowseDiscoveryReferencesAsync(
                    session, phase, Ua.ReferenceTypeIds.HasTypeDefinition, ct).ConfigureAwait(false);
                Assert.That(types.Count, Is.EqualTo(1));
                Assert.That(LocalDiscoveryTarget(types[0].NodeId, session), Is.EqualTo(expectedType));

                NodeId running = Member(new QualifiedName("Running"), NodeClass.Object);
                ArrayOf<ReferenceDescription> machines = await BrowseDiscoveryReferencesAsync(
                    session, running, Ua.ReferenceTypeIds.HasSubStateMachine, ct).ConfigureAwait(false);
                Assert.That(machines.Count, Is.EqualTo(1));
                Assert.That(LocalDiscoveryTarget(machines[0].NodeId, session), Is.EqualTo(phase));

                async Task<NodeId> SubtypeAsync(NodeId parent, QualifiedName name)
                {
                    ArrayOf<ReferenceDescription> children = await BrowseDiscoveryReferencesAsync(
                        session, parent, Ua.ReferenceTypeIds.HasSubtype, ct).ConfigureAwait(false);
                    return LocalDiscoveryTarget(RequireDiscoveryChild(children, name, NodeClass.ObjectType).NodeId,
                        session);
                }

                NodeId Member(QualifiedName name, NodeClass nodeClass) =>
                    LocalDiscoveryTarget(RequireDiscoveryChild(members, name, nodeClass).NodeId, session);
            });
        }

        /// <summary>
        /// Checks each local binding against its own policy, retention setting and live enumeration labels.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Category("CTT-AiModelManagement-DataTypes-04")]
        [Category("CTT-AI-Residency-01")]
        public Task SignedDeploymentPropertiesMatchBothLocalBindingsAsync()
        {
            return WithFallbackAsync(async (session, _, _, fixture, source, alternate, ct) =>
            {
                ushort ns = await ReadSignedProfileContextAsync(session, ct).ConfigureAwait(false);
                ArrayOf<ReferenceDescription> enums = await BrowseDiscoveryReferencesAsync(
                    session, Ua.DataTypeIds.Enumeration, Ua.ReferenceTypeIds.HasSubtype, ct).ConfigureAwait(false);
                await CheckBindingAsync(fixture.Primary.NodeId, "primary", "FallBackTo", true).ConfigureAwait(false);
                await CheckBindingAsync(fixture.Target.NodeId, "fallback", "Fail", false).ConfigureAwait(false);
                Assert.That(source.Attempts, Is.Zero);
                AssertNoAlternate(alternate);

                async Task CheckBindingAsync(NodeId deployment, string id, string policy, bool retainsInput)
                {
                    ArrayOf<ReferenceDescription> fields = await BrowseDiscoveryReferencesAsync(
                        session, deployment, Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                    Assert.That(await ValueAsync("DeploymentId").ConfigureAwait(false), Is.EqualTo(Variant.From(id)));
                    Assert.That(await ValueAsync("DataJurisdiction").ConfigureAwait(false),
                        Is.EqualTo(Variant.From(k_fallbackJurisdiction)), id);
                    Assert.That(await ValueAsync("EgressPermitted").ConfigureAwait(false),
                        Is.EqualTo(Variant.From(false)), id);
                    Assert.That(await ValueAsync("RetainsInput").ConfigureAwait(false),
                        Is.EqualTo(Variant.From(retainsInput)), id);

                    await CheckEnumAsync("State", "DeploymentStateEnum", "Ready").ConfigureAwait(false);
                    await CheckEnumAsync("InferenceLocation", "InferenceLocationEnum", "OnServer")
                        .ConfigureAwait(false);
                    await CheckEnumAsync("VersionBinding", "VersionBindingEnum", "Pinned").ConfigureAwait(false);
                    await CheckEnumAsync("FallbackPolicy", "FallbackPolicyEnum", policy).ConfigureAwait(false);

                    NodeId Property(string name) => LocalDiscoveryTarget(
                        RequireDiscoveryChild(fields, new QualifiedName(name, ns), NodeClass.Variable).NodeId, session);

                    Task<Variant> ValueAsync(string name) =>
                        ReadSignedAttributeAsync(session, Property(name), Attributes.Value, ct);

                    async Task CheckEnumAsync(string name, string typeName, string expected)
                    {
                        string label = $"{id}.{name}";
                        NodeId type = LocalDiscoveryTarget(RequireDiscoveryChild(
                            enums, new QualifiedName(typeName, ns), NodeClass.DataType).NodeId, session);
                        Variant declared = await ReadSignedAttributeAsync(session, Property(name), Attributes.DataType,
                            ct).ConfigureAwait(false);
                        Assert.That(declared, Is.EqualTo(Variant.From(type)), label);
                        Variant number = await ValueAsync(name).ConfigureAwait(false);
                        Assert.That(number.TryGetValue(out int ordinal), Is.True, label);
                        ArrayOf<ReferenceDescription> properties = await BrowseDiscoveryReferencesAsync(
                            session, type, Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                        NodeId strings = LocalDiscoveryTarget(RequireDiscoveryChild(
                            properties, new QualifiedName("EnumStrings"), NodeClass.Variable).NodeId, session);
                        Variant names = await ReadSignedAttributeAsync(session, strings, Attributes.Value, ct)
                            .ConfigureAwait(false);
                        Assert.That(names.TryGetValue(out ArrayOf<LocalizedText> labels), Is.True, label);
                        Assert.That(ordinal, Is.InRange(0, labels.Count - 1), label);
                        Assert.That(labels[ordinal].Text, Is.EqualTo(expected), label);
                    }
                }
            }, optIn: true, configureServices: services =>
                services.Configure<InferenceBackendOptions>(options => options.RetainsInput = true));
        }

        private static async Task<ushort> ReadSignedProfileContextAsync(ISession session, CancellationToken ct)
        {
            Variant value = await ReadSignedAttributeAsync(session,
                Ua.VariableIds.Server_ServerCapabilities_ServerProfileArray, Attributes.Value, ct)
                    .ConfigureAwait(false);
            Assert.That(value.TryGetValue(out ArrayOf<string> profiles), Is.True);
            Assert.That(profiles.Count, Is.Positive);
            TestContext.Out.WriteLine($"Advertised profiles: {string.Join(", ", profiles.ToList())}");
            int ns = session.NamespaceUris.GetIndex(Namespaces.AI);
            Assert.That(ns, Is.InRange(1, ushort.MaxValue));
            return (ushort)ns;
        }

        private static async Task<Variant> ReadSignedAttributeAsync(
            ISession session, NodeId node, uint attribute, CancellationToken ct)
        {
            ReadResponse response = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = node, AttributeId = attribute }], ct).ConfigureAwait(false);
            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results.Count, Is.EqualTo(1));
            DataValue value = response.Results[0];
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good), node.ToString());
            Assert.That(value.WrappedValue.IsNull, Is.False, node.ToString());
            return value.WrappedValue;
        }
    }
}
