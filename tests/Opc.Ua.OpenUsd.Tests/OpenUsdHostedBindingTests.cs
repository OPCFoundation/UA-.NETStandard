// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.OpenUsd.Tests;
using static Opc.Ua.OpenUsd.Client.Tests.OpenUsdConnectorAssetsTests;
using Ua = Opc.Ua;

namespace Opc.Ua.OpenUsd.Client.Tests
{
    /// <summary>
    /// Service-level observations on a mounted model with simulated command destinations.
    /// </summary>
    [TestFixture]
    [Category("OpenUsd")]
    [Category("Integration")]
    [NonParallelizable]
    public sealed class OpenUsdHostedBindingTests
    {
        [Test]
        [Category("CTT-OU-History-02")]
        [Category("CTT-OU-Binding-02")]
        [Category("CTT-OU-Binding-04")]
        [Category("CTT-OU-Conversion-Scalar-01")]
        [Category("CTT-OU-Conversion-Scalar-02")]
        public async Task SignedRawHistoryAndLiveDescriptorsResolveToOneReadableSourceAsync()
        {
            var epoch = new DateTime(2024, 2, 18, 14, 0, 0, DateTimeKind.Utc);
            DateTime sampleTime = epoch.AddMilliseconds(500);
            await using var host = new StagedOpenUsdHost([new HostedStage("meter.usda", [], false)]);
            host.ConfigureRepresentation = (context, rep, stage) =>
            {
                ushort ns = stage.BrowseName.NamespaceIndex;
                var reading = new BaseDataVariableState<double>.Implementation<VariantBuilder>(rep.Parent)
                {
                    NodeId = new NodeId("Meter.Reading", ns),
                    BrowseName = new QualifiedName("Reading", ns),
                    ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                    TypeDefinitionId = Ua.VariableTypeIds.BaseDataVariableType,
                    DataType = Ua.DataTypeIds.Double,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead,
                    UserAccessLevel = AccessLevels.CurrentRead | AccessLevels.HistoryRead,
                    Historizing = true,
                    Value = 87.0
                };
                rep.Parent!.AddChild(reading);
                host.HistorySamples.Add(reading.NodeId,
                    new DataValue(Variant.From(13.5), StatusCodes.Good, DateTimeUtc.From(sampleTime)));
                rep.AddLiveBinding(context, ns, stage.NodeId, "Current", Guid.NewGuid(), reading.NodeId,
                    "/Fixture", "current", "double", OpenUsdRenderTargetKindEnum.Custom, 1.0);
                OpenUsdLiveBindingState history = rep.AddLiveBinding(context, ns, stage.NodeId, "Archive",
                    Guid.NewGuid(), reading.NodeId, "/Fixture", "recorded", "double",
                    OpenUsdRenderTargetKindEnum.Custom, 2.0, ObjectTypes.OpenUsdHistoryBindingType);
                var sampled = context.CreateOpenUsdHistoryBindingType_TimeSampled(history, forInstance: true);
                sampled.Value = true;
                history.AddChild(sampled);
                context.AssignInstanceNodeId(sampled);
                var origin = context.CreateOpenUsdHistoryBindingType_RecordingEpoch(history, forInstance: true);
                origin.Value = DateTimeUtc.From(epoch);
                history.AddChild(origin);
                context.AssignInstanceNodeId(origin);
            };
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            var graph = new Inventory(session);
            NodeId facility = await graph.ComponentAsync(Ua.ObjectIds.Server, "OpenUSD");
            NodeId reps = await graph.ComponentAsync(facility, "Representations");
            NodeId rep = (await graph.MembersAsync(reps)).Single();
            var bindings = await graph.BrowseAsync(rep, Ua.ReferenceTypeIds.HasComponent);
            Assert.That(bindings, Has.Count.EqualTo(2));
            NodeId source = host.HistorySamples.Keys.Single();
            foreach (string name in new[] { "Current", "Archive" })
            {
                bool archive = name == "Archive";
                NodeId binding = graph.Local(bindings.Single(b => b.BrowseName == graph.Binding(name)));
                await graph.RequireTypeAsync(binding, archive ? 53u : 50u);
                Dictionary<QualifiedName, NodeId> fields = await graph.FieldsAsync(binding);
                Assert.That(
                    await ValueAsync(session, fields[graph.Binding("Enabled")]),
                    Is.EqualTo(Variant.From(true)));
                Assert.That(
                    await ValueAsync(session, fields[graph.Binding("SourceNodeId")]),
                    Is.EqualTo(Variant.From(source)));
                Assert.That(await ValueAsync(session, fields[graph.Binding("Scale")]),
                    Is.EqualTo(Variant.From(archive ? 2.0 : 1.0)));
                foreach (string absent in new[] { "SourceBrowsePath", "SourceSemanticId", "Offset",
                    "SourceEngineeringUnits", "TargetEngineeringUnits" })
                {
                    Assert.That(fields.ContainsKey(graph.Binding(absent)), Is.False, absent);
                }
                if (archive)
                {
                    Assert.That(await ValueAsync(session, fields[graph.Binding("TimeSampled")]),
                        Is.EqualTo(Variant.From(true)));
                    Assert.That(await ValueAsync(session, fields[graph.Binding("RecordingEpoch")]),
                        Is.EqualTo(Variant.From(DateTimeUtc.From(epoch))));
                    Assert.That(fields.ContainsKey(graph.Binding("RecordingTimeCode")), Is.False);
                }
            }
            ReadResponse levels = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [
                    new ReadValueId { NodeId = source, AttributeId = Attributes.AccessLevel },
                    new ReadValueId { NodeId = source, AttributeId = Attributes.UserAccessLevel }
                ], default);
            Assert.That(levels.Results.Count, Is.EqualTo(2));
            foreach (DataValue level in levels.Results)
            {
                Assert.That(level.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(level.WrappedValue.TryGetValue(out byte mask), Is.True);
                Assert.That(mask & AccessLevels.HistoryRead, Is.Not.Zero);
            }
            Assert.That(await ValueAsync(session, source), Is.EqualTo(Variant.From(87.0)));
            var range = new ReadRawModifiedDetails { StartTime = epoch, EndTime = epoch.AddSeconds(1) };
            HistoryReadResponse raw = await session.HistoryReadAsync(null, new ExtensionObject(range),
                TimestampsToReturn.Source, false, [new HistoryReadValueId { NodeId = source }], default);
            Assert.That(raw.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(raw.Results.Count, Is.EqualTo(1));
            Assert.That(raw.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(raw.Results[0].ContinuationPoint.IsEmpty, Is.True);
            var data = (HistoryData)ExtensionObject.ToEncodeable(raw.Results[0].HistoryData)!;
            Assert.That(data.DataValues.Count, Is.EqualTo(1));
            Assert.That(data.DataValues[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(data.DataValues[0].SourceTimestamp, Is.EqualTo(DateTimeUtc.From(sampleTime)));
            Assert.That(data.DataValues[0].WrappedValue, Is.EqualTo(Variant.From(13.5)));
            var sink = new MockUsdSink();
            await using var connector = new OpenUsdConnector(session, sink);
            Assert.That(await connector.ReplayHistoryAsync(epoch, epoch.AddSeconds(1), default), Is.EqualTo(1));
            Assert.That(sink.TryGetWritten("/Fixture", "recorded", out Variant sample), Is.True);
            Assert.That(sample, Is.EqualTo(Variant.From(27.0)));
            Assert.That(await connector.ReplayHistoryAsync(epoch, sampleTime.AddTicks(-1), default), Is.Zero);
            Assert.That(sink.TimeSampleWrites, Is.EqualTo(1));
            Assert.That(sink.TotalWrites, Is.Zero);
        }

        [Test]
        [Category("CTT-OU-Command-02")]
        [Category("CTT-OU-Command-03")]
        [Category("CTT-OU-Command-05")]
        [Category("CTT-OU-Binding-05")]
        public async Task SignedCommandDestinationsEnforceWriteAndCallRightsAsync()
        {
            BaseDataVariableState<double> setpoint = null!;
            MethodState reset = null!;
            int executions = 0;
            await using var host = new StagedOpenUsdHost([new HostedStage("panel.usda", [], false)])
            {
                ConfigureRepresentation = Configure
            };
            await using var wire = new SignedStageSession(host);
            await using ISession session = await wire.ConnectAsync();
            Assert.That(session.Identity.TokenType, Is.EqualTo(UserTokenType.Anonymous));
            var graph = new Inventory(session);
            NodeId facility = await graph.ComponentAsync(Ua.ObjectIds.Server, "OpenUSD");
            NodeId reps = await graph.ComponentAsync(facility, "Representations");
            NodeId rep = (await graph.MembersAsync(reps)).Single();
            var descriptors = await graph.BrowseAsync(rep, Ua.ReferenceTypeIds.HasComponent);
            Assert.That(descriptors, Has.Count.EqualTo(2));
            foreach (ReferenceDescription descriptor in descriptors)
            {
                NodeId id = graph.Local(descriptor);
                await graph.RequireTypeAsync(id, 55);
                Dictionary<QualifiedName, NodeId> fields = await graph.FieldsAsync(id);
                foreach (string source in new[] { "SourceNodeId", "SourceBrowsePath", "SourceSemanticId" })
                {
                    Assert.That(fields.ContainsKey(graph.Binding(source)), Is.False, source);
                }
                Assert.That(
                    await ValueAsync(session, fields[graph.Binding("SignalRole")]),
                    Is.EqualTo(Variant.From(1)));
                string name = await graph.StringAsync(id, graph.Binding("TargetPropertyName"));
                Assert.That(await graph.StringAsync(id, graph.Binding("CommandTriggerPropertyName")), Is.EqualTo(name));
                Variant target = await ValueAsync(session, fields[graph.Binding("CommandTargetNodeId")]);
                if (name == "reset")
                {
                    Assert.That(target, Is.EqualTo(Variant.From(reset.Parent!.NodeId)));
                    Assert.That(await ValueAsync(session, fields[graph.Binding("CommandMethodId")]),
                        Is.EqualTo(Variant.From(reset.NodeId)));
                    Assert.That(fields.ContainsKey(graph.Binding("CommandArgumentIndex")), Is.False);
                    Assert.That(fields.ContainsKey(graph.Binding("CommandArgumentValues")), Is.False);
                }
                else
                {
                    Assert.That(name, Is.EqualTo("setpoint"));
                    Assert.That(target, Is.EqualTo(Variant.From(setpoint.NodeId)));
                    Assert.That(fields.ContainsKey(graph.Binding("CommandMethodId")), Is.False);
                }
            }
            NodeId owner = reset.Parent!.NodeId;
            var targets = await graph.BrowseAsync(owner, Ua.ReferenceTypeIds.HasComponent);
            Assert.That(targets.Single(r => graph.Local(r) == reset.NodeId).NodeClass, Is.EqualTo(NodeClass.Method));
            Assert.That(
                targets.Single(r => graph.Local(r) == setpoint.NodeId).NodeClass,
                Is.EqualTo(NodeClass.Variable));
            await graph.RequireTypeAsync(owner, Ua.ObjectTypeIds.BaseObjectType);
            Assert.That(await ValueAsync(session, setpoint.NodeId), Is.EqualTo(Variant.From(17.5)));
            await AttemptAsync(28, StatusCodes.BadUserAccessDenied);
            Assert.That(await ValueAsync(session, setpoint.NodeId), Is.EqualTo(Variant.From(17.5)));
            Assert.That(Volatile.Read(ref executions), Is.Zero);

            // Confirm the operations were otherwise valid, then withdraw both grants again.
            setpoint.RolePermissions = Permissions(PermissionType.Write);
            reset.RolePermissions = Permissions(PermissionType.Call);
            await AttemptAsync(32, StatusCodes.Good);
            Assert.That(await ValueAsync(session, setpoint.NodeId), Is.EqualTo(Variant.From(32.0)));
            Assert.That(Volatile.Read(ref executions), Is.EqualTo(1));
            setpoint.RolePermissions = Permissions();
            reset.RolePermissions = Permissions();
            await AttemptAsync(41, StatusCodes.BadUserAccessDenied);
            Assert.That(await ValueAsync(session, setpoint.NodeId), Is.EqualTo(Variant.From(32.0)));
            Assert.That(Volatile.Read(ref executions), Is.EqualTo(1));

            async Task AttemptAsync(double requested, StatusCode expected)
            {
                WriteResponse write = await session.WriteAsync(null,
                    [new WriteValue
                    {
                        NodeId = setpoint.NodeId,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(Variant.From(requested))
                    }], default);
                Assert.That(write.Results.Count, Is.EqualTo(1));
                Assert.That(write.Results[0], Is.EqualTo(expected));
                CallResponse call = await session.CallAsync(null,
                    [new CallMethodRequest { ObjectId = owner, MethodId = reset.NodeId, InputArguments = [] }],
                    default);
                Assert.That(call.Results.Count, Is.EqualTo(1));
                Assert.That(call.Results[0].StatusCode, Is.EqualTo(expected));
            }

            void Configure(ISystemContext context, OpenUsdRepresentationState representation, OpenUsdStageState stage)
            {
                ushort ns = stage.BrowseName.NamespaceIndex;
                NodeState parent = representation.Parent!;
                setpoint = new BaseDataVariableState<double>.Implementation<VariantBuilder>(parent)
                {
                    NodeId = new NodeId("Panel.Setpoint", ns),
                    BrowseName = new QualifiedName("Setpoint", ns),
                    ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                    TypeDefinitionId = Ua.VariableTypeIds.BaseDataVariableType,
                    DataType = Ua.DataTypeIds.Double,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentReadOrWrite,
                    UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                    Value = 17.5,
                    RolePermissions = Permissions()
                };
                parent.AddChild(setpoint);
                reset = new MethodState(parent)
                {
                    NodeId = new NodeId("Panel.Reset", ns),
                    BrowseName = new QualifiedName("Reset", ns),
                    ReferenceTypeId = Ua.ReferenceTypeIds.HasComponent,
                    Executable = true,
                    UserExecutable = true,
                    RolePermissions = Permissions(),
                    OnCall = (_, _) =>
                    {
                        Interlocked.Increment(ref executions);
                        return new ValueTask<ServiceResult>(ServiceResult.Good);
                    }
                };
                parent.AddChild(reset);
                representation.AddLiveBinding(context, ns, stage.NodeId, "Set", Guid.NewGuid(), NodeId.Null,
                    "/Fixture", "setpoint", "double", null, 1, ObjectTypes.OpenUsdCommandBindingType,
                    OpenUsdSignalRoleEnum.Controllable, commandTargetNodeId: setpoint.NodeId,
                    commandTriggerPropertyName: "setpoint");
                OpenUsdLiveBindingState command = representation.AddLiveBinding(context, ns, stage.NodeId, "Clear",
                    Guid.NewGuid(), NodeId.Null, "/Fixture", "reset", "bool", null, 1,
                    ObjectTypes.OpenUsdCommandBindingType, OpenUsdSignalRoleEnum.Controllable,
                    commandTargetNodeId: parent.NodeId, commandTriggerPropertyName: "reset");
                var method = context.CreateOpenUsdCommandBindingType_CommandMethodId(command, forInstance: true);
                method.Value = reset.NodeId;
                command.AddChild(method);
                context.AssignInstanceNodeId(method);
            }
        }

        private static ArrayOf<RolePermissionType> Permissions(PermissionType extra = 0)
        {
            return [
            new RolePermissionType
            {
                RoleId = Ua.ObjectIds.WellKnownRole_Anonymous,
                Permissions = (uint)(PermissionType.Browse | PermissionType.Read | extra)
            }
        ];
        }
    }
}
