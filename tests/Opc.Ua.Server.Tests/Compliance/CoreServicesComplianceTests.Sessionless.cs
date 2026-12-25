// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Session Sessionless Invocation test cases: requests with a null AuthenticationToken
    /// on a server that enables session-less invocation (OPC 10000-4 §6.3), end to end
    /// through the service dispatch of the reference server.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        private async Task WithSessionlessAsync(Func<RequestHeader, Task> body)
        {
            var manager = (SessionManager)m_server.CurrentInstance.SessionManager;
            SessionlessInvocationOptions? previous = manager.SessionlessInvocation;
            manager.SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true };
            try
            {
                await body(new RequestHeader
                {
                    AuthenticationToken = NodeId.Null,
                    Timestamp = DateTimeUtc.Now,
                    TimeoutHint = 30000
                }).ConfigureAwait(false);
            }
            finally
            {
                manager.SessionlessInvocation = previous;
            }
        }

        /// <summary>
        /// A session-less Read of a node restricted to authenticated users sees
        /// the identity from the WSS bearer offer, but not a plain upstream identity.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task SessionlessReadUsesWssBearerIdentityForNodePermissionsAsync(bool validatedBearer)
        {
            var endpoint = new EndpointDescription
            {
                EndpointUrl = "opc.wss://localhost:4843/",
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None,
                TransportProfileUri = Profiles.WssOpenApiTransport,
                UserIdentityTokens = [new UserTokenPolicy(UserTokenType.Anonymous)]
            };
            var identity = new UserIdentity("test.jwt.value"u8, Profiles.JwtUserToken);
            var channel = new SecureChannelContext("sessionless-wss", endpoint, RequestEncoding.Json)
            {
                UpstreamIdentity = identity,
                WssBearerIdentity = validatedBearer ? identity : null
            };
            await WithSessionlessAsync(async header =>
            {
                ReadResponse read = await m_server.ReadAsync(
                    channel, header, 0, TimestampsToReturn.Both,
                    [new ReadValueId
                    {
                        NodeId = N("AccessRights_RolePermissions_AuthenticatedUser"),
                        AttributeId = Attributes.Value
                    }],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(read.Results[0].StatusCode, Is.EqualTo(
                    validatedBearer ? StatusCodes.Good : StatusCodes.BadUserAccessDenied));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The services of the View, Attribute, Method and Node Management service
        /// sets are invoked without a session.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Sessionless Invocation | 001")]
        [Property("Compliance", "Session Sessionless Invocation | 002")]
        [Property("Compliance", "Session Sessionless Invocation | 003")]
        [Property("Compliance", "Session Sessionless Invocation | 006")]
        [Property("Compliance", "Session Sessionless Invocation | 007")]
        [Property("Compliance", "Session Sessionless Invocation | 008")]
        [Property("Compliance", "Session Sessionless Invocation | 009")]
        [Property("Compliance", "Session Sessionless Invocation | 010")]
        [Property("Compliance", "Session Sessionless Invocation | 011")]
        [Property("Compliance", "Session Sessionless Invocation | 012")]
        [Property("Compliance", "Session Sessionless Invocation | 013")]
        [Property("Compliance", "Session Sessionless Invocation | 014")]
        public async Task SessionlessServicesAreInvokedWithoutASessionAsync()
        {
            SecureChannelContext channel = NoneChannel("Sessionless");
            await WithSessionlessAsync(async header =>
            {
                // 001 Browse and 002 BrowseNext.
                BrowseResponse browse = await m_server.BrowseAsync(channel, header, null, 0,
                    [ComplianceSession.Forward(ObjectIds.Server)], RequestLifetime.None).ConfigureAwait(false);
                Assert.That(browse.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good), "001");
                Assert.That(browse.Results[0].References.Count, Is.GreaterThan(1), "001");

                // without a session there is nothing to keep a continuation point in: a limited
                // Browse reports BadNoContinuationPoints and BrowseNext finds no point.
                BrowseResponse limited = await m_server.BrowseAsync(channel, header, null, 1,
                    [ComplianceSession.Forward(ObjectIds.Server)], RequestLifetime.None).ConfigureAwait(false);
                Assert.That(limited.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNoContinuationPoints), "001");
                BrowseNextResponse next = await m_server.BrowseNextAsync(channel, header, false,
                    [new byte[] { 1, 2, 3 }.ToByteString()], RequestLifetime.None).ConfigureAwait(false);
                Assert.That(next.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "002");
                Assert.That(next.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid), "002");

                // 003 TranslateBrowsePathsToNodeIds.
                TranslateBrowsePathsToNodeIdsResponse translate = await m_server.TranslateBrowsePathsToNodeIdsAsync(
                    channel, header,
                    [
                        new BrowsePath
                        {
                            StartingNode = ObjectIds.ObjectsFolder,
                            RelativePath = new RelativePath
                            {
                                Elements =
                                [
                                    new RelativePathElement
                                    {
                                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                                        IncludeSubtypes = true,
                                        TargetName = new QualifiedName(BrowseNames.Server)
                                    }
                                ]
                            }
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(translate.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good), "003");

                // 006 Read.
                ReadResponse read = await m_server.ReadAsync(channel, header, 0, TimestampsToReturn.Both,
                    [new ReadValueId { NodeId = VariableIds.Server_ServerStatus_State, AttributeId = Attributes.Value }],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(read.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good), "006");

                // 007 Write.
                WriteResponse write = await m_server.WriteAsync(channel, header,
                    [
                        new WriteValue
                        {
                            NodeId = N("Scalar_Static_Int32"),
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(3335))
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(write.Results[0], Is.AnyOf(StatusCodes.Good, StatusCodes.BadUserAccessDenied), "007");

                // 008 HistoryRead and 009 HistoryUpdate.
                HistoryReadResponse historyRead = await m_server.HistoryReadAsync(channel, header,
                    new ExtensionObject(new ReadRawModifiedDetails
                    {
                        StartTime = DateTimeUtc.Now - TimeSpan.FromHours(1),
                        EndTime = DateTimeUtc.Now,
                        NumValuesPerNode = 10
                    }),
                    TimestampsToReturn.Both, false,
                    [new HistoryReadValueId { NodeId = N("Scalar_Static_Int32") }],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(historyRead.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "008");
                HistoryUpdateResponse historyUpdate = await m_server.HistoryUpdateAsync(channel, header,
                    [
                        new ExtensionObject(new UpdateDataDetails
                        {
                            NodeId = N("Scalar_Static_Int32"),
                            PerformInsertReplace = PerformUpdateType.Insert,
                            UpdateValues = [new DataValue(new Variant(1), StatusCodes.Good, DateTimeUtc.Now)]
                        })
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(historyUpdate.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "009");

                // 010 Call.
                CallResponse call = await m_server.CallAsync(channel, header,
                    [
                        new CallMethodRequest
                        {
                            ObjectId = N("Methods"),
                            MethodId = N("Methods_Add"),
                            InputArguments = [new Variant(1.0f), new Variant((uint)2)]
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(call.Results[0].StatusCode, Is.AnyOf(StatusCodes.Good, StatusCodes.BadUserAccessDenied), "010");

                // 011 AddNodes, 012 AddReferences, 013 DeleteNodes, 014 DeleteReferences.
                AddNodesResponse addNodes = await m_server.AddNodesAsync(channel, header,
                    [
                        new AddNodesItem
                        {
                            ParentNodeId = N("CTT"),
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            BrowseName = new QualifiedName("Sessionless", m_ns),
                            NodeClass = NodeClass.Object,
                            TypeDefinition = ObjectTypeIds.FolderType,
                            NodeAttributes = new ExtensionObject(new ObjectAttributes())
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(addNodes.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "011");
                AddReferencesResponse addReferences = await m_server.AddReferencesAsync(channel, header,
                    [
                        new AddReferencesItem
                        {
                            SourceNodeId = N("CTT"),
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            IsForward = true,
                            TargetNodeId = ObjectIds.Server,
                            TargetNodeClass = NodeClass.Object
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(addReferences.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "012");
                DeleteNodesResponse deleteNodes = await m_server.DeleteNodesAsync(channel, header,
                    [
                        new DeleteNodesItem
                        {
                            NodeId = StatusCode.IsGood(addNodes.Results[0].StatusCode)
                                ? addNodes.Results[0].AddedNodeId
                                : N("DoesNotExist_Sessionless")
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(deleteNodes.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "013");
                DeleteReferencesResponse deleteReferences = await m_server.DeleteReferencesAsync(channel, header,
                    [
                        new DeleteReferencesItem
                        {
                            SourceNodeId = N("CTT"),
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            IsForward = true,
                            TargetNodeId = ObjectIds.Server,
                            DeleteBidirectional = true
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(deleteReferences.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good), "014");
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// The services that need a session are refused without one, even when session-less
        /// invocation is enabled.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Sessionless Invocation | Err-006")]
        [Property("Compliance", "Session Sessionless Invocation | Err-007")]
        [Property("Compliance", "Session Sessionless Invocation | Err-008")]
        [Property("Compliance", "Session Sessionless Invocation | Err-009")]
        [Property("Compliance", "Session Sessionless Invocation | Err-010")]
        [Property("Compliance", "Session Sessionless Invocation | Err-011")]
        [Property("Compliance", "Session Sessionless Invocation | Err-012")]
        [Property("Compliance", "Session Sessionless Invocation | Err-013")]
        [Property("Compliance", "Session Sessionless Invocation | Err-014")]
        [Property("Compliance", "Session Sessionless Invocation | Err-015")]
        [Property("Compliance", "Session Sessionless Invocation | Err-016")]
        [Property("Compliance", "Session Sessionless Invocation | Err-017")]
        [Property("Compliance", "Session Sessionless Invocation | Err-018")]
        [Property("Compliance", "Session Sessionless Invocation | Err-019")]
        [Property("Compliance", "Session Sessionless Invocation | Err-020")]
        [Property("Compliance", "Session Sessionless Invocation | Err-021")]
        public async Task SessionServicesNeedASessionAsync()
        {
            SecureChannelContext channel = NoneChannel("SessionlessRefused");
            await WithSessionlessAsync(async header =>
            {
                (string Case, Func<Task> Call)[] calls =
                [
                    ("Err-006 CloseSession", async () => await m_server.CloseSessionAsync(channel, header, true,
                        RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-007 Cancel", async () => await m_server.CancelAsync(channel, header, 1,
                        RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-008 RegisterNodes", async () => await m_server.RegisterNodesAsync(channel, header,
                        [ObjectIds.Server], RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-009 UnregisterNodes", async () => await m_server.UnregisterNodesAsync(channel, header,
                        [ObjectIds.Server], RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-010 CreateMonitoredItems", async () => await m_server.CreateMonitoredItemsAsync(channel, header,
                        1, TimestampsToReturn.Both, [ValueItem(ObjectIds.Server, 1, attributeId: Attributes.BrowseName)],
                        RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-011 ModifyMonitoredItems", async () => await m_server.ModifyMonitoredItemsAsync(channel, header,
                        1, TimestampsToReturn.Both, [new MonitoredItemModifyRequest { MonitoredItemId = 1 }],
                        RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-012 SetMonitoringMode", async () => await m_server.SetMonitoringModeAsync(channel, header,
                        1, MonitoringMode.Disabled, [1u], RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-013 SetTriggering", async () => await m_server.SetTriggeringAsync(channel, header,
                        1, 1, [2u], default, RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-014 DeleteMonitoredItems", async () => await m_server.DeleteMonitoredItemsAsync(channel, header,
                        1, [1u], RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-015 CreateSubscription", async () => await m_server.CreateSubscriptionAsync(channel, header,
                        100, 100, 10, 0, true, 0, RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-016 ModifySubscription", async () => await m_server.ModifySubscriptionAsync(channel, header,
                        1, 100, 100, 10, 0, 0, RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-017 SetPublishingMode", async () => await m_server.SetPublishingModeAsync(channel, header,
                        true, [1u], RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-018 Publish", async () => await m_server.PublishAsync(channel, header,
                        [], RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-019 Republish", async () => await m_server.RepublishAsync(channel, header,
                        1, 1, RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-020 TransferSubscriptions", async () => await m_server.TransferSubscriptionsAsync(channel, header,
                        [1u], false, RequestLifetime.None).ConfigureAwait(false)),
                    ("Err-021 DeleteSubscriptions", async () => await m_server.DeleteSubscriptionsAsync(channel, header,
                        [1u], RequestLifetime.None).ConfigureAwait(false))
                ];
                foreach ((string name, Func<Task> call) in calls)
                {
                    ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await call().ConfigureAwait(false), name);
                    Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid), name);
                }
            }).ConfigureAwait(false);
        }
    }
}
