// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

#pragma warning disable CA1861 // literal arrays in assertions are clearer than shared fields

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Method Service Set and Node Management Service Set test cases.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        private CallMethodRequest Add(params Variant[] arguments)
        {
            return new CallMethodRequest
            {
                ObjectId = N("Methods"),
                MethodId = N("Methods_Add"),
                InputArguments = arguments.ToArrayOf()
            };
        }

        /// <summary>
        /// Error cases of the Call service, one at a time and all in the same Call.
        /// </summary>
        [Test]
        [Property("Compliance", "Method Call | Err-006")]
        [Property("Compliance", "Method Call | Err-007")]
        [Property("Compliance", "Method Call | Err-008")]
        [Property("Compliance", "Method Call | Err-009")]
        [Property("Compliance", "Method Call | Err-010")]
        public async Task CallErrorsAreReportedPerMethodAsync()
        {
            CallMethodRequest[] requests =
            [
                // Err-007: an object that does not exist.
                new CallMethodRequest { ObjectId = N("DoesNotExist_Object"), MethodId = N("Methods_Add") },
                // Err-008: a method of another object.
                new CallMethodRequest { ObjectId = ObjectIds.Server, MethodId = N("Methods_Add") },
                // Err-009: a method NodeId that does not exist.
                new CallMethodRequest { ObjectId = N("Methods"), MethodId = N("DoesNotExist_Method") },
                // Err-010: more arguments than the method takes.
                Add(new Variant(1.0f), new Variant((uint)2), new Variant(3)),
                // a valid call in the same request.
                Add(new Variant(1.0f), new Variant((uint)2))
            ];

            // Err-006: all error cases in one Call.
            CallResponse response = await m_session.CallAsync(requests).ConfigureAwait(false);
            ServerFixtureUtilsValidate(response.ResponseHeader);
            Assert.That(response.Results.Count, Is.EqualTo(requests.Length));
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));
            Assert.That(response.Results[2].StatusCode, Is.AnyOf(StatusCodes.BadMethodInvalid, StatusCodes.BadNodeIdUnknown));
            Assert.That(response.Results[3].StatusCode, Is.EqualTo(StatusCodes.BadTooManyArguments));
            Assert.That(response.Results[4].StatusCode, Is.EqualTo(StatusCodes.Good));

            // and each one on its own.
            for (int ii = 0; ii < requests.Length; ii++)
            {
                CallResponse single = await m_session.CallAsync(requests[ii]).ConfigureAwait(false);
                Assert.That(single.Results[0].StatusCode, Is.EqualTo(response.Results[ii].StatusCode), ii.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        /// <summary>
        /// A method only an administrator may call reports UserExecutable false to an anonymous
        /// user, who gets BadUserAccessDenied when calling it.
        /// </summary>
        [Test]
        [Property("Compliance", "Method Call | Err-005")]
        [Property("Compliance", "Method Call | Err-011")]
        public async Task CallOfARestrictedMethodIsDeniedAsync()
        {
            NodeId methodId = MethodIds.ServerConfiguration_ApplyChanges;
            ArrayOf<DataValue> executable = await m_session.ReadAsync(
                new ReadValueId { NodeId = methodId, AttributeId = Attributes.Executable },
                new ReadValueId { NodeId = methodId, AttributeId = Attributes.UserExecutable }).ConfigureAwait(false);
            // the method is either hidden from the anonymous user or reported as not executable.
            if (executable[1].StatusCode == StatusCodes.Good)
            {
                Assert.That(executable[1].WrappedValue.TryGetValue(out bool isUserExecutable), Is.True);
                Assert.That(isUserExecutable, Is.False, "UserExecutable");
            }
            else
            {
                Assert.That(executable[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied), "Executable");
                Assert.That(executable[1].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied), "UserExecutable");
            }

            CallResponse response = await m_session.CallAsync(new CallMethodRequest
            {
                ObjectId = ObjectIds.ServerConfiguration,
                MethodId = methodId
            }).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// A method that needs an encrypted channel is refused to an administrator on an
        /// unencrypted channel and is called on an encrypted one.
        /// </summary>
        [Test]
        [Property("Compliance", "Method Call | 007")]
        [Property("Compliance", "Method Call | Err-012")]
        public async Task CallOfAnEncryptionRequiredMethodAsync()
        {
            // TrustList Open (read) needs SecurityAdmin and an encrypted channel (OPC 10000-12 §7.8.2).
            var request = new CallMethodRequest
            {
                ObjectId = ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup_TrustList,
                MethodId = MethodIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup_TrustList_Open,
                InputArguments = [new Variant((byte)1)]
            };
            ComplianceSession plain = await OpenAsync("PlainAdmin", UserToken(AdminUser, AdminPassword))
                .ConfigureAwait(false);
            try
            {
                CallResponse response = await plain.CallAsync(request).ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeInsufficient));
            }
            finally
            {
                await plain.CloseAsync().ConfigureAwait(false);
            }

            ComplianceSession encrypted = await OpenAsync(
                "EncryptedAdmin", UserToken(AdminUser, AdminPassword),
                securityMode: MessageSecurityMode.SignAndEncrypt).ConfigureAwait(false);
            try
            {
                CallResponse response = await encrypted.CallAsync(request).ConfigureAwait(false);
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[0].OutputArguments[0].TryGetValue(out uint fileHandle), Is.True);
                CallResponse closed = await encrypted.CallAsync(new CallMethodRequest
                {
                    ObjectId = ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup_TrustList,
                    MethodId = MethodIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup_TrustList_Close,
                    InputArguments = [new Variant(fileHandle)]
                }).ConfigureAwait(false);
                Assert.That(closed.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                await encrypted.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A method with a structure input argument (RoleType AddIdentity with an
        /// IdentityMappingRuleType) is called and undone.
        /// </summary>
        [Test]
        [Property("Compliance", "Method Call Complex | 001")]
        public async Task CallWithAStructureInputArgumentAsync()
        {
            ComplianceSession admin = await OpenAsync(
                "ComplexArgumentAdmin", UserToken(AdminUser, AdminPassword),
                securityMode: MessageSecurityMode.SignAndEncrypt).ConfigureAwait(false);
            try
            {
                var rule = new IdentityMappingRuleType
                {
                    CriteriaType = IdentityCriteriaType.UserName,
                    Criteria = "compliance-method-call-complex"
                };
                CallResponse added = await admin.CallAsync(new CallMethodRequest
                {
                    ObjectId = ObjectIds.WellKnownRole_Operator,
                    MethodId = MethodIds.WellKnownRole_Operator_AddIdentity,
                    InputArguments = [new Variant(new ExtensionObject(rule))]
                }).ConfigureAwait(false);
                Assert.That(added.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));

                CallResponse removed = await admin.CallAsync(new CallMethodRequest
                {
                    ObjectId = ObjectIds.WellKnownRole_Operator,
                    MethodId = MethodIds.WellKnownRole_Operator_RemoveIdentity,
                    InputArguments = [new Variant(new ExtensionObject(rule))]
                }).ConfigureAwait(false);
                Assert.That(removed.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                await admin.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// An Object of a type with nested components is added and deleted again.
        /// </summary>
        [Test]
        [Property("Compliance", "Node Management Add Node | 004")]
        [Property("Compliance", "Node Management Delete Node | 001")]
        public async Task AddAndDeleteAnObjectWithNestedComponentsAsync()
        {
            ComplianceSession admin = await OpenAsync("NodeManagementAdmin", UserToken(AdminUser, AdminPassword))
                .ConfigureAwait(false);
            try
            {
                // ServerType has mandatory objects and variables that have mandatory components themselves.
                AddNodesResponse added = await m_server.AddNodesAsync(
                    admin.Channel, admin.H(),
                    [
                        new AddNodesItem
                        {
                            ParentNodeId = N("CTT"),
                            ReferenceTypeId = ReferenceTypeIds.Organizes,
                            BrowseName = new QualifiedName("ComplianceNested", m_ns),
                            NodeClass = NodeClass.Object,
                            TypeDefinition = ObjectTypeIds.ServerType,
                            NodeAttributes = new ExtensionObject(new ObjectAttributes
                            {
                                DisplayName = new LocalizedText("ComplianceNested"),
                                SpecifiedAttributes = (uint)NodeAttributesMask.DisplayName
                            })
                        }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(added.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                NodeId nodeId = added.Results[0].AddedNodeId;

                BrowseResponse browse = await admin.BrowseAsync(0, null, ComplianceSession.Forward(nodeId))
                    .ConfigureAwait(false);
                Assert.That(browse.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(browse.Results[0].References.ToArray()!
                    .Any(r => r.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition &&
                        r.NodeId == new ExpandedNodeId(ObjectTypeIds.ServerType)), Is.True);

                // the mandatory components of the type, and the mandatory components of those.
                Dictionary<string, NodeId> children = await ChildrenAsync(admin, nodeId).ConfigureAwait(false);
                Assert.That(children.Keys, Is.SupersetOf(new[]
                {
                    BrowseNames.ServerCapabilities, BrowseNames.ServerDiagnostics, BrowseNames.ServerStatus
                }));
                Dictionary<string, NodeId> capabilities = await ChildrenAsync(
                    admin, children[BrowseNames.ServerCapabilities]).ConfigureAwait(false);
                Assert.That(capabilities.Keys, Is.SupersetOf(new[]
                {
                    BrowseNames.LocaleIdArray, BrowseNames.MaxBrowseContinuationPoints, BrowseNames.ModellingRules
                }));
                Dictionary<string, NodeId> status = await ChildrenAsync(
                    admin, children[BrowseNames.ServerStatus]).ConfigureAwait(false);
                Assert.That(status.Keys, Is.SupersetOf(new[] { BrowseNames.CurrentTime, BrowseNames.State }));

                DeleteNodesResponse deleted = await m_server.DeleteNodesAsync(
                    admin.Channel, admin.H(),
                    [new DeleteNodesItem { NodeId = nodeId, DeleteTargetReferences = true }],
                    RequestLifetime.None).ConfigureAwait(false);
                Assert.That(deleted.Results[0], Is.EqualTo(StatusCodes.Good));

                DataValue read = await admin.ReadValueAsync(nodeId, Attributes.BrowseName).ConfigureAwait(false);
                Assert.That(read.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                foreach (NodeId component in children.Values.Concat(capabilities.Values).Concat(status.Values))
                {
                    read = await admin.ReadValueAsync(component, Attributes.BrowseName).ConfigureAwait(false);
                    Assert.That(read.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown), component.ToString());
                }
            }
            finally
            {
                await admin.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The components and properties of a node by the name of their BrowseName.
        /// </summary>
        private static async Task<Dictionary<string, NodeId>> ChildrenAsync(ComplianceSession session, NodeId nodeId)
        {
            BrowseResponse response = await session.BrowseAsync(0, null, new BrowseDescription
            {
                NodeId = nodeId,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.Aggregates,
                IncludeSubtypes = true,
                ResultMask = (uint)BrowseResultMask.All
            }).ConfigureAwait(false);
            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.Results[0].ContinuationPoint.IsEmpty, Is.True);
            return response.Results[0].References.ToArray()!.ToDictionary(
                r => r.BrowseName.Name!,
                r => ExpandedNodeId.ToNodeId(r.NodeId, session.Server.CurrentInstance.NamespaceUris));
        }

        private static void ServerFixtureUtilsValidate(ResponseHeader header)
        {
            TestFramework.ServerFixtureUtils.ValidateResponse(header);
        }
    }
}
