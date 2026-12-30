// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies the route-once dispatch of the master node manager: every operation is routed
    /// to the node manager that resolves its node, each node manager receives only its own
    /// operations, and the results land at the request index of the operation.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable(ParallelScope.All)]
    public sealed class RouteOnceDispatchTests
    {
        // the expected arrays are test data, created once per test.
#pragma warning disable CA1861
        [Test]
        public async Task ReadOfInterleavedOwnersReturnsEveryValueAtItsRequestIndexAsync()
        {
            using var harness = new Harness();
            ReadValueId[] nodesToRead =
            [
                harness.Read(harness.B, "b1"),
                harness.Read(harness.A, "a1"),
                harness.Read(harness.C, "c1"),
                harness.Read(harness.A, "a2"),
                harness.Read(harness.B, "b2")
            ];

            (ArrayOf<DataValue> values, _) = await harness.Master.ReadAsync(
                harness.Internal(RequestType.Read),
                0,
                TimestampsToReturn.Neither,
                nodesToRead.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Values(values), Is.EqualTo(new[] { "B/b1", "A/a1", "C/c1", "A/a2", "B/b2" }));
                Assert.That(harness.A.Calls("Read"), Is.EqualTo(new[] { new[] { 1, 3 } }));
                Assert.That(harness.B.Calls("Read"), Is.EqualTo(new[] { new[] { 0, 4 } }));
                Assert.That(harness.C.Calls("Read"), Is.EqualTo(new[] { new[] { 2 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        [Test]
        public async Task WriteOfInterleavedOwnersReturnsEveryResultAtItsRequestIndexAsync()
        {
            using var harness = new Harness();
            WriteValue[] nodesToWrite =
            [
                harness.Write(harness.C, "c1"),
                harness.Write(harness.A, "a1"),
                harness.Write(harness.B, "b1"),
                harness.Write(harness.C, "c2")
            ];

            (ArrayOf<StatusCode> results, _) = await harness.Master.WriteAsync(
                harness.Internal(RequestType.Write),
                nodesToWrite.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results), Is.EqualTo(new StatusCode[]
                {
                    harness.C.WriteResult,
                    harness.A.WriteResult,
                    harness.B.WriteResult,
                    harness.C.WriteResult
                }));
                Assert.That(harness.A.Calls("Write"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.B.Calls("Write"), Is.EqualTo(new[] { new[] { 2 } }));
                Assert.That(harness.C.Calls("Write"), Is.EqualTo(new[] { new[] { 0, 3 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        [Test]
        public async Task CallOfInterleavedOwnersReturnsEveryResultAtItsRequestIndexAsync()
        {
            using var harness = new Harness();
            CallMethodRequest[] methodsToCall =
            [
                harness.Call(harness.A, "a1"),
                harness.Call(harness.B, "b1"),
                harness.Call(harness.A, "a2")
            ];

            (ArrayOf<CallMethodResult> results, _) = await harness.Master.CallAsync(
                harness.Internal(RequestType.Call),
                methodsToCall.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    Items(results).Select(r => Text(r.OutputArguments[0])),
                    Is.EqualTo(new[] { "A/a1", "B/b1", "A/a2" }));
                Assert.That(Items(results).Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(harness.A.Calls("Call"), Is.EqualTo(new[] { new[] { 0, 2 } }));
                Assert.That(harness.B.Calls("Call"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.C.Calls("Call"), Is.Empty);
                harness.AssertOwnOperationsOnly();
            });
        }

        [Test]
        public async Task LaterMethodCancellingTheRequestAbortsStagedResultsAsync([Values] bool timedOut)
        {
            StatusCode status = timedOut ? StatusCodes.BadTimeout : StatusCodes.BadRequestCancelledByClient;
            using var harness = new Harness();
            using var lifetime = new RequestLifetime();
            using var context = new OperationContext(new RequestHeader(), null, RequestType.Call, lifetime);
            var outcomes = new List<bool>();
            harness.A.AfterCall = operation =>
            {
                if (operation.Index == 0)
                {
                    operation.DeferCompletion(outcomes.Add);
                }
                else
                {
                    Assert.That(outcomes, Is.Empty);
                    Assert.That(lifetime.TryCancel(status), Is.True);
                }
            };

            ServiceResultException failure = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await harness.Master.CallAsync(context,
                    [harness.Call(harness.A, "staged"), harness.Call(harness.A, "cancel")],
                    lifetime.CancellationToken).ConfigureAwait(false));

            Assert.That(failure.StatusCode, Is.EqualTo(status));
            Assert.That(outcomes, Is.EqualTo(new[] { false }));
        }

        [TestCase("success")]
        [TestCase("overflow")]
        [TestCase("cancel")]
        public async Task ThrowingCompletionsPreserveCallOutcomeAndNotifyEveryOwnerAsync(string outcome)
        {
            using var logs = new RecordingLoggerProvider();
            using ILoggerFactory loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs));
            using var harness = new Harness(loggerFactory);
            using var lifetime = new RequestLifetime();
            using var context = new OperationContext(new RequestHeader(), null, RequestType.Call, lifetime);
            context.Execution.StartResponseBudget(512);
            var notifications = new List<(int Index, bool Accepted)>();
            harness.A.AfterCall = operation =>
            {
                int index = operation.Index;
                operation.DeferCompletion(accepted =>
                {
                    notifications.Add((index, accepted));
                    if (index != 1)
                    {
                        throw new InvalidOperationException("Dependent callback failed.");
                    }
                });
                if (index == 2 && outcome == "cancel")
                {
                    Assert.That(lifetime.TryCancel(StatusCodes.BadRequestCancelledByClient), Is.True);
                }
            };
            ArrayOf<CallMethodRequest> calls =
            [
                harness.Call(harness.A, "first"),
                harness.Call(harness.A, "second"),
                harness.Call(harness.A, outcome == "overflow" ? new string('x', 1024) : "third")
            ];
            bool success = outcome == "success";
            if (success)
            {
                (ArrayOf<CallMethodResult> results, _) = await harness.Master.CallAsync(context, calls)
                    .ConfigureAwait(false);
                Assert.That(Items(results).Select(r => Text(r.OutputArguments[0])),
                    Is.EqualTo(new[] { "A/first", "A/second", "A/third" }));
            }
            else
            {
                ServiceResultException failure = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await harness.Master.CallAsync(context, calls).ConfigureAwait(false));
                Assert.That(failure.StatusCode, Is.EqualTo(outcome == "overflow"
                    ? StatusCodes.BadResponseTooLarge : StatusCodes.BadRequestCancelledByClient));
            }
            Assert.That(notifications, Is.EqualTo(new[] { (0, success), (1, success), (2, success) }));
            RecordedLogRecord[] failures = logs.Records
                .Where(record => record.EventId.Name == "CallResultCompletionFailed").ToArray();
            Assert.That(failures.Select(record => record.Properties["Index"]), Is.EqualTo(new[] { 0, 2 }));
            Assert.That(failures.Select(record => record.Properties["Accepted"]), Is.All.EqualTo(success));
        }

        [Test]
        public async Task HistoryReadOfInterleavedOwnersReturnsEveryResultAtItsRequestIndexAsync()
        {
            using var harness = new Harness();
            HistoryReadValueId[] nodesToRead =
            [
                harness.HistoryRead(harness.C, "c1"),
                harness.HistoryRead(harness.B, "b1"),
                harness.HistoryRead(harness.C, "c2"),
                harness.HistoryRead(harness.A, "a1")
            ];

            (ArrayOf<HistoryReadResult> results, _) = await harness.Master.HistoryReadAsync(
                harness.Client(RequestType.HistoryRead),
                new ExtensionObject(new ReadRawModifiedDetails { NumValuesPerNode = 1 }),
                TimestampsToReturn.Source,
                false,
                nodesToRead.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(
                    Items(results).Select(HistoryValue),
                    Is.EqualTo(new[] { "C/c1", "B/b1", "C/c2", "A/a1" }));
                Assert.That(harness.A.Calls("HistoryRead"), Is.EqualTo(new[] { new[] { 3 } }));
                Assert.That(harness.B.Calls("HistoryRead"), Is.EqualTo(new[] { new[] { 1 } }));
                Assert.That(harness.C.Calls("HistoryRead"), Is.EqualTo(new[] { new[] { 0, 2 } }));
                harness.AssertOwnOperationsOnly();
            });
        }

        /// <summary>
        /// A Server shall ignore the data encoding (Part 4 5.11.3.2 and 7.28), so no node manager
        /// receives one, and the caller's array of the Read keeps its own.
        /// </summary>
        [Test]
        public async Task OwnersNeverReceiveADataEncodingAsync()
        {
            using var harness = new Harness();
            var encoding = new QualifiedName("Modbus", 250);
            ReadValueId encoded = harness.Read(harness.A, "a1");
            encoded.DataEncoding = encoding;
            ReadValueId[] nodesToRead = [harness.Read(harness.A, "a2"), encoded];
            HistoryReadValueId historyRead = harness.HistoryRead(harness.A, "a1");
            historyRead.DataEncoding = encoding;
            MonitoredItemCreateRequest create = harness.Create(harness.A, "a1");
            create.ItemToMonitor = encoded;

            (ArrayOf<DataValue> values, _) = await harness.Master.ReadAsync(
                harness.Internal(RequestType.Read),
                0,
                TimestampsToReturn.Neither,
                nodesToRead.ToArrayOf()).ConfigureAwait(false);
            (ArrayOf<HistoryReadResult> history, _) = await harness.Master.HistoryReadAsync(
                harness.Client(RequestType.HistoryRead),
                new ExtensionObject(new ReadRawModifiedDetails { NumValuesPerNode = 1 }),
                TimestampsToReturn.Source,
                false,
                new[] { historyRead }.ToArrayOf()).ConfigureAwait(false);
            var errors = new ServiceResult[1];
            await harness.Master.CreateMonitoredItemsAsync(
                harness.Internal(RequestType.CreateMonitoredItems),
                1,
                1000,
                TimestampsToReturn.Both,
                new[] { create }.ToArrayOf(),
                errors,
                new MonitoringFilterResult[1],
                new IMonitoredItem[1],
                false).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Values(values), Is.EqualTo(new[] { "A/a2", "A/a1" }));
                Assert.That(history[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
                Assert.That(harness.A.DataEncodings, Has.Count.EqualTo(4));
                Assert.That(harness.A.DataEncodings.All(received => received.IsNull), Is.True);
                Assert.That(nodesToRead[1].DataEncoding, Is.EqualTo(encoding));
            });
        }

        /// <summary>
        /// The data encoding of a monitored item that an older version stored is dropped.
        /// </summary>
        [Test]
        public async Task RestoredMonitoredItemLosesItsDataEncodingAsync()
        {
            using var harness = new Harness();
            var stored = new StoredMonitoredItem
            {
                SubscriptionId = 1,
                Id = 41,
                TypeMask = MonitoredItemTypeMask.DataChange,
                NodeId = harness.A.Node("a1"),
                AttributeId = Attributes.Value,
                TimestampsToReturn = TimestampsToReturn.Both,
                MonitoringMode = MonitoringMode.Disabled,
                SamplingInterval = 1000,
                SourceSamplingInterval = 1000,
                QueueSize = 1,
                DiscardOldest = true,
                Encoding = new QualifiedName("Default XML"),
                LastValue = new DataValue(new Variant(1), StatusCodes.Good),
                LastError = ServiceResult.Good
            };
            var restored = new IMonitoredItem[1];
            harness.SetStarting();

            await harness.Master.RestoreMonitoredItemsAsync(
                new IStoredMonitoredItem[] { stored }, restored, new UserIdentity()).ConfigureAwait(false);

            using IMonitoredItem item = restored[0];
            Assert.That(item.DataChangeItem!.DataEncoding.IsNull, Is.True);
        }

        [Test]
        public async Task HistoryReadProcessedWithAnAggregateListMismatchCallsNoOwnerAsync()
        {
            using var harness = new Harness();
            var details = new ReadProcessedDetails
            {
                StartTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                EndTime = new DateTime(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc),
                ProcessingInterval = 1000,
                AggregateType = [ObjectIds.AggregateFunction_Average, ObjectIds.AggregateFunction_Count]
            };

            // the aggregates are indexed by the request: one node with two aggregates.
            ServiceResultException? exception = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await harness.Master.HistoryReadAsync(
                    harness.Client(RequestType.HistoryRead),
                    new ExtensionObject(details),
                    TimestampsToReturn.Source,
                    false,
                    new[] { harness.HistoryRead(harness.A, "a1") }.ToArrayOf()).ConfigureAwait(false)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(exception!.StatusCode, Is.EqualTo(StatusCodes.BadAggregateListMismatch));
                Assert.That(harness.A.Calls("HistoryRead"), Is.Empty);
            });
        }

        [Test]
        public async Task ConditionMethodsOnTheConditionTypeAreBadNodeIdInvalidAsync()
        {
            using var harness = new Harness();
            CallMethodRequest[] methodsToCall =
            [
                ConditionTypeCall(MethodIds.AcknowledgeableConditionType_Acknowledge),
                harness.Call(harness.A, "a1"),
                ConditionTypeCall(MethodIds.AcknowledgeableConditionType_Confirm),
                ConditionTypeCall(MethodIds.ConditionType_AddComment)
            ];

            (ArrayOf<CallMethodResult> results, _) = await harness.Master.CallAsync(
                harness.Client(RequestType.Call),
                methodsToCall.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid), "Acknowledge");
                Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(results[2].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid), "Confirm");
                Assert.That(results[3].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid), "AddComment");
                Assert.That(harness.A.Calls("Call"), Is.EqualTo(new[] { new[] { 1 } }));
            });

            static CallMethodRequest ConditionTypeCall(NodeId methodId)
            {
                return new CallMethodRequest
                {
                    ObjectId = ObjectTypeIds.ConditionType,
                    MethodId = methodId,
                    InputArguments = [new Variant(new ByteString(new byte[] { 1 })), new Variant(new LocalizedText("c"))]
                };
            }
        }

        [Test]
        public async Task OwnersOfOneRequestRunConcurrentlyAsync()
        {
            using var harness = new Harness();

            // each owner waits until the other one has entered its read: a dispatcher that
            // called them one after another would never complete the request.
            var entered = 0;
            var both = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task BarrierAsync()
            {
                if (Interlocked.Increment(ref entered) == 2)
                {
                    both.TrySetResult(true);
                }
                await both.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            harness.A.BeforeService = BarrierAsync;
            harness.B.BeforeService = BarrierAsync;

            (ArrayOf<DataValue> values, _) = await harness.Master.ReadAsync(
                harness.Internal(RequestType.Read),
                0,
                TimestampsToReturn.Neither,
                new[] { harness.Read(harness.A, "a1"), harness.Read(harness.B, "b1") }.ToArrayOf())
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(60))
                .ConfigureAwait(false);

            Assert.That(Values(values), Is.EqualTo(new[] { "A/a1", "B/b1" }));
            Assert.That(both.Task.IsCompleted, Is.True);
        }

        [Test]
        public async Task UnknownNodesAndOperationsLeftAloneAreBadNodeIdUnknownAsync()
        {
            using var harness = new Harness();
            ReadValueId[] nodesToRead =
            [
                harness.Read(harness.A, "a1"),
                harness.Read(harness.A, Harness.Unknown),
                harness.Read(harness.B, Harness.LeftAlone),
                new ReadValueId { NodeId = new NodeId("nowhere", 250), AttributeId = Attributes.Value },
                harness.Read(harness.B, "b1")
            ];

            (ArrayOf<DataValue> values, _) = await harness.Master.ReadAsync(
                harness.Internal(RequestType.Read),
                0,
                TimestampsToReturn.Neither,
                nodesToRead.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(values[1].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown), "not resolved");
                Assert.That(values[2].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown), "left alone");
                Assert.That(values[3].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown), "no node manager");
                Assert.That(values[4].StatusCode, Is.EqualTo(StatusCodes.Good));

                // the unresolved node never reaches a node manager.
                Assert.That(harness.A.Calls("Read"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls("Read"), Is.EqualTo(new[] { new[] { 2, 4 } }));
                Assert.That(harness.C.Calls("Read"), Is.Empty);
            });

            (ArrayOf<StatusCode> results, _) = await harness.Master.WriteAsync(
                harness.Internal(RequestType.Write),
                new[] { harness.Write(harness.C, Harness.LeftAlone), harness.Write(harness.C, Harness.Unknown) }
                    .ToArrayOf()).ConfigureAwait(false);
            Assert.That(Items(results), Is.All.EqualTo((StatusCode)StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task PermissionDeniedOperationsNeverReachTheOwnerAsync()
        {
            using var harness = new Harness();
            ReadValueId[] nodesToRead =
            [
                harness.Read(harness.A, "a1"),
                harness.Read(harness.A, Harness.Denied),
                harness.Read(harness.B, Harness.Denied),
                harness.Read(harness.B, "b1")
            ];

            (ArrayOf<DataValue> values, _) = await harness.Master.ReadAsync(
                harness.Client(RequestType.Read),
                0,
                TimestampsToReturn.Neither,
                nodesToRead.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Values(values)[0], Is.EqualTo("A/a1"));
                Assert.That(values[1].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(values[2].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(Values(values)[3], Is.EqualTo("B/b1"));
                Assert.That(harness.A.Calls("Read"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls("Read"), Is.EqualTo(new[] { new[] { 3 } }));
            });

            // an internal call without session, identity or channel is not checked.
            (values, _) = await harness.Master.ReadAsync(
                harness.Internal(RequestType.Read),
                0,
                TimestampsToReturn.Neither,
                new[] { harness.Read(harness.A, Harness.Denied) }.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Values(values)[0], Is.EqualTo("A/" + Harness.Denied));
                Assert.That(harness.A.Calls("Read").Last(), Is.EqualTo(new[] { 0 }));
            });
        }

        [Test]
        public async Task SingleOwnerReceivesTheWholeRequestInOneSliceAsync()
        {
            using var harness = new Harness();
            ReadValueId[] nodesToRead =
            [
                harness.Read(harness.B, "b4"),
                harness.Read(harness.B, "b1"),
                harness.Read(harness.B, "b3"),
                harness.Read(harness.B, "b2")
            ];

            (ArrayOf<DataValue> values, _) = await harness.Master.ReadAsync(
                harness.Internal(RequestType.Read),
                0,
                TimestampsToReturn.Neither,
                nodesToRead.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Values(values), Is.EqualTo(new[] { "B/b4", "B/b1", "B/b3", "B/b2" }));
                Assert.That(harness.B.Calls("Read"), Is.EqualTo(new[] { new[] { 0, 1, 2, 3 } }));
                Assert.That(harness.A.Calls("Read"), Is.Empty);
                Assert.That(harness.C.Calls("Read"), Is.Empty);
            });
        }

        [Test]
        public async Task ThrowingOwnerLetsTheOthersFinishThenFaultsTheReadAsync()
        {
            using var harness = new Harness();
            var failure = new InvalidOperationException("owner failure");
            harness.B.Failure = failure;
            harness.A.BeforeService = () => Task.Delay(50);

            Exception? thrown = null;
            try
            {
                await harness.Master.ReadAsync(
                    harness.Internal(RequestType.Read),
                    0,
                    TimestampsToReturn.Neither,
                    new[] { harness.Read(harness.A, "a1"), harness.Read(harness.B, "b1") }.ToArrayOf())
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                thrown = e;
            }

            Assert.Multiple(() =>
            {
                Assert.That(thrown, Is.Not.Null);
                Assert.That(harness.A.Completed("Read"), Is.EqualTo(1), "the other owner finished");
            });
        }

        [Test]
        public async Task ThrowingOwnerLetsTheOthersFinishThenFaultsTheWriteAsync()
        {
            using var harness = new Harness();
            harness.A.Failure = new InvalidOperationException("owner failure");
            harness.C.BeforeService = () => Task.Delay(50);

            Exception? thrown = null;
            try
            {
                await harness.Master.WriteAsync(
                    harness.Internal(RequestType.Write),
                    new[] { harness.Write(harness.A, "a1"), harness.Write(harness.C, "c1") }.ToArrayOf())
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                thrown = e;
            }

            Assert.Multiple(() =>
            {
                Assert.That(thrown, Is.Not.Null);
                Assert.That(harness.C.Completed("Write"), Is.EqualTo(1), "the other owner finished");
            });
        }

        [Test]
        public async Task GoodAndBadCallsOfOneRequestKeepTheirResultsAsync()
        {
            using var harness = new Harness();
            CallMethodRequest noMethod = harness.Call(harness.A, "a2");
            noMethod.MethodId = NodeId.Null;
            CallMethodRequest[] methodsToCall =
            [
                harness.Call(harness.A, "a1"),
                harness.Call(harness.A, Harness.Denied),
                harness.Call(harness.B, Harness.LeftAlone),
                harness.Call(harness.B, Harness.Unknown),
                noMethod,
                harness.Call(harness.B, "b1")
            ];
            StatusCode[] expected =
            [
                StatusCodes.Good,
                StatusCodes.BadUserAccessDenied,
                StatusCodes.BadNodeIdUnknown,
                StatusCodes.BadNodeIdUnknown,
                StatusCodes.BadMethodInvalid,
                StatusCodes.Good
            ];

            (ArrayOf<CallMethodResult> results, ArrayOf<DiagnosticInfo> diagnostics) =
                await harness.Master.CallAsync(
                    harness.Client(RequestType.Call, DiagnosticsMasks.OperationSymbolicId),
                    methodsToCall.ToArrayOf()).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(Items(results).Select(r => r.StatusCode), Is.EqualTo(expected));
                Assert.That(Text(results[0].OutputArguments[0]), Is.EqualTo("A/a1"));
                Assert.That(Text(results[5].OutputArguments[0]), Is.EqualTo("B/b1"));
                Assert.That(
                    Items(diagnostics).Select(d => d == null),
                    Is.EqualTo(expected.Select(e => e == StatusCodes.Good)));
                Assert.That(harness.A.Calls("Call"), Is.EqualTo(new[] { new[] { 0 } }));
                Assert.That(harness.B.Calls("Call"), Is.EqualTo(new[] { new[] { 2, 5 } }));
            });

            // each call alone, without the permission cache of the request, has the same result.
            for (int ii = 0; ii < methodsToCall.Length; ii++)
            {
                (results, diagnostics) = await harness.Master.CallAsync(
                    harness.Client(RequestType.Call),
                    new[] { methodsToCall[ii] }.ToArrayOf()).ConfigureAwait(false);

                Assert.That(results.Count, Is.EqualTo(1));
                Assert.That(results[0].StatusCode, Is.EqualTo(expected[ii]), "call " + ii);
                Assert.That(diagnostics.Count, Is.Zero, "no diagnostics were requested");
            }
        }

        [Test]
        public async Task SingleOperationPassesAPermissionCacheToTheOwnerAsync()
        {
            using var harness = new Harness();

            (ArrayOf<CallMethodResult> results, _) = await harness.Master.CallAsync(
                harness.Client(RequestType.Call),
                new[] { harness.Call(harness.A, "a1") }.ToArrayOf()).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(harness.A.PermissionCaches, Is.Not.Empty.And.All.Not.Null, "Call");

            harness.A.PermissionCaches.Clear();
            (ArrayOf<DataValue> values, _) = await harness.Master.ReadAsync(
                harness.Client(RequestType.Read),
                0,
                TimestampsToReturn.Both,
                new[] { harness.Read(harness.A, "a1") }.ToArrayOf()).ConfigureAwait(false);
            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(harness.A.PermissionCaches, Is.Not.Empty.And.All.Not.Null, "Read");
        }

        [Test]
        public async Task ThrowingOwnerFaultsTheCallAndLeavesNothingToTheNextOneAsync()
        {
            using var harness = new Harness();
            harness.B.Failure = new InvalidOperationException("owner failure");
            harness.A.BeforeService = () => Task.Delay(50);

            Exception? thrown = null;
            try
            {
                await harness.Master.CallAsync(
                    harness.Internal(RequestType.Call),
                    new[] { harness.Call(harness.A, "a1"), harness.Call(harness.B, "b1") }.ToArrayOf())
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                thrown = e;
            }

            Assert.That(thrown, Is.Not.Null);
            Assert.That(harness.A.Completed("Call"), Is.EqualTo(1), "the other owner finished");

            harness.B.Failure = null;
            (ArrayOf<CallMethodResult> results, _) = await harness.Master.CallAsync(
                harness.Internal(RequestType.Call),
                new[] { harness.Call(harness.B, Harness.LeftAlone), harness.Call(harness.B, "b2") }.ToArrayOf())
                .ConfigureAwait(false);

            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            Assert.That(results[0].OutputArguments.Count, Is.Zero);
            Assert.That(Text(results[1].OutputArguments[0]), Is.EqualTo("B/b2"));
        }

        [Test]
        public async Task ThrowingOwnerFailsOnlyItsOwnMonitoredItemsAsync()
        {
            using var harness = new Harness();
            harness.B.Failure = new InvalidOperationException("owner failure");
            harness.A.BeforeService = () => Task.Delay(50);
            MonitoredItemCreateRequest[] itemsToCreate =
            [
                harness.Create(harness.B, "b1"),
                harness.Create(harness.A, "a1"),
                harness.Create(harness.B, "b2"),
                harness.Create(harness.A, "a2")
            ];
            var errors = new ServiceResult[itemsToCreate.Length];
            var filterResults = new MonitoringFilterResult[itemsToCreate.Length];
            var monitoredItems = new IMonitoredItem[itemsToCreate.Length];

            await harness.Master.CreateMonitoredItemsAsync(
                harness.Internal(RequestType.CreateMonitoredItems),
                1,
                1000,
                TimestampsToReturn.Both,
                itemsToCreate.ToArrayOf(),
                errors,
                filterResults,
                monitoredItems,
                false).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(errors[2].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
                Assert.That(monitoredItems[0], Is.Null);
                Assert.That(monitoredItems[2], Is.Null);
                Assert.That(ServiceResult.IsGood(errors[1]), Is.True);
                Assert.That(ServiceResult.IsGood(errors[3]), Is.True);
                Assert.That(monitoredItems[1].NodeManager, Is.SameAs(harness.A.Object));
                Assert.That(monitoredItems[3].NodeManager, Is.SameAs(harness.A.Object));
                Assert.That(harness.A.Calls("CreateMonitoredItems"), Is.EqualTo(new[] { new[] { 1, 3 } }));
                Assert.That(harness.A.Completed("CreateMonitoredItems"), Is.EqualTo(1));
                harness.AssertOwnOperationsOnly();
            });
        }

        private static string[] Values(ArrayOf<DataValue> values)
        {
            return Items(values).Select(v => v.WrappedValue.TryGetValue(out string s) ? s : v.StatusCode.ToString())
                .ToArray();
        }

        private static T[] Items<T>(ArrayOf<T> values)
        {
            return values.ToArray() ?? [];
        }

        private static string Text(Variant value)
        {
            return value.TryGetValue(out string text) ? text : string.Empty;
        }

        private static string HistoryValue(HistoryReadResult result)
        {
            return result.HistoryData.TryGetValue(out HistoryData? data)
                ? Text(data.DataValues[0].WrappedValue)
                : string.Empty;
        }

        /// <summary>
        /// A master node manager with three fake node managers, each owning the nodes of its
        /// namespace.
        /// </summary>
        private sealed class Harness : IDisposable
        {
            public const string Unknown = "unknown";
            public const string LeftAlone = "left-alone";
            public const string Denied = "denied";

            public Harness(ILoggerFactory? loggerFactory = null)
            {
                m_server = DeterministicServerMock.Create(out m_queues);
                if (loggerFactory is not null)
                {
                    Mock.Get(m_server.Object.Telemetry).SetupGet(value => value.LoggerFactory).Returns(loggerFactory);
                }
                A = new FakeOwner("A", "urn:route-once:a", StatusCodes.Good);
                B = new FakeOwner("B", "urn:route-once:b", StatusCodes.GoodClamped);
                C = new FakeOwner("C", "urn:route-once:c", StatusCodes.GoodLocalOverride);
                Master = DeterministicServerMock.CreateMasterNodeManager(
                    m_server, new[] { A.Object, B.Object, C.Object }.ToArrayOf());
                NamespaceTable namespaces = m_server.Object.NamespaceUris;
                foreach (FakeOwner owner in new[] { A, B, C })
                {
                    owner.NamespaceIndex = (ushort)namespaces.GetIndex(owner.NamespaceUri);
                    Assert.That(owner.NamespaceIndex, Is.GreaterThan(0));
                }

                var identity = new Mock<IUserIdentity>();
                identity.SetupGet(i => i.GrantedRoleIds).Returns(new[] { FakeOwner.Role }.ToArrayOf());
                m_session.SetupGet(s => s.Id).Returns(new NodeId("RouteOnceSession", 0));
                m_session.SetupGet(s => s.EffectiveIdentity).Returns(identity.Object);
                m_session.SetupGet(s => s.PreferredLocales).Returns([]);
                m_session.SetupGet(s => s.ContinuationPoints)
                    .Returns(new SessionContinuationPoints(() => new NodeId(99, 1), 10, 10, null));
            }

            public FakeOwner A { get; }

            public FakeOwner B { get; }

            public FakeOwner C { get; }

            public MasterNodeManager Master { get; }

            /// <summary>
            /// Reports the server as not running yet, as it is while subscriptions are restored.
            /// </summary>
            public void SetStarting()
            {
                m_server.SetupGet(s => s.IsRunning).Returns(false);
            }

            public OperationContext Internal(RequestType requestType)
            {
                return Track(new OperationContext(new RequestHeader(), null, requestType, RequestLifetime.None));
            }

            public OperationContext Client(
                RequestType requestType,
                DiagnosticsMasks diagnostics = DiagnosticsMasks.None)
            {
                var endpoint = new EndpointDescription
                {
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = SecurityPolicies.Basic256Sha256,
                    TransportProfileUri = Profiles.UaTcpTransport
                };
                return Track(new OperationContext(
                    new RequestHeader { ReturnDiagnostics = (uint)diagnostics },
                    new SecureChannelContext("RouteOnceChannel", endpoint, RequestEncoding.Binary),
                    requestType,
                    RequestLifetime.None,
                    m_session.Object));
            }

            public ReadValueId Read(FakeOwner owner, string name)
            {
                return new ReadValueId { NodeId = owner.Node(name), AttributeId = Attributes.Value };
            }

            public WriteValue Write(FakeOwner owner, string name)
            {
                return new WriteValue
                {
                    NodeId = owner.Node(name),
                    AttributeId = Attributes.Value,
                    Value = new DataValue(new Variant(1))
                };
            }

            public CallMethodRequest Call(FakeOwner owner, string name)
            {
                return new CallMethodRequest
                {
                    ObjectId = owner.Node(name),
                    MethodId = owner.Node(name + "-method"),
                    InputArguments = []
                };
            }

            public HistoryReadValueId HistoryRead(FakeOwner owner, string name)
            {
                return new HistoryReadValueId { NodeId = owner.Node(name) };
            }

            public MonitoredItemCreateRequest Create(FakeOwner owner, string name)
            {
                return new MonitoredItemCreateRequest
                {
                    ItemToMonitor = Read(owner, name),
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = 1,
                        SamplingInterval = 1000,
                        QueueSize = 1,
                        DiscardOldest = true
                    }
                };
            }

            public void AssertOwnOperationsOnly()
            {
                foreach (FakeOwner owner in new[] { A, B, C })
                {
                    Assert.That(owner.ForeignOperations, Is.Zero, owner.Tag + " saw another owner's operation");
                }
            }

            public void Dispose()
            {
                foreach (OperationContext context in m_contexts)
                {
                    context.Dispose();
                }
                Master.Dispose();
                m_queues.Dispose();
            }

            private OperationContext Track(OperationContext context)
            {
                m_contexts.Add(context);
                return context;
            }

            private readonly Mock<IServerInternal> m_server;
            private readonly MonitoredItemQueueFactory m_queues;
            private readonly Mock<ISession> m_session = new();
            private readonly List<OperationContext> m_contexts = [];
        }

        /// <summary>
        /// A node manager that owns every node of its namespace except <see cref="Harness.Unknown"/>,
        /// answers every operation except <see cref="Harness.LeftAlone"/> with its tag, and
        /// records the request indexes of the operations of every call.
        /// </summary>
        private sealed class FakeOwner
        {
            public static readonly NodeId Role = ObjectIds.WellKnownRole_Operator;

            public List<Dictionary<NodeId, Variant[]>?> PermissionCaches { get; } = [];

            public FakeOwner(string tag, string namespaceUri, StatusCode writeResult)
            {
                Tag = tag;
                NamespaceUri = namespaceUri;
                WriteResult = writeResult;
                m_mock.SetupGet(m => m.NamespaceUris).Returns([namespaceUri]);
                m_mock.Setup(m => m.GetManagerHandleAsync(It.IsAny<NodeId>(), It.IsAny<CancellationToken>()))
                    .Returns((NodeId nodeId, CancellationToken _) => new ValueTask<NodeHandle?>(
                        nodeId.NamespaceIndex == NamespaceIndex && !Name(nodeId).Equals(Harness.Unknown, StringComparison.Ordinal)
                            ? new NodeHandle { NodeId = nodeId }
                            : null));
                m_mock.Setup(m => m.GetPermissionMetadataAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<NodeHandle>(),
                        It.IsAny<BrowseResultMask>(),
                        It.IsAny<Dictionary<NodeId, Variant[]>>(),
                        It.IsAny<bool>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, NodeHandle handle, BrowseResultMask _, Dictionary<NodeId, Variant[]> cache,
                        bool _, CancellationToken _) =>
                    {
                        PermissionCaches.Add(cache);
                        return new ValueTask<NodeMetadata?>(Metadata(handle.NodeId));
                    });
                m_mock.Setup(m => m.GetNodeMetadataAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<NodeHandle>(),
                        It.IsAny<BrowseResultMask>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, NodeHandle handle, BrowseResultMask _, CancellationToken _) =>
                        new ValueTask<NodeMetadata?>(Metadata(handle.NodeId)));
                m_mock.Setup(m => m.ReadAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<double>(),
                        It.IsAny<ReadOnlyMemory<ReadOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, double _, ReadOnlyMemory<ReadOperation> operations,
                        CancellationToken _) => new ValueTask(ReadAsync(operations)));
                m_mock.Setup(m => m.WriteAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<WriteOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, ReadOnlyMemory<WriteOperation> operations, CancellationToken _) =>
                        new ValueTask(WriteAsync(operations)));
                m_mock.Setup(m => m.FindMethodStateAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<CallMethodRequest>(),
                        It.IsAny<NodeHandle?>(),
                        It.IsAny<NodeState?>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, CallMethodRequest request, NodeHandle? _, NodeState? _,
                        CancellationToken _) => new ValueTask<MethodState?>(
                            new MethodState(null) { NodeId = request.MethodId }));
                m_mock.Setup(m => m.CallAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<ReadOnlyMemory<CallOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, ReadOnlyMemory<CallOperation> operations, CancellationToken _) =>
                        new ValueTask(CallAsync(operations)));
                m_mock.Setup(m => m.HistoryReadAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<HistoryReadDetails>(),
                        It.IsAny<TimestampsToReturn>(),
                        It.IsAny<bool>(),
                        It.IsAny<ReadOnlyMemory<HistoryReadOperation>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, HistoryReadDetails _, TimestampsToReturn _, bool _,
                        ReadOnlyMemory<HistoryReadOperation> operations, CancellationToken _) =>
                        new ValueTask(HistoryReadAsync(operations)));
                m_mock.Setup(m => m.CreateMonitoredItemsAsync(
                        It.IsAny<OperationContext>(),
                        It.IsAny<uint>(),
                        It.IsAny<double>(),
                        It.IsAny<TimestampsToReturn>(),
                        It.IsAny<ReadOnlyMemory<MonitoredItemCreateOperation>>(),
                        It.IsAny<bool>(),
                        It.IsAny<MonitoredItemIdFactory>(),
                        It.IsAny<CancellationToken>()))
                    .Returns((OperationContext _, uint _, double _, TimestampsToReturn _,
                        ReadOnlyMemory<MonitoredItemCreateOperation> operations, bool _, MonitoredItemIdFactory _,
                        CancellationToken _) => new ValueTask(CreateAsync(operations)));
            }

            public string Tag { get; }

            public string NamespaceUri { get; }

            public StatusCode WriteResult { get; }

            public ushort NamespaceIndex { get; set; }

            public IAsyncNodeManager Object => m_mock.Object;

            public Func<Task>? BeforeService { get; set; }

            public Action<CallOperation>? AfterCall { get; set; }

            public Exception? Failure { get; set; }

            public int ForeignOperations => Volatile.Read(ref m_foreignOperations);

            /// <summary>
            /// The data encodings of the received Read, HistoryRead and CreateMonitoredItems operations.
            /// </summary>
            public ConcurrentQueue<QualifiedName> DataEncodings { get; } = new();

            public NodeId Node(string name)
            {
                return new NodeId(name, NamespaceIndex);
            }

            public int[][] Calls(string service)
            {
                return m_calls.Where(call => call.Service == service).Select(call => call.Indexes).ToArray();
            }

            public int Completed(string service)
            {
                return m_completed.Count(completed => completed == service);
            }

            private static string Name(NodeId nodeId)
            {
                return nodeId.TryGetValue(out string name) ? name : string.Empty;
            }

            private static NodeMetadata? Metadata(NodeId nodeId)
            {
                PermissionType permissions = Name(nodeId).Equals(Harness.Denied, StringComparison.Ordinal)
                    ? PermissionType.Browse
                    : PermissionType.Browse |
                        PermissionType.Read |
                        PermissionType.Write |
                        PermissionType.ReadHistory |
                        PermissionType.Call;
                return new NodeMetadata(new NodeHandle { NodeId = nodeId }, nodeId)
                {
                    NodeClass = NodeClass.Variable,
                    AccessLevel = (byte)(AccessLevels.CurrentReadOrWrite | AccessLevels.HistoryRead),
                    RolePermissions =
                    [
                        new RolePermissionType { RoleId = Role, Permissions = (uint)permissions }
                    ]
                };
            }

            private async Task EnterAsync(string service, int[] indexes, IEnumerable<NodeId> nodeIds)
            {
                m_calls.Enqueue((service, indexes));
                foreach (NodeId nodeId in nodeIds)
                {
                    if (nodeId.NamespaceIndex != NamespaceIndex)
                    {
                        Interlocked.Increment(ref m_foreignOperations);
                    }
                }
                if (BeforeService != null)
                {
                    await BeforeService().ConfigureAwait(false);
                }
                if (Failure != null)
                {
                    throw Failure;
                }
            }

            private async Task ReadAsync(ReadOnlyMemory<ReadOperation> operations)
            {
                ReadOperation[] items = operations.ToArray();
                await EnterAsync("Read", [.. items.Select(o => o.Index)], items.Select(o => o.Request.NodeId))
                    .ConfigureAwait(false);
                foreach (ReadOperation operation in items)
                {
                    DataEncodings.Enqueue(operation.Request.DataEncoding);
                    if (!IsLeftAlone(operation.Request.NodeId))
                    {
                        operation.SetResult(new DataValue(new Variant(Tag + "/" + Name(operation.Request.NodeId))));
                    }
                }
                m_completed.Enqueue("Read");
            }

            private async Task WriteAsync(ReadOnlyMemory<WriteOperation> operations)
            {
                WriteOperation[] items = operations.ToArray();
                await EnterAsync("Write", [.. items.Select(o => o.Index)], items.Select(o => o.Request.NodeId))
                    .ConfigureAwait(false);
                foreach (WriteOperation operation in items)
                {
                    if (!IsLeftAlone(operation.Request.NodeId))
                    {
                        operation.SetError(new ServiceResult(WriteResult));
                    }
                }
                m_completed.Enqueue("Write");
            }

            private async Task CallAsync(ReadOnlyMemory<CallOperation> operations)
            {
                CallOperation[] items = operations.ToArray();
                await EnterAsync("Call", [.. items.Select(o => o.Index)], items.Select(o => o.Request.ObjectId))
                    .ConfigureAwait(false);
                foreach (CallOperation operation in items)
                {
                    if (IsLeftAlone(operation.Request.ObjectId))
                    {
                        continue;
                    }
                    operation.SetResult(new CallMethodResult
                    {
                        StatusCode = StatusCodes.Good,
                        OutputArguments = [new Variant(Tag + "/" + Name(operation.Request.ObjectId))]
                    });
                    AfterCall?.Invoke(operation);
                }
                m_completed.Enqueue("Call");
            }

            private async Task HistoryReadAsync(ReadOnlyMemory<HistoryReadOperation> operations)
            {
                HistoryReadOperation[] items = operations.ToArray();
                await EnterAsync("HistoryRead", [.. items.Select(o => o.Index)], items.Select(o => o.Request.NodeId))
                    .ConfigureAwait(false);
                foreach (HistoryReadOperation operation in items)
                {
                    DataEncodings.Enqueue(operation.Request.DataEncoding);
                    var data = new HistoryData
                    {
                        DataValues = [new DataValue(new Variant(Tag + "/" + Name(operation.Request.NodeId)))]
                    };
                    operation.SetResult(new HistoryReadResult
                    {
                        StatusCode = StatusCodes.Good,
                        HistoryData = new ExtensionObject(data)
                    });
                }
                m_completed.Enqueue("HistoryRead");
            }

            private async Task CreateAsync(ReadOnlyMemory<MonitoredItemCreateOperation> operations)
            {
                MonitoredItemCreateOperation[] items = operations.ToArray();
                await EnterAsync(
                        "CreateMonitoredItems",
                        [.. items.Select(o => o.Index)],
                        items.Select(o => o.Request.ItemToMonitor.NodeId))
                    .ConfigureAwait(false);
                foreach (MonitoredItemCreateOperation operation in items)
                {
                    DataEncodings.Enqueue(operation.Request.ItemToMonitor.DataEncoding);
                    var item = new Mock<IMonitoredItem>();
                    item.SetupGet(i => i.NodeManager).Returns(m_mock.Object);
                    item.SetupGet(i => i.Id).Returns((uint)(operation.Index + 1));
                    item.SetupGet(i => i.MonitoredItemType).Returns(MonitoredItemTypeMask.DataChange);
                    operation.SetResult(item.Object);
                }
                m_completed.Enqueue("CreateMonitoredItems");
            }

            private static bool IsLeftAlone(NodeId nodeId)
            {
                return Name(nodeId).Equals(Harness.LeftAlone, StringComparison.Ordinal);
            }

            private readonly Mock<IAsyncNodeManager> m_mock = new();
            private readonly ConcurrentQueue<(string Service, int[] Indexes)> m_calls = new();
            private readonly ConcurrentQueue<string> m_completed = new();
            private int m_foreignOperations;
        }
    }
}
