// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.PubSub.Application;
using Opc.Ua.PubSub.Security;
using Opc.Ua.PubSub.Security.Sks;
using Opc.Ua.PubSub.Transports;
using Opc.Ua.Server;
using Opc.Ua.Tests;

namespace Opc.Ua.PubSub.Server.Tests
{
    /// <summary>
    /// Deterministic, offline coverage for the residual address-space,
    /// configuration-file, security-group, key-push-target and per-instance
    /// status paths of <see cref="PubSubNodeManager"/> that are not already
    /// exercised by <see cref="PubSubNodeManagerTests"/>.
    /// </summary>
    [TestFixture]
    [Category("PubSubNodeManagerDeterministic")]
    public class PubSubNodeManagerDeterministicTests
    {
        [Test]
        public async Task CreateAddressSpaceAsyncWithoutServerNodeManagerDoesNotBindMethods()
        {
            using var harness = new Harness(withoutServerNodeManager: true);

            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(harness.Manager.AreMethodsBound, Is.False);
                Assert.That(harness.Manager.StatusBinding, Is.Null);
                Assert.That(harness.EnableMethod.OnCall, Is.Null);
                Assert.That(
                    harness.Manager.FindPredefinedNode<BaseObjectState>(
                        new NodeId("pubsub:configuration", harness.Manager.AddressSpaceNamespaceIndex)),
                    Is.Null);
            });
        }

        [Test]
        public async Task RebuildConfigurationAddressSpace_WithRichTopology_MaterializesInstanceNodes()
        {
            Mock<IPubSubApplication> app = CreateRichApplicationMock();
            using var harness = new Harness(applicationOverride: app.Object);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            ushort ns = harness.Manager.AddressSpaceNamespaceIndex;

            BaseObjectState connection = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:connection:Conn1", ns));
            BaseObjectState writerGroup = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:writer-group:Conn1:WG1", ns));
            BaseObjectState writer = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:writer:Conn1:WG1:W1", ns));
            BaseObjectState readerGroup = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:reader-group:Conn1:RG1", ns));
            BaseObjectState reader = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:reader:Conn1:RG1:R1", ns));
            BaseObjectState publishedDataSet = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:published-data-set:PDS1", ns));
            var addWriter = (MethodState)writerGroup.FindChild(
                harness.Context, new QualifiedName("AddDataSetWriter", ns))!;
            var addReader = (MethodState)readerGroup.FindChild(
                harness.Context, new QualifiedName("AddDataSetReader", ns))!;
            var addVariables = (MethodState)publishedDataSet.FindChild(
                harness.Context, new QualifiedName("AddVariables", ns))!;
            var publishedData = (BaseDataVariableState)publishedDataSet.FindChild(
                harness.Context, new QualifiedName("PublishedData", ns))!;

            Assert.Multiple(() =>
            {
                Assert.That(connection.TypeDefinitionId, Is.EqualTo(new NodeId(14209u)));
                Assert.That(connection.BrowseName.Name, Is.EqualTo("Conn1"));
                Assert.That(writerGroup.TypeDefinitionId, Is.EqualTo(new NodeId(17725u)));
                Assert.That(writerGroup.BrowseName.Name, Is.EqualTo("WG1"));
                Assert.That(writer.TypeDefinitionId, Is.EqualTo(new NodeId(15298u)));
                Assert.That(writer.BrowseName.Name, Is.EqualTo("W1"));
                Assert.That(readerGroup.TypeDefinitionId, Is.EqualTo(new NodeId(17999u)));
                Assert.That(readerGroup.BrowseName.Name, Is.EqualTo("RG1"));
                Assert.That(reader.TypeDefinitionId, Is.EqualTo(new NodeId(15306u)));
                Assert.That(reader.BrowseName.Name, Is.EqualTo("R1"));
                Assert.That(publishedDataSet.TypeDefinitionId, Is.EqualTo(new NodeId(14534u)));
                Assert.That(publishedDataSet.BrowseName.Name, Is.EqualTo("PDS1"));
                Assert.That(addWriter, Is.Not.Null);
                Assert.That(addReader, Is.Not.Null);
                Assert.That(addVariables, Is.Not.Null);
                Assert.That(publishedData.BrowseName.Name, Is.EqualTo("PublishedData"));
            });
        }

        [Test]
        public async Task PubSubConfigurationFileRead_WithInvalidArguments_ReturnsBadInvalidArgument()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState read = FindConfigurationFileMethod(harness, "Read");

            ServiceResult missingArguments = await read.InvokeAsync(
                harness.Context, BuildArray(Variant.From(1u)), []).ConfigureAwait(false);
            ServiceResult unknownHandle = await read.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(4242u), Variant.From(1024)),
                []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(missingArguments.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(unknownHandle.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
            });
        }

        [Test]
        public async Task PubSubConfigurationFileWrite_WithInvalidArguments_ReturnsExpectedStatus()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState open = FindConfigurationFileMethod(harness, "Open");
            MethodState write = FindConfigurationFileMethod(harness, "Write");
            var openOutputs = new List<Variant>();
            await open.InvokeAsync(harness.Context, BuildArray(Variant.From((byte)1)), openOutputs).ConfigureAwait(false);
            Assert.That(openOutputs[0].TryGetValue(out uint readHandle), Is.True);

            ServiceResult missingArguments = await write.InvokeAsync(
                harness.Context, BuildArray(Variant.From(readHandle)), []).ConfigureAwait(false);
            ServiceResult readOnlyHandle = await write.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(readHandle), Variant.From(new ArrayOf<byte>(new byte[] { 1, 2, 3 }))),
                []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(missingArguments.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(readOnlyHandle.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
            });
        }

        [Test]
        public async Task PubSubConfigurationFileClose_RemovesHandleAndRejectsMissingArguments()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState open = FindConfigurationFileMethod(harness, "Open");
            MethodState read = FindConfigurationFileMethod(harness, "Read");
            MethodState close = FindConfigurationFileMethod(harness, "Close");
            var openOutputs = new List<Variant>();
            await open.InvokeAsync(harness.Context, BuildArray(Variant.From((byte)1)), openOutputs).ConfigureAwait(false);
            Assert.That(openOutputs[0].TryGetValue(out uint handle), Is.True);

            ServiceResult closeResult = await close.InvokeAsync(
                harness.Context, BuildArray(Variant.From(handle)), []).ConfigureAwait(false);
            ServiceResult readAfterClose = await read.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(handle), Variant.From(1024)),
                []).ConfigureAwait(false);
            ServiceResult missingArguments = await close.InvokeAsync(
                harness.Context, BuildArray(), []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(closeResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
                Assert.That(readAfterClose.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(missingArguments.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
            });
        }

        [Test]
        public async Task PubSubConfigurationFileCloseAndUpdate_WithInvalidInputs_ReturnsExpectedStatus()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState open = FindConfigurationFileMethod(harness, "Open");
            MethodState write = FindConfigurationFileMethod(harness, "Write");
            MethodState closeAndUpdate = FindConfigurationFileMethod(harness, "CloseAndUpdate");
            var openOutputs = new List<Variant>();
            await open.InvokeAsync(harness.Context, BuildArray(Variant.From((byte)2)), openOutputs).ConfigureAwait(false);
            Assert.That(openOutputs[0].TryGetValue(out uint writeHandle), Is.True);
            await write.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(writeHandle), Variant.From(new ArrayOf<byte>(new byte[] { 0, 1, 2, 3, 4 }))),
                []).ConfigureAwait(false);

            ServiceResult missingArguments = await closeAndUpdate.InvokeAsync(
                harness.Context, BuildArray(), []).ConfigureAwait(false);
            ServiceResult unknownHandle = await closeAndUpdate.InvokeAsync(
                harness.Context, BuildArray(Variant.From(9999u)), []).ConfigureAwait(false);
            ServiceResult corruptPayload = await closeAndUpdate.InvokeAsync(
                harness.Context, BuildArray(Variant.From(writeHandle)), []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(missingArguments.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(unknownHandle.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(corruptPayload.StatusCode.Code, Is.EqualTo(StatusCodes.BadConfigurationError));
            });
        }

        [Test]
        public async Task PubSubConfigurationReserveIds_WithMissingArguments_ReturnsBadInvalidArgument()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState reserve = FindConfigurationFileMethod(harness, "ReserveIds");

            ServiceResult result = await reserve.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(Profiles.PubSubUdpUadpTransport), Variant.From((ushort)1)),
                []).ConfigureAwait(false);

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task AddDataSetFolder_WithEmptyOrMissingName_ReturnsBadInvalidArgument()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState addFolder = harness.AddDataSetFolderMethod;

            ServiceResult emptyName = await addFolder.InvokeAsync(
                harness.Context, BuildArray(Variant.From(string.Empty)), []).ConfigureAwait(false);
            ServiceResult missingArguments = await addFolder.InvokeAsync(
                harness.Context, BuildArray(), []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(emptyName.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(missingArguments.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
            });
        }

        [Test]
        public async Task RemoveDataSetFolder_WithInvalidInputs_ReturnsExpectedStatus()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState removeFolder = harness.RemoveDataSetFolderMethod;

            ServiceResult missingArguments = await removeFolder.InvokeAsync(
                harness.Context, BuildArray(), []).ConfigureAwait(false);
            ServiceResult nonFolderNodeId = await removeFolder.InvokeAsync(
                harness.Context, BuildArray(Variant.From(new NodeId(4321u))), []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(missingArguments.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(nonFolderNodeId.StatusCode.Code, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            });
        }

        [Test]
        public async Task AddPushTarget_WithMissingOrEmptyArguments_ReturnsBadInvalidArgument()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState addPushTarget = harness.AddPushTargetMethod;

            ServiceResult missingArguments = await addPushTarget.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From("app"), Variant.From("endpoint")),
                []).ConfigureAwait(false);
            ServiceResult emptyApplicationUri = await addPushTarget.InvokeAsync(
                harness.Context,
                BuildArray(
                    Variant.From(string.Empty),
                    Variant.From("endpoint"),
                    Variant.From(PubSubSecurityPolicyUri.PubSubAes128Ctr),
                    Variant.From(UserTokenType.Anonymous),
                    Variant.From((ushort)1),
                    Variant.From(1000.0)),
                []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(missingArguments.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(emptyApplicationUri.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
            });
        }

        [Test]
        public async Task RemovePushTarget_WithInvalidInputs_ReturnsExpectedStatus()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            MethodState removePushTarget = harness.RemovePushTargetMethod;

            ServiceResult missingArguments = await removePushTarget.InvokeAsync(
                harness.Context, BuildArray(), []).ConfigureAwait(false);
            ServiceResult unknownTarget = await removePushTarget.InvokeAsync(
                harness.Context, BuildArray(Variant.From(new NodeId(7777u))), []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(missingArguments.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
                Assert.That(unknownTarget.StatusCode.Code, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            });
        }

        [Test]
        public async Task GetSecurityGroup_ForExistingGroup_MaterializesSecurityGroupNode()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            await harness.SksServer.AddSecurityGroupAsync(new SksSecurityGroup(
                "grp-get",
                PubSubSecurityPolicyUri.PubSubAes128Ctr,
                TimeSpan.FromMinutes(1),
                1,
                1,
                Array.Empty<PubSubSecurityKey>())).ConfigureAwait(false);
            MethodState getGroup = harness.GetSecurityGroupMethod;
            var outputs = new List<Variant>();

            ServiceResult result = await getGroup.InvokeAsync(
                harness.Context, BuildArray(Variant.From("grp-get")), outputs).ConfigureAwait(false);
            Assert.That(outputs[0].TryGetValue(out NodeId groupNodeId), Is.True);
            BaseObjectState groupNode = harness.Manager.FindPredefinedNode<BaseObjectState>(groupNodeId);

            Assert.Multiple(() =>
            {
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
                Assert.That(groupNode, Is.Not.Null);
                Assert.That(groupNode.TypeDefinitionId, Is.EqualTo(new NodeId(15471u)));
            });
        }

        [Test]
        public async Task RemoveSecurityGroup_ForExistingGroup_RemovesNodeAndSksEntry()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            await harness.SksServer.AddSecurityGroupAsync(new SksSecurityGroup(
                "grp-remove",
                PubSubSecurityPolicyUri.PubSubAes128Ctr,
                TimeSpan.FromMinutes(1),
                1,
                1,
                Array.Empty<PubSubSecurityKey>())).ConfigureAwait(false);
            await harness.Manager.RebuildSksAddressSpaceForTestsAsync().ConfigureAwait(false);
            NodeId groupNodeId = harness.Manager.MethodHandlers.TryGetSecurityGroupNodeId("grp-remove") ?? NodeId.Null;
            MethodState removeGroup = harness.RemoveSecurityGroupMethod;

            ServiceResult result = await removeGroup.InvokeAsync(
                harness.Context, BuildArray(Variant.From(groupNodeId)), []).ConfigureAwait(false);
            SksSecurityGroup? afterRemoval = await harness.SksServer
                .GetSecurityGroupAsync("grp-remove").ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
                Assert.That(harness.Manager.FindPredefinedNode<BaseObjectState>(groupNodeId), Is.Null);
                Assert.That(afterRemoval, Is.Null);
            });
        }

        [Test]
        public async Task ConnectSecurityGroups_WithUnknownGroupNode_ReturnsElementBadNodeIdUnknown()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            NodeId targetNodeId = await AddPushTargetAsync(harness, "connect-app", "connect-endpoint").ConfigureAwait(false);
            BaseObjectState targetNode = harness.Manager.FindPredefinedNode<BaseObjectState>(targetNodeId);
            var connect = (MethodState)targetNode.FindChild(
                harness.Context,
                new QualifiedName("ConnectSecurityGroups", harness.Manager.AddressSpaceNamespaceIndex))!;
            var outputs = new List<Variant>();

            ServiceResult result = await connect.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(new ArrayOf<NodeId>(new[] { new NodeId(654321u) }))),
                outputs).ConfigureAwait(false);
            Assert.That(outputs[0].TryGetValue(out ArrayOf<StatusCode> results), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
                Assert.That(results, Has.Count.EqualTo(1));
                Assert.That(results[0].Code, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            });
        }

        [Test]
        public async Task DisconnectSecurityGroups_ForConnectedGroup_ReturnsGoodResults()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            await harness.SksServer.AddSecurityGroupAsync(new SksSecurityGroup(
                "grp-disconnect",
                PubSubSecurityPolicyUri.PubSubAes128Ctr,
                TimeSpan.FromMinutes(1),
                1,
                1,
                Array.Empty<PubSubSecurityKey>())).ConfigureAwait(false);
            await harness.Manager.RebuildSksAddressSpaceForTestsAsync().ConfigureAwait(false);
            NodeId groupNodeId = harness.Manager.MethodHandlers
                .TryGetSecurityGroupNodeId("grp-disconnect") ??
                NodeId.Null;
            NodeId targetNodeId = await AddPushTargetAsync(harness, "disconnect-app", "disconnect-endpoint").ConfigureAwait(false);
            BaseObjectState targetNode = harness.Manager.FindPredefinedNode<BaseObjectState>(targetNodeId);
            ushort ns = harness.Manager.AddressSpaceNamespaceIndex;
            var connect = (MethodState)targetNode.FindChild(
                harness.Context, new QualifiedName("ConnectSecurityGroups", ns))!;
            var disconnect = (MethodState)targetNode.FindChild(
                harness.Context, new QualifiedName("DisconnectSecurityGroups", ns))!;

            ServiceResult connectResult = await connect.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(new ArrayOf<NodeId>(new[] { groupNodeId }))),
                []).ConfigureAwait(false);
            var disconnectOutputs = new List<Variant>();
            ServiceResult disconnectResult = await disconnect.InvokeAsync(
                harness.Context,
                BuildArray(Variant.From(new ArrayOf<NodeId>(new[] { groupNodeId }))),
                disconnectOutputs).ConfigureAwait(false);
            Assert.That(disconnectOutputs[0].TryGetValue(out ArrayOf<StatusCode> results), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(connectResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
                Assert.That(disconnectResult.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
                Assert.That(results, Has.Count.EqualTo(1));
                Assert.That(results[0].Code, Is.EqualTo(StatusCodes.Good));
            });
        }

        [Test]
        public async Task TriggerKeyUpdate_WithoutConnectedGroups_ReturnsBadInvalidState()
        {
            var pushProvider = new PushSecurityKeyProvider("push-endpoint", NUnitTelemetryContext.Create());
            using var harness = new Harness(
                opt => opt.ExposeSecurityKeyService = true, includeSks: true, pushProvider: pushProvider);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            NodeId targetNodeId = await AddPushTargetAsync(harness, "trigger-app", "push-endpoint").ConfigureAwait(false);
            BaseObjectState targetNode = harness.Manager.FindPredefinedNode<BaseObjectState>(targetNodeId);
            var trigger = (MethodState)targetNode.FindChild(
                harness.Context,
                new QualifiedName("TriggerKeyUpdate", harness.Manager.AddressSpaceNamespaceIndex))!;

            ServiceResult result = await trigger.InvokeAsync(harness.Context, BuildArray(), []).ConfigureAwait(false);

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task TriggerKeyUpdate_WithoutMatchingPushProvider_ReturnsBadNotFound()
        {
            using var harness = new Harness(opt => opt.ExposeSecurityKeyService = true, includeSks: true);
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            NodeId targetNodeId = await AddPushTargetAsync(harness, "orphan-app", "orphan-endpoint").ConfigureAwait(false);
            BaseObjectState targetNode = harness.Manager.FindPredefinedNode<BaseObjectState>(targetNodeId);
            var trigger = (MethodState)targetNode.FindChild(
                harness.Context,
                new QualifiedName("TriggerKeyUpdate", harness.Manager.AddressSpaceNamespaceIndex))!;

            ServiceResult result = await trigger.InvokeAsync(harness.Context, BuildArray(), []).ConfigureAwait(false);

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadNotFound));
        }

        [Test]
        public async Task ConnectionStatusEnable_WhenTransportUnavailable_ReturnsBadInvalidState()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            NodeId connectionId = await harness.Application.AddConnectionAsync(new PubSubConnectionDataType
            {
                Name = "enable-conn",
                TransportProfileUri = Profiles.PubSubUdpUadpTransport,
                Address = new ExtensionObject(new NetworkAddressUrlDataType
                {
                    Url = "opc.udp://224.0.0.22:4840"
                })
            }).ConfigureAwait(false);
            MethodState enable = harness.Manager.FindPredefinedNode<MethodState>(
                new NodeId(
                    "pubsub:connection:enable-conn:Status:Enable",
                    harness.Manager.AddressSpaceNamespaceIndex));

            ServiceResult result = await enable.InvokeAsync(harness.Context, BuildArray(), []).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(connectionId.IsNull, Is.False);
                Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
            });
        }

        [Test]
        public async Task ConnectionStatusDisable_ForExistingConnection_ReturnsGood()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            _ = await harness.Application.AddConnectionAsync(new PubSubConnectionDataType
            {
                Name = "disable-conn",
                TransportProfileUri = Profiles.PubSubUdpUadpTransport,
                Address = new ExtensionObject(new NetworkAddressUrlDataType
                {
                    Url = "opc.udp://224.0.0.22:4840"
                })
            }).ConfigureAwait(false);
            MethodState disable = harness.Manager.FindPredefinedNode<MethodState>(
                new NodeId(
                    "pubsub:connection:disable-conn:Status:Disable",
                    harness.Manager.AddressSpaceNamespaceIndex));

            ServiceResult result = await disable.InvokeAsync(harness.Context, BuildArray(), []).ConfigureAwait(false);

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task ConnectionStatusEnable_ForRemovedComponent_ReturnsBadInvalidState()
        {
            using var harness = new Harness();
            await harness.Manager.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            NodeId connectionId = await harness.Application.AddConnectionAsync(new PubSubConnectionDataType
            {
                Name = "removed-conn",
                TransportProfileUri = Profiles.PubSubUdpUadpTransport,
                Address = new ExtensionObject(new NetworkAddressUrlDataType
                {
                    Url = "opc.udp://224.0.0.22:4840"
                })
            }).ConfigureAwait(false);
            MethodState enable = harness.Manager.FindPredefinedNode<MethodState>(
                new NodeId(
                    "pubsub:connection:removed-conn:Status:Enable",
                    harness.Manager.AddressSpaceNamespaceIndex));
            await harness.Application.RemoveConnectionAsync(connectionId).ConfigureAwait(false);

            ServiceResult result = await enable.InvokeAsync(harness.Context, BuildArray(), []).ConfigureAwait(false);

            Assert.That(result.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        private static ArrayOf<Variant> BuildArray(params Variant[] values)
        {
            return new ArrayOf<Variant>(values);
        }

        private static async Task<NodeId> AddPushTargetAsync(Harness harness, string applicationUri, string endpointUrl)
        {
            var outputs = new List<Variant>();
            await harness.AddPushTargetMethod.InvokeAsync(
                harness.Context,
                BuildArray(
                    Variant.From(applicationUri),
                    Variant.From(endpointUrl),
                    Variant.From(PubSubSecurityPolicyUri.PubSubAes128Ctr),
                    Variant.From(UserTokenType.Anonymous),
                    Variant.From((ushort)1),
                    Variant.From(1000.0)),
                outputs).ConfigureAwait(false);
            _ = outputs[0].TryGetValue(out NodeId targetNodeId);
            return targetNodeId;
        }

        private static MethodState FindConfigurationFileMethod(Harness harness, string browseName)
        {
            ushort ns = harness.Manager.AddressSpaceNamespaceIndex;
            BaseObjectState fileNode = harness.Manager.FindPredefinedNode<BaseObjectState>(
                new NodeId("pubsub:configuration", ns));
            return (MethodState)fileNode.FindChild(harness.Context, new QualifiedName(browseName, ns))!;
        }

        private static Mock<IPubSubApplication> CreateRichApplicationMock()
        {
            var app = new Mock<IPubSubApplication>();
            app.Setup(a => a.GetConfiguration()).Returns(CreateRichConfiguration());
            app.Setup(a => a.ConfigurationVersion).Returns(new ConfigurationVersionDataType());
            return app;
        }

        private static PubSubConfigurationDataType CreateRichConfiguration()
        {
            var writer = new DataSetWriterDataType { Name = "W1" };
            var writerGroup = new WriterGroupDataType
            {
                Name = "WG1",
                DataSetWriters = new ArrayOf<DataSetWriterDataType>(new[] { writer })
            };
            var reader = new DataSetReaderDataType { Name = "R1" };
            var readerGroup = new ReaderGroupDataType
            {
                Name = "RG1",
                DataSetReaders = new ArrayOf<DataSetReaderDataType>(new[] { reader })
            };
            var connection = new PubSubConnectionDataType
            {
                Name = "Conn1",
                WriterGroups = new ArrayOf<WriterGroupDataType>(new[] { writerGroup }),
                ReaderGroups = new ArrayOf<ReaderGroupDataType>(new[] { readerGroup })
            };
            var publishedDataSet = new PublishedDataSetDataType
            {
                Name = "PDS1",
                DataSetSource = new ExtensionObject(new PublishedDataItemsDataType
                {
                    PublishedData = new ArrayOf<PublishedVariableDataType>(
                        Array.Empty<PublishedVariableDataType>())
                })
            };
            return new PubSubConfigurationDataType
            {
                Enabled = true,
                Connections = new ArrayOf<PubSubConnectionDataType>(new[] { connection }),
                PublishedDataSets = new ArrayOf<PublishedDataSetDataType>(new[] { publishedDataSet })
            };
        }

        private sealed class Harness : IDisposable
        {
            public Harness(
                Action<PubSubServerOptions>? configure = null,
                bool includeSks = false,
                PushSecurityKeyProvider? pushProvider = null,
                IPubSubApplication? applicationOverride = null,
                bool withoutServerNodeManager = false)
            {
                MockServer = new Mock<IServerInternal>();
                NamespaceTable = new NamespaceTable();
                NamespaceTable.Append(Namespaces.OpcUa);
                MockServer.Setup(s => s.NamespaceUris).Returns(NamespaceTable);
                MockServer.Setup(s => s.ServerUris).Returns(new StringTable());
                MockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
                MockServer.Setup(s => s.TypeTree).Returns(new TypeTable(NamespaceTable));

                var mockMaster = new Mock<IMasterNodeManager>();
                var mockMetadata = new Mock<INamespaceMetadataService>();
                MockServer.Setup(s => s.NamespaceMetadata).Returns(mockMetadata.Object);
                MockServer.Setup(s => s.NodeManager).Returns(mockMaster.Object);

                ITelemetryContext telemetry = NUnitTelemetryContext.Create();
                MockServer.Setup(s => s.Telemetry).Returns(telemetry);

                m_queueFactory = new MonitoredItemQueueFactory(telemetry);
                MockServer.Setup(s => s.MonitoredItemQueueFactory).Returns(m_queueFactory);

                Context = new ServerSystemContext(MockServer.Object);
                MockServer.Setup(s => s.DefaultSystemContext).Returns(Context);

                Configuration = new ApplicationConfiguration
                {
                    ServerConfiguration = new ServerConfiguration
                    {
                        MaxNotificationQueueSize = 100,
                        MaxDurableNotificationQueueSize = 200
                    }
                };

                EnableMethod = NewMethod(17407);
                DisableMethod = NewMethod(17408);
                SetSecurityKeysMethod = NewMethod(17364);
                AddConnectionMethod = NewMethod(17366);
                RemoveConnectionMethod = NewMethod(17369);
                GetSecurityKeysMethod = NewMethod(15215);
                GetSecurityGroupMethod = NewMethod(15440);
                AddSecurityGroupMethod = NewMethod(15444);
                RemoveSecurityGroupMethod = NewMethod(15447);
                AddPushTargetMethod = NewMethod(25441);
                RemovePushTargetMethod = NewMethod(25444);
                AddDataSetFolderMethod = NewMethod(PublishedDataSetsNodeIds.AddDataSetFolder);
                RemoveDataSetFolderMethod = NewMethod(PublishedDataSetsNodeIds.RemoveDataSetFolder);
                StatusVariable = new BaseDataVariableState(null)
                {
                    NodeId = new NodeId(17406u),
                    BrowseName = new QualifiedName("State")
                };
                PublishSubscribeObject = new BaseObjectState(null)
                {
                    NodeId = ObjectIds.PublishSubscribe,
                    BrowseName = new QualifiedName("PublishSubscribe")
                };
                PublishedDataSetsObject = new BaseObjectState(PublishSubscribeObject)
                {
                    NodeId = ObjectIds.PublishSubscribe_PublishedDataSets,
                    BrowseName = new QualifiedName("PublishedDataSets")
                };
                SecurityGroupsObject = new BaseObjectState(PublishSubscribeObject)
                {
                    NodeId = new NodeId(15443u),
                    BrowseName = new QualifiedName("SecurityGroups")
                };
                KeyPushTargetsObject = new BaseObjectState(PublishSubscribeObject)
                {
                    NodeId = new NodeId(25440u),
                    BrowseName = new QualifiedName("KeyPushTargets")
                };

                var diagnosticsNm = new Mock<IServerNodeManager>();
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17407u))).Returns(EnableMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17408u))).Returns(DisableMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17364u))).Returns(SetSecurityKeysMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17366u))).Returns(AddConnectionMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(17369u))).Returns(RemoveConnectionMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(15215u))).Returns(GetSecurityKeysMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(15440u))).Returns(GetSecurityGroupMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(15444u))).Returns(AddSecurityGroupMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(15447u))).Returns(RemoveSecurityGroupMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(25441u))).Returns(AddPushTargetMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(new NodeId(25444u))).Returns(RemovePushTargetMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.AddDataSetFolder))).Returns(AddDataSetFolderMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<MethodState>(
                        new NodeId(PublishedDataSetsNodeIds.RemoveDataSetFolder))).Returns(RemoveDataSetFolderMethod);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseVariableState>(new NodeId(17406u))).Returns(StatusVariable);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseVariableState>(It.IsAny<NodeId>()))
                    .Returns((NodeId id) => id == new NodeId(17406u) ? StatusVariable : null!);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(ObjectIds.PublishSubscribe))
                    .Returns(PublishSubscribeObject);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(ObjectIds.PublishSubscribe_PublishedDataSets))
                    .Returns(PublishedDataSetsObject);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(new NodeId(15443u)))
                    .Returns(SecurityGroupsObject);
                diagnosticsNm.Setup(m => m.FindPredefinedNode<BaseObjectState>(new NodeId(25440u)))
                    .Returns(KeyPushTargetsObject);
                // The PubSub nodes are added under parents of the diagnostics manager; the
                // address space editor publishes the parent's reference through the master,
                // which resolves those parents to the diagnostics manager.
                var diagnosticsNodes = new NodeState[]
                {
                    PublishSubscribeObject,
                    PublishedDataSetsObject,
                    SecurityGroupsObject,
                    KeyPushTargetsObject
                };
                mockMaster.Setup(m => m.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns((NodeId nodeId, CancellationToken _) =>
                    {
                        NodeState? owned = Array.Find(diagnosticsNodes, node => node.NodeId == nodeId);
                        return new ValueTask<(NodeHandle?, IAsyncNodeManager?)>(owned is null
                            ? (null, null)
                            : (new NodeHandle(nodeId, owned), diagnosticsNm.Object));
                    });
                if (!withoutServerNodeManager)
                {
                    MockServer.Setup(s => s.ServerNodeManager).Returns(diagnosticsNm.Object);
                }

                if (applicationOverride is not null)
                {
                    Application = applicationOverride;
                    m_ownsApplication = false;
                }
                else
                {
                    Application = new PubSubApplicationBuilder(NUnitTelemetryContext.Create())
                        .WithApplicationId("test-nodemanager")
                        .UseConfiguration(new PubSubConfigurationDataType
                        {
                            Connections = [],
                            PublishedDataSets = []
                        })
                        .UseAllStandardEncoders()
                        .AddTransportFactory(new StubTransportFactory())
                        .Build();
                    m_ownsApplication = true;
                }

                SksServer = new InMemoryPubSubKeyServiceServer();

                Options = new PubSubServerOptions();
                configure?.Invoke(Options);

                Manager = new PubSubNodeManager(
                    MockServer.Object.AsNodeProviderContext(),
                    Configuration,
                    Application,
                    includeSks ? SksServer : null,
                    Options,
                    telemetry,
                    pushKeyProviders: pushProvider is null ? null : [pushProvider]);
            }

            public Mock<IServerInternal> MockServer { get; }
            public NamespaceTable NamespaceTable { get; }
            public ApplicationConfiguration Configuration { get; }
            public IPubSubApplication Application { get; }
            public InMemoryPubSubKeyServiceServer SksServer { get; }
            public PubSubServerOptions Options { get; }
            public PubSubNodeManager Manager { get; }
            public MethodState EnableMethod { get; }
            public MethodState DisableMethod { get; }
            public MethodState SetSecurityKeysMethod { get; }
            public MethodState AddConnectionMethod { get; }
            public MethodState RemoveConnectionMethod { get; }
            public MethodState GetSecurityKeysMethod { get; }
            public MethodState GetSecurityGroupMethod { get; }
            public MethodState AddSecurityGroupMethod { get; }
            public MethodState RemoveSecurityGroupMethod { get; }
            public MethodState AddPushTargetMethod { get; }
            public MethodState RemovePushTargetMethod { get; }
            public MethodState AddDataSetFolderMethod { get; }
            public MethodState RemoveDataSetFolderMethod { get; }
            public BaseDataVariableState StatusVariable { get; }
            public BaseObjectState PublishSubscribeObject { get; }
            public BaseObjectState PublishedDataSetsObject { get; }
            public BaseObjectState SecurityGroupsObject { get; }
            public BaseObjectState KeyPushTargetsObject { get; }
            public ServerSystemContext Context { get; }

            public void Dispose()
            {
                Manager.Dispose();
                if (m_ownsApplication)
                {
                    (Application as IDisposable)?.Dispose();
                    (Application as IAsyncDisposable)?.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                m_queueFactory.Dispose();
            }

            private static MethodState NewMethod(uint nodeId)
            {
                return new MethodState(null)
                {
                    NodeId = new NodeId(nodeId),
                    BrowseName = new QualifiedName("M" + nodeId)
                };
            }

            private readonly bool m_ownsApplication;
            private readonly MonitoredItemQueueFactory m_queueFactory;

            private sealed class StubTransportFactory : IPubSubTransportFactory
            {
                public string TransportProfileUri => Profiles.PubSubUdpUadpTransport;

                public IPubSubTransport Create(
                    PubSubConnectionDataType connection,
                    ITelemetryContext telemetry,
                    TimeProvider timeProvider)
                {
                    _ = connection;
                    _ = telemetry;
                    _ = timeProvider;
                    throw new NotSupportedException();
                }
            }
        }
    }
}
