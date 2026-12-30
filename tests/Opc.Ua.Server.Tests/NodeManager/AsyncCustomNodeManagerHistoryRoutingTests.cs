// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// CA2000: test code; disposables are ownership-transferred to test fixtures or are short-lived,
// making CA2000 noisy without a real leak risk. Disabled file-level for the suite.
#pragma warning disable CA2000

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies asynchronous node-manager routing of history reads, updates, annotations, events, and continuations.
    /// </summary>
    [TestFixture]
    [Category("Historian")]
    [Category("NodeManager")]
    [Parallelizable(ParallelScope.All)]
    public class AsyncCustomNodeManagerHistoryRoutingTests
    {
        private static readonly DateTime BaseTime
            = new(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc);

        private const string TestNamespaceUri = "http://test.org/UA/HistoryRouting/";

        /// <summary>
        /// Verifies that history reads requesting continuation release invoke the release path.
        /// </summary>
        [Test]
        public async Task HistoryReadWithReleaseContinuationPointsCallsReleaseAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState variable = CreateHistoryReadVariable(h, "RelCp");
            await h.Manager.AddressSpace.AddNodeAsync(variable, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            var nodesToRead = new List<HistoryReadValueId>
            {
                new()
                {
                    NodeId = variable.NodeId,
                    ContinuationPoint = new ByteString(new byte[] { 0xAB, 0xCD })
                }
            };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext,
                new ReadRawModifiedDetails { StartTime = BaseTime, EndTime = BaseTime.AddMinutes(1) },
                TimestampsToReturn.Source,
                releaseContinuationPoints: true,
                nodesToRead,
                results,
                errors).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
        }

        /// <summary>
        /// Verifies that raw-history reads on a historized variable route to its provider.
        /// </summary>
        [Test]
        public async Task HistoryReadRawOnHistorizedVariableRoutesToProviderAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState variable = CreateHistoryReadVariable(h, "RawRead");
            await h.Manager.AddressSpace.AddNodeAsync(variable, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(variable.NodeId, provider);
            provider.Register(variable.NodeId);

            DateTime t1 = BaseTime;
            DateTime t2 = BaseTime.AddSeconds(1);
            DateTime t3 = BaseTime.AddSeconds(2);
            HistorianUpdateOutcome<DataValue> insertOutcome = await provider.InsertAsync(
                h.CreateHistorianOpContext(),
                variable.NodeId,
                [
                    new DataValue(new Variant(10.0), StatusCodes.Good, t1, t1),
                    new DataValue(new Variant(20.0), StatusCodes.Good, t2, t2),
                    new DataValue(new Variant(30.0), StatusCodes.Good, t3, t3)
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(insertOutcome.OperationResults, Has.Count.EqualTo(3));
            Assert.That(insertOutcome.OperationResults.ToArray(), Has.All.Matches<StatusCode>(StatusCode.IsGood));

            var details = new ReadRawModifiedDetails
            {
                StartTime = BaseTime.AddSeconds(-1),
                EndTime = BaseTime.AddSeconds(10)
            };
            var nodesToRead = new List<HistoryReadValueId> { new() { NodeId = variable.NodeId } };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext, details, TimestampsToReturn.Source,
                false, nodesToRead, results, errors).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            Assert.That(results[0], Is.Not.Null);

            var historyData = ExtensionObject.ToEncodeable(results[0].HistoryData) as HistoryData;
            Assert.That(historyData, Is.Not.Null);
            Assert.That(historyData!.DataValues, Has.Count.EqualTo(3));
            Assert.That(historyData.DataValues[0].GetValue<double>(0), Is.EqualTo(10.0));
            Assert.That(historyData.DataValues[1].GetValue<double>(0), Is.EqualTo(20.0));
            Assert.That(historyData.DataValues[2].GetValue<double>(0), Is.EqualTo(30.0));
        }

        /// <summary>
        /// Verifies that annotation-property reads route to the parent variable's provider.
        /// </summary>
        [Test]
        public async Task HistoryReadAnnotationsPropertyRoutesToParentProviderAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            ushort nsIdx = h.Manager.NamespaceIndexes[0];
            var parent = new BaseDataVariableState(null);
            parent.CreateAsPredefinedNode(h.Context);
            parent.NodeId = new NodeId("AnnotParent", nsIdx);
            parent.BrowseName = new QualifiedName("AnnotParent", nsIdx);
            parent.DataType = DataTypeIds.Int32;
            parent.ValueRank = ValueRanks.Scalar;
            parent.AccessLevel = AccessLevels.HistoryRead;
            parent.UserAccessLevel = AccessLevels.HistoryRead;
            parent.Historizing = true;

            var annotProp = new PropertyState(parent);
            annotProp.CreateAsPredefinedNode(h.Context);
            annotProp.NodeId = new NodeId("AnnotParent_Annotations", nsIdx);
            annotProp.BrowseName = new QualifiedName(BrowseNames.Annotations, 0);
            annotProp.DataType = DataTypeIds.BaseDataType;
            annotProp.ValueRank = ValueRanks.Scalar;
            annotProp.AccessLevel = AccessLevels.HistoryRead;
            annotProp.UserAccessLevel = AccessLevels.HistoryRead;

            await h.Manager.AddressSpace.AddNodeAsync(parent, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);
            await h.Manager.AddressSpace.AddNodeAsync(annotProp, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(parent.NodeId, provider);
            provider.Register(parent.NodeId);

            DateTime annotTime = BaseTime.AddSeconds(5);
            await provider.InsertAnnotationsAsync(
                h.CreateHistorianOpContext(),
                parent.NodeId,
                [new Annotation { AnnotationTime = annotTime, UserName = "tester", Message = "note1" }],
                CancellationToken.None).ConfigureAwait(false);

            var details = new ReadRawModifiedDetails
            {
                StartTime = BaseTime,
                EndTime = BaseTime.AddMinutes(1)
            };
            var nodesToRead = new List<HistoryReadValueId> { new() { NodeId = annotProp.NodeId } };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext, details, TimestampsToReturn.Source,
                false, nodesToRead, results, errors).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            Assert.That(results[0], Is.Not.Null);

            var historyData = ExtensionObject.ToEncodeable(results[0].HistoryData) as HistoryData;
            Assert.That(historyData, Is.Not.Null);
            Assert.That(historyData!.DataValues, Has.Count.EqualTo(1));

            ExtensionObject annotExt = historyData.DataValues[0].GetValue<ExtensionObject>(default);
            var annotation = ExtensionObject.ToEncodeable(annotExt) as Annotation;
            Assert.That(annotation, Is.Not.Null);
            Assert.That(annotation!.Message, Is.EqualTo("note1"));
        }

        /// <summary>
        /// Verifies that an annotation-property read is denied when the parent variable
        /// denies history read to the user, although the property itself allows it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task HistoryReadAnnotationsPropertyAppliesParentAccessAsync(bool denyByRolePermissions)
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            (BaseDataVariableState parent, PropertyState annotProp) =
                await AddAnnotatedVariableAsync(h, "DeniedReadParent").ConfigureAwait(false);
            if (denyByRolePermissions)
            {
                parent.RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_SecurityAdmin,
                        Permissions = (uint)PermissionType.ReadHistory
                    }
                ];
            }
            else
            {
                parent.OnReadUserAccessLevel = (ISystemContext _, NodeState _, ref byte value) =>
                {
                    value = AccessLevels.None;
                    return ServiceResult.Good;
                };
            }

            var details = new ReadRawModifiedDetails
            {
                StartTime = BaseTime,
                EndTime = BaseTime.AddMinutes(1)
            };
            var nodesToRead = new List<HistoryReadValueId> { new() { NodeId = annotProp.NodeId } };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext, details, TimestampsToReturn.Source,
                false, nodesToRead, results, errors).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(results[0].HistoryData.IsNull, Is.True);
        }

        /// <summary>
        /// Verifies that an annotation-property update is denied when the role permissions
        /// of the parent variable withhold the history permission from the user.
        /// </summary>
        [Test]
        public async Task HistoryUpdateAnnotationsPropertyAppliesParentRolePermissionsAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            (BaseDataVariableState parent, PropertyState annotProp) =
                await AddAnnotatedVariableAsync(h, "DeniedUpdateParent").ConfigureAwait(false);
            parent.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_SecurityAdmin,
                    Permissions = (uint)PermissionType.InsertHistory
                }
            ];

            var update = new UpdateStructureDataDetails
            {
                NodeId = annotProp.NodeId,
                PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues =
                [
                    new DataValue(
                        new Variant(new ExtensionObject(new Annotation
                        {
                            AnnotationTime = BaseTime.AddSeconds(7),
                            UserName = "intruder",
                            Message = "forged"
                        })),
                        StatusCodes.Good,
                        BaseTime.AddSeconds(7))
                ]
            };
            var nodesToUpdate = new List<HistoryUpdateDetails> { update };
            var results = new List<HistoryUpdateResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryUpdateAsync(
                h.OperationContext, typeof(UpdateStructureDataDetails),
                nodesToUpdate, results, errors).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// Verifies that the parent access checks also apply when the node of the handle
        /// is resolved only after the request was scanned.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task HistoryOnDeferredAnnotationsHandleAppliesParentAccessAsync(bool denied)
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            (BaseDataVariableState parent, PropertyState annotProp) =
                await AddAnnotatedVariableAsync(h, "DeferredParent").ConfigureAwait(false);
            if (denied)
            {
                parent.RolePermissions =
                [
                    new RolePermissionType
                    {
                        RoleId = ObjectIds.WellKnownRole_SecurityAdmin,
                        Permissions = (uint)(PermissionType.ReadHistory | PermissionType.InsertHistory)
                    }
                ];
            }
            h.Manager.DeferHandles = true;
            StatusCode expected = denied ? StatusCodes.BadUserAccessDenied : StatusCodes.Good;

            (ServiceResult readError, HistoryReadResult readResult) =
                await ReadAnnotationsAsync(h, annotProp.NodeId).ConfigureAwait(false);
            Assert.That(readError.StatusCode, Is.EqualTo(expected));
            Assert.That(readResult.HistoryData.IsNull, Is.EqualTo(denied));

            // the provider of the harness does not advertise annotation inserts, so an
            // update that passes the access checks is rejected by the provider instead.
            ServiceResult updateError = await InsertAnnotationAsync(h, annotProp.NodeId).ConfigureAwait(false);
            Assert.That(
                updateError.StatusCode,
                Is.EqualTo(denied ? StatusCodes.BadUserAccessDenied : StatusCodes.BadHistoryOperationUnsupported));
        }

        /// <summary>
        /// Verifies that a deferred handle which cannot be resolved for the access checks
        /// is not passed on, although a second resolution would succeed.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task HistoryOnDeferredAnnotationsHandleStopsWhenResolutionFailsOnceAsync(bool missingNode)
        {
            StatusCode expected = missingNode ? StatusCodes.BadNodeIdUnknown : StatusCodes.BadResourceUnavailable;
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            (BaseDataVariableState parent, PropertyState annotProp) =
                await AddAnnotatedVariableAsync(h, "FailOnceParent").ConfigureAwait(false);
            parent.RolePermissions =
            [
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_SecurityAdmin,
                    Permissions = (uint)(PermissionType.ReadHistory | PermissionType.InsertHistory)
                }
            ];
            h.Manager.DeferHandles = true;
            h.Manager.FailWithMissingNode = missingNode;

            h.Manager.FailNextValidation = true;
            (ServiceResult readError, HistoryReadResult readResult) =
                await ReadAnnotationsAsync(h, annotProp.NodeId).ConfigureAwait(false);
            Assert.That(readError.StatusCode, Is.EqualTo(expected));
            Assert.That(readResult.HistoryData.IsNull, Is.True);

            h.Manager.FailNextValidation = true;
            ServiceResult updateError = await InsertAnnotationAsync(h, annotProp.NodeId).ConfigureAwait(false);
            Assert.That(updateError.StatusCode, Is.EqualTo(expected));
        }

        /// <summary>
        /// Verifies that a failing user access level callback of the parent variable denies
        /// the operation although it leaves the stored history bits untouched.
        /// </summary>
        [Test]
        public async Task HistoryOnAnnotationsPropertyPropagatesParentAccessCallbackFailureAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            (BaseDataVariableState parent, PropertyState annotProp) =
                await AddAnnotatedVariableAsync(h, "FailingCallbackParent").ConfigureAwait(false);
            parent.OnReadUserAccessLevel = (ISystemContext _, NodeState _, ref byte _) =>
                StatusCodes.BadConfigurationError;

            (ServiceResult readError, HistoryReadResult readResult) =
                await ReadAnnotationsAsync(h, annotProp.NodeId).ConfigureAwait(false);
            Assert.That(readError.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(readResult.HistoryData.IsNull, Is.True);

            ServiceResult updateError = await InsertAnnotationAsync(h, annotProp.NodeId).ConfigureAwait(false);
            Assert.That(updateError.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
        }

        /// <summary>
        /// Verifies that the user access level of the Annotations property itself applies
        /// to an update although the parent variable allows history writes.
        /// </summary>
        [Test]
        public async Task HistoryUpdateAnnotationsPropertyAppliesPropertyUserAccessLevelAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            (_, PropertyState annotProp) =
                await AddAnnotatedVariableAsync(h, "ReadOnlyAnnotations").ConfigureAwait(false);
            annotProp.UserAccessLevel = AccessLevels.HistoryRead;

            (ServiceResult readError, _) = await ReadAnnotationsAsync(h, annotProp.NodeId).ConfigureAwait(false);
            Assert.That(readError.StatusCode, Is.EqualTo(StatusCodes.Good));

            ServiceResult updateError = await InsertAnnotationAsync(h, annotProp.NodeId).ConfigureAwait(false);
            Assert.That(updateError.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        private static async Task<(ServiceResult Error, HistoryReadResult Result)> ReadAnnotationsAsync(
            Harness h,
            NodeId annotationsId)
        {
            var details = new ReadRawModifiedDetails
            {
                StartTime = BaseTime,
                EndTime = BaseTime.AddMinutes(1)
            };
            var nodesToRead = new List<HistoryReadValueId> { new() { NodeId = annotationsId } };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext, details, TimestampsToReturn.Source,
                false, nodesToRead, results, errors).ConfigureAwait(false);

            return (errors[0], results[0]);
        }

        private static async Task<ServiceResult> InsertAnnotationAsync(Harness h, NodeId annotationsId)
        {
            var update = new UpdateStructureDataDetails
            {
                NodeId = annotationsId,
                PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues =
                [
                    new DataValue(
                        new Variant(new ExtensionObject(new Annotation
                        {
                            AnnotationTime = BaseTime.AddSeconds(9),
                            UserName = "tester",
                            Message = "note2"
                        })),
                        StatusCodes.Good,
                        BaseTime.AddSeconds(9))
                ]
            };
            var nodesToUpdate = new List<HistoryUpdateDetails> { update };
            var results = new List<HistoryUpdateResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryUpdateAsync(
                h.OperationContext, typeof(UpdateStructureDataDetails),
                nodesToUpdate, results, errors).ConfigureAwait(false);

            return errors[0];
        }

        /// <summary>
        /// Verifies that history reads on an unowned node leave the default error untouched.
        /// </summary>
        [Test]
        public async Task HistoryReadOnUnownedNodeLeavesDefaultErrorAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            var unknownNodeId = new NodeId("DoesNotExist", h.Manager.NamespaceIndexes[0]);
            var nodesToRead = new List<HistoryReadValueId> { new() { NodeId = unknownNodeId } };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext,
                new ReadRawModifiedDetails { StartTime = BaseTime, EndTime = BaseTime.AddMinutes(1) },
                TimestampsToReturn.Source,
                false, nodesToRead, results, errors).ConfigureAwait(false);

            // GetManagerHandleAsync returns null for unknown nodes — the loop
            // continues without modifying errors[0], so it stays null.
            Assert.That(errors[0], Is.Null);
            Assert.That(results[0], Is.Null);
        }

        /// <summary>
        /// Verifies that event-history reads on a notifier object route to its provider.
        /// </summary>
        [Test]
        public async Task HistoryReadEventsOnNotifierObjectRoutesToProviderAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            ushort nsIdx = h.Manager.NamespaceIndexes[0];

            var notifier = new BaseObjectState(null);
            notifier.CreateAsPredefinedNode(h.Context);
            notifier.NodeId = new NodeId("EventNotifier", nsIdx);
            notifier.BrowseName = new QualifiedName("EventNotifier", nsIdx);
            notifier.EventNotifier = EventNotifiers.HistoryRead | EventNotifiers.SubscribeToEvents;
            Historian.HistoricalEventAuthorizationTestHelper.RegisterUnrestrictedEventNodes(
                h.Context, [ObjectTypeIds.BaseEventType]);

            await h.Manager.AddressSpace.AddNodeAsync(notifier, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(notifier.NodeId, provider);
            provider.Register(
                notifier.NodeId,
                CreateEventCapabilities());

            var eventId = new ByteString(Encoding.UTF8.GetBytes("evt-1"));
            var record = new HistorianEventRecord(
                eventId,
                ObjectTypeIds.BaseEventType,
                BaseTime.AddSeconds(10),
                new Dictionary<string, Variant>(StringComparer.Ordinal)
                {
                    [BrowseNames.EventId] = new Variant(eventId),
                    [BrowseNames.EventType] = new Variant(ObjectTypeIds.BaseEventType),
                    [BrowseNames.Time] = new Variant((DateTimeUtc)BaseTime.AddSeconds(10)),
                    [BrowseNames.Message] = new Variant(new LocalizedText("test event"))
                }.ToArrayOf());

            await provider.InsertEventsAsync(
                h.CreateHistorianOpContext(),
                notifier.NodeId,
                [record],
                CancellationToken.None).ConfigureAwait(false);

            var filter = new EventFilter();
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, BrowseNames.Message, Attributes.Value);

            var details = new ReadEventDetails
            {
                NumValuesPerNode = 100,
                StartTime = BaseTime,
                EndTime = BaseTime.AddMinutes(1),
                Filter = filter
            };
            var nodesToRead = new List<HistoryReadValueId> { new() { NodeId = notifier.NodeId } };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext, details, TimestampsToReturn.Source,
                false, nodesToRead, results, errors).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            Assert.That(results[0], Is.Not.Null);

            var historyEvent = ExtensionObject.ToEncodeable(results[0].HistoryData) as HistoryEvent;
            Assert.That(historyEvent, Is.Not.Null);
            Assert.That(historyEvent!.Events, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task FreshHistoryEventEntryValidatesFilterDespiteOtherContinuationAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            ushort namespaceIndex = h.Manager.NamespaceIndexes[0];
            var notifier = new BaseObjectState(null)
            {
                NodeId = new NodeId("MixedEventReads", namespaceIndex),
                BrowseName = new QualifiedName("MixedEventReads", namespaceIndex),
                EventNotifier = EventNotifiers.HistoryRead
            };
            await h.Manager.AddressSpace.AddNodeAsync(notifier, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);
            using InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(notifier.NodeId, provider);
            provider.Register(notifier.NodeId, CreateEventCapabilities());

            var invalid = new ContentFilterElement { FilterOperator = FilterOperator.Not };
            invalid.SetOperands([new ElementOperand(0)]);
            var filter = new EventFilter { WhereClause = new ContentFilter { Elements = [invalid] } };
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, BrowseNames.Message, Attributes.Value);
            var details = new ReadEventDetails
            {
                NumValuesPerNode = 10,
                StartTime = BaseTime,
                EndTime = BaseTime.AddMinutes(1),
                Filter = filter
            };
            HistoryReadValueId[] nodes =
            [
                new() { NodeId = notifier.NodeId, ContinuationPoint = ByteString.From([1, 2, 3]) },
                new() { NodeId = notifier.NodeId }
            ];
            var results = new List<HistoryReadResult> { null!, null! };
            var errors = new List<ServiceResult> { null!, null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext, details, TimestampsToReturn.Neither,
                false, nodes, results, errors).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadContinuationPointInvalid));
                Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.BadEventFilterInvalid));
                Assert.That(results[1].HistoryData.IsNull, Is.True);
            });
        }

        /// <summary>
        /// Verifies that history reads reject invalid timestamp selections.
        /// </summary>
        [Test]
        public async Task HistoryReadWithInvalidTimestampsToReturnThrowsAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState variable = CreateHistoryReadVariable(h, "TsInvalid");
            await h.Manager.AddressSpace.AddNodeAsync(variable, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(variable.NodeId, provider);
            provider.Register(variable.NodeId);

            var details = new ReadRawModifiedDetails
            {
                StartTime = BaseTime,
                EndTime = BaseTime.AddMinutes(1)
            };
            var nodesToRead = new List<HistoryReadValueId> { new() { NodeId = variable.NodeId } };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await h.Manager.HistoryReadAsync(
                    h.OperationContext, details,
                    (TimestampsToReturn)99,
                    false, nodesToRead, results, errors).ConfigureAwait(false));

            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadTimestampsToReturnInvalid));
        }

        /// <summary>
        /// Verifies that raw-history reads reject missing timestamps combined with a zero value limit.
        /// </summary>
        [Test]
        public async Task HistoryReadRawWithMissingTimestampsAndZeroMaxThrowsAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState variable = CreateHistoryReadVariable(h, "NoTs");
            await h.Manager.AddressSpace.AddNodeAsync(variable, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(variable.NodeId, provider);
            provider.Register(variable.NodeId);

            var details = new ReadRawModifiedDetails
            {
                StartTime = DateTime.MinValue,
                EndTime = DateTime.MinValue,
                NumValuesPerNode = 0
            };
            var nodesToRead = new List<HistoryReadValueId> { new() { NodeId = variable.NodeId } };
            var results = new List<HistoryReadResult> { null! };
            var errors = new List<ServiceResult> { null! };

            ServiceResultException? ex = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await h.Manager.HistoryReadAsync(
                    h.OperationContext, details,
                    TimestampsToReturn.Source,
                    false, nodesToRead, results, errors).ConfigureAwait(false));

            Assert.That(ex!.StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationInvalid));
        }

        /// <summary>
        /// Verifies that processed reads with equal times return BadInvalidArgument per node.
        /// </summary>
        [Test]
        public async Task HistoryReadProcessedWithEqualStartAndEndTimeReturnsBadInvalidArgumentPerNodeAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState node1 = CreateHistoryReadVariable(h, "EqualTimesA");
            BaseDataVariableState node2 = CreateHistoryReadVariable(h, "EqualTimesB");
            await h.Manager.AddressSpace.AddNodeAsync(node1, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);
            await h.Manager.AddressSpace.AddNodeAsync(node2, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(node1.NodeId, provider);
            h.RegisterProvider(node2.NodeId, provider);
            provider.Register(node1.NodeId);
            provider.Register(node2.NodeId);

            // Part 11 v1.05.07 §6.5.4.2: startTime == endTime is a zero-width time domain that
            // "has no meaningful way to interpret", so the Server shall return Bad_InvalidArgument.
            // This reproduces CTT aggregate_002_01 (multi-node): each per-node operation result
            // must carry Bad_InvalidArgument while the HistoryRead service call itself succeeds.
            var details = new ReadProcessedDetails
            {
                StartTime = BaseTime,
                EndTime = BaseTime,
                ProcessingInterval = 1000,
                AggregateType = [ObjectIds.AggregateFunction_Average, ObjectIds.AggregateFunction_Average]
            };

            var nodesToRead = new List<HistoryReadValueId>
            {
                new() { NodeId = node1.NodeId },
                new() { NodeId = node2.NodeId }
            };
            var results = new List<HistoryReadResult> { null!, null! };
            var errors = new List<ServiceResult> { null!, null! };

            await h.Manager.HistoryReadAsync(
                h.OperationContext, details, TimestampsToReturn.Source,
                false, nodesToRead, results, errors).ConfigureAwait(false);

            Assert.That(errors, Has.Count.EqualTo(2));
            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(errors[1].StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        /// <summary>
        /// Verifies that historical data insertion routes to the provider.
        /// </summary>
        [Test]
        public async Task HistoryUpdateInsertDataDispatchesToProviderAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState variable = CreateHistoryWriteVariable(h, "InsertData");
            await h.Manager.AddressSpace.AddNodeAsync(variable, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(variable.NodeId, provider);
            provider.Register(variable.NodeId);

            DateTime ts = BaseTime.AddSeconds(1);
            var updateDetails = new UpdateDataDetails
            {
                NodeId = variable.NodeId,
                PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues =
                [
                    new DataValue(new Variant(42.0), StatusCodes.Good, ts, ts)
                ]
            };

            var nodesToUpdate = new List<HistoryUpdateDetails> { updateDetails };
            var results = new List<HistoryUpdateResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryUpdateAsync(
                h.OperationContext, typeof(UpdateDataDetails),
                nodesToUpdate, results, errors).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            Assert.That(results[0], Is.Not.Null);
            Assert.That(results[0]!.OperationResults, Has.Count.EqualTo(1));
            Assert.That(StatusCode.IsGood(results[0].OperationResults[0]), Is.True);

            // Verify data actually stored.
            HistorianPage<HistoricalDataValue> page = await provider.ReadRawAsync(
                h.CreateHistorianOpContext(),
                new HistorianRawReadRequest
                {
                    NodeId = variable.NodeId,
                    StartTime = BaseTime,
                    EndTime = BaseTime.AddMinutes(1),
                    IsForward = true
                },
                default,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(page.Values, Has.Count.EqualTo(1));
            Assert.That(page.Values[0].Value.GetValue<double>(0), Is.EqualTo(42.0));
        }

        /// <summary>
        /// Verifies that raw-history deletion routes to the provider.
        /// </summary>
        [Test]
        public async Task HistoryUpdateDeleteRawDispatchesToProviderAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState variable = CreateHistoryWriteVariable(h, "DeleteRaw");
            await h.Manager.AddressSpace.AddNodeAsync(variable, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(variable.NodeId, provider);
            provider.Register(variable.NodeId);

            // Seed 3 values.
            for (int i = 0; i < 3; i++)
            {
                DateTime t = BaseTime.AddSeconds(i);
                HistorianUpdateOutcome<DataValue> insertOutcome = await provider.InsertAsync(
                    h.CreateHistorianOpContext(),
                    variable.NodeId,
                    [new DataValue(new Variant((double)i), StatusCodes.Good, t, t)],
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(insertOutcome.OperationResults, Has.Count.EqualTo(1));
                Assert.That(insertOutcome.OperationResults[0], Is.EqualTo(StatusCodes.GoodEntryInserted));
            }

            var deleteDetails = new DeleteRawModifiedDetails
            {
                NodeId = variable.NodeId,
                StartTime = BaseTime.AddSeconds(-1),
                EndTime = BaseTime.AddSeconds(10),
                IsDeleteModified = false
            };
            var nodesToUpdate = new List<HistoryUpdateDetails> { deleteDetails };
            var results = new List<HistoryUpdateResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryUpdateAsync(
                h.OperationContext, typeof(DeleteRawModifiedDetails),
                nodesToUpdate, results, errors).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);

            // Verify all deleted.
            HistorianPage<HistoricalDataValue> page = await provider.ReadRawAsync(
                h.CreateHistorianOpContext(),
                new HistorianRawReadRequest
                {
                    NodeId = variable.NodeId,
                    StartTime = BaseTime.AddSeconds(-1),
                    EndTime = BaseTime.AddSeconds(10),
                    IsForward = true
                },
                default,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(page.Values, Has.Count.EqualTo(0));
        }

        /// <summary>
        /// Verifies that historical event updates route to the provider.
        /// </summary>
        [Test]
        public async Task HistoryUpdateUpdateEventDispatchesToProviderAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);
            ushort nsIdx = h.Manager.NamespaceIndexes[0];

            var notifier = new BaseObjectState(null);
            notifier.CreateAsPredefinedNode(h.Context);
            notifier.NodeId = new NodeId("EventUpdNotifier", nsIdx);
            notifier.BrowseName = new QualifiedName("EventUpdNotifier", nsIdx);
            notifier.EventNotifier = EventNotifiers.HistoryRead | EventNotifiers.HistoryWrite;

            await h.Manager.AddressSpace.AddNodeAsync(notifier, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(notifier.NodeId, provider);
            provider.Register(
                notifier.NodeId,
                CreateEventCapabilities());

            var eventId = new ByteString(Encoding.UTF8.GetBytes("upd-evt-1"));
            var filter = new EventFilter();
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, BrowseNames.EventId, Attributes.Value);
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, BrowseNames.Message, Attributes.Value);
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, BrowseNames.Time, Attributes.Value);
            filter.AddSelectClause(ObjectTypeIds.BaseEventType, BrowseNames.EventType, Attributes.Value);

            var eventFieldList = new HistoryEventFieldList
            {
                EventFields =
                [
                    new Variant(eventId),
                    new Variant(new LocalizedText("update event")),
                    new Variant((DateTimeUtc)BaseTime.AddSeconds(20)),
                    new Variant(ObjectTypeIds.BaseEventType)
                ]
            };

            var updateDetails = new UpdateEventDetails
            {
                NodeId = notifier.NodeId,
                PerformInsertReplace = PerformUpdateType.Insert,
                EventData = [eventFieldList],
                Filter = filter
            };

            var nodesToUpdate = new List<HistoryUpdateDetails> { updateDetails };
            var results = new List<HistoryUpdateResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryUpdateAsync(
                h.OperationContext, typeof(UpdateEventDetails),
                nodesToUpdate, results, errors).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            Assert.That(results[0], Is.Not.Null);
            Assert.That(results[0]!.OperationResults, Has.Count.EqualTo(1));
            Assert.That(StatusCode.IsGood(results[0].OperationResults[0]), Is.True);

            // Verify stored via provider.
            HistorianPage<HistorianEventRecord> page = await provider.ReadEventsAsync(
                h.CreateHistorianOpContext(),
                new HistorianEventReadRequest
                {
                    NodeId = notifier.NodeId,
                    StartTime = BaseTime,
                    EndTime = BaseTime.AddMinutes(1),
                    IsForward = true,
                    Filter = filter
                },
                default,
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(page.Values, Has.Count.EqualTo(1));
            Assert.That(page.Values[0].EventId, Is.EqualTo(eventId));
        }

        /// <summary>
        /// Verifies that history updates on a variable without a provider return BadHistoryOperationUnsupported.
        /// </summary>
        [Test]
        public async Task HistoryUpdateOnVariableWithoutProviderReturnsBadHistoryOperationUnsupportedAsync()
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState variable = CreateHistoryWriteVariable(h, "NoProvider");
            await h.Manager.AddressSpace.AddNodeAsync(variable, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            // Intentionally do NOT register a provider.

            DateTime ts = BaseTime.AddSeconds(1);
            var updateDetails = new UpdateDataDetails
            {
                NodeId = variable.NodeId,
                PerformInsertReplace = PerformUpdateType.Insert,
                UpdateValues =
                [
                    new DataValue(new Variant(1.0), StatusCodes.Good, ts, ts)
                ]
            };

            var nodesToUpdate = new List<HistoryUpdateDetails> { updateDetails };
            var results = new List<HistoryUpdateResult> { null! };
            var errors = new List<ServiceResult> { null! };

            await h.Manager.HistoryUpdateAsync(
                h.OperationContext, typeof(UpdateDataDetails),
                nodesToUpdate, results, errors).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadHistoryOperationUnsupported));
        }

        /// <summary>
        /// Verifies that an update of a read-only variable depends on whether the provider serves its
        /// history, not on Historizing, and that a slow provider does not block writes meanwhile.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task HistoryUpdateOnPausedReadOnlyVariableDoesNotBlockWritesAsync(bool hasArchive)
        {
            using Harness h = await CreateHarnessAsync().ConfigureAwait(false);

            BaseDataVariableState variable = CreateHistoryWriteVariable(h, "PausedReadOnly");
            variable.AccessLevel = AccessLevels.HistoryRead;
            variable.UserAccessLevel = AccessLevels.HistoryRead;
            variable.Historizing = false;
            await h.Manager.AddressSpace.AddNodeAsync(variable).ConfigureAwait(false);

            BaseDataVariableState writable = CreateHistoryWriteVariable(h, "Writable");
            writable.AccessLevel = AccessLevels.CurrentReadOrWrite;
            writable.UserAccessLevel = AccessLevels.CurrentReadOrWrite;
            await h.Manager.AddressSpace.AddNodeAsync(writable).ConfigureAwait(false);

            var lookupStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lookupResult = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = new Mock<IHistorianProvider>();
            provider
                .Setup(p => p.IsHistorizingAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    lookupStarted.TrySetResult(true);
                    return new ValueTask<bool>(lookupResult.Task);
                });
            h.RegisterProvider(variable.NodeId, provider.Object);

            var results = new List<HistoryUpdateResult> { null! };
            var errors = new List<ServiceResult> { null! };
            Task update = h.Manager.HistoryUpdateAsync(
                h.OperationContext,
                typeof(UpdateDataDetails),
                new List<HistoryUpdateDetails>
                {
                    new UpdateDataDetails
                    {
                        NodeId = variable.NodeId,
                        PerformInsertReplace = PerformUpdateType.Insert,
                        UpdateValues = [new DataValue(new Variant(1.0), StatusCodes.Good, BaseTime, BaseTime)]
                    }
                },
                results,
                errors).AsTask();

            try
            {
                // an update that never asks the provider fails the test instead of hanging it.
                await Task.WhenAny(lookupStarted.Task, update, Task.Delay(TimeSpan.FromSeconds(30))).ConfigureAwait(false);
                Assert.That(lookupStarted.Task.IsCompleted, Is.True, "The provider was not asked for the history.");

                // the write is canceled when it has to wait for the update.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var writeErrors = new List<ServiceResult> { null! };
                await h.Manager.WriteAsync(
                    h.OperationContext,
                    new List<WriteValue>
                    {
                        new()
                        {
                            NodeId = writable.NodeId,
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(2.0))
                        }
                    },
                    writeErrors,
                    timeout.Token).ConfigureAwait(false);

                Assert.That(ServiceResult.IsGood(writeErrors[0]), Is.True, $"{writeErrors[0]}");
                Assert.That(update.IsCompleted, Is.False);
            }
            finally
            {
                lookupResult.TrySetResult(hasArchive);
                await update.ConfigureAwait(false);
            }

            Assert.That(
                errors[0].StatusCode,
                Is.EqualTo(hasArchive ? StatusCodes.BadNotWritable : StatusCodes.BadHistoryOperationUnsupported));
        }

        private static InMemoryHistorianProvider CreateProvider()
        {
            return new InMemoryHistorianProvider(
                new InMemoryHistorianOptions(),
                new FakeTimeProvider(BaseTime));
        }

        private static HistorianNodeCapabilities CreateEventCapabilities()
        {
            return HistorianNodeCapabilities.EventReadWrite with
            {
                EventTypes = [ObjectTypeIds.BaseEventType],
                MandatoryEventFields =
                [
                    new SimpleAttributeOperand
                    {
                        TypeDefinitionId = ObjectTypeIds.BaseEventType,
                        BrowsePath = [new QualifiedName(BrowseNames.EventType)],
                        AttributeId = Attributes.Value
                    },
                    new SimpleAttributeOperand
                    {
                        TypeDefinitionId = ObjectTypeIds.BaseEventType,
                        BrowsePath = [new QualifiedName(BrowseNames.Time)],
                        AttributeId = Attributes.Value
                    }
                ]
            };
        }

        private static BaseDataVariableState CreateHistoryReadVariable(Harness h, string name)
        {
            ushort nsIdx = h.Manager.NamespaceIndexes[0];
            var variable = new BaseDataVariableState(null);
            variable.CreateAsPredefinedNode(h.Context);
            variable.NodeId = new NodeId(name, nsIdx);
            variable.BrowseName = new QualifiedName(name, nsIdx);
            variable.DataType = DataTypeIds.Double;
            variable.ValueRank = ValueRanks.Scalar;
            variable.AccessLevel = AccessLevels.HistoryRead;
            variable.UserAccessLevel = AccessLevels.HistoryRead;
            variable.Historizing = true;
            return variable;
        }

        /// <summary>
        /// Adds a historized variable with one stored annotation and an Annotations
        /// property that itself allows history read and write.
        /// </summary>
        private static async ValueTask<(BaseDataVariableState Parent, PropertyState Annotations)>
            AddAnnotatedVariableAsync(Harness h, string name)
        {
            ushort nsIdx = h.Manager.NamespaceIndexes[0];
            BaseDataVariableState parent = CreateHistoryWriteVariable(h, name);

            var annotProp = new PropertyState(parent);
            annotProp.CreateAsPredefinedNode(h.Context);
            annotProp.NodeId = new NodeId(name + "_Annotations", nsIdx);
            annotProp.BrowseName = new QualifiedName(BrowseNames.Annotations, 0);
            annotProp.DataType = DataTypeIds.Annotation;
            annotProp.ValueRank = ValueRanks.Scalar;
            annotProp.AccessLevel = AccessLevels.HistoryRead | AccessLevels.HistoryWrite;
            annotProp.UserAccessLevel = AccessLevels.HistoryRead | AccessLevels.HistoryWrite;

            await h.Manager.AddressSpace.AddNodeAsync(parent, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);
            await h.Manager.AddressSpace.AddNodeAsync(annotProp, new AddNodeOptions { NodeIds = NodeIdAssignment.Assign }).ConfigureAwait(false);

            InMemoryHistorianProvider provider = CreateProvider();
            h.RegisterProvider(parent.NodeId, provider);
            provider.Register(parent.NodeId);
            await provider.InsertAnnotationsAsync(
                h.CreateHistorianOpContext(),
                parent.NodeId,
                [new Annotation { AnnotationTime = BaseTime.AddSeconds(5), UserName = "tester", Message = "note1" }],
                CancellationToken.None).ConfigureAwait(false);

            return (parent, annotProp);
        }

        private static BaseDataVariableState CreateHistoryWriteVariable(Harness h, string name)
        {
            ushort nsIdx = h.Manager.NamespaceIndexes[0];
            var variable = new BaseDataVariableState(null);
            variable.CreateAsPredefinedNode(h.Context);
            variable.NodeId = new NodeId(name, nsIdx);
            variable.BrowseName = new QualifiedName(name, nsIdx);
            variable.DataType = DataTypeIds.Double;
            variable.ValueRank = ValueRanks.Scalar;
            variable.AccessLevel = AccessLevels.HistoryRead | AccessLevels.HistoryWrite;
            variable.UserAccessLevel = AccessLevels.HistoryRead | AccessLevels.HistoryWrite;
            variable.Historizing = true;
            return variable;
        }

        private static async ValueTask<Harness> CreateHarnessAsync()
        {
            Mock<IServerInternal> mockServer = new Mock<IServerInternal>().WithServerDefaults();
            var mockLogger = new Mock<ILogger>();
            var mockMasterNodeManager = new Mock<IMasterNodeManager>();
            var mockNamespaceMetadata = new Mock<INamespaceMetadataService>();
            var mockServerDiagnostics = new Mock<IServerDiagnostics>();
            var mockCapabilities = new Mock<IServerCapabilitiesRegistry>();
            var mockServerNodeManager = new Mock<IServerNodeManager>();
            mockServerNodeManager.Setup(m => m.NamespaceMetadata).Returns(mockNamespaceMetadata.Object);
            mockServerNodeManager.Setup(m => m.Diagnostics).Returns(mockServerDiagnostics.Object);
            mockServerNodeManager.Setup(m => m.Capabilities).Returns(mockCapabilities.Object);

            var mockSession = new Mock<ISession>();
            mockSession.Setup(s => s.EffectiveIdentity).Returns(new Mock<IUserIdentity>().Object);
            mockSession.Setup(s => s.PreferredLocales).Returns([]);
            mockSession.Setup(s => s.ContinuationPoints).Returns(
                new SessionContinuationPoints(
                    () => NodeId.Null, maxBrowse: 10, maxHistory: 10, store: null));

            var namespaceTable = new NamespaceTable();
            namespaceTable.Append(TestNamespaceUri);

            mockServer.Setup(s => s.NamespaceUris).Returns(namespaceTable);
            mockServer.Setup(s => s.ServerUris).Returns(new StringTable());
            mockServer.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceTable));
            mockServer.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            mockServer.Setup(s => s.NodeManager).Returns(mockMasterNodeManager.Object);
            mockMasterNodeManager.Setup(m => m.ServerNodeManager).Returns(mockServerNodeManager.Object);
            mockServer.Setup(s => s.Diagnostics).Returns(mockServerDiagnostics.Object);
            mockServer.Setup(s => s.Capabilities).Returns(mockCapabilities.Object);
            mockServer.Setup(s => s.NamespaceMetadata).Returns(mockNamespaceMetadata.Object);

            var mockTelemetry = new Mock<ITelemetryContext>();
            mockServer.Setup(s => s.Telemetry).Returns(mockTelemetry.Object);

            var monitoredItemQueueFactory = new MonitoredItemQueueFactory(mockTelemetry.Object);
            mockServer.Setup(s => s.MonitoredItemQueueFactory).Returns(monitoredItemQueueFactory);

            var serverSystemContext = new ServerSystemContext(mockServer.Object);
            mockServer.Setup(s => s.DefaultSystemContext).Returns(serverSystemContext);

            var configuration = new ApplicationConfiguration
            {
                ServerConfiguration = new ServerConfiguration
                {
                    MaxNotificationQueueSize = 100,
                    MaxDurableNotificationQueueSize = 200
                }
            };

            var manager = new HistoryRoutingTestNodeManager(
                mockServer.Object, configuration, mockLogger.Object, TestNamespaceUri);

            mockMasterNodeManager
                .Setup(m => m.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                .Returns<NodeId, CancellationToken>((nodeId, _) =>
                {
                    NodeState? nodeState = manager.Find(nodeId);
                    if (nodeState == null)
                    {
                        return new ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)>((null, null));
                    }

                    var handle = new NodeHandle(nodeId, nodeState);
                    return new ValueTask<(NodeHandle? handle, IAsyncNodeManager? nodeManager)>((handle, manager));
                });

            var opContext = new OperationContext(
                new RequestHeader(), null!, RequestType.HistoryRead, RequestLifetime.None, mockSession.Object);

            await Task.CompletedTask.ConfigureAwait(false);
            return new Harness(manager, serverSystemContext, opContext, mockServer.Object, monitoredItemQueueFactory);
        }

        private sealed class Harness : IDisposable
        {
            public HistoryRoutingTestNodeManager Manager { get; }
            public ServerSystemContext Context { get; }
            public OperationContext OperationContext { get; }

            private readonly IServerInternal m_server;
            private readonly MonitoredItemQueueFactory m_queueFactory;

            public Harness(
                HistoryRoutingTestNodeManager manager,
                ServerSystemContext context,
                OperationContext operationContext,
                IServerInternal server,
                MonitoredItemQueueFactory queueFactory)
            {
                Manager = manager;
                Context = context;
                OperationContext = operationContext;
                m_server = server;
                m_queueFactory = queueFactory;
            }

            public void RegisterProvider(NodeId nodeId, IHistorianProvider provider)
            {
                Manager.ProviderMap[nodeId] = provider;
            }

            public HistorianOperationContext CreateHistorianOpContext()
            {
                var systemContext = new ServerSystemContext(m_server, OperationContext);
                return new HistorianOperationContext(
                    systemContext, OperationContext, null, HistoryUpdateType.Insert);
            }

            public void Dispose()
            {
                m_queueFactory.Dispose();
                Manager.Dispose();
            }
        }

        private sealed class HistoryRoutingTestNodeManager : AsyncCustomNodeManager
        {
            public NodeIdDictionary<IHistorianProvider> ProviderMap { get; } = [];

            public HistoryRoutingTestNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                ILogger logger,
                params string[] namespaceUris)
                : base(server.AsNodeProviderContext(), configuration, logger, namespaceUris)
            {
            }

            public new PredefinedNodeDictionary PredefinedNodes => base.PredefinedNodes;

            /// <summary>
            /// Whether handles are returned without their node, which is then resolved
            /// when the handle is validated.
            /// </summary>
            public bool DeferHandles { get; set; }

            /// <summary>
            /// Whether the next validation of a handle fails; later validations succeed.
            /// </summary>
            public bool FailNextValidation { get; set; }

            /// <summary>
            /// Whether a failing validation finds no node instead of throwing.
            /// </summary>
            public bool FailWithMissingNode { get; set; }

            protected override async ValueTask<NodeHandle> GetManagerHandleAsync(
                ServerSystemContext context,
                NodeId nodeId,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                NodeHandle handle = await base.GetManagerHandleAsync(context, nodeId, cache, cancellationToken)
                    .ConfigureAwait(false);
                if (DeferHandles && handle != null)
                {
                    handle.Node = null!;
                    handle.Validated = false;
                }
                return handle!;
            }

            protected override ValueTask<NodeState> ValidateNodeAsync(
                ServerSystemContext context,
                NodeHandle handle,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                if (FailNextValidation)
                {
                    FailNextValidation = false;
                    if (FailWithMissingNode)
                    {
                        return default;
                    }
                    throw new ServiceResultException(StatusCodes.BadResourceUnavailable);
                }
                if (handle.Node == null && base.PredefinedNodes.TryGetValue(handle.NodeId, out NodeState? node))
                {
                    handle.Node = node;
                    handle.Validated = true;
                }
                return base.ValidateNodeAsync(context, handle, cache, cancellationToken);
            }

            protected override IHistorianProvider? GetHistorianProvider(NodeState node)
            {
                if (ProviderMap.TryGetValue(node.NodeId, out IHistorianProvider? provider))
                {
                    return provider;
                }

                return null;
            }
        }
    }
}
