// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Opc.Ua.Client;

#pragma warning disable CS0618 // tests exercise the obsolete classic API

namespace Opc.Ua.Interop.LegacyPeer
{
    /// <summary>
    /// Checks for the Interoperability cases of the OPC Foundation server
    /// test lab (Server test suite, Interoperability) that the session,
    /// extended and feature checks do not cover: view filters, non
    /// hierarchical TranslateBrowsePath, registered ns0 nodes, MaxAge and
    /// DataEncoding reads, standard folders and types, several sessions,
    /// session user change, the subscription services one by one, the
    /// monitoring mode, references through NodeManagement, condition types,
    /// Enable/Disable and Confirm. Only the 1.5 peer implements them.
    /// </summary>
    public static partial class LegacyClientChecks
    {
        private static readonly (string Name, Func<ClientContext, Task> Check)[] s_labChecks =
        [
            ("ActivateSessionChangeUser", ActivateSessionChangeUserAsync),
            ("BrowseReferenceFilter", BrowseReferenceFilterAsync),
            ("BrowseNodeClassFilter", BrowseNodeClassFilterAsync),
            ("BrowseResultMaskFilter", BrowseResultMaskFilterAsync),
            ("TranslateBrowsePathNonHierarchical", TranslateBrowsePathNonHierarchicalAsync),
            ("RegisterUaNodes", RegisterUaNodesAsync),
            ("ReadMaxAge", ReadMaxAgeAsync),
            ("ReadDataEncoding", ReadDataEncodingAsync),
            ("StandardFolders", StandardFoldersAsync),
            ("StandardTypes", StandardTypesAsync),
            ("MultipleSessions", MultipleSessionsAsync),
            ("SubscriptionEmptyKeepAlive", SubscriptionEmptyKeepAliveAsync),
            ("SubscriptionModify", SubscriptionModifyAsync),
            ("SubscriptionSetPublishingMode", SubscriptionSetPublishingModeAsync),
            ("PublishParallel", PublishParallelAsync),
            ("SubscriptionDelete", SubscriptionDeleteAsync),
            ("MonitoringModeSampling", MonitoringModeSamplingAsync),
            ("NodeManagementReferences", NodeManagementReferencesAsync),
            ("ConditionTypesBrowse", ConditionTypesBrowseAsync),
            ("ConditionEnableDisable", ConditionEnableDisableAsync),
            ("AlarmConfirm", AlarmConfirmAsync)
        ];

        /// <summary>
        /// ActivateSession on the existing session with another user (user1),
        /// then back to anonymous; the session id stays the same.
        /// </summary>
        private static async Task ActivateSessionChangeUserAsync(ClientContext c)
        {
            NodeId before = c.Session.SessionId;
            await c.Session.UpdateSessionAsync(new UserIdentity("user1", System.Text.Encoding.UTF8.GetBytes("password")), null, c.Ct).ConfigureAwait(false);
            Require(c.Session.SessionId == before, "the session id changed with the user");
            Require(c.Session.Identity.TokenType == UserTokenType.UserName, "the session identity is " + c.Session.Identity.TokenType);
            DataValue state = await c.Session.ReadValueAsync(VariableIds.Server_ServerStatus_State, c.Ct).ConfigureAwait(false);
            Require(StatusCode.IsGood(state.StatusCode), "read as user1 returned " + state.StatusCode);
            await c.Session.UpdateSessionAsync(new UserIdentity(), null, c.Ct).ConfigureAwait(false);
            Require(c.Session.Identity.TokenType == UserTokenType.Anonymous, "the session did not return to anonymous");
        }

        /// <summary>
        /// Browse with a ReferenceType filter: only HasProperty references.
        /// </summary>
        private static async Task BrowseReferenceFilterAsync(ClientContext c)
        {
            BrowseResult result = await BrowseOnceAsync(c, new BrowseDescription
            {
                NodeId = ObjectIds.Server,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                IncludeSubtypes = false,
                ResultMask = (uint)BrowseResultMask.All
            }).ConfigureAwait(false);
            Require(result.References.Count > 0, "the Server object has no properties");
            Require(result.References.All(r => r.ReferenceTypeId == ReferenceTypeIds.HasProperty),
                "a reference of another type was returned");
            Require(result.References.Any(r => r.BrowseName.Name == BrowseNames.ServerArray), "ServerArray missing");
        }

        /// <summary>
        /// Browse with a NodeClass filter: only Variables.
        /// </summary>
        private static async Task BrowseNodeClassFilterAsync(ClientContext c)
        {
            BrowseResult result = await BrowseOnceAsync(c, new BrowseDescription
            {
                NodeId = ObjectIds.Server,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                NodeClassMask = (uint)NodeClass.Variable,
                ResultMask = (uint)BrowseResultMask.All
            }).ConfigureAwait(false);
            Require(result.References.Count > 0, "no variables below the Server object");
            Require(result.References.All(r => r.NodeClass == NodeClass.Variable), "a node of another class was returned");
        }

        /// <summary>
        /// Browse with a ResultMask: only the BrowseName is filled in.
        /// </summary>
        private static async Task BrowseResultMaskFilterAsync(ClientContext c)
        {
            BrowseResult result = await BrowseOnceAsync(c, new BrowseDescription
            {
                NodeId = ObjectIds.ObjectsFolder,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                IncludeSubtypes = true,
                ResultMask = (uint)BrowseResultMask.BrowseName
            }).ConfigureAwait(false);
            Require(result.References.Count > 0, "the Objects folder is empty");
            Require(result.References.All(r => !QualifiedName.IsNull(r.BrowseName)), "a BrowseName is missing");
            Require(result.References.All(r => LocalizedText.IsNullOrEmpty(r.DisplayName)),
                "the DisplayName was returned although the mask excludes it");
            Require(result.References.All(r => NodeId.IsNull(r.TypeDefinition)),
                "the TypeDefinition was returned although the mask excludes it");
        }

        /// <summary>
        /// TranslateBrowsePathsToNodeIds along a non-hierarchical reference
        /// (HasTypeDefinition of ServerStatus/CurrentTime).
        /// </summary>
        private static async Task TranslateBrowsePathNonHierarchicalAsync(ClientContext c)
        {
            var path = new BrowsePath
            {
                StartingNode = VariableIds.Server_ServerStatus_CurrentTime,
                RelativePath = new RelativePath
                {
                    Elements =
                    [
                        new RelativePathElement
                        {
                            ReferenceTypeId = ReferenceTypeIds.HasTypeDefinition,
                            IsInverse = false,
                            IncludeSubtypes = false,
                            TargetName = new QualifiedName(BrowseNames.BaseDataVariableType)
                        }
                    ]
                }
            };
            TranslateBrowsePathsToNodeIdsResponse response = await c.Session
                .TranslateBrowsePathsToNodeIdsAsync(null, new BrowsePathCollection { path }, c.Ct)
                .ConfigureAwait(false);
            Require(StatusCode.IsGood(response.Results[0].StatusCode), "status " + response.Results[0].StatusCode);
            Require((NodeId)response.Results[0].Targets[0].TargetId == VariableTypeIds.BaseDataVariableType,
                "target " + response.Results[0].Targets[0].TargetId);
        }

        /// <summary>
        /// RegisterNodes for namespace 0 nodes, Read through the registered
        /// ids, UnregisterNodes.
        /// </summary>
        private static async Task RegisterUaNodesAsync(ClientContext c)
        {
            var nodes = new NodeIdCollection { VariableIds.Server_ServerStatus_State, VariableIds.Server_ServiceLevel };
            RegisterNodesResponse registered = await c.Session.RegisterNodesAsync(null, nodes, c.Ct).ConfigureAwait(false);
            Require(registered.RegisteredNodeIds.Count == nodes.Count, "registered " + registered.RegisteredNodeIds.Count);
            ReadResponse read = await c.Session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                new ReadValueIdCollection(registered.RegisteredNodeIds.Select(Value)), c.Ct).ConfigureAwait(false);
            Require(read.Results.All(r => StatusCode.IsGood(r.StatusCode)),
                "read through the registered ids: " + string.Join(",", read.Results.Select(r => r.StatusCode)));
            UnregisterNodesResponse unregistered = await c.Session
                .UnregisterNodesAsync(null, registered.RegisteredNodeIds, c.Ct).ConfigureAwait(false);
            Require(StatusCode.IsGood(unregistered.ResponseHeader.ServiceResult), "UnregisterNodes failed");
        }

        /// <summary>
        /// Read with MaxAge 0 (fresh value) and with a large MaxAge.
        /// </summary>
        private static async Task ReadMaxAgeAsync(ClientContext c)
        {
            foreach (double maxAge in new[] { 0.0, 60_000.0, int.MaxValue })
            {
                ReadResponse read = await c.Session.ReadAsync(null, maxAge, TimestampsToReturn.Both,
                    new ReadValueIdCollection { Value(VariableIds.Server_ServerStatus_CurrentTime), Value(c.Id("Scalar_Static_Int32")) },
                    c.Ct).ConfigureAwait(false);
                Require(read.Results.All(r => StatusCode.IsGood(r.StatusCode)),
                    $"MaxAge {maxAge}: " + string.Join(",", read.Results.Select(r => r.StatusCode)));
            }
        }

        /// <summary>
        /// Read a structure value with DataEncoding "Default Binary" and with an
        /// unknown encoding name, which the server ignores (Part 4 7.28).
        /// </summary>
        private static async Task ReadDataEncodingAsync(ClientContext c)
        {
            ReadResponse read = await c.Session.ReadAsync(null, 0, TimestampsToReturn.Neither, new ReadValueIdCollection
            {
                new ReadValueId
                {
                    NodeId = VariableIds.Server_ServerStatus,
                    AttributeId = Attributes.Value,
                    DataEncoding = new QualifiedName(BrowseNames.DefaultBinary)
                },
                new ReadValueId
                {
                    NodeId = VariableIds.Server_ServerStatus,
                    AttributeId = Attributes.Value,
                    DataEncoding = new QualifiedName("No Such Encoding")
                }
            }, c.Ct).ConfigureAwait(false);
            Require(StatusCode.IsGood(read.Results[0].StatusCode), "Default Binary returned " + read.Results[0].StatusCode);
            Require(read.Results[0].Value is ExtensionObject, "Default Binary did not return a structure");
            Require(StatusCode.IsGood(read.Results[1].StatusCode), "an unknown encoding returned " + read.Results[1].StatusCode);
            Require(read.Results[1].Value is ExtensionObject, "an unknown encoding did not return a structure");
        }

        /// <summary>
        /// The standard folders exist below the Root folder.
        /// </summary>
        private static async Task StandardFoldersAsync(ClientContext c)
        {
            ReferenceDescriptionCollection root = await BrowseAsync(c, ObjectIds.RootFolder, 0).ConfigureAwait(false);
            foreach (string name in new[] { "Objects", "Types", "Views" })
            {
                Require(root.Any(r => r.BrowseName.Name == name), name + " folder missing");
            }
            ReferenceDescriptionCollection types = await BrowseAsync(c, ObjectIds.TypesFolder, 0).ConfigureAwait(false);
            foreach (string name in new[] { "ObjectTypes", "VariableTypes", "DataTypes", "ReferenceTypes" })
            {
                Require(types.Any(r => r.BrowseName.Name == name), name + " folder missing");
            }
        }

        /// <summary>
        /// The standard types of namespace 0 are exposed with their names.
        /// </summary>
        private static async Task StandardTypesAsync(ClientContext c)
        {
            (NodeId Id, string Name)[] types =
            [
                (ObjectTypeIds.BaseObjectType, BrowseNames.BaseObjectType),
                (ObjectTypeIds.FolderType, BrowseNames.FolderType),
                (ObjectTypeIds.ServerType, BrowseNames.ServerType),
                (ObjectTypeIds.BaseEventType, BrowseNames.BaseEventType),
                (VariableTypeIds.BaseDataVariableType, BrowseNames.BaseDataVariableType),
                (VariableTypeIds.PropertyType, BrowseNames.PropertyType),
                (DataTypeIds.Structure, BrowseNames.Structure),
                (ReferenceTypeIds.HierarchicalReferences, BrowseNames.HierarchicalReferences)
            ];
            ReadResponse read = await c.Session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                new ReadValueIdCollection(types.Select(t => new ReadValueId { NodeId = t.Id, AttributeId = Attributes.BrowseName })),
                c.Ct).ConfigureAwait(false);
            for (int ii = 0; ii < types.Length; ii++)
            {
                Require(StatusCode.IsGood(read.Results[ii].StatusCode), $"{types[ii].Name}: {read.Results[ii].StatusCode}");
                Require(((QualifiedName)read.Results[ii].Value).Name == types[ii].Name, $"{types[ii].Name}: {read.Results[ii].Value}");
            }
        }

        /// <summary>
        /// Three sessions at the same time, each used differently (browse,
        /// read, write), with distinct session ids.
        /// </summary>
        private static async Task MultipleSessionsAsync(ClientContext c)
        {
            var sessions = new List<ISession>();
            try
            {
                for (int ii = 0; ii < 3; ii++)
                {
                    sessions.Add(await c.NewSessionAsync(new UserIdentity()).ConfigureAwait(false));
                }
                Require(sessions.Select(s => s.SessionId).Distinct().Count() == 3, "the sessions share an id");
                Task<BrowseResponse> browse = sessions[0].BrowseAsync(null, null, 0,
                    new BrowseDescriptionCollection { BrowseAll(ObjectIds.ObjectsFolder) }, c.Ct);
                Task<ReadResponse> read = sessions[1].ReadAsync(null, 0, TimestampsToReturn.Neither,
                    new ReadValueIdCollection { Value(VariableIds.Server_ServerStatus_CurrentTime) }, c.Ct);
                Task<WriteResponse> write = sessions[2].WriteAsync(null,
                    new WriteValueCollection { Write(c.Id("Scalar_Static_Int32"), 4711) }, c.Ct);
                await Task.WhenAll(browse, read, write).ConfigureAwait(false);
                Require(StatusCode.IsGood(browse.Result.Results[0].StatusCode), "browse " + browse.Result.Results[0].StatusCode);
                Require(StatusCode.IsGood(read.Result.Results[0].StatusCode), "read " + read.Result.Results[0].StatusCode);
                Require(StatusCode.IsGood(write.Result.Results[0]), "write " + write.Result.Results[0]);
            }
            finally
            {
                foreach (ISession session in sessions)
                {
                    await session.CloseAsync(c.Ct).ConfigureAwait(false);
                    session.Dispose();
                }
            }
        }

        /// <summary>
        /// An empty subscription returns keep-alive messages (no data) after
        /// about MaxKeepAliveCount publishing intervals.
        /// </summary>
        private static Task SubscriptionEmptyKeepAliveAsync(ClientContext c)
        {
            return WithRawSessionAsync(c, async session =>
            {
                CreateSubscriptionResponse created = await session
                    .CreateSubscriptionAsync(null, 200, 100, 3, 0, true, 0, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(created.ResponseHeader.ServiceResult), "CreateSubscription failed");
                var stopwatch = Stopwatch.StartNew();
                PublishResponse first = await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
                PublishResponse second = await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
                Require(first.SubscriptionId == created.SubscriptionId && second.SubscriptionId == created.SubscriptionId,
                    "publish returned another subscription");
                Require(first.NotificationMessage.NotificationData.Count == 0 && second.NotificationMessage.NotificationData.Count == 0,
                    "an empty subscription returned data");
                double keepAlive = created.RevisedPublishingInterval * created.RevisedMaxKeepAliveCount;
                Require(stopwatch.Elapsed.TotalMilliseconds >= keepAlive * 0.5,
                    $"two keep-alives in {stopwatch.Elapsed.TotalMilliseconds} ms, keep-alive interval {keepAlive} ms");
                await DeleteRawAsync(c, session, created.SubscriptionId).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// ModifySubscription changes the publishing interval and counts.
        /// </summary>
        private static Task SubscriptionModifyAsync(ClientContext c)
        {
            return WithRawSessionAsync(c, async session =>
            {
                CreateSubscriptionResponse created = await session
                    .CreateSubscriptionAsync(null, 500, 100, 10, 0, true, 0, c.Ct).ConfigureAwait(false);
                ModifySubscriptionResponse modified = await session
                    .ModifySubscriptionAsync(null, created.SubscriptionId, 2000, 60, 5, 10, 1, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(modified.ResponseHeader.ServiceResult), "ModifySubscription failed");
                Require(modified.RevisedPublishingInterval == 2000, "revised interval " + modified.RevisedPublishingInterval);
                Require(modified.RevisedMaxKeepAliveCount == 5, "revised keep-alive count " + modified.RevisedMaxKeepAliveCount);
                await DeleteRawAsync(c, session, created.SubscriptionId).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// SetPublishingMode disables and re-enables publishing; while
        /// disabled only keep-alives arrive, afterwards data again.
        /// </summary>
        private static Task SubscriptionSetPublishingModeAsync(ClientContext c)
        {
            return WithRawSessionAsync(c, async session =>
            {
                uint id = await CreateRawDataSubscriptionAsync(c, session).ConfigureAwait(false);
                Require(await PublishUntilDataAsync(c, session).ConfigureAwait(false), "no data before disabling");
                SetPublishingModeResponse off = await session
                    .SetPublishingModeAsync(null, false, new UInt32Collection { id }, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(off.Results[0]), "disable returned " + off.Results[0]);
                // Drain what was queued before the mode change, then expect keep-alives only.
                await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
                PublishResponse disabled = await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
                Require(disabled.NotificationMessage.NotificationData.Count == 0, "data while publishing is disabled");
                SetPublishingModeResponse on = await session
                    .SetPublishingModeAsync(null, true, new UInt32Collection { id }, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(on.Results[0]), "enable returned " + on.Results[0]);
                Require(await PublishUntilDataAsync(c, session).ConfigureAwait(false), "no data after enabling");
                await DeleteRawAsync(c, session, id).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// Several Publish requests outstanding at the same time are all
        /// answered.
        /// </summary>
        private static Task PublishParallelAsync(ClientContext c)
        {
            return WithRawSessionAsync(c, async session =>
            {
                uint id = await CreateRawDataSubscriptionAsync(c, session).ConfigureAwait(false);
                Task<PublishResponse>[] publishes = [.. Enumerable.Range(0, 3).Select(_ => session.PublishAsync(null, [], c.Ct))];
                PublishResponse[] responses = await Task.WhenAll(publishes).ConfigureAwait(false);
                Require(responses.All(r => StatusCode.IsGood(r.ResponseHeader.ServiceResult) && r.SubscriptionId == id),
                    "a parallel publish failed");
                await DeleteRawAsync(c, session, id).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// DeleteSubscriptions of a reporting subscription; Publish then
        /// reports that there is no subscription.
        /// </summary>
        private static Task SubscriptionDeleteAsync(ClientContext c)
        {
            return WithRawSessionAsync(c, async session =>
            {
                uint id = await CreateRawDataSubscriptionAsync(c, session).ConfigureAwait(false);
                Require(await PublishUntilDataAsync(c, session).ConfigureAwait(false), "no data before delete");
                DeleteSubscriptionsResponse deleted = await session
                    .DeleteSubscriptionsAsync(null, new UInt32Collection { id }, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(deleted.Results[0]), "DeleteSubscriptions returned " + deleted.Results[0]);
                try
                {
                    PublishResponse response = await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
                    Require(response.ResponseHeader.ServiceResult == StatusCodes.BadNoSubscription,
                        "publish after delete returned " + response.ResponseHeader.ServiceResult);
                }
                catch (ServiceResultException sre)
                {
                    Require(sre.StatusCode == StatusCodes.BadNoSubscription, "publish after delete failed with " + sre.StatusCode);
                }
            });
        }

        /// <summary>
        /// SetMonitoringMode moves an item on ServerStatus.CurrentTime (a
        /// value that changes on every sample) through Disabled, Sampling and
        /// Reporting. While Disabled or Sampling no data change is reported.
        /// The item has a queue of 10, so the values sampled while in
        /// Sampling mode are queued (OPC 10000-4 7.23) and, once Reporting
        /// resumes, delivered: the first data change carries values sampled
        /// between the switch to Sampling and the switch to Reporting.
        /// </summary>
        private static Task MonitoringModeSamplingAsync(ClientContext c)
        {
            return WithRawSessionAsync(c, async session =>
            {
                uint id = await CreateRawDataSubscriptionAsync(c, session, queueSize: 10).ConfigureAwait(false);
                Require(await PublishUntilDataAsync(c, session).ConfigureAwait(false), "no data while reporting");

                SetMonitoringModeResponse disabled = await session.SetMonitoringModeAsync(null, id,
                    MonitoringMode.Disabled, new UInt32Collection { s_rawItemId }, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(disabled.Results[0]), "Disabled returned " + disabled.Results[0]);
                await RequireNoDataAsync(c, session, "Disabled").ConfigureAwait(false);

                SetMonitoringModeResponse sampling = await session.SetMonitoringModeAsync(null, id,
                    MonitoringMode.Sampling, new UInt32Collection { s_rawItemId }, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(sampling.Results[0]), "Sampling returned " + sampling.Results[0]);
                await RequireNoDataAsync(c, session, "Sampling").ConfigureAwait(false);

                SetMonitoringModeResponse reporting = await session.SetMonitoringModeAsync(null, id,
                    MonitoringMode.Reporting, new UInt32Collection { s_rawItemId }, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(reporting.Results[0]), "Reporting returned " + reporting.Results[0]);
                DateTime samplingFrom = sampling.ResponseHeader.Timestamp;
                DateTime reportingFrom = reporting.ResponseHeader.Timestamp;
                List<DataValue> first = [];
                for (int ii = 0; ii < 20 && first.Count == 0; ii++)
                {
                    PublishResponse response = await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
                    first = [.. DataChanges(response)];
                }
                Require(first.Count > 0, "no data after reporting again");
                Require(first.Any(v => v.ServerTimestamp > samplingFrom && v.ServerTimestamp < reportingFrom),
                    $"none of the {first.Count} values delivered after Reporting ({string.Join(", ", first.Select(v => v.ServerTimestamp.ToString("O")))}) " +
                    $"was sampled in Sampling mode ({samplingFrom:O} to {reportingFrom:O})");
                await DeleteRawAsync(c, session, id).ConfigureAwait(false);
            });
        }

        /// <summary>
        /// Drains what was queued before a mode change, then requires that
        /// the next two Publish responses carry no data change.
        /// </summary>
        private static async Task RequireNoDataAsync(ClientContext c, ISession session, string mode)
        {
            await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
            for (int ii = 0; ii < 2; ii++)
            {
                PublishResponse response = await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
                Require(!DataChanges(response).Any(), "data change reported while the item is " + mode);
            }
        }

        private static IEnumerable<DataValue> DataChanges(PublishResponse response)
        {
            foreach (ExtensionObject data in response.NotificationMessage.NotificationData)
            {
                if (data.Body is DataChangeNotification change)
                {
                    foreach (MonitoredItemNotification item in change.MonitoredItems)
                    {
                        yield return item.Value;
                    }
                }
            }
        }

        /// <summary>
        /// AddReferences and DeleteReferences between two added nodes.
        /// </summary>
        private static async Task NodeManagementReferencesAsync(ClientContext c)
        {
            NodeId first = await AddObjectAsync(c, "InteropRefA_").ConfigureAwait(false);
            NodeId second = await AddObjectAsync(c, "InteropRefB_").ConfigureAwait(false);
            try
            {
                AddReferencesResponse added = await c.Session.AddReferencesAsync(null, new AddReferencesItemCollection
                {
                    new AddReferencesItem
                    {
                        SourceNodeId = first,
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        IsForward = true,
                        TargetNodeId = second,
                        TargetNodeClass = NodeClass.Object
                    }
                }, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(added.Results[0]), "AddReferences returned " + added.Results[0]);
                ReferenceDescriptionCollection refs = await BrowseAsync(c, first, 0).ConfigureAwait(false);
                Require(refs.Any(r => (NodeId)r.NodeId == second), "the added reference is not browsable");
                DeleteReferencesResponse deleted = await c.Session.DeleteReferencesAsync(null, new DeleteReferencesItemCollection
                {
                    new DeleteReferencesItem
                    {
                        SourceNodeId = first,
                        ReferenceTypeId = ReferenceTypeIds.Organizes,
                        IsForward = true,
                        TargetNodeId = second,
                        DeleteBidirectional = true
                    }
                }, c.Ct).ConfigureAwait(false);
                Require(StatusCode.IsGood(deleted.Results[0]), "DeleteReferences returned " + deleted.Results[0]);
                refs = await BrowseAsync(c, first, 0).ConfigureAwait(false);
                Require(refs.All(r => (NodeId)r.NodeId != second), "the deleted reference is still browsable");
            }
            finally
            {
                await c.Session.DeleteNodesAsync(null, new DeleteNodesItemCollection
                {
                    new DeleteNodesItem { NodeId = first, DeleteTargetReferences = true },
                    new DeleteNodesItem { NodeId = second, DeleteTargetReferences = true }
                }, c.Ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The Alarm and Condition types are exposed below ConditionType.
        /// </summary>
        private static async Task ConditionTypesBrowseAsync(ClientContext c)
        {
            ReferenceDescriptionCollection subtypes = await BrowseAsync(c, ObjectTypeIds.ConditionType, 0,
                ReferenceTypeIds.HasSubtype).ConfigureAwait(false);
            Require(subtypes.Any(r => (NodeId)r.NodeId == ObjectTypeIds.AcknowledgeableConditionType),
                "AcknowledgeableConditionType missing");
            ReferenceDescriptionCollection alarms = await BrowseAsync(c, ObjectTypeIds.AcknowledgeableConditionType, 0,
                ReferenceTypeIds.HasSubtype).ConfigureAwait(false);
            Require(alarms.Any(r => (NodeId)r.NodeId == ObjectTypeIds.AlarmConditionType), "AlarmConditionType missing");
            ReferenceDescriptionCollection limits = await BrowseAsync(c, ObjectTypeIds.AlarmConditionType, 0,
                ReferenceTypeIds.HasSubtype).ConfigureAwait(false);
            Require(limits.Any(r => (NodeId)r.NodeId == ObjectTypeIds.LimitAlarmType), "LimitAlarmType missing");
        }

        /// <summary>
        /// Disable and Enable an alarm condition of the reference server.
        /// </summary>
        private static Task ConditionEnableDisableAsync(ClientContext c)
        {
            return WithAlarmAsync(c, async (alarm, events) =>
            {
                NodeId conditionId = (NodeId)alarm.EventFields[6].Value;
                CallMethodResult disabled = await CallAsync(c, conditionId, MethodIds.ConditionType_Disable).ConfigureAwait(false);
                Require(StatusCode.IsGood(disabled.StatusCode), "Disable returned " + disabled.StatusCode);
                CallMethodResult enabled = await CallAsync(c, conditionId, MethodIds.ConditionType_Enable).ConfigureAwait(false);
                Require(StatusCode.IsGood(enabled.StatusCode), "Enable returned " + enabled.StatusCode);
            });
        }

        /// <summary>
        /// Acknowledge an alarm, then Confirm it with the EventId of the
        /// event that reports the acknowledgement.
        /// </summary>
        private static Task AlarmConfirmAsync(ClientContext c)
        {
            return WithAlarmAsync(c, async (alarm, events) =>
            {
                NodeId conditionId = (NodeId)alarm.EventFields[6].Value;
                CallMethodResult ack = await CallAsync(c, conditionId,
                    MethodIds.AcknowledgeableConditionType_Acknowledge,
                    new Variant((byte[])alarm.EventFields[0].Value),
                    new Variant(new LocalizedText("acknowledged by the interop test"))).ConfigureAwait(false);
                Require(StatusCode.IsGood(ack.StatusCode), "Acknowledge returned " + ack.StatusCode);
                EventFieldList acked = await WaitForEventAsync(events, e =>
                    Equals(e.EventFields[6].Value, conditionId) && Equals(e.EventFields[7].Value, true)).ConfigureAwait(false);
                Require(acked != null, "no event reports the acknowledgement");
                CallMethodResult confirm = await CallAsync(c, conditionId,
                    MethodIds.AcknowledgeableConditionType_Confirm,
                    new Variant((byte[])acked.EventFields[0].Value),
                    new Variant(new LocalizedText("confirmed by the interop test"))).ConfigureAwait(false);
                Require(StatusCode.IsGood(confirm.StatusCode), "Confirm returned " + confirm.StatusCode);
            }, confirmable: true);
        }

        private const uint kRawItemHandle = 1;
        private static uint s_rawItemId;

        private static async Task<BrowseResult> BrowseOnceAsync(ClientContext c, BrowseDescription description)
        {
            BrowseResponse response = await c.Session
                .BrowseAsync(null, null, 0, new BrowseDescriptionCollection { description }, c.Ct)
                .ConfigureAwait(false);
            Require(StatusCode.IsGood(response.Results[0].StatusCode), "browse returned " + response.Results[0].StatusCode);
            return response.Results[0];
        }

        private static async Task WithRawSessionAsync(ClientContext c, Func<ISession, Task> action)
        {
            ISession session = await c.NewSessionAsync(new UserIdentity()).ConfigureAwait(false);
            try
            {
                await action(session).ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync(c.Ct).ConfigureAwait(false);
                session.Dispose();
            }
        }

        private static async Task<uint> CreateRawDataSubscriptionAsync(ClientContext c, ISession session, uint queueSize = 1)
        {
            CreateSubscriptionResponse created = await session
                .CreateSubscriptionAsync(null, 100, 300, 10, 0, true, 0, c.Ct).ConfigureAwait(false);
            Require(StatusCode.IsGood(created.ResponseHeader.ServiceResult), "CreateSubscription failed");
            CreateMonitoredItemsResponse items = await session.CreateMonitoredItemsAsync(null, created.SubscriptionId,
                TimestampsToReturn.Both, new MonitoredItemCreateRequestCollection
                {
                    new MonitoredItemCreateRequest
                    {
                        ItemToMonitor = Value(VariableIds.Server_ServerStatus_CurrentTime),
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = kRawItemHandle,
                            SamplingInterval = 100,
                            QueueSize = queueSize,
                            DiscardOldest = true
                        }
                    }
                }, c.Ct).ConfigureAwait(false);
            Require(StatusCode.IsGood(items.Results[0].StatusCode), "CreateMonitoredItems returned " + items.Results[0].StatusCode);
            s_rawItemId = items.Results[0].MonitoredItemId;
            return created.SubscriptionId;
        }

        private static async Task<bool> PublishUntilDataAsync(ClientContext c, ISession session)
        {
            for (int ii = 0; ii < 20; ii++)
            {
                PublishResponse response = await session.PublishAsync(null, [], c.Ct).ConfigureAwait(false);
                if (response.NotificationMessage.NotificationData.Count > 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static async Task DeleteRawAsync(ClientContext c, ISession session, uint subscriptionId)
        {
            await session.DeleteSubscriptionsAsync(null, new UInt32Collection { subscriptionId }, c.Ct).ConfigureAwait(false);
        }

        private static async Task<NodeId> AddObjectAsync(ClientContext c, string prefix)
        {
            string name = prefix + Guid.NewGuid().ToString("N")[..8];
            AddNodesResponse added = await c.Session.AddNodesAsync(null, new AddNodesItemCollection
            {
                new AddNodesItem
                {
                    ParentNodeId = ObjectIds.ObjectsFolder,
                    ReferenceTypeId = ReferenceTypeIds.Organizes,
                    RequestedNewNodeId = new NodeId(name, c.Ns),
                    BrowseName = new QualifiedName(name, c.Ns),
                    NodeClass = NodeClass.Object,
                    NodeAttributes = new ExtensionObject(new ObjectAttributes
                    {
                        DisplayName = new LocalizedText(name),
                        SpecifiedAttributes = (uint)NodeAttributesMask.DisplayName
                    }),
                    TypeDefinition = ObjectTypeIds.BaseObjectType
                }
            }, c.Ct).ConfigureAwait(false);
            Require(StatusCode.IsGood(added.Results[0].StatusCode), "AddNodes returned " + added.Results[0].StatusCode);
            return added.Results[0].AddedNodeId;
        }

        /// <summary>
        /// Starts the alarm simulation, waits for an unacknowledged active
        /// condition and runs the action with it.
        /// </summary>
        private static async Task WithAlarmAsync(
            ClientContext c, Func<EventFieldList, List<EventFieldList>, Task> action, bool confirmable = false)
        {
            ushort alarmsNs = (ushort)c.Session.NamespaceUris.GetIndex(AlarmsNamespace);
            Require(alarmsNs != ushort.MaxValue, "the Alarms namespace is missing");
            var folder = new NodeId("Alarms", alarmsNs);
            var events = new List<EventFieldList>();
            Subscription subscription = await CreateEventSubscriptionAsync(c, folder, events, condition: true)
                .ConfigureAwait(false);
            try
            {
                CallMethodResult started = await CallAsync(c, folder, new NodeId("Alarms.Start", alarmsNs),
                    new Variant(30u)).ConfigureAwait(false);
                Require(StatusCode.IsGood(started.StatusCode), "Alarms.Start returned " + started.StatusCode);
                EventFieldList unacked = await WaitForEventAsync(events, e =>
                    e.EventFields[6].Value is NodeId && Equals(e.EventFields[7].Value, false) &&
                    Equals(e.EventFields[8].Value, true) &&
                    (!confirmable || e.EventFields[9].Value is bool), TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                Require(
                    unacked != null,
                    $"no matching unacknowledged condition in 20 s; received {events.Count} events");
                await action(unacked, events).ConfigureAwait(false);
            }
            finally
            {
                await CallAsync(c, folder, new NodeId("Alarms.End", alarmsNs)).ConfigureAwait(false);
                await DeleteSubscriptionAsync(c, subscription).ConfigureAwait(false);
            }
        }
    }
}
