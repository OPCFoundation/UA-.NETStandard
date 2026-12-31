// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.OpenUsd.Client;
using Opc.Ua.OpenUsd.Scene;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Server.Scene;
using static Opc.Ua.OpenUsd.Client.Tests.OpenUsdConnectorAssetsTests;
using Ua = Opc.Ua;

namespace Opc.Ua.OpenUsd.Tests
{
    [TestFixture]
    [Category("OpenUsd")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class SignedMaterializedSceneTests
    {
        [Test]
        public async Task PublishedTargetsResolveToOneCanonicalVariableWithoutExecutingAsync()
        {
            await using StagedOpenUsdHost host = CreateHost((context, rep, descriptor, scene) =>
            {
                ushort ns = descriptor.BrowseName.NamespaceIndex;
                NodeId source = scene.AttributesByPath["/Fixture.input"].NodeId;
                rep.AddLiveBinding(context, ns, scene.Stage.NodeId, "PathOnly", Guid.NewGuid(),
                    source, "Dial", "reading", "double", OpenUsdRenderTargetKindEnum.Custom, 1);
                OpenUsdLiveBindingState binding = rep.AddLiveBinding(context, ns, descriptor.NodeId,
                    "Direct", Guid.NewGuid(), source, "Dial", "reading", "double",
                    OpenUsdRenderTargetKindEnum.Custom, 1);
                UsdMaterializationResult[] stages = [scene];
                Assert.That(stages.TryAuthorBindingTargetNodeId(context, binding, scene.Stage.NodeId,
                    "/Fixture/Dial", "reading", ns), Is.True);
            });
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            var graph = new Inventory(session);
            NodeId root = await graph.ComponentAsync(Ua.ObjectIds.Server, "OpenUSD");
            NodeId descriptor = (await graph.MembersAsync(await graph.ComponentAsync(root, "Stages"))).Single();
            NodeId rep = (await graph.MembersAsync(await graph.ComponentAsync(root, "Representations"))).Single();
            Dictionary<QualifiedName, NodeId> repFields = await graph.FieldsAsync(rep);
            Assert.That(
                await ValueAsync(session, repFields[graph.Binding("Stage")]),
                Is.EqualTo(Variant.From(descriptor)));
            string path = await graph.StringAsync(rep, graph.Binding("PrimPath"));
            Assert.That(path, Is.EqualTo("/Fixture"));
            Dictionary<QualifiedName, NodeId> fields = await graph.FieldsAsync(descriptor);
            Variant link = await ValueAsync(session, fields[graph.Binding("MaterializedStage")]);
            Assert.That(link.TryGetValue(out NodeId stage), Is.True);
            Assert.That(stage, Is.Not.EqualTo(descriptor));
            ushort sceneNs = SceneNamespace(session);
            NodeId parent = await ChildAsync(graph, stage, new QualifiedName(path[1..], sceneNs));
            NodeId input = await ChildAsync(graph, parent, new QualifiedName("input", sceneNs));
            NodeId dial = await ChildAsync(graph, parent, new QualifiedName("Dial", sceneNs));
            var target = (await graph.BrowseAsync(dial, Ua.ReferenceTypeIds.HasComponent)).Single();
            Assert.That(target.BrowseName, Is.EqualTo(new QualifiedName("reading", sceneNs)));
            Assert.That(target.NodeClass, Is.EqualTo(NodeClass.Variable));
            Assert.That(ExpandedNodeId.ToNodeId(target.TypeDefinition, session.NamespaceUris),
                Is.EqualTo(new NodeId(Scene.VariableTypes.UsdAttributeType, sceneNs)));
            NodeId sink = graph.Local(target);
            Assert.That(sink, Is.Not.EqualTo(input));
            Assert.That(await graph.StringAsync(sink, new QualifiedName("UsdTypeName", sceneNs)), Is.EqualTo("double"));

            await using var connector = new OpenUsdConnector(session, new MockUsdSink());
            var discovered = (await connector.DiscoverAllRepresentationsAsync(default)).Single();
            Assert.That(discovered.StageNodeId, Is.EqualTo(descriptor));
            Assert.That(discovered.Bindings, Has.Count.EqualTo(2));
            foreach (string name in new[] { "PathOnly", "Direct" })
            {
                NodeId binding = await graph.ComponentAsync(rep, name);
                await graph.RequireTypeAsync(binding, ObjectTypes.OpenUsdValueChangeBindingType);
                Dictionary<QualifiedName, NodeId> properties = await graph.FieldsAsync(binding);
                bool direct = name == "Direct";
                Assert.That(await ValueAsync(session, properties[graph.Binding("TargetStage")]),
                    Is.EqualTo(Variant.From(direct ? descriptor : stage)));
                Assert.That(properties.ContainsKey(graph.Binding("TargetNodeId")), Is.EqualTo(direct));
                if (direct)
                {
                    Assert.That(await ValueAsync(session, properties[graph.Binding("TargetNodeId")]),
                        Is.EqualTo(Variant.From(sink)));
                }
                string relative = await graph.StringAsync(binding, graph.Binding("TargetPrimPath"));
                string property = await graph.StringAsync(binding, graph.Binding("TargetPropertyName"));
                Assert.That(relative, Is.EqualTo("Dial"));
                Assert.That(property, Is.EqualTo("reading"));
                OpenUsdConnector.BindingInfo resolved = discovered.Bindings.Single(b => b.DescriptorNodeId == binding);
                Assert.That(resolved.SourceNodeId, Is.EqualTo(input));
                Assert.That(resolved.PrimPath, Is.EqualTo(path + "/" + relative));
                Assert.That(resolved.PropertyName, Is.EqualTo(property));
            }

            // Discovery is not execution. Change the actual source without starting the connector.
            Assert.That(await ValueAsync(session, input), Is.EqualTo(Variant.From(3.25)));
            Assert.That(await ValueAsync(session, sink), Is.EqualTo(Variant.From(8.5)));
            await WriteAsync(session, input, Variant.From(71.25), StatusCodes.Good);
            Assert.That(await ValueAsync(session, input), Is.EqualTo(Variant.From(71.25)));
            Assert.That(await ValueAsync(session, sink), Is.EqualTo(Variant.From(8.5)));
        }

        [Test]
        public async Task CanonicalWritesEnforceTypeRankAndIndependentAccessMasksAsync()
        {
            UsdAttributeState target = null!;
            await using var host = CreateHost((_, _, _, scene) =>
                target = scene.AttributesByPath["/Fixture/Dial.reading"]);
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            var graph = new Inventory(session);
            NodeId id = target.NodeId;
            byte full = AccessLevels.CurrentReadOrWrite | AccessLevels.HistoryRead;
            await CheckDeclarationAsync(full, full);
            await CheckValueAsync(8.5);
            await WriteAsync(session, id, Variant.From(14.75), StatusCodes.Good);
            await CheckValueAsync(14.75);
            await CheckDeclarationAsync(full, full);
            await WriteAsync(session, id, Variant.From("14.75"), StatusCodes.BadTypeMismatch);
            await CheckValueAsync(14.75);
            await WriteAsync(session, id, Variant.From((ArrayOf<double>)[4.0, 6.0]), StatusCodes.BadTypeMismatch);
            await CheckValueAsync(14.75);
            await WriteAsync(session, id, Variant.From(8.5), StatusCodes.Good);
            await CheckValueAsync(8.5);

            // Hold the session and payload fixed. Restrict only the user's mask, then
            // only the variable's capability, before restoring the positive control.
            target.UserAccessLevel = AccessLevels.CurrentRead;
            await CheckDeclarationAsync(full, AccessLevels.CurrentRead);
            await WriteAsync(session, id, Variant.From(14.75), StatusCodes.BadUserAccessDenied);
            await CheckValueAsync(8.5);
            target.UserAccessLevel = 0;
            Assert.That(await ChildAsync(graph, target.Parent!.NodeId, target.BrowseName), Is.EqualTo(id));
            Assert.That(await ReadAsync(session, id, Attributes.UserAccessLevel), Is.EqualTo(Variant.From((byte)0)));
            await ReadAsync(session, id, Attributes.Value, StatusCodes.BadUserAccessDenied);
            await WriteAsync(session, id, Variant.From(14.75), StatusCodes.BadUserAccessDenied);
            target.UserAccessLevel = full;
            await CheckValueAsync(8.5);
            target.AccessLevel = AccessLevels.CurrentRead;
            Assert.That(
                await ReadAsync(session, id, Attributes.AccessLevel),
                Is.EqualTo(Variant.From(AccessLevels.CurrentRead)));
            await WriteAsync(session, id, Variant.From(14.75), StatusCodes.BadNotWritable);
            await CheckValueAsync(8.5);
            target.AccessLevel = full;
            await WriteAsync(session, id, Variant.From(14.75), StatusCodes.Good);
            await CheckValueAsync(14.75);

            async Task CheckValueAsync(double expected)
            {
                Assert.That(await ValueAsync(session, id), Is.EqualTo(Variant.From(expected)));
                Assert.That(target.Value, Is.EqualTo(Variant.From(expected)));
            }

            async Task CheckDeclarationAsync(byte access, byte user)
            {
                Assert.That(await ReadAsync(session, id, Attributes.AccessLevel), Is.EqualTo(Variant.From(access)));
                Assert.That(await ReadAsync(session, id, Attributes.UserAccessLevel), Is.EqualTo(Variant.From(user)));
                Assert.That(
                    await ReadAsync(session, id, Attributes.DataType),
                    Is.EqualTo(Variant.From(Ua.DataTypeIds.Double)));
                Assert.That(
                    await ReadAsync(session, id, Attributes.ValueRank),
                    Is.EqualTo(Variant.From(ValueRanks.Scalar)));
                Assert.That(await graph.StringAsync(id, new QualifiedName("UsdTypeName", SceneNamespace(session))),
                    Is.EqualTo("double"));
            }
        }

        [Test]
        public async Task RawHistoryKeepsTheRecordedInstantSeparateFromTheDefaultAndGapAsync()
        {
            DateTime instant = s_epoch.AddMilliseconds(375);
            UsdHistoricalAccess history = null!;
            NodeId stage = NodeId.Null;
            NodeId rate = NodeId.Null;
            var variability = new Dictionary<NodeId, NodeId>();
            await using StagedOpenUsdHost host = CreateHost((context, _, _, scene) =>
            {
                stage = scene.Stage.NodeId;
                rate = scene.Stage.TimeCodesPerSecond!.NodeId;
                history = scene.HistoricalAccessByPath["/Fixture/Dial.reading"];
                Assert.That(history.Node, Is.SameAs(scene.AttributesByPath["/Fixture/Dial.reading"]));
                Assert.That(history.EpochUtc, Is.EqualTo(s_epoch));
                Assert.That(history.TimeCodesPerSecond, Is.EqualTo(40.0));
                UsdTimeSample retained = history.Samples.Single();
                Assert.That(retained.TimeCode, Is.EqualTo(15.0));
                Assert.That(retained.Value, Is.EqualTo(UsdValue.From(6.75)));
                Assert.That(history.ResolveUtc(retained.TimeCode), Is.EqualTo(instant));
                // The hosting server supplies the epoch and declares its live mode.
                scene.Stage.AddRecordingEpoch(context).RecordingEpoch!.Value = DateTimeUtc.From(s_epoch);
                foreach (UsdAttributeState node in scene.AttributesByPath.Values)
                {
                    variability.Add(node.NodeId, node.Variability!.NodeId);
                    node.AddIsLive(context).IsLive!.Value = true;
                }
                history.Node.AccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead;
                history.Node.UserAccessLevel = history.Node.AccessLevel;
            });
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            NodeId id = history.Node.NodeId;
            host.HistorySamples.Add(id, new DataValue(Variant.From(6.75), StatusCodes.Good, DateTimeUtc.From(instant)));
            var graph = new Inventory(session);
            ushort ns = SceneNamespace(session);
            Dictionary<QualifiedName, NodeId> fields = await graph.FieldsAsync(stage);
            Assert.That(await ValueAsync(session, fields[new QualifiedName("RecordingEpoch", ns)]),
                Is.EqualTo(Variant.From(DateTimeUtc.From(s_epoch))));
            Assert.That(await ReadAsync(session, rate, Attributes.BrowseName),
                Is.EqualTo(Variant.From(new QualifiedName("TimeCodesPerSecond", ns))));
            Assert.That(await ValueAsync(session, rate), Is.EqualTo(Variant.From(40.0)));
            Assert.That(fields.ContainsKey(new QualifiedName("RecordingTimeCode", ns)), Is.False);
            NodeId fixture = await ChildAsync(graph, stage, new QualifiedName("Fixture", ns));
            NodeId input = await ChildAsync(graph, fixture, new QualifiedName("input", ns));
            foreach (NodeId live in new[] { id, input })
            {
                Dictionary<QualifiedName, NodeId> properties = await graph.FieldsAsync(live);
                Assert.That(await ValueAsync(session, properties[new QualifiedName("IsLive", ns)]),
                    Is.EqualTo(Variant.From(true)));
                Assert.That(await ReadAsync(session, variability[live], Attributes.BrowseName),
                    Is.EqualTo(Variant.From(new QualifiedName("Variability", ns))));
                Assert.That(await ValueAsync(session, variability[live]),
                    Is.EqualTo(Variant.From((int)UsdVariabilityEnum.Varying)));
                Assert.That(
                    (await ReadAsync(session, live, Attributes.AccessLevel)).TryGetValue(out byte access),
                    Is.True);
                Assert.That(access & AccessLevels.HistoryRead, Is.Not.Zero);
                Assert.That((access & AccessLevels.CurrentWrite) != 0, Is.EqualTo(live == input));
            }
            Assert.That(await ValueAsync(session, id), Is.EqualTo(Variant.From(8.5)));
            HistoryData raw = await WindowAsync(s_epoch, s_epoch.AddSeconds(1));
            Assert.That(raw.DataValues.Count, Is.EqualTo(1));
            DataValue sample = raw.DataValues[0];
            Assert.That(sample.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(sample.WrappedValue, Is.EqualTo(Variant.From(6.75)));
            Assert.That(sample.SourceTimestamp, Is.EqualTo(DateTimeUtc.From(instant)));
            Assert.That((await WindowAsync(s_epoch, instant.AddTicks(-1))).DataValues.Count, Is.Zero);
            Assert.That((await WindowAsync(instant.AddTicks(1), s_epoch.AddSeconds(1))).DataValues.Count, Is.Zero);
            Assert.That(await ValueAsync(session, id), Is.EqualTo(Variant.From(8.5)));

            async Task<HistoryData> WindowAsync(DateTime from, DateTime to)
            {
                var range = new ReadRawModifiedDetails { StartTime = from, EndTime = to, ReturnBounds = false };
                HistoryReadResponse read = await session.HistoryReadAsync(null, new ExtensionObject(range),
                    TimestampsToReturn.Source, false, [new HistoryReadValueId { NodeId = id }], default);
                Assert.That(read.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                Assert.That(read.Results.Count, Is.EqualTo(1));
                Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(read.Results[0].ContinuationPoint.IsEmpty, Is.True);
                return (HistoryData)ExtensionObject.ToEncodeable(read.Results[0].HistoryData)!;
            }
        }

        private static StagedOpenUsdHost CreateHost(
            Action<ISystemContext, OpenUsdRepresentationState, OpenUsdStageState, UsdMaterializationResult> configure)
        {
            return new StagedOpenUsdHost([new HostedStage("gauges.usda", [], false)])
            {
                ConfigureRepresentation = (context, rep, descriptor) =>
                {
                    ushort ns = context.NamespaceUris.GetIndexOrAppend(Scene.Namespaces.OpenUSDScene);
                    var model = new UsdStage("Gauges") { TimeCodesPerSecond = 40.0 };
                    var fixture = new UsdPrim("Fixture", "Xform");
                    fixture.Attributes.Add(new UsdAttribute("input", "double")
                    {
                        Value = UsdValue.From(3.25),
                        Live = true
                    });
                    var dial = new UsdPrim("Dial", "MeterDial");
                    var reading = new UsdAttribute("reading", "double") { Value = UsdValue.From(8.5), Live = true };
                    reading.TimeSamples.Add(15.0, UsdValue.From(6.75));
                    dial.Attributes.Add(reading);
                    fixture.AddChild(dial);
                    model.AddRootPrim(fixture);
                    UsdMaterializationResult scene = context.MaterializeUsdStage(rep.Parent!, model, ns,
                        new UsdMaterializationOptions { TimeCodeEpochUtc = s_epoch });
                    Assert.That(
                        scene.Stage.TypeDefinitionId,
                        Is.EqualTo(new NodeId(Scene.ObjectTypes.UsdStageType, ns)));
                    Assert.That(scene.AttributesByPath["/Fixture/Dial.reading"].TypeDefinitionId,
                        Is.EqualTo(new NodeId(Scene.VariableTypes.UsdAttributeType, ns)));
                    context.AssignInstanceNodeId(scene.Stage);
                    context.AssignInstanceChildNodeIds(scene.Stage);
                    descriptor.AddMaterializedStage(context).MaterializedStage!.Value = scene.Stage.NodeId;
                    configure(context, rep, descriptor, scene);
                }
            };
        }

        private static ushort SceneNamespace(ISession session)
        {
            return checked((ushort)session.NamespaceUris.GetIndex(Scene.Namespaces.OpenUSDScene));
        }

        private static async Task<NodeId> ChildAsync(Inventory graph, NodeId parent, QualifiedName name)
        {
            return graph.Local((await graph.BrowseAsync(parent, Ua.ReferenceTypeIds.HasComponent))
                .Single(r => r.BrowseName == name));
        }

        private static async Task<Variant> ReadAsync(ISession session, NodeId id, uint attribute,
            StatusCode expected = default)
        {
            ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Source,
                [new ReadValueId { NodeId = id, AttributeId = attribute }], default);
            Assert.That(read.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(read.Results.Count, Is.EqualTo(1));
            Assert.That(read.Results[0].StatusCode, Is.EqualTo(expected));
            return read.Results[0].WrappedValue;
        }

        private static async Task WriteAsync(ISession session, NodeId id, Variant value, StatusCode expected)
        {
            WriteResponse write = await session.WriteAsync(null,
                [new WriteValue { NodeId = id, AttributeId = Attributes.Value, Value = new DataValue(value) }],
                default);
            Assert.That(write.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(write.Results.Count, Is.EqualTo(1));
            Assert.That(write.Results[0], Is.EqualTo(expected));
        }

        private static readonly DateTime s_epoch = new(2025, 7, 1, 13, 0, 0, DateTimeKind.Utc);
    }
}
