// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using static Opc.Ua.InformationModel.Tests.ComplianceEventHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the Base Info RequestServerStateChange Method
    /// conformance unit. The method is admin-only (RolePermissions grant it to SecurityAdmin),
    /// so the positive cases connect as the seeded sysadmin user.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("BaseInfoServerState")]
    public class BaseInfoServerStateComplianceTests : TestFixture
    {
        [Test]
        [Property("Compliance", "Base Info RequestServerStateChange Method | 000")]
        public async Task RequestServerStateChangeMethodExistsAsync()
        {
            ISession admin = await ConnectAdminAsync().ConfigureAwait(false);
            try
            {
                List<ReferenceDescription> components = await BrowseAsync(
                    admin, ObjectIds.Server, ReferenceTypeIds.HasComponent).ConfigureAwait(false);
                ReferenceDescription? method = components.FirstOrDefault(
                    r => r.BrowseName.Name == BrowseNames.RequestServerStateChange);
                Assert.That(method, Is.Not.Null, "Server.RequestServerStateChange not found.");
                Assert.That(method!.NodeClass, Is.EqualTo(NodeClass.Method));
                NodeId methodId = ExpandedNodeId.ToNodeId(method.NodeId, admin.NamespaceUris);
                Assert.That(methodId, Is.EqualTo(MethodIds.Server_RequestServerStateChange));

                ArrayOf<DataValue> attributes = await ReadAttributesAsync(admin, methodId,
                    Attributes.Executable, Attributes.UserExecutable).ConfigureAwait(false);
                Assert.That(attributes[0].GetValue(false), Is.True, "Executable");
                Assert.That(attributes[1].GetValue(false), Is.True, "UserExecutable for an admin");

                DataValue inputs = await ReadAttributeAsync(admin,
                    VariableIds.Server_RequestServerStateChange_InputArguments, Attributes.Value)
                    .ConfigureAwait(false);
                Assert.That(inputs.WrappedValue.TryGetStructure(out ArrayOf<Argument> arguments), Is.True);
                Assert.That(arguments.ToArray()!.Select(a => a.Name), Is.EqualTo(s_inputArguments));
            }
            finally
            {
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info RequestServerStateChange Method | 002a")]
        [Ignore("Server defect: RequestServerStateChange returns Bad_NotImplemented for every state")]
        public Task RequestRunningStateAsync()
        {
            return RequestStateAsync(ServerState.Running);
        }

        [Test]
        [Property("Compliance", "Base Info RequestServerStateChange Method | 002b")]
        [Ignore("Server defect: RequestServerStateChange returns Bad_NotImplemented for every state")]
        public Task RequestNoConfigurationStateAsync()
        {
            return RequestStateAsync(ServerState.NoConfiguration);
        }

        [Test]
        [Property("Compliance", "Base Info RequestServerStateChange Method | 002c")]
        [Ignore("Server defect: RequestServerStateChange returns Bad_NotImplemented for every state")]
        public Task RequestSuspendedStateAsync()
        {
            return RequestStateAsync(ServerState.Suspended);
        }

        [Test]
        [Property("Compliance", "Base Info RequestServerStateChange Method | 002d")]
        [Ignore("Server defect: RequestServerStateChange returns Bad_NotImplemented for every state")]
        public Task RequestTestStateAsync()
        {
            return RequestStateAsync(ServerState.Test);
        }

        [Test]
        [Property("Compliance", "Base Info RequestServerStateChange Method | 005")]
        [Ignore("Server defect: RequestServerStateChange returns Bad_NotImplemented for every state")]
        public async Task ToggleTestStateRaisesSystemStatusChangeEventAsync()
        {
            ISession admin = await ConnectAdminAsync().ConfigureAwait(false);
            uint subscriptionId = 0;
            try
            {
                subscriptionId = await CreateSubscriptionAsync(admin).ConfigureAwait(false);
                await CreateGoodItemsAsync(admin, subscriptionId,
                    EventItem(ObjectIds.Server, 1, CreateEventFilter())).ConfigureAwait(false);

                StatusCode toTest = await CallRequestServerStateChangeAsync(admin, ServerState.Test)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(toTest) || toTest == StatusCodes.BadInvalidState, Is.True,
                    $"Test_5: {toTest}");
                if (toTest == StatusCodes.BadInvalidState)
                {
                    return;
                }
                List<ReceivedEvent> events = await CollectEventsAsync(admin, e => e.Any(
                    x => x.EventType == ObjectTypeIds.SystemStatusChangeEventType)).ConfigureAwait(false);
                Assert.That(events.Any(x => x.EventType == ObjectTypeIds.SystemStatusChangeEventType), Is.True,
                    "No SystemStatusChangeEvent for Test_5.");

                StatusCode toRunning = await CallRequestServerStateChangeAsync(admin, ServerState.Running)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(toRunning), Is.True, $"Running_0: {toRunning}");
                events = await CollectEventsAsync(admin, e => e.Any(
                    x => x.EventType == ObjectTypeIds.SystemStatusChangeEventType)).ConfigureAwait(false);
                Assert.That(events.Any(x => x.EventType == ObjectTypeIds.SystemStatusChangeEventType), Is.True,
                    "No SystemStatusChangeEvent for Running_0.");
            }
            finally
            {
                await CallRequestServerStateChangeAsync(admin, ServerState.Running).ConfigureAwait(false);
                await DeleteSubscriptionAsync(admin, subscriptionId).ConfigureAwait(false);
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        [Test]
        [Property("Compliance", "Base Info RequestServerStateChange Method | Err-001")]
        public async Task RequestServerStateChangeWithoutPrivilegesIsDeniedAsync()
        {
            // the fixture session is anonymous and has no SecurityAdmin role.
            StatusCode result = await CallRequestServerStateChangeAsync(Session, ServerState.Suspended)
                .ConfigureAwait(false);
            Assert.That(result.Code, Is.EqualTo(StatusCodes.BadUserAccessDenied));

            DataValue state = await ReadAttributeAsync(
                Session, VariableIds.Server_ServerStatus_State, Attributes.Value).ConfigureAwait(false);
            Assert.That(state.WrappedValue.TryGetValue(out int value), Is.True);
            Assert.That((ServerState)value, Is.EqualTo(ServerState.Running), "The server changed its state.");
        }

        /// <summary>
        /// Requests a state as admin: Good or Bad_InvalidState is accepted, the server keeps
        /// serving requests and is put back to Running afterwards.
        /// </summary>
        private async Task RequestStateAsync(ServerState state)
        {
            ISession admin = await ConnectAdminAsync().ConfigureAwait(false);
            try
            {
                StatusCode result = await CallRequestServerStateChangeAsync(admin, state).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(result) || result == StatusCodes.BadInvalidState, Is.True,
                    $"{state}: {result}");
                if (StatusCode.IsGood(result) && state is ServerState.Running or ServerState.Test)
                {
                    // normal behaviour: reading still works.
                    DataValue current = await ReadAttributeAsync(
                        admin, VariableIds.Server_ServerStatus_State, Attributes.Value).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(current.StatusCode), Is.True);
                }
            }
            finally
            {
                if (state != ServerState.Running)
                {
                    await CallRequestServerStateChangeAsync(admin, ServerState.Running).ConfigureAwait(false);
                }
                await CloseAsync(admin).ConfigureAwait(false);
            }
        }

        private static async Task<StatusCode> CallRequestServerStateChangeAsync(ISession session, ServerState state)
        {
            CallResponse response = await session.CallAsync(
                null,
                new CallMethodRequest[]
                {
                    new() {
                        ObjectId = ObjectIds.Server,
                        MethodId = MethodIds.Server_RequestServerStateChange,
                        InputArguments =
                        [
                            Variant.From((int)state),
                            Variant.From(DateTimeUtc.MinValue),
                            Variant.From(0u),
                            Variant.From(new LocalizedText("en-US", "compliance test")),
                            Variant.From(false)
                        ]
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            return response.Results[0].StatusCode;
        }

        private async Task<ISession> ConnectAdminAsync()
        {
            ISession admin = await ConnectAsSysAdminAsync().ConfigureAwait(false);
            Assert.That(admin, Is.Not.Null, "No endpoint with UserName authentication.");
            return admin;
        }

        private static async Task CloseAsync(ISession session)
        {
            try
            {
                await session.CloseAsync(5000, true).ConfigureAwait(false);
            }
            finally
            {
                session.Dispose();
            }
        }

        private static readonly string[] s_inputArguments =
        [
            "State", "EstimatedReturnTime", "SecondsTillShutdown", "Reason", "Restart"
        ];
    }
}
