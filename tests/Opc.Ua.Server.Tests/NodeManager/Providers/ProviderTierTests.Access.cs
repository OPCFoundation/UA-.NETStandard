// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// What the host of a raw provider checks for the user of a request, and what the server knows
    /// about the historian of a definition.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        /// <summary>
        /// A write of the StatusCode or the SourceTimestamp needs the AccessLevel for it.
        /// </summary>
        [Test]
        public async Task WritesOfStatusAndTimestampsNeedTheirAccessLevelAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            var value = Variant.From(3.0);
            var status = new DataValue(value, StatusCodes.UncertainInitialValue);
            var timestamp = new DataValue(value, StatusCodes.Good, DateTime.UtcNow);
            var serverTimestamp = new DataValue(value, StatusCodes.Good, DateTimeUtc.MinValue, DateTime.UtcNow);
            raw.ForgetReceived();
            try
            {
                Assert.That(
                    await WriteDataValueAsync(speed, status).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadWriteNotSupported));
                Assert.That(
                    await WriteDataValueAsync(speed, timestamp).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadWriteNotSupported));

                raw.Overlays["Plant.Line.Station.Speed"] = metadata => metadata.AccessLevel |=
                    AccessLevels.StatusWrite | AccessLevels.TimestampWrite;
                Assert.That(
                    await WriteDataValueAsync(speed, serverTimestamp).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadWriteNotSupported));
                Assert.That(raw.Received, Is.Empty);
                Assert.That(
                    await WriteDataValueAsync(speed, status).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                Assert.That(
                    await WriteDataValueAsync(speed, timestamp).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));

                // the user may not do everything the node allows.
                raw.Overlays["Plant.Line.Station.Speed"] = metadata =>
                {
                    metadata.AccessLevel |= AccessLevels.StatusWrite | AccessLevels.TimestampWrite;
                    metadata.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
                };
                Assert.That(
                    await WriteDataValueAsync(speed, status).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
            }
            finally
            {
                raw.Overlays.Clear();
                await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// What the node does not allow stays denied when its metadata allows it to the user.
        /// </summary>
        [Test]
        public async Task HostEnforcesTheAccessOfTheNodeForEveryUserAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            var status = new DataValue(Variant.From(3.0), StatusCodes.UncertainInitialValue);
            try
            {
                raw.Overlays["Plant.Line.Station.Speed"] = metadata =>
                {
                    metadata.AccessLevel = AccessLevels.CurrentWrite;
                    metadata.UserAccessLevel = AccessLevels.CurrentReadOrWrite | AccessLevels.StatusWrite;
                    metadata.UserWriteMask = AttributeWriteMask.DisplayName;
                };
                raw.Overlays["Tools.Echo"] = metadata =>
                {
                    metadata.Executable = false;
                    metadata.UserExecutable = true;
                };
                raw.ForgetReceived();

                Assert.That(
                    await ReadStatusAsync(speed).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadNotReadable));
                Assert.That(
                    await WriteDataValueAsync(speed, status).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadWriteNotSupported));
                Assert.That(
                    await WriteAsync(speed, Attributes.DisplayName, Variant.From(LocalizedText.From("x")))
                        .ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadNotWritable));
                CallMethodResult call = await CallAsync(raw.Id("Tools"), raw.Id("Tools.Echo")).ConfigureAwait(false);
                Assert.That(call.StatusCode, Is.EqualTo(StatusCodes.BadNotExecutable));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// What the node, its restrictions or the user do not allow is denied in every service, whatever the
        /// others allow.
        /// </summary>
        [Test]
        public async Task PermissionsOfTheNodeAndTheUserCountInEveryServiceAsync([Values] DeniedBy denied)
        {
            string[] paths = ["Plant.Line.Station", "Plant.Line.Station.Speed", "Tools.Echo"];
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId station = raw.Id(paths[0]);
            NodeId speed = raw.Id(paths[1]);
            ArrayOf<RolePermissionType> allowed =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Anonymous,
                    Permissions = (uint)(PermissionType.Browse |
                        PermissionType.Read |
                        PermissionType.Write |
                        PermissionType.Call)
                }
            ];
            try
            {
                Describe(metadata =>
                {
                    metadata.RolePermissions = allowed;
                    metadata.UserRolePermissions = allowed;
                });
                Assert.That(await RequestAsync().ConfigureAwait(false), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(await IsStationVisibleAsync().ConfigureAwait(false), Is.True);

                Describe(metadata =>
                {
                    metadata.RolePermissions = denied == DeniedBy.Node
                        ? DictionaryNodeProvider.SecretPermissions
                        : allowed;
                    metadata.UserRolePermissions = denied == DeniedBy.User
                        ? DictionaryNodeProvider.SecretPermissions
                        : allowed;
                    if (denied == DeniedBy.Restrictions)
                    {
                        metadata.AccessRestrictions =
                            AccessRestrictionType.EncryptionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse;
                    }
                });
                raw.ForgetReceived();
                Assert.That(await RequestAsync().ConfigureAwait(false), Is.All.EqualTo(
                    denied == DeniedBy.Restrictions
                        ? StatusCodes.BadSecurityModeInsufficient
                        : StatusCodes.BadUserAccessDenied));
                Assert.That(await IsStationVisibleAsync().ConfigureAwait(false), Is.False);
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.Overlays.Clear();
            }

            void Describe(Action<NodeMetadata> overlay)
            {
                foreach (string path in paths)
                {
                    raw.Overlays[path] = overlay;
                }
            }

            async Task<List<StatusCode>> RequestAsync()
            {
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                BrowseResponse browse = await m_server.BrowseAsync(
                    m_secureChannelContext,
                    m_requestHeader,
                    null,
                    0,
                    [ProviderTierTests.Describe(station, BrowseDirection.Forward)],
                    RequestLifetime.None).ConfigureAwait(false);
                return
                [
                    browse.Results[0].StatusCode,
                    await ReadStatusAsync(speed).ConfigureAwait(false),
                    await WriteValueAsync(speed, Variant.From(42.0)).ConfigureAwait(false),
                    (await CallAsync(raw.Id("Tools"), raw.Id(paths[2])).ConfigureAwait(false)).StatusCode
                ];
            }

            async Task<bool> IsStationVisibleAsync()
            {
                ArrayOf<ReferenceDescription> references = await BrowseAsync(
                    raw.Id("Plant.Line"), BrowseDirection.Forward).ConfigureAwait(false);
                return references.ToList().Any(reference => reference.NodeId == station);
            }
        }

        /// <summary>
        /// Who denies the access.
        /// </summary>
        public enum DeniedBy
        {
            /// <summary>The role permissions of the node.</summary>
            Node,

            /// <summary>The access restrictions of the node.</summary>
            Restrictions,

            /// <summary>The role permissions of the user.</summary>
            User
        }

        /// <summary>
        /// What ends while a request is processed.
        /// </summary>
        public enum EndingAccess
        {
            /// <summary>What the node allows.</summary>
            OfTheNode,

            /// <summary>What the node allows the user.</summary>
            OfTheUser,

            /// <summary>The permission of the user.</summary>
            Permission,

            /// <summary>The permission to use a channel without encryption.</summary>
            OpenChannel
        }

        /// <summary>
        /// The node or the user can lose the access between the lookups of a request. The last answer of the
        /// provider counts.
        /// </summary>
        [Test]
        public async Task AccessThatEndsDuringARequestIsDeniedAsync(
            [Values(RequestType.Read, RequestType.Write, RequestType.Call)] RequestType request,
            [Values] EndingAccess ending)
        {
            const string speed = "Plant.Line.Station.Speed";
            const string echo = "Tools.Echo";
            DictionaryNodeProvider raw = m_server.RawProvider;
            StatusCode expected = (ending, request) switch
            {
                (EndingAccess.OfTheNode, RequestType.Read) => StatusCodes.BadNotReadable,
                (EndingAccess.OfTheNode, RequestType.Write) => StatusCodes.BadNotWritable,
                (EndingAccess.OfTheNode, _) => StatusCodes.BadNotExecutable,
                (EndingAccess.OpenChannel, _) => StatusCodes.BadSecurityModeInsufficient,
                _ => StatusCodes.BadUserAccessDenied
            };
            int lookups = 0;
            int first = int.MaxValue;
            raw.Overlays[request == RequestType.Call ? echo : speed] = metadata =>
            {
                if (++lookups < first)
                {
                    return;
                }
                switch (ending)
                {
                    case EndingAccess.OfTheNode:
                        metadata.AccessLevel = AccessLevels.None;
                        metadata.Executable = false;
                        break;
                    case EndingAccess.OfTheUser:
                        metadata.UserAccessLevel = AccessLevels.None;
                        metadata.UserExecutable = false;
                        break;
                    case EndingAccess.Permission:
                        metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
                        break;
                    default:
                        metadata.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                        break;
                }
            };
            try
            {
                Assert.That(await RequestAsync().ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
                int count = lookups;
                // one lookup for the permissions and one for the access, and one to find a method.
                Assert.That(count, Is.EqualTo(request == RequestType.Call ? 3 : 2));

                for (first = 1; first <= count; first++)
                {
                    lookups = 0;
                    raw.ForgetReceived();
                    Assert.That(await RequestAsync().ConfigureAwait(false), Is.EqualTo(expected), $"Lookup {first}");
                    Assert.That(raw.Received, Is.Empty);
                }
            }
            finally
            {
                raw.Overlays.Clear();
            }

            async Task<StatusCode> RequestAsync()
            {
                return request switch
                {
                    RequestType.Read => await ReadStatusAsync(raw.Id(speed)).ConfigureAwait(false),
                    RequestType.Write => await WriteValueAsync(raw.Id(speed), Variant.From(42.0)).ConfigureAwait(false),
                    _ => (await CallAsync(raw.Id("Tools"), raw.Id(echo)).ConfigureAwait(false)).StatusCode
                };
            }
        }

        /// <summary>
        /// What a request does with a node.
        /// </summary>
        public enum NodeUse
        {
            /// <summary>Reads an attribute other than the Value.</summary>
            ReadName,

            /// <summary>Returns the references of the node.</summary>
            Browse,

            /// <summary>Follows a path from the node.</summary>
            Translate,

            /// <summary>Calls a method on the object.</summary>
            CallOnObject
        }

        /// <summary>
        /// The permission or the access restrictions of a node can also change between the lookups of a request
        /// that does not depend on the access level of the node.
        /// </summary>
        [Test]
        public async Task PermissionThatEndsDuringARequestIsDeniedAsync([Values] NodeUse use, [Values] bool isRestriction)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            string path = use == NodeUse.CallOnObject ? "Tools" : "Plant.Line.Station";
            int lookups = 0;
            int first = int.MaxValue;
            raw.Overlays[path] = metadata =>
            {
                if (++lookups < first)
                {
                    return;
                }
                if (isRestriction)
                {
                    metadata.AccessRestrictions =
                        AccessRestrictionType.EncryptionRequired | AccessRestrictionType.ApplyRestrictionsToBrowse;
                }
                else
                {
                    metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
                }
            };
            try
            {
                (StatusCode status, int results) = await RequestAsync().ConfigureAwait(false);
                Assert.That(status, Is.EqualTo(StatusCodes.Good));
                Assert.That(results, Is.Positive);
                int count = lookups;
                // one lookup of the dispatcher and one of the host, and one to find the methods of an object or to
                // answer what the provider leaves to the host.
                Assert.That(count, Is.EqualTo(use is NodeUse.CallOnObject or NodeUse.ReadName ? 3 : 2));

                for (first = 1; first <= count; first++)
                {
                    lookups = 0;
                    raw.ForgetReceived();
                    (status, results) = await RequestAsync().ConfigureAwait(false);
                    Assert.That(
                        status,
                        Is.EqualTo(isRestriction
                            ? StatusCodes.BadSecurityModeInsufficient
                            : StatusCodes.BadUserAccessDenied),
                        $"Lookup {first}");
                    Assert.That(results, Is.Zero);
                    Assert.That(raw.Received.IsEmpty, Is.EqualTo(use != NodeUse.ReadName || first < count));
                }
            }
            finally
            {
                raw.Overlays.Clear();
            }

            async Task<(StatusCode Status, int Results)> RequestAsync()
            {
                NodeId nodeId = raw.Id(path);
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                switch (use)
                {
                    case NodeUse.ReadName:
                        ReadResponse read = await m_server.ReadAsync(
                            m_secureChannelContext,
                            m_requestHeader,
                            0,
                            TimestampsToReturn.Neither,
                            [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.DisplayName }],
                            RequestLifetime.None).ConfigureAwait(false);
                        return (read.Results[0].StatusCode, read.Results[0].WrappedValue.IsNull ? 0 : 1);
                    case NodeUse.Browse:
                        BrowseResponse browse = await m_server.BrowseAsync(
                            m_secureChannelContext,
                            m_requestHeader,
                            null,
                            0,
                            [Describe(nodeId, BrowseDirection.Forward)],
                            RequestLifetime.None).ConfigureAwait(false);
                        return (browse.Results[0].StatusCode, browse.Results[0].References.Count);
                    case NodeUse.Translate:
                        BrowsePathResult translated = await TranslateAsync(
                            nodeId, Element(ReferenceTypeIds.HasComponent, "Speed", raw.NamespaceIndex))
                            .ConfigureAwait(false);
                        return (translated.StatusCode, translated.Targets.Count);
                    default:
                        CallMethodResult call = await CallAsync(nodeId, raw.Id("Tools.Echo"), Variant.From(7))
                            .ConfigureAwait(false);
                        return (call.StatusCode, call.OutputArguments.Count);
                }
            }
        }

        /// <summary>
        /// The references a provider returns count towards the work of a translation, also when their
        /// type or direction does not match or no target has the name.
        /// </summary>
        [Test]
        public async Task TranslateOfTooManyReferencesIsTooComplexAsync()
        {
            const int limit = NodeManagerServiceDispatcher.MaxTranslateBrowsePathWork;
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            Refer(limit - 100);
            try
            {
                int reads = raw.MetadataReads;
                Assert.That(
                    await StatusAsync(ReferenceTypeIds.HasComponent, "Echo").ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                // the reference type is matched before a target is looked up.
                Assert.That(raw.MetadataReads - reads, Is.LessThan(100));

                Refer(101);
                reads = raw.MetadataReads;
                foreach ((NodeId typeId, string name) in new[]
                {
                    (ReferenceTypeIds.HasEffect, "Unknown"),
                    (ReferenceTypeIds.HasEffect, "Station"),
                    (ReferenceTypeIds.HasComponent, "Echo")
                })
                {
                    Assert.That(
                        await StatusAsync(typeId, name).ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.BadQueryTooComplex));
                }
                RelativePathElement inverse = Element(ReferenceTypeIds.HasEffect, "Unknown", raw.NamespaceIndex);
                inverse.IsInverse = true;
                BrowsePathResult result = await TranslateAsync(tools, inverse).ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadQueryTooComplex));
                Assert.That(result.Targets.Count, Is.Zero);
                Assert.That(raw.MetadataReads - reads, Is.LessThan(100));
            }
            finally
            {
                raw.ForgetReferences("Tools", ReferenceTypeIds.HasEffect);
            }

            void Refer(int count)
            {
                for (int ii = 0; ii < count; ii++)
                {
                    raw.Refer("Tools", ReferenceTypeIds.HasEffect, raw.Id("Plant.Line.Station"));
                }
            }

            async Task<StatusCode> StatusAsync(NodeId typeId, string name)
            {
                BrowsePathResult result = await TranslateAsync(tools, Element(typeId, name, raw.NamespaceIndex))
                    .ConfigureAwait(false);
                return result.StatusCode;
            }
        }

        /// <summary>
        /// The metadata a provider returns also holds what the user of the request may do. A node that the
        /// provider keeps in its handle does not answer for it.
        /// </summary>
        [Test]
        public async Task HostEnforcesTheAccessOfTheUserAsync([Values] bool hasNode)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            var node = new MethodState(null)
            {
                NodeId = raw.Id("Tools.Echo"),
                Executable = true,
                UserExecutable = true
            };
            raw.HandleNode = hasNode ? node : null;
            try
            {
                raw.Overlays["Plant.Line.Station.Speed"] = metadata =>
                {
                    metadata.WriteMask = AttributeWriteMask.DisplayName;
                    metadata.UserAccessLevel = AccessLevels.None;
                    metadata.UserWriteMask = AttributeWriteMask.None;
                };
                raw.Overlays["Tools.Echo"] = metadata => metadata.UserExecutable = false;
                raw.ForgetReceived();

                Assert.That(
                    await ReadStatusAsync(speed).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(
                    await WriteValueAsync(speed, Variant.From(1.0)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(
                    await WriteAsync(speed, Attributes.DisplayName, Variant.From(LocalizedText.From("x")))
                        .ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
                CallMethodResult call = await CallAsync(raw.Id("Tools"), raw.Id("Tools.Echo")).ConfigureAwait(false);
                Assert.That(call.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.HandleNode = null;
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// The provider can revoke the right to run a method while the server looks for the nodes of the other
        /// calls in the request.
        /// </summary>
        [Test]
        public async Task CallRevokedWhileTheRequestIsRoutedIsRefusedAsync([Values] bool isUser)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId echo = raw.Id("Tools.Echo");
            raw.Overlays["Plant.Line.Station.Speed"] = _ => raw.Overlays["Tools.Echo"] = isUser
                ? metadata => metadata.UserExecutable = false
                : metadata => metadata.Executable = false;
            raw.ForgetReceived();
            try
            {
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                CallResponse response = await m_server.CallAsync(
                    m_secureChannelContext,
                    m_requestHeader,
                    [
                        new CallMethodRequest { ObjectId = tools, MethodId = echo },
                        new CallMethodRequest { ObjectId = raw.Id("Plant.Line.Station.Speed"), MethodId = echo }
                    ],
                    RequestLifetime.None).ConfigureAwait(false);

                Assert.That(
                    response.Results[0].StatusCode,
                    Is.EqualTo(isUser ? StatusCodes.BadUserAccessDenied : StatusCodes.BadNotExecutable));
                Assert.That(response.Results[1].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// A method of another node manager can be disabled for everybody while it tells whether the user may
        /// run it. The provider does not get the call then.
        /// </summary>
        [Test]
        public async Task ForeignMethodDisabledWhileItTellsAboutTheUserIsRefusedAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId add = CallbackId("Add");
            var method = (MethodState)(await m_server.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(add).ConfigureAwait(false))!;
            raw.Refer("Tools", ReferenceTypeIds.HasComponent, add);
            raw.ForgetReceived();
            try
            {
                method.OnReadUserExecutable = (ISystemContext _, NodeState _, ref bool _) =>
                {
                    method.Executable = false;
                    return ServiceResult.Good;
                };
                CallMethodResult refused = await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadNotExecutable));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                method.OnReadUserExecutable = null;
                method.Executable = true;
                await raw.RemoveReferenceAsync(tools, ReferenceTypeIds.HasComponent, false, add, default)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The permission to call a method of another node manager can end while the server looks for the nodes
        /// of the request. The provider does not get the call then.
        /// </summary>
        [Test]
        public async Task ForeignMethodThatIsNoLongerPermittedIsRefusedAsync([Values] bool isRestriction)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId add = CallbackId("Add");
            var method = (MethodState)(await m_server.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(add).ConfigureAwait(false))!;
            ArrayOf<RolePermissionType> permissions = method.RolePermissions;
            AccessRestrictionType? restrictions = method.AccessRestrictions;
            raw.Refer("Tools", ReferenceTypeIds.HasComponent, add);
            int lookups = 0;
            int last = int.MaxValue;
            raw.Overlays["Tools"] = _ =>
            {
                if (++lookups < last)
                {
                    return;
                }
                if (isRestriction)
                {
                    method.AccessRestrictions = AccessRestrictionType.EncryptionRequired;
                }
                else
                {
                    method.RolePermissions = DictionaryNodeProvider.SecretPermissions;
                }
            };
            raw.ForgetReceived();
            try
            {
                await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(raw.Received, Has.Count.EqualTo(1));

                // the host asks about the object after the dispatcher has checked the method.
                last = lookups;
                lookups = 0;
                raw.ForgetReceived();
                CallMethodResult refused = await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(
                    refused.StatusCode,
                    Is.EqualTo(isRestriction
                        ? StatusCodes.BadSecurityModeInsufficient
                        : StatusCodes.BadUserAccessDenied));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.Overlays.Clear();
                method.RolePermissions = permissions;
                method.AccessRestrictions = restrictions;
                await raw.RemoveReferenceAsync(tools, ReferenceTypeIds.HasComponent, false, add, default)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A method of another node manager can decide per user whether it is executable, also with a
        /// middleware.
        /// </summary>
        [Test]
        public async Task HostAsksAForeignMethodWhetherItIsExecutableAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId add = CallbackId("Add");
            var method = (MethodState)(await m_server.CurrentInstance.NodeManager
                .FindNodeInAddressSpaceAsync(add).ConfigureAwait(false))!;
            (AttributeMiddleware Middleware, StatusCode Status)[] refusals =
            [
                (Refuse(Attributes.UserExecutable), StatusCodes.BadUserAccessDenied),
                (Refuse(Attributes.Executable), StatusCodes.BadNotExecutable)
            ];
            raw.Refer("Tools", ReferenceTypeIds.HasComponent, add);
            raw.ForgetReceived();
            try
            {
                method.OnReadUserExecutable = (ISystemContext context, NodeState node, ref bool value) =>
                {
                    value = false;
                    return ServiceResult.Good;
                };
                CallMethodResult denied = await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

                method.OnReadExecutable = (ISystemContext context, NodeState node, ref bool value) =>
                {
                    value = false;
                    return ServiceResult.Good;
                };
                CallMethodResult disabled = await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(disabled.StatusCode, Is.EqualTo(StatusCodes.BadNotExecutable));
                Assert.That(raw.Received, Is.Empty);

                method.OnReadExecutable = null;
                method.OnReadUserExecutable = null;
                foreach ((AttributeMiddleware middleware, StatusCode status) in refusals)
                {
                    method.UseMiddleware(middleware);
                    CallMethodResult refused = await CallAsync(tools, add).ConfigureAwait(false);
                    Assert.That(refused.StatusCode, Is.EqualTo(status));
                    method.RemoveMiddleware(middleware);
                }
                Assert.That(raw.Received, Is.Empty);

                await CallAsync(tools, add).ConfigureAwait(false);
                Assert.That(raw.Received, Has.Count.EqualTo(1));
            }
            finally
            {
                method.OnReadExecutable = null;
                method.OnReadUserExecutable = null;
                foreach ((AttributeMiddleware middleware, _) in refusals)
                {
                    method.RemoveMiddleware(middleware);
                }
                await raw.RemoveReferenceAsync(tools, ReferenceTypeIds.HasComponent, false, add, default)
                    .ConfigureAwait(false);
            }

            static AttributeMiddleware Refuse(uint attributeId)
            {
                return AttributeMiddleware.TransformRead(
                    attributeId,
                    (in AttributeAccess access, ref DataValue value) => value = new DataValue(Variant.From(false)));
            }
        }

        /// <summary>
        /// The access of the method of the object also counts when the provider owns the declaration,
        /// whose modelling rule it may leave out.
        /// </summary>
        [Test]
        public async Task CallOfADeclarationOfTheProviderUsesTheMethodOfTheObjectAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId declaration = raw.Id("ToolsType.Echo");
            raw.Overlays["Tools"] = metadata => metadata.TypeDefinition = raw.Id("ToolsType");
            raw.ForgetReceived();
            try
            {
                CallMethodResult called = await CallAsync(tools, declaration, Variant.From(7)).ConfigureAwait(false);
                Assert.That(called.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(raw.Received, Is.EqualTo(s_calledEcho));

                raw.ForgetReceived();
                raw.Overlays["Tools.Echo"] = metadata => metadata.Executable = false;
                CallMethodResult disabled = await CallAsync(tools, declaration).ConfigureAwait(false);
                Assert.That(disabled.StatusCode, Is.EqualTo(StatusCodes.BadNotExecutable));

                raw.Overlays["Tools.Echo"] =
                    metadata => metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
                CallMethodResult denied = await CallAsync(tools, declaration).ConfigureAwait(false);
                Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// The type of an object inherits the declarations of its supertypes, also when a provider owns
        /// the types. The user does not have to be able to browse them.
        /// </summary>
        [Test]
        public async Task CallOfADeclarationFollowsTheTypesOfTheProviderAsync([Values] bool foreign, [Values] bool hidden)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            raw.Overlays["Tools"] = metadata => metadata.TypeDefinition = raw.Id("SpecialToolsType");
            if (hidden)
            {
                raw.Overlays["ToolsType"] = raw.Overlays["SpecialToolsType"] =
                    metadata => metadata.RolePermissions = DictionaryNodeProvider.SecretPermissions;
            }
            if (foreign)
            {
                raw.Overlays["Tools.Echo"] = metadata => metadata.BrowseName = new QualifiedName(BrowseNames.Open);
            }
            raw.ForgetReceived();
            try
            {
                CallMethodResult called = await CallAsync(
                    raw.Id("Tools"),
                    foreign ? MethodIds.FileType_Open : raw.Id("ToolsType.Echo"),
                    Variant.From(7)).ConfigureAwait(false);
                Assert.That(called.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(raw.Received, Is.EqualTo(s_calledEcho));
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// Browse and TranslateBrowsePathsToNodeIds follow the subtypes of a reference type, also when a
        /// provider owns the types.
        /// </summary>
        [Test]
        public async Task ReferenceTypesOfAProviderHaveTheirSupertypesAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId target = raw.Id("Plant.Line.Station");
            NodeId flows = raw.Id("Flows");
            NodeId feeds = raw.Id("Feeds");
            raw.Refer("Tools", feeds, target);
            try
            {
                foreach (NodeId typeId in new[] { feeds, flows, ReferenceTypeIds.NonHierarchicalReferences })
                {
                    await ExpectAsync(typeId, includeSubtypes: true, found: true).ConfigureAwait(false);
                    await ExpectAsync(typeId, includeSubtypes: false, found: typeId == feeds).ConfigureAwait(false);
                }
                await ExpectAsync(ReferenceTypeIds.HierarchicalReferences, includeSubtypes: true, found: false)
                    .ConfigureAwait(false);

                foreach (string path in new[] { "Circular", "ToolsType", "Plant", "Missing" })
                {
                    BrowseResult refused = await BrowseTypeAsync(raw.Id(path), includeSubtypes: true)
                        .ConfigureAwait(false);
                    Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadReferenceTypeIdInvalid), path);
                }
            }
            finally
            {
                raw.ForgetReferences("Tools", feeds);
            }

            async Task ExpectAsync(NodeId typeId, bool includeSubtypes, bool found)
            {
                BrowseResult browsed = await BrowseTypeAsync(typeId, includeSubtypes).ConfigureAwait(false);
                Assert.That(browsed.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(
                    browsed.References.ToList().Exists(reference =>
                        reference.NodeId == target && reference.ReferenceTypeId == feeds),
                    Is.EqualTo(found),
                    typeId.ToString());

                RelativePathElement element = Element(typeId, "Station", raw.NamespaceIndex);
                element.IncludeSubtypes = includeSubtypes;
                BrowsePathResult translated = await TranslateAsync(tools, element).ConfigureAwait(false);
                Assert.That(
                    translated.StatusCode, Is.EqualTo(found ? StatusCodes.Good : StatusCodes.BadNoMatch));
            }

            async Task<BrowseResult> BrowseTypeAsync(NodeId typeId, bool includeSubtypes)
            {
                BrowseDescription description = Describe(tools, BrowseDirection.Forward);
                description.ReferenceTypeId = typeId;
                description.IncludeSubtypes = includeSubtypes;
                m_requestHeader.Timestamp = DateTimeUtc.Now;
                BrowseResponse response = await m_server.BrowseAsync(
                    m_secureChannelContext, m_requestHeader, null, 0, [description], RequestLifetime.None)
                    .ConfigureAwait(false);
                return response.Results[0];
            }
        }

        /// <summary>
        /// Another node manager can replace the method of an object, so its rules apply.
        /// </summary>
        [Test]
        public async Task CallOfADeclarationUsesTheReplacementOfTheMethodAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId declaration = MethodIds.FileType_Open;
            var name = new QualifiedName(BrowseNames.Open);
            raw.Overlays["Tools"] = metadata => metadata.TypeDefinition = ObjectTypeIds.FileType;
            raw.Overlays["Tools.Echo"] = metadata => metadata.BrowseName = name;
            raw.ForgetReceived();
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new ReplacingFactory(raw.Id("Tools.Echo"), nodeId => new MethodState(null)
                    {
                        NodeId = nodeId,
                        BrowseName = name,
                        DisplayName = LocalizedText.From("Open"),
                        Executable = false,
                        UserExecutable = false
                    }))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                CallMethodResult replaced = await CallAsync(raw.Id("Tools"), declaration).ConfigureAwait(false);
                Assert.That(replaced.StatusCode, Is.EqualTo(StatusCodes.BadNotExecutable));
                Assert.That(raw.Received, Is.Empty);
            }
            finally
            {
                raw.Overlays.Clear();
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A write of another attribute than the Value has no StatusCode, not even info bits of a Good one,
        /// as in the in-memory tier.
        /// </summary>
        [Test]
        public async Task WritesOfOtherAttributesHaveNoStatusAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            StatusCode overflow = StatusCodes.Good.SetOverflow(true);
            raw.Overlays["Plant.Line.Station.Speed"] = metadata =>
                metadata.WriteMask = AttributeWriteMask.DisplayName;
            raw.ForgetReceived();
            try
            {
                foreach (NodeId nodeId in new[] { speed, InMemoryId("Plant.Line.Station.Speed") })
                {
                    Assert.That(
                        await WriteDataValueAsync(
                            nodeId,
                            new DataValue(Variant.From(new LocalizedText("Speed")), overflow),
                            Attributes.DisplayName).ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.BadWriteNotSupported));
                }
                Assert.That(raw.Received, Is.Empty);

                // the Value of a variable can have them without the AccessLevel to write a StatusCode.
                Assert.That(
                    await WriteDataValueAsync(speed, new DataValue(Variant.From(42.0), overflow)).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
            }
            finally
            {
                raw.Overlays.Clear();
            }
        }

        /// <summary>
        /// The outputs of a provider count towards the size limit of the response.
        /// </summary>
        [Test]
        public async Task OutputsOfAProviderCountTowardsTheResponseLimitAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            var request = new CallMethodRequest
            {
                ObjectId = raw.Id("Tools"),
                MethodId = raw.Id("Tools.Echo"),
                InputArguments = [Variant.From(new string('x', 4000))]
            };
            Assert.That(await CallTwiceAsync(100_000).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Assert.That(await CallTwiceAsync(6_000).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadResponseTooLarge));

            // the smallest limit the response fits into: the results have no framing besides the one that
            // the server reserves for each of them.
            long size = ResponseSizeEstimator.ResponseFramingSize +
                (2 * ResponseSizeEstimator.Estimate(request.InputArguments));
            Assert.That(await CallTwiceAsync((int)size).ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));
            Assert.That(
                await CallTwiceAsync((int)size - 1).ConfigureAwait(false), Is.EqualTo(StatusCodes.BadResponseTooLarge));

            async Task<StatusCode> CallTwiceAsync(int maxResponseBytes)
            {
                using OperationContext context = CreateContext(RequestType.Call);
                context.Execution.StartResponseBudget(maxResponseBytes);
                try
                {
                    (ArrayOf<CallMethodResult> results, _) = await m_server.CurrentInstance.NodeManager
                        .CallAsync(context, [request, request]).ConfigureAwait(false);
                    Assert.That(results[1].OutputArguments.Count, Is.EqualTo(1));
                    return results[1].StatusCode;
                }
                catch (ServiceResultException exception)
                {
                    return exception.StatusCode;
                }
            }
        }

        /// <summary>
        /// A reference target whose backend fails does not hide the others.
        /// </summary>
        [Test]
        public async Task TranslateSkipsTargetsThatFailAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            raw.Overlays["Plant.Line.Secret"] = _ => throw new ServiceResultException(StatusCodes.BadNoCommunication);
            raw.Refer("Tools", ReferenceTypeIds.Organizes, raw.Id("Plant.Line.Secret"));
            raw.Refer("Tools", ReferenceTypeIds.Organizes, raw.Id("Plant.Line.Station"));
            try
            {
                BrowsePathResult result = await TranslateAsync(
                    raw.Id("Tools"), Element(ReferenceTypeIds.Organizes, "Station", raw.NamespaceIndex))
                    .ConfigureAwait(false);
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(result.Targets.Count, Is.EqualTo(1));
            }
            finally
            {
                raw.Overlays.Clear();
                foreach (string target in new[] { "Plant.Line.Secret", "Plant.Line.Station" })
                {
                    await raw.RemoveReferenceAsync(
                        raw.Id("Tools"), ReferenceTypeIds.Organizes, false, raw.Id(target), default)
                        .ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// A target in another node manager that several references lead to is returned once.
        /// </summary>
        [Test]
        public async Task TranslateReturnsATargetOfAnotherNodeManagerOnceAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId station = InMemoryId("Plant.Line.Station");
            NodeId[] types = [ReferenceTypeIds.Organizes, ReferenceTypeIds.HasComponent];
            foreach (NodeId type in types)
            {
                raw.Refer("Tools", type, station);
            }
            try
            {
                RelativePathElement element = Element(
                    ReferenceTypeIds.HierarchicalReferences, "Station", station.NamespaceIndex);
                element.IncludeSubtypes = true;
                BrowsePathResult result = await TranslateAsync(raw.Id("Tools"), element).ConfigureAwait(false);
                Assert.That(
                    result.Targets.ToList().Select(target => target.TargetId),
                    Is.EqualTo(new ExpandedNodeId[] { station }));
            }
            finally
            {
                foreach (NodeId type in types)
                {
                    await raw.RemoveReferenceAsync(raw.Id("Tools"), type, false, station, default)
                        .ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// A target that several references lead to, or that was found before, is returned once.
        /// </summary>
        [Test]
        public async Task TranslateReturnsATargetOnceAsync()
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId station = raw.Id("Plant.Line.Station");
            NodeId[] types = [ReferenceTypeIds.Organizes, ReferenceTypeIds.HasComponent];
            foreach (NodeId type in types)
            {
                raw.Refer("Tools", type, station);
            }
            try
            {
                RelativePathElement element = Element(
                    ReferenceTypeIds.HierarchicalReferences, "Station", raw.NamespaceIndex);
                element.IncludeSubtypes = true;
                var targets = new List<ExpandedNodeId>();
                using OperationContext context = CreateContext(RequestType.TranslateBrowsePathsToNodeIds);
                for (int ii = 0; ii < 2; ii++)
                {
                    await RawHost().TranslateBrowsePathAsync(
                        context, new NodeHandle { NodeId = tools }, element, targets, []).ConfigureAwait(false);
                    Assert.That(targets, Is.EqualTo(new ExpandedNodeId[] { station }));
                }
            }
            finally
            {
                foreach (NodeId type in types)
                {
                    await raw.RemoveReferenceAsync(tools, type, false, station, default).ConfigureAwait(false);
                }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task DeletedReferencesOfAProviderCanLoseBothDirectionsAsync(bool deleteBidirectional)
        {
            DictionaryNodeProvider raw = m_server.RawProvider;
            NodeId tools = raw.Id("Tools");
            NodeId speed = raw.Id("Plant.Line.Station.Speed");
            var forward = new ProviderReference(ReferenceTypeIds.HasEffect, false, speed);
            var inverse = new ProviderReference(ReferenceTypeIds.HasEffect, true, tools);
            var references = new ExternalReferences();
            references.Add(tools, ReferenceTypeIds.HasEffect, false, speed);
            references.Add(speed, ReferenceTypeIds.HasEffect, true, tools);
            await raw.AddReferencesAsync(references, default).ConfigureAwait(false);
            Assert.That(await ReferencesAsync(tools).ConfigureAwait(false), Does.Contain(forward));
            Assert.That(await ReferencesAsync(speed).ConfigureAwait(false), Does.Contain(inverse));

            ServiceResult deleted = await RawHost().DeleteReferenceAsync(
                new NodeHandle { NodeId = tools }, ReferenceTypeIds.HasEffect, false, speed, deleteBidirectional)
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(deleted), Is.True);
            Assert.That(await ReferencesAsync(tools).ConfigureAwait(false), Does.Not.Contain(forward));
            bool removed = await raw.RemoveReferenceAsync(speed, ReferenceTypeIds.HasEffect, true, tools, default)
                .ConfigureAwait(false);
            Assert.That(removed, Is.EqualTo(!deleteBidirectional));

            async Task<List<ProviderReference>> ReferencesAsync(NodeId nodeId)
            {
                return (await raw.GetReferencesAsync(null, new NodeHandle { NodeId = nodeId }, default)
                    .ConfigureAwait(false)).ToList();
            }
        }

        /// <summary>
        /// Everything that asks the server for its historians knows the one of a definition too:
        /// the capabilities, whose changes a client can monitor, the conformance units and the
        /// continuation points.
        /// </summary>
        [Test]
        public async Task HistorianOfADefinitionIsAHistorianOfTheServerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            IServerInternal server = m_server.CurrentInstance;
            Assert.That(ServerHistorians.GetAll(server).ToList(), Does.Contain(m_server.Historian));

            IHistorianProvider historian = CreateEventHistorian();
            const string namespaceUri = "urn:opcfoundation.org:tests:providers:historian";
            HistoryServerCapabilitiesState capabilities = await server.Capabilities
                .GetDefaultHistoryCapabilitiesAsync(timeout.Token).ConfigureAwait(false);
            uint before = capabilities.MaxReturnEventValues!.Value;
            await using PublishingClient client = await PublishingClient.StartAsync(this).ConfigureAwait(false);
            Assert.That(
                await client.MonitorAsync(VariableIds.HistoryServerCapabilities_MaxReturnEventValues).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
            Assert.That(await PublishedLimitAsync().ConfigureAwait(false), Is.EqualTo(before));
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new FluentNodeManagerFactory(
                        definition => definition
                            .ConfigureFluent(nodes => nodes.AddFolder("Archive"))
                            .UseHistorian(historian),
                        namespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                Assert.That(before, Is.Not.EqualTo(kMaxReturnEventValues));
                Assert.That(capabilities.MaxReturnEventValues.Value, Is.EqualTo(kMaxReturnEventValues));
                Assert.That(await PublishedLimitAsync().ConfigureAwait(false), Is.EqualTo(kMaxReturnEventValues));
                Assert.That(ServerHistorians.GetAll(server).ToList(), Does.Contain(historian));

                var contributor = new HistorianConformanceContributor(server);
                await contributor.RefreshAsync(timeout.Token).ConfigureAwait(false);
                Assert.That(contributor.ServerProfiles.Count, Is.Not.Zero);

                AsyncCustomNodeManager manager = server.NodeManager.AsyncNodeManagers
                    .OfType<AsyncCustomNodeManager>()
                    .Single(candidate => ReferenceEquals(candidate.DefinedHistorian, historian));
                ArrayOf<ReferenceDescription> roots = await BrowseAsync(ObjectIds.ObjectsFolder, BrowseDirection.Forward)
                    .ConfigureAwait(false);
                var nodeId = ExpandedNodeId.ToNodeId(
                    roots.ToList().Single(root => root.BrowseName.Name == "Archive").NodeId, server.NamespaceUris);
                Assert.That(manager.NamespaceUris, Does.Contain(namespaceUri));
                await AssertCursorRoundTripsAsync(server, nodeId, historian).ConfigureAwait(false);
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
            Assert.That(ServerHistorians.GetAll(server).ToList(), Does.Not.Contain(historian));
            Assert.That(capabilities.MaxReturnEventValues.Value, Is.EqualTo(before));
            Assert.That(await PublishedLimitAsync().ConfigureAwait(false), Is.EqualTo(before));

            async Task<uint> PublishedLimitAsync()
            {
                List<DataValue> values = await client.PublishAsync(1).ConfigureAwait(false);
                Assert.That(values, Has.Count.EqualTo(1));
                Assert.That(values[0].WrappedValue.TryGetValue(out uint limit), Is.True);
                return limit;
            }
        }

        /// <summary>
        /// A node manager can return a handle without the node, which it looks up for the operation. The
        /// historian it selects for that node is the one everything else gets too.
        /// </summary>
        [Test]
        public async Task HistorianOfANodeThatIsLookedUpLateIsFoundAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            IServerInternal server = m_server.CurrentInstance;
            IHistorianProvider historian = CreateEventHistorian();
            var factory = new LateNodeManagerFactory(historian);
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(factory)], timeout.Token).ConfigureAwait(false);
            try
            {
                LateNodeManager manager = factory.Manager!;
                using OperationContext context = CreateContext(RequestType.HistoryRead);
                Assert.That(
                    await ServerHistorians.ResolveAsync(server, context, manager.NodeId, timeout.Token)
                        .ConfigureAwait(false),
                    Is.SameAs(historian));
                await AssertCursorRoundTripsAsync(server, manager.NodeId, historian).ConfigureAwait(false);

                manager.Failure = StatusCodes.BadNodeIdUnknown;
                Assert.That(
                    await ServerHistorians.ResolveAsync(server, context, manager.NodeId, timeout.Token)
                        .ConfigureAwait(false),
                    Is.Null);
                manager.Failure = StatusCodes.BadNoCommunication;
                Assert.That(
                    async () => await ServerHistorians.ResolveAsync(server, context, manager.NodeId, timeout.Token)
                        .ConfigureAwait(false),
                    Throws.TypeOf<ServiceResultException>()
                        .With.Property(nameof(ServiceResultException.StatusCode))
                        .EqualTo((StatusCode)StatusCodes.BadNoCommunication));
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        private sealed class LateNodeManagerFactory(IHistorianProvider historian) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => ["urn:opcfoundation.org:tests:providers:late"];

            public LateNodeManager? Manager { get; private set; }

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext server,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                // the server owns the returned manager.
                Manager = new LateNodeManager(server, configuration, historian, NamespacesUris[0]);
                return new ValueTask<IAsyncNodeManager>(Manager);
            }
        }

        /// <summary>
        /// Looks up its node when an operation validates the handle.
        /// </summary>
        private sealed class LateNodeManager(
            INodeProviderContext server,
            ApplicationConfiguration configuration,
            IHistorianProvider historian,
            string namespaceUri)
            : AsyncCustomNodeManager(server, configuration, namespaceUri)
        {
            public NodeId NodeId => new("Late", NamespaceIndexes[0]);

            /// <summary>BadNodeIdUnknown when there is no node, or another failure of the lookup.</summary>
            public StatusCode Failure { get; set; }

            protected override ValueTask<NodeHandle> GetManagerHandleAsync(
                ServerSystemContext context,
                NodeId nodeId,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<NodeHandle>(nodeId == NodeId ? new NodeHandle { NodeId = nodeId } : null!);
            }

            protected override ValueTask<NodeState> ValidateNodeAsync(
                ServerSystemContext context,
                NodeHandle handle,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                if (Failure == StatusCodes.BadNodeIdUnknown)
                {
                    return default;
                }
                if (StatusCode.IsBad(Failure))
                {
                    throw new ServiceResultException(Failure);
                }
                return new ValueTask<NodeState>(new BaseDataVariableState(null)
                {
                    NodeId = handle.NodeId,
                    BrowseName = new QualifiedName("Late", handle.NodeId.NamespaceIndex),
                    Historizing = true
                });
            }

            protected override IHistorianProvider? GetHistorianProvider(NodeState node)
            {
                return node.NodeId == NodeId ? historian : null;
            }
        }

        /// <summary>
        /// Two definitions can have historians that are equal. Both are historians of the server.
        /// </summary>
        [Test]
        public async Task EqualHistoriansOfTwoDefinitionsAreTwoHistoriansAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            IHistorianProvider[] historians = [CreateEqual(), CreateEqual()];
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    .. historians.Select((historian, index) => LifecycleChange.Add(new FluentNodeManagerFactory(
                        definition => definition
                            .ConfigureFluent(nodes => nodes.AddFolder("Archive" + index))
                            .UseHistorian(historian),
                        "urn:opcfoundation.org:tests:providers:equal" + index)))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                List<IHistorianProvider> all = ServerHistorians.GetAll(m_server.CurrentInstance).ToList();
                foreach (IHistorianProvider historian in historians)
                {
                    Assert.That(all.Count(known => ReferenceEquals(known, historian)), Is.EqualTo(1));
                }
            }
            finally
            {
                await m_server.NodeManagerLifecycle.ApplyAsync(
                    [.. added.Registrations.ToList().Select(registration => LifecycleChange.Remove(registration.Slot))],
                    timeout.Token).ConfigureAwait(false);
            }

            static IHistorianProvider CreateEqual()
            {
                var historian = new Mock<IHistorianProvider>();
                historian.Setup(h => h.Equals(It.IsAny<object>())).Returns(true);
                historian.Setup(h => h.GetHashCode()).Returns(1);
                historian.Setup(h => h.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns(new ValueTask<HistorianNodeCapabilities>(HistorianNodeCapabilities.ReadOnly));
                return historian.Object;
            }
        }

        /// <summary>
        /// A variable that the fluent builder historizes is captured by the historian of the
        /// definition, from which its history is read. It cannot use another one.
        /// </summary>
        [Test]
        public async Task HistorizedVariablesUseTheHistorianOfTheDefinitionAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var historian = new InMemoryHistorianProvider();
            using var other = new InMemoryHistorianProvider();
            const string namespaceUri = "urn:opcfoundation.org:tests:providers:historized";
            BaseVariableState level = null!;
            INodeManagerBuilder builder = null!;
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new FluentNodeManagerFactory(
                        definition => definition
                            .UseHistorian(historian)
                            .ConfigureFluent(nodes =>
                            {
                                IVariableBuilder<double> variable = nodes.AddVariable<double>("Level");
                                Assert.That(
                                    () => variable.Historize(provider: other), Throws.InvalidOperationException);
                                Assert.That(
                                    () => variable.WithHistorian(other), Throws.InvalidOperationException);
                                variable.WithHistorian(historian).Historize();
                                level = variable.Node;
                                builder = nodes;
                            }),
                        namespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);
            try
            {
                var registry = (IHistorianRegistryProvider)m_server.CurrentInstance;
                Assert.That(registry.HistorianRegistry.Providers.ToList(), Does.Not.Contain(historian));

                level.Value = Variant.From(7.5);
                level.Timestamp = DateTimeUtc.Now;
                level.ClearChangeMasks(builder.Context, false);

                List<double> archived = [];
                while (!archived.Contains(7.5))
                {
                    await Task.Delay(20, timeout.Token).ConfigureAwait(false);
                    HistoryReadResult result = await HistoryReadAsync(level.NodeId).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(result.StatusCode), Is.True, result.StatusCode.ToString());
                    archived = result.HistoryData.TryGetValue(out HistoryData? data)
                        ? data.DataValues.ToList().ConvertAll(Value)
                        : [];
                }
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A replacement that fails after it historized its variables leaves the historian, which the
        /// serving node manager uses too, as it was.
        /// </summary>
        [Test]
        public async Task FailedReplacementLeavesTheHistorianUnchangedAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var historian = new InMemoryHistorianProvider();
            var before = new HistorianNodeCapabilities { ReadRawData = true, Definition = "before" };
            var after = new HistorianNodeCapabilities { ReadRawData = true, Definition = "after" };
            NodeId level = default;
            NodeId added = default;
            LifecycleResult result = await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Add(CreateFactory(before, addsVariable: false, fails: false))],
                timeout.Token).ConfigureAwait(false);
            try
            {
                Assert.That(await DefinitionAsync(level).ConfigureAwait(false), Is.EqualTo("before"));

                Assert.That(
                    async () => await m_server.NodeManagerLifecycle.ApplyAsync(
                        [
                            LifecycleChange.Remove(result.Registrations[0].Slot),
                            LifecycleChange.Add(CreateFactory(after, addsVariable: true, fails: true))
                        ],
                        timeout.Token).ConfigureAwait(false),
                    Throws.Exception);
                Assert.That(added.IsNull, Is.False);
                Assert.That(await DefinitionAsync(level).ConfigureAwait(false), Is.EqualTo("before"));
                Assert.That(
                    await historian.IsHistorizingAsync(added, timeout.Token).ConfigureAwait(false), Is.False);

                result = await m_server.NodeManagerLifecycle.ApplyAsync(
                    [
                        LifecycleChange.Remove(result.Registrations[0].Slot),
                        LifecycleChange.Add(CreateFactory(after, addsVariable: true, fails: false))
                    ],
                    timeout.Token).ConfigureAwait(false);
                Assert.That(await DefinitionAsync(level).ConfigureAwait(false), Is.EqualTo("after"));
                Assert.That(
                    await historian.IsHistorizingAsync(added, timeout.Token).ConfigureAwait(false), Is.True);
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(result.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }

            IAsyncNodeManagerFactory CreateFactory(
                HistorianNodeCapabilities capabilities, bool addsVariable, bool fails)
            {
                return new FluentNodeManagerFactory(
                    definition => definition
                        .UseHistorian(historian)
                        .ConfigureFluent(nodes =>
                        {
                            IVariableBuilder<double> variable = nodes.AddVariable<double>("Level");
                            variable.Historize(capabilities: capabilities, autoCapture: false);
                            level = variable.Node.NodeId;
                            if (addsVariable)
                            {
                                IVariableBuilder<double> other = nodes.AddVariable<double>("Added");
                                other.Historize(capabilities: capabilities);
                                added = other.Node.NodeId;
                            }
                            if (fails)
                            {
                                throw new InvalidOperationException("The configuration fails.");
                            }
                        }),
                    "urn:opcfoundation.org:tests:providers:reloadedhistory");
            }

            async Task<string?> DefinitionAsync(NodeId nodeId)
            {
                HistorianNodeCapabilities capabilities = await historian
                    .GetCapabilitiesAsync(nodeId, timeout.Token).ConfigureAwait(false);
                return capabilities.Definition;
            }
        }

        /// <summary>
        /// The values and events a node manager reports while it is activated reach the historian when
        /// it is published. Those of a replacement that fails do not.
        /// </summary>
        [Test]
        public async Task HistoryOfAnActivationIsWrittenWhenItIsPublishedAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var historian = new InMemoryHistorianProvider();
            NodeId level = default;
            NodeId notifier = default;
            LifecycleResult result = await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Add(CreateFactory(1.0, fails: false))], timeout.Token).ConfigureAwait(false);
            try
            {
                await ExpectAsync(1.0).ConfigureAwait(false);

                Assert.That(
                    async () => await m_server.NodeManagerLifecycle.ApplyAsync(
                        [
                            LifecycleChange.Remove(result.Registrations[0].Slot),
                            LifecycleChange.Add(CreateFactory(2.0, fails: true))
                        ],
                        timeout.Token).ConfigureAwait(false),
                    Throws.Exception);

                result = await m_server.NodeManagerLifecycle.ApplyAsync(
                    [
                        LifecycleChange.Remove(result.Registrations[0].Slot),
                        LifecycleChange.Add(CreateFactory(3.0, fails: false))
                    ],
                    timeout.Token).ConfigureAwait(false);
                await ExpectAsync(1.0, 3.0).ConfigureAwait(false);
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(result.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }

            IAsyncNodeManagerFactory CreateFactory(double value, bool fails)
            {
                return new FluentNodeManagerFactory(
                    definition => definition.ConfigureFluent(
                        (nodes, cancellationToken) => ConfigureAsync(nodes, value, fails, cancellationToken)),
                    "urn:opcfoundation.org:tests:providers:capturedhistory");
            }

            async ValueTask ConfigureAsync(
                INodeManagerBuilder nodes, double value, bool fails, CancellationToken cancellationToken)
            {
                var options = new HistorianCaptureOptions { BatchTarget = 1 };
                BaseVariableState variable = nodes.AddVariable<double>("Level").Node;
                var source = (BaseObjectState)nodes.AddFolder("Notifier").Node;
                level = variable.NodeId;
                notifier = source.NodeId;
                HistorianBuilder builder = new HistorianBuilder(((ServerSystemContext)nodes.Context).Server)
                    .UseProvider(historian);
                builder.Historize(variable, systemContext: nodes.Context, captureOptions: options);
                await builder.HistorizeEventsAsync(
                    source,
                    nodes.Context,
                    capabilities: HistorianNodeCapabilities.EventReadWrite,
                    captureOptions: options,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                variable.Value = Variant.From(value);
                variable.Timestamp = DateTimeUtc.Now;
                variable.ClearChangeMasks(nodes.Context, false);
                var reported = new BaseEventState(null);
                reported.Initialize(nodes.Context, source, EventSeverity.Medium, new LocalizedText("Reported"));
                source.ReportEvent(nodes.Context, reported);
                if (fails)
                {
                    // enough to write it.
                    await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                    throw new InvalidOperationException("The configuration fails.");
                }
            }

            async Task ExpectAsync(params double[] expected)
            {
                List<double> values;
                int events;
                do
                {
                    await Task.Delay(20, timeout.Token).ConfigureAwait(false);
                    (values, events) = await ReadAsync().ConfigureAwait(false);
                }
                while (!values.Contains(expected[^1]) || events < expected.Length);
                Assert.That(values, Is.EqualTo(expected));
                Assert.That(events, Is.EqualTo(expected.Length));
            }

            async Task<(List<double> Values, int Events)> ReadAsync()
            {
                using OperationContext operation = CreateContext(RequestType.HistoryRead);
                var context = new HistorianOperationContext(
                    m_server.CurrentInstance.DefaultSystemContext, operation, null, HistoryUpdateType.Insert);
                DateTimeUtc start = DateTime.UtcNow.AddHours(-1);
                DateTimeUtc end = DateTime.UtcNow.AddHours(1);
                HistorianPage<HistoricalDataValue> values = await historian.ReadRawAsync(
                    context,
                    new HistorianRawReadRequest { NodeId = level, StartTime = start, EndTime = end, IsForward = true },
                    default,
                    timeout.Token).ConfigureAwait(false);
                HistorianPage<HistorianEventRecord> events = await historian.ReadEventsAsync(
                    context,
                    new HistorianEventReadRequest
                    {
                        NodeId = notifier,
                        StartTime = start,
                        EndTime = end,
                        IsForward = true,
                        Filter = new EventFilter()
                    },
                    default,
                    timeout.Token).ConfigureAwait(false);
                return ([.. values.Values.ToList().Select(value => Value(value.Value))], events.Values.Count);
            }
        }

        /// <summary>
        /// The application sets the capabilities of the nodes while a node manager is activated. Those
        /// stay, so what the node manager shows of them has to be the same.
        /// </summary>
        [Test]
        public async Task HistoryConfigurationShowsTheCapabilitiesOfTheHistorianAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var historian = new InMemoryHistorianProvider();
            NodeId unknownType = new("UnknownEventType", 0);
            DateTimeUtc start = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var stagedData = new HistorianNodeCapabilities { Definition = "staged", MaxTimeInterval = 10 };
            var data = new HistorianNodeCapabilities
            {
                Definition = "newest",
                Stepped = true,
                MinTimeInterval = 5,
                InsertAnnotation = true
            };
            var events = new HistorianNodeCapabilities
            {
                ReadEventHistory = true,
                EventTypes = [ObjectTypeIds.SystemEventType, ObjectTypeIds.DeviceFailureEventType, unknownType],
                StartOfArchive = start
            };
            var stagedEvents = new HistorianNodeCapabilities
            {
                ReadEventHistory = true,
                UpdateEvent = true,
                EventTypes = [ObjectTypeIds.AuditEventType, ObjectTypeIds.SystemEventType]
            };
            BaseVariableState level = null!;
            BaseVariableState plain = null!;
            BaseObjectState notifier = null!;
            HistoricalDataConfigurationState dataConfiguration = null!;
            HistoricalEventConfigurationState eventConfiguration = null!;
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Add(new FluentNodeManagerFactory(
                    definition => definition.ConfigureFluent(ConfigureAsync),
                    "urn:opcfoundation.org:tests:providers:historyconfiguration"))],
                timeout.Token).ConfigureAwait(false);
            try
            {
                Assert.That(
                    await historian.GetCapabilitiesAsync(level.NodeId, timeout.Token).ConfigureAwait(false),
                    Is.SameAs(data));
                Assert.That(dataConfiguration.Stepped!.Value, Is.True);
                Assert.That(dataConfiguration.Definition!.Value, Is.EqualTo("newest"));
                Assert.That(dataConfiguration.MaxTimeInterval!.Value, Is.Zero);
                Assert.That(
                    Value(await ReadValueAsync(dataConfiguration.MinTimeInterval!.NodeId).ConfigureAwait(false)),
                    Is.EqualTo(5.0));
                foreach (BaseVariableState variable in new[] { level, plain })
                {
                    ArrayOf<ReferenceDescription> children = await BrowseAsync(
                        variable.NodeId, BrowseDirection.Forward).ConfigureAwait(false);
                    Assert.That(
                        children.ToList().ConvertAll(child => child.BrowseName.Name),
                        Has.Member(BrowseNames.Annotations));
                }

                Assert.That(
                    notifier.EventNotifier,
                    Is.EqualTo(EventNotifiers.SubscribeToEvents | EventNotifiers.HistoryRead));
                DataValue archive = await ReadValueAsync(eventConfiguration.StartOfArchive!.NodeId)
                    .ConfigureAwait(false);
                Assert.That(archive.WrappedValue, Is.EqualTo(Variant.From(start)));
                ArrayOf<ReferenceDescription> eventTypes = await BrowseAsync(
                    eventConfiguration.EventTypes!.NodeId, BrowseDirection.Forward).ConfigureAwait(false);
                Assert.That(
                    eventTypes.ToList()
                        .Where(reference => reference.ReferenceTypeId == ReferenceTypeIds.Organizes)
                        .Select(reference => reference.NodeId),
                    Is.EquivalentTo(
                        new ExpandedNodeId[] { ObjectTypeIds.SystemEventType, ObjectTypeIds.DeviceFailureEventType }));
                Assert.That(
                    eventConfiguration.EventTypes.ReferenceExists(ReferenceTypeIds.Organizes, false, unknownType),
                    Is.True);
                await ExpectListedAsync(ObjectTypeIds.SystemEventType, ObjectTypeIds.DeviceFailureEventType)
                    .ConfigureAwait(false);
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }
            await ExpectListedAsync().ConfigureAwait(false);

            // the event types refer back to the configuration that lists them.
            async Task ExpectListedAsync(params NodeId[] listed)
            {
                foreach (NodeId eventType in new[]
                {
                    ObjectTypeIds.AuditEventType,
                    ObjectTypeIds.SystemEventType,
                    ObjectTypeIds.DeviceFailureEventType
                })
                {
                    ArrayOf<ReferenceDescription> references = await BrowseAsync(
                        eventType, BrowseDirection.Inverse).ConfigureAwait(false);
                    Assert.That(
                        references.ToList().Exists(
                            reference => reference.NodeId == eventConfiguration.EventTypes!.NodeId),
                        Is.EqualTo(listed.Contains(eventType)),
                        eventType.ToString());
                }
            }

            async ValueTask ConfigureAsync(INodeManagerBuilder nodes, CancellationToken cancellationToken)
            {
                level = nodes.AddVariable<double>("Level").Node;
                plain = nodes.AddVariable<double>("Plain").Node;
                notifier = (BaseObjectState)nodes.AddFolder("Notifier").Node;
                notifier.EventNotifier = EventNotifiers.SubscribeToEvents;
                HistorianBuilder builder = new HistorianBuilder(((ServerSystemContext)nodes.Context).Server)
                    .UseProvider(historian);
                await builder.HistorizeAsync(
                    level, nodes.Context, capabilities: stagedData, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                dataConfiguration = (HistoricalDataConfigurationState)level.FindChild(
                    nodes.Context, QualifiedName.From(BrowseNames.HAConfiguration))!;
                eventConfiguration = (await builder.HistorizeEventsAsync(
                    notifier, nodes.Context, capabilities: stagedEvents, cancellationToken: cancellationToken)
                    .ConfigureAwait(false))!;
                // without capabilities the variable shows the ones the historian has by default.
                builder.Historize(plain, systemContext: nodes.Context, autoCapture: false);
                historian.SetCapabilities(level.NodeId, data);
                historian.SetCapabilities(plain.NodeId, data);
                historian.SetCapabilities(notifier.NodeId, events);
            }
        }

        /// <summary>
        /// The events a node manager reports while it is activated are recorded as the application wants it
        /// when the node manager is published: with those types and fields, and as they were reported.
        /// </summary>
        /// <param name="kind">What the source reports: its event, a snapshot, or an object of its own.</param>
        [Test]
        public async Task EventsOfAnActivationAreRecordedWithThePublishedCapabilitiesAsync([Values] ReportedKind kind)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var historian = new InMemoryHistorianProvider();
            ArrayOf<SimpleAttributeOperand> fields =
            [
                new SimpleAttributeOperand
                {
                    TypeDefinitionId = ObjectTypeIds.BaseEventType,
                    BrowsePath = [QualifiedName.From(BrowseNames.ConditionClassName)],
                    AttributeId = Attributes.Value
                },
                new SimpleAttributeOperand
                {
                    TypeDefinitionId = ObjectTypeIds.BaseEventType,
                    BrowsePath = [QualifiedName.From("Samples")],
                    AttributeId = Attributes.Value,
                    IndexRange = "1:2"
                }
            ];
            var staged = new HistorianNodeCapabilities
            {
                ReadEventHistory = true,
                UpdateEvent = true,
                EventTypes = [ObjectTypeIds.AuditEventType],
                // an object the server cannot copy has to be read when it is reported.
                EventFields = kind == ReportedKind.Other ? fields : []
            };
            var newest = new HistorianNodeCapabilities
            {
                ReadEventHistory = true,
                UpdateEvent = true,
                EventTypes = [ObjectTypeIds.SystemEventType],
                EventFields = fields
            };
            BaseObjectState notifier = null!;
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [LifecycleChange.Add(new FluentNodeManagerFactory(
                    definition => definition.ConfigureFluent(ConfigureAsync),
                    "urn:opcfoundation.org:tests:providers:recordedevents"))],
                timeout.Token).ConfigureAwait(false);
            try
            {
                ArrayOf<HistorianEventRecord> records;
                do
                {
                    await Task.Delay(20, timeout.Token).ConfigureAwait(false);
                    records = await ReadAsync().ConfigureAwait(false);
                }
                while (!records.ToList().Exists(record => Message(record) == "Last"));

                Assert.That(records.ToList().ConvertAll(Message), Is.EqualTo(s_recordedEvents));
                foreach (HistorianEventRecord record in records)
                {
                    Assert.That(record.EventType, Is.EqualTo(ObjectTypeIds.SystemEventType));
                    Assert.That(record.TryGetField(BrowseNames.ConditionClassName, out Variant value), Is.True);
                    Assert.That(value.TryGetValue(out LocalizedText name) ? name.Text : null, Is.EqualTo("Class"));
                    Assert.That(record.TryGetField("Samples", out Variant samples), Is.True);
                    Assert.That(
                        samples.TryGetValue(out ArrayOf<int> recorded) ? recorded.ToArray() : null,
                        Is.EqualTo(s_recordedSamples));
                }
            }
            finally
            {
                await m_server.NodeManagerLifecycle
                    .ApplyAsync([LifecycleChange.Remove(added.Registrations[0].Slot)], timeout.Token)
                    .ConfigureAwait(false);
            }

            async ValueTask ConfigureAsync(INodeManagerBuilder nodes, CancellationToken cancellationToken)
            {
                notifier = (BaseObjectState)nodes.AddFolder("Notifier").Node;
                HistorianBuilder builder = new HistorianBuilder(((ServerSystemContext)nodes.Context).Server)
                    .UseProvider(historian);
                await builder.HistorizeEventsAsync(
                    notifier,
                    nodes.Context,
                    installConfiguration: false,
                    capabilities: staged,
                    captureOptions: new HistorianCaptureOptions { BatchTarget = 1 },
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                Action<LocalizedText> change = Report(new SystemEventState(null), "First");
                Report(new AuditEventState(null), "Audit");
                historian.SetCapabilities(notifier.NodeId, newest);
                // the source uses its event again.
                change(new LocalizedText("Changed"));
                Report(new SystemEventState(null), "Last");

                Action<LocalizedText> Report(BaseEventState reported, string message)
                {
                    reported.Initialize(nodes.Context, notifier, EventSeverity.Medium, new LocalizedText(message));
                    reported.AddChild(new PropertyState<LocalizedText>.Implementation<VariantBuilder>(reported)
                    {
                        BrowseName = QualifiedName.From(BrowseNames.ConditionClassName),
                        Value = new LocalizedText("Class")
                    });
                    reported.AddChild(new PropertyState<ArrayOf<int>>.Implementation<VariantBuilder>(reported)
                    {
                        BrowseName = QualifiedName.From("Samples"),
                        Value = [0, 1, 2, 3]
                    });
                    if (kind == ReportedKind.Node)
                    {
                        notifier.ReportEvent(nodes.Context, reported);
                        return changed => reported.Message!.Value = changed;
                    }
                    var snapshot = new InstanceStateSnapshot();
                    snapshot.Initialize(nodes.Context, reported);
                    // the fields of an event that was not created from its type have no BrowseName.
                    Set(BrowseNames.EventType, reported.EventType!.Value);
                    Set(BrowseNames.Message, new LocalizedText(message));
                    notifier.ReportEvent(
                        nodes.Context, kind == ReportedKind.Snapshot ? snapshot : new ReportedObject(snapshot));
                    return changed => Set(BrowseNames.Message, changed);

                    void Set(string name, Variant value)
                    {
                        snapshot.SetChildValue(QualifiedName.From(name), NodeClass.Variable, value);
                    }
                }
            }

            async Task<ArrayOf<HistorianEventRecord>> ReadAsync()
            {
                using OperationContext operation = CreateContext(RequestType.HistoryRead);
                HistorianPage<HistorianEventRecord> page = await historian.ReadEventsAsync(
                    new HistorianOperationContext(
                        m_server.CurrentInstance.DefaultSystemContext, operation, null, HistoryUpdateType.Insert),
                    new HistorianEventReadRequest
                    {
                        NodeId = notifier.NodeId,
                        StartTime = DateTime.UtcNow.AddHours(-1),
                        EndTime = DateTime.UtcNow.AddHours(1),
                        IsForward = true,
                        Filter = new EventFilter()
                    },
                    default,
                    timeout.Token).ConfigureAwait(false);
                return page.Values;
            }

            static string? Message(HistorianEventRecord record)
            {
                return record.TryGetField(BrowseNames.Message, out Variant value) &&
                    value.TryGetValue(out LocalizedText message)
                        ? message.Text
                        : null;
            }
        }

        private static readonly string[] s_recordedEvents = ["First", "Last"];
        private static readonly int[] s_recordedSamples = [1, 2];

        /// <summary>
        /// What a source reports as an event.
        /// </summary>
        public enum ReportedKind
        {
            Node,
            Snapshot,
            Other
        }

        /// <summary>
        /// An event the server cannot copy.
        /// </summary>
        private sealed class ReportedObject(InstanceStateSnapshot current) : IFilterTarget
        {
            public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
            {
                return current.IsTypeOf(context, typeDefinitionId);
            }

            public Variant GetAttributeValue(
                IFilterContext context,
                NodeId typeDefinitionId,
                ArrayOf<QualifiedName> relativePath,
                uint attributeId,
                NumericRange indexRange)
            {
                return current.GetAttributeValue(context, typeDefinitionId, relativePath, attributeId, indexRange);
            }
        }

        /// <summary>
        /// A continuation point of the historian is stored and restored.
        /// </summary>
        private static async Task AssertCursorRoundTripsAsync(
            IServerInternal server,
            NodeId nodeId,
            IHistorianProvider historian)
        {
            DateTimeUtc start = DateTime.UtcNow.AddHours(-1);
            using var cursor = new HistorianContinuationState
            {
                Id = Guid.NewGuid(),
                Provider = historian,
                Kind = HistorianReadKind.Raw,
                NodeId = nodeId,
                ResumeToken = new HistorianResumeToken(ByteString.From([1, 2, 3])),
                TimestampsToReturn = TimestampsToReturn.Both,
                RawRequest = new HistorianRawReadRequest
                {
                    NodeId = nodeId,
                    StartTime = start,
                    EndTime = DateTime.UtcNow
                }
            };
            var codec = new HistorianContinuationPointCodec(server);
            HistoryContinuationPointEnvelope? envelope = await codec
                .EncodeAsync(new NodeId(Guid.NewGuid()), cursor, CancellationToken.None).ConfigureAwait(false);
            Assert.That(envelope, Is.Not.Null);
            using IHistoryContinuationPoint? decoded = await codec
                .DecodeAsync(envelope!, CancellationToken.None).ConfigureAwait(false);
            Assert.That(decoded, Is.TypeOf<HistorianContinuationState>());
            Assert.That(((HistorianContinuationState)decoded!).Provider, Is.SameAs(historian));
        }

        private IAsyncNodeManager RawHost()
        {
            return m_server.CurrentInstance.NodeManager.AsyncNodeManagers
                .First(manager => manager.NamespaceUris.Contains(ProviderTierTestServer.RawNamespaceUri));
        }

        private OperationContext CreateContext(RequestType requestType)
        {
            ISession session = m_server.CurrentInstance.SessionManager
                .GetSession(m_requestHeader.AuthenticationToken)!;
            return new OperationContext(
                m_requestHeader, m_secureChannelContext, requestType, RequestLifetime.None, session);
        }

        private async Task<StatusCode> WriteDataValueAsync(
            NodeId nodeId, DataValue value, uint attributeId = Attributes.Value)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            WriteResponse response = await m_server.WriteAsync(
                m_secureChannelContext,
                m_requestHeader,
                [new WriteValue { NodeId = nodeId, AttributeId = attributeId, Value = value }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<StatusCode> ReadStatusAsync(NodeId nodeId)
        {
            m_requestHeader.Timestamp = DateTimeUtc.Now;
            ReadResponse response = await m_server.ReadAsync(
                m_secureChannelContext,
                m_requestHeader,
                0,
                TimestampsToReturn.Both,
                [new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value }],
                RequestLifetime.None).ConfigureAwait(false);
            return response.Results[0].StatusCode;
        }

        /// <summary>
        /// A historian with a portable cursor that also returns a few events.
        /// </summary>
        private static IHistorianProvider CreateEventHistorian()
        {
            var historian = new Mock<IHistorianProvider>();
            historian.As<IHistorianEventProvider>();
            historian.As<IHistorianProviderIdentity>().SetupGet(h => h.ProviderId).Returns("provider-tier-historian");
            historian.Setup(h => h.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<bool>(true));
            historian.Setup(h => h.GetCapabilitiesAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<HistorianNodeCapabilities>(new HistorianNodeCapabilities
                {
                    ReadEventHistory = true,
                    MaxReturnEventValues = kMaxReturnEventValues,
                    PortableResumeTokens = true
                }));
            return historian.Object;
        }

        private const uint kMaxReturnEventValues = 3;
    }
}
