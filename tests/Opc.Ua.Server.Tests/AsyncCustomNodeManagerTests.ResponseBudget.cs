// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Verifies the response byte budget of the Read, Call and Browse services: results are
    /// charged against the message size limit while they are built. The services start
    /// the budget with the message size limit of the server.
    /// </summary>
    public partial class AsyncCustomNodeManagerTests
    {
        /// <summary>
        /// A large default translation must not displace the short value selected for this session.
        /// </summary>
        [TestCase("de-DE", false)]
        [TestCase("en-US", true)]
        public async Task ReadResponseBudgetUsesPreferredTranslationOnceAsync(string locale, bool omit)
        {
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> requests, Counter reads) =
                await CreateReadDispatcherAsync(1, 1, optionalFirst: true).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                var translator = new Mock<ResourceManager>(m_configuration) { CallBase = true };
                using ResourceManager resources = translator.Object;
                resources.Add("optional", "de-DE", "kurz");
                m_mockServer.SetupGet(server => server.ResourceManager).Returns(resources);
                m_mockSession.SetupGet(session => session.PreferredLocales).Returns([locale]);
                (NodeHandle? handle, _) = await dispatcher.ResolveManagerHandleAsync(null, requests[0].NodeId)
                    .ConfigureAwait(false);
                var variable = (BaseVariableState)handle!.Node;
                variable.DataType = DataTypeIds.LocalizedText;
                variable.ValueRank = ValueRanks.Scalar;
                variable.Value = new LocalizedText("optional", "en-US", new string('x', 4096));
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(128);
                (ArrayOf<DataValue> values, _) = await dispatcher.ReadAsync(
                    context, 0, TimestampsToReturn.Neither, requests).ConfigureAwait(false);

                Assert.That(reads.Value, Is.EqualTo(1));
                translator.Verify(r => r.TranslateValue(It.IsAny<ArrayOf<string>>(), It.IsAny<Variant>()), Times.Once);
                Assert.That(values[0].StatusCode,
                    Is.EqualTo(omit ? StatusCodes.BadEncodingLimitsExceeded : StatusCodes.Good));
                Assert.That(values[0].WrappedValue.IsNull, Is.EqualTo(omit));
                if (!omit)
                {
                    Assert.That(values[0].WrappedValue.TryGetValue(out LocalizedText text), Is.True);
                    Assert.That(text.Locale, Is.EqualTo(locale));
                    Assert.That(text.Text, Is.EqualTo("kurz"));
                }
            }
        }

        /// <summary>
        /// Both services must select the representation with the actual response override,
        /// not an empty header or a second invocation of the override.
        /// </summary>
        [Test]
        public async Task ResponseBudgetUsesFinalReadAndCallHeadersAsync()
        {
            using var server = new StandardServerResponseStringTableTests.HookServer();
            server.AddResponseOverhead();
            (MasterNodeManager reader, ArrayOf<ReadValueId> requests, _) =
                await CreateReadDispatcherAsync(1, 512, optionalFirst: true).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                server.StartResponseBudget(context, new RequestHeader(), 4200);
                (ArrayOf<DataValue> values, _) = await reader.ReadAsync(
                    context, 0, TimestampsToReturn.Both, requests).ConfigureAwait(false);
                Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
                Assert.That(server.HeaderCalls, Is.EqualTo(1));
                Assert.That(context.Execution.GetResponseHeader(context)!.StringTable[0],
                    Is.EqualTo("Custom response"));
                Assert.That(server.HeaderCalls, Is.EqualTo(1));
            }
            (MasterNodeManager caller, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (caller.ConfigureAwait(false))
            {
                method.OnResponseBudgetFallback = _ => CallOutput([42u]).OutputArguments;
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                server.StartResponseBudget(context, new RequestHeader(), 4200);
                (ArrayOf<CallMethodResult> results, _) = await caller.CallAsync(context,
                    [new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId }])
                    .ConfigureAwait(false);
                Assert.That(results[0].OutputArguments, Is.EqualTo(CallOutput([42u]).OutputArguments));
                Assert.That(calls.Value, Is.EqualTo(1));
                Assert.That(server.HeaderCalls, Is.EqualTo(2));
            }
        }

        /// <summary>
        /// The original method executes once and the output fallback runs only on overflow.
        /// </summary>
        [TestCase(8192, false)]
        [TestCase(256, true)]
        public async Task CallUsesOptionalOutputOnlyWhenItFitsAsync(int budget, bool reduced)
        {
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                int projections = 0;
                method.OnResponseBudgetFallback = outputs =>
                {
                    projections++;
                    Assert.That(outputs.Count, Is.EqualTo(1));
                    return [Variant.From(ArrayOf.Wrapped(new uint[] { 42 }))];
                };
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(budget);
                (ArrayOf<CallMethodResult> results, _) = await dispatcher.CallAsync(
                    context,
                    [new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId }])
                    .ConfigureAwait(false);
                Assert.That(calls.Value, Is.EqualTo(1));
                Assert.That(projections, Is.EqualTo(reduced ? 1 : 0));
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(results[0].OutputArguments[0].TryGetValue(out ArrayOf<uint> output), Is.True);
                Assert.That(output.Count, Is.EqualTo(reduced ? 1 : 1024));
                Assert.That(output[0], Is.EqualTo(reduced ? 42u : 0u));
            }
        }

        /// <summary>
        /// A fallback that changes output arity or still exceeds the limit cannot turn a failed Call into success.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task CallRejectsAnUnusableResponseBudgetFallbackAsync(bool wrongArity)
        {
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                method.OnResponseBudgetFallback = outputs => wrongArity ? [] : outputs;
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(256);
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.CallAsync(context,
                        [new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId }])
                        .ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                Assert.That(calls.Value, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// A required value following an optional one must still be read if their combined size is too big.
        /// </summary>
        [TestCase(16384, false)]
        [TestCase(6000, true)]
        public async Task ReadOmitsOnlyOptionalValuesOnOverflowAsync(int budget, bool reduced)
        {
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> requests, Counter reads) =
                await CreateReadDispatcherAsync(2, 512, optionalFirst: true).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(budget);
                (ArrayOf<DataValue> values, _) = await dispatcher.ReadAsync(
                    context, 0, TimestampsToReturn.Both, requests).ConfigureAwait(false);
                Assert.That(reads.Value, Is.EqualTo(2));
                Assert.That(values[0].StatusCode,
                    Is.EqualTo(reduced ? StatusCodes.BadEncodingLimitsExceeded : StatusCodes.Good));
                Assert.That(values[0].WrappedValue.IsNull, Is.EqualTo(reduced));
                Assert.That(values[0].ServerTimestamp.IsNull, Is.False);
                Assert.That(values[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(values[1].WrappedValue.TryGetValue(out ArrayOf<double> array), Is.True);
                Assert.That(array.Count, Is.EqualTo(512));
            }
        }

        /// <summary>
        /// The size of an optional value is only measured for the binary encoding: a JSON
        /// response keeps the value, or fails when the values exceed the limit.
        /// </summary>
        [TestCase(16384, false)]
        [TestCase(1200, true)]
        public async Task JsonReadTreatsOptionalValuesAsRequiredAsync(int budget, bool tooLarge)
        {
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> requests, _) =
                await CreateReadDispatcherAsync(2, 512, optionalFirst: true).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                using OperationContext context = CreateContext(RequestEncoding.Json);
                context.Execution.StartResponseBudget(budget);
                if (tooLarge)
                {
                    ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await dispatcher.ReadAsync(context, 0, TimestampsToReturn.Both, requests)
                            .ConfigureAwait(false));
                    Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                    return;
                }
                (ArrayOf<DataValue> values, _) = await dispatcher.ReadAsync(
                    context, 0, TimestampsToReturn.Both, requests).ConfigureAwait(false);
                Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(values[0].WrappedValue.IsNull, Is.False);
                Assert.That(values[1].WrappedValue.IsNull, Is.False);
            }
        }

        /// <summary>
        /// The outputs of a method with a fallback count as required for a JSON response:
        /// the fallback does not run.
        /// </summary>
        [TestCase(8192, false)]
        [TestCase(256, true)]
        public async Task JsonCallDoesNotReduceOutputsAsync(int budget, bool tooLarge)
        {
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                int projections = 0;
                method.OnResponseBudgetFallback = outputs =>
                {
                    projections++;
                    return outputs;
                };
                ArrayOf<CallMethodRequest> requests =
                    [new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId }];
                using OperationContext context = CreateContext(RequestEncoding.Json);
                context.Execution.StartResponseBudget(budget);
                if (tooLarge)
                {
                    ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await dispatcher.CallAsync(context, requests).ConfigureAwait(false));
                    Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                }
                else
                {
                    (ArrayOf<CallMethodResult> results, _) = await dispatcher.CallAsync(context, requests)
                        .ConfigureAwait(false);
                    Assert.That(results[0].OutputArguments[0].TryGetValue(out ArrayOf<uint> output), Is.True);
                    Assert.That(output.Count, Is.EqualTo(1024));
                }
                Assert.That(calls.Value, Is.EqualTo(1));
                Assert.That(projections, Is.Zero);
            }
        }

        /// <summary>
        /// Dropping an optional value cannot hide overflow of the remaining required values.
        /// </summary>
        [Test]
        public async Task RequiredValuesStillEnforceReadBudgetAfterOmissionAsync()
        {
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> requests, Counter reads) =
                await CreateReadDispatcherAsync(2, 512, optionalFirst: true).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(512);
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.ReadAsync(context, 0, TimestampsToReturn.Both, requests)
                        .ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                Assert.That(reads.Value, Is.EqualTo(2));
            }
        }

        /// <summary>
        /// A Call whose outputs exceed the message size limit fails with
        /// BadResponseTooLarge once the limit is passed, without running the
        /// remaining operations or keeping their outputs.
        /// </summary>
        [TestCase(RequestEncoding.Binary, 4)]
        [TestCase(RequestEncoding.Json, 8)]
        [TestCase(RequestEncoding.Xml, 8)]
        public async Task CallStopsOnceTheOutputsExceedTheResponseSizeLimitAsync(
            RequestEncoding encoding, int expectedCalls)
        {
            const int maxMessageSize = 16 * 1024;
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                var requests = new CallMethodRequest[64];
                for (int ii = 0; ii < requests.Length; ii++)
                {
                    requests[ii] = new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId };
                }
                using OperationContext context = CreateContext(encoding);
                context.Execution.StartResponseBudget(maxMessageSize);

                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.CallAsync(context, requests).ConfigureAwait(false));

                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                // each output is 4 KiB in the binary encoding: the fourth passes the 16 KiB
                // limit. The JSON encoding of its 1024 zeros is at least 2 KiB.
                Assert.That(calls.Value, Is.EqualTo(expectedCalls));
            }
        }

        /// <summary>
        /// A Call whose outputs fit the message size limit returns all of them.
        /// </summary>
        [Test]
        public async Task CallWithinTheResponseSizeLimitReturnsAllOutputsAsync()
        {
            const int maxMessageSize = 16 * 1024;
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(maxMessageSize);

                (ArrayOf<CallMethodResult> results, _) = await dispatcher.CallAsync(
                    context,
                    [
                        new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId },
                        new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId },
                        new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId }
                    ]).ConfigureAwait(false);

                Assert.That(calls.Value, Is.EqualTo(3));
                Assert.That(results.Count, Is.EqualTo(3));
                for (int ii = 0; ii < results.Count; ii++)
                {
                    Assert.That(results[ii].StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(results[ii].OutputArguments.Count, Is.EqualTo(1));
                }
            }
        }

        /// <summary>
        /// A Browse that asks for every reference of a node fails with
        /// BadResponseTooLarge when the references exceed the message size limit.
        /// </summary>
        [TestCase(RequestEncoding.Binary)]
        [TestCase(RequestEncoding.Json)]
        [TestCase(RequestEncoding.Xml)]
        public async Task BrowseOfMoreReferencesThanTheResponseSizeLimitHoldsFailsAsync(RequestEncoding encoding)
        {
            const int maxMessageSize = 2048;
            (MasterNodeManager dispatcher, BaseObjectState parent) =
                await CreateBrowseDispatcherAsync(childCount: 300).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                using OperationContext context = CreateContext(encoding);
                context.Execution.StartResponseBudget(maxMessageSize);

                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.BrowseAsync(
                        context, new ViewDescription(), 0, [CreateBrowseDescription(parent.NodeId)]).ConfigureAwait(false));

                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
            }
        }

        /// <summary>
        /// A Browse whose references fit the message size limit returns them all,
        /// without a continuation point.
        /// </summary>
        [Test]
        public async Task BrowseWithinTheResponseSizeLimitReturnsAllReferencesAsync()
        {
            const int maxMessageSize = 1024 * 1024;
            (MasterNodeManager dispatcher, BaseObjectState parent) =
                await CreateBrowseDispatcherAsync(childCount: 300).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(maxMessageSize);

                (ArrayOf<BrowseResult> results, _) = await dispatcher.BrowseAsync(
                    context, new ViewDescription(), 0, [CreateBrowseDescription(parent.NodeId)]).ConfigureAwait(false);

                Assert.That(results.Count, Is.EqualTo(1));
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(results[0].References.Count, Is.GreaterThanOrEqualTo(300));
                Assert.That(results[0].ContinuationPoint.IsEmpty, Is.True);
            }
        }

        /// <summary>
        /// A BrowseNext whose later page passes the message size limit fails with
        /// BadResponseTooLarge and releases both the continuation points it restored and
        /// the ones it saved for the pages it had already built, so their session slots
        /// can be used again.
        /// </summary>
        [TestCase(RequestEncoding.Binary)]
        [TestCase(RequestEncoding.Json)]
        public async Task BrowseNextOfALaterPagePastTheResponseSizeLimitFailsAndReleasesItsPointsAsync(
            RequestEncoding encoding)
        {
            (MasterNodeManager dispatcher, BaseObjectState parent) =
                await CreateBrowseDispatcherAsync(childCount: 300, maxBrowseContinuationPoints: 3).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                (ArrayOf<ByteString> points, long pageSize) =
                    await BrowseFirstPagesAsync(dispatcher, parent, encoding).ConfigureAwait(false);
                using OperationContext context = CreateContext(encoding);
                // the first two pages fit, the third does not.
                context.Execution.StartResponseBudget((int)((2 * pageSize) + (pageSize / 2)));

                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.BrowseNextAsync(context, false, points).ConfigureAwait(false));

                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                // every slot is free again: a new Browse gets all three points.
                (ArrayOf<ByteString> again, _) = await BrowseFirstPagesAsync(dispatcher, parent).ConfigureAwait(false);
                Assert.That(again.Count, Is.EqualTo(3));
            }
        }

        /// <summary>
        /// A BrowseNext whose pages fit the message size limit returns each of them with
        /// a continuation point for the rest of the references.
        /// </summary>
        [TestCase(RequestEncoding.Binary)]
        [TestCase(RequestEncoding.Json)]
        public async Task BrowseNextWithinTheResponseSizeLimitReturnsEveryPageAsync(RequestEncoding encoding)
        {
            (MasterNodeManager dispatcher, BaseObjectState parent) =
                await CreateBrowseDispatcherAsync(childCount: 300, maxBrowseContinuationPoints: 3).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                (ArrayOf<ByteString> points, long pageSize) =
                    await BrowseFirstPagesAsync(dispatcher, parent, encoding).ConfigureAwait(false);
                using OperationContext context = CreateContext(encoding);
                context.Execution.StartResponseBudget((int)((3 * pageSize) + (pageSize / 2)));

                (ArrayOf<BrowseResult> results, _) =
                    await dispatcher.BrowseNextAsync(context, false, points).ConfigureAwait(false);

                Assert.That(results.Count, Is.EqualTo(3));
                for (int ii = 0; ii < results.Count; ii++)
                {
                    Assert.That(results[ii].StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(results[ii].References.Count, Is.EqualTo(10));
                    Assert.That(results[ii].ContinuationPoint.IsEmpty, Is.False);
                }
            }
        }

        /// <summary>
        /// The references fetched for one node are limited to one more than the rest
        /// of the response byte budget can hold at the smallest reference size.
        /// </summary>
        [TestCase(0u, -1L, 0u)]
        [TestCase(10u, -1L, 10u)]
        [TestCase(0u, 1800L, 101u)]
        [TestCase(50u, 1800L, 50u)]
        [TestCase(500u, 1800L, 101u)]
        [TestCase(0u, 0L, 1u)]
        public void ReferencesPerNodeAreLimitedByTheRestOfTheResponseBudget(
            uint requested, long remaining, uint expected)
        {
            Assert.That(
                NodeManagerServiceDispatcher.LimitReferencesPerNode(requested, remaining),
                Is.EqualTo(expected));
            // the smallest reference is 16 bytes as JSON and 18 bytes in the binary encoding.
            Assert.That(
                NodeManagerServiceDispatcher.LimitReferencesPerNode(
                    requested, remaining < 0 ? remaining : remaining / 18 * 16, RequestEncoding.Json),
                Is.EqualTo(expected));
        }

        /// <summary>
        /// The response byte budget refuses the charge that passes the limit and every
        /// charge after it; a context without a budget accepts every charge.
        /// </summary>
        [Test]
        public void ResponseBudgetRefusesChargesPastTheLimit()
        {
            using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
            Assert.That(context.Execution.TryChargeResponse(long.MaxValue), Is.True);
            Assert.That(context.Execution.ResponseBytesRemaining, Is.EqualTo(-1));

            context.Execution.StartResponseBudget(100);
            Assert.That(context.Execution.TryChargeResponse(60), Is.True);
            Assert.That(context.Execution.TryChargeResponse(40), Is.True);
            Assert.That(context.Execution.ResponseBytesRemaining, Is.Zero);
            Assert.That(context.Execution.ResponseBudgetExceeded, Is.False);
            Assert.That(context.Execution.TryChargeResponse(1), Is.False);
            Assert.That(context.Execution.ResponseBudgetExceeded, Is.True);
            Assert.That(context.Execution.TryChargeResponse(0), Is.False);
            Assert.That(context.Execution.ResponseBytesRemaining, Is.Zero);
        }

        /// <summary>
        /// A Read of 2500 nodes that each hold a large array fails with
        /// BadResponseTooLarge once the values pass the message size limit. A node
        /// manager that charges its values itself stops reading at that point.
        /// </summary>
        [TestCase(RequestEncoding.Binary, 128)]
        [TestCase(RequestEncoding.Json, 507)]
        [TestCase(RequestEncoding.Xml, 507)]
        public async Task ReadOfMoreValuesThanTheResponseSizeLimitHoldsFailsAsync(
            RequestEncoding encoding, int expectedReads)
        {
            const int maxMessageSize = 1024 * 1024;
            const int nodeCount = 2500;
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> nodesToRead, Counter reads) =
                await CreateReadDispatcherAsync(nodeCount, arrayLength: 1024).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                using OperationContext context = CreateContext(encoding);
                context.Execution.StartResponseBudget(maxMessageSize);

                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.ReadAsync(
                        context, 0, TimestampsToReturn.Both, nodesToRead).ConfigureAwait(false));

                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                // each value is 1 + (1 + 4 + 8192) bytes: the 128th passes 1 MiB. As JSON its
                // 1024 zeros and their separators are 2070 bytes: the 507th passes it.
                Assert.That(reads.Value, Is.EqualTo(expectedReads));
            }
        }

        /// <summary>
        /// A Read whose values fit the message size limit returns all of them, and the
        /// same Read without a response budget (an in-process caller) is not limited.
        /// </summary>
        [Test]
        public async Task ReadWithinTheResponseSizeLimitReturnsAllValuesAsync()
        {
            const int maxMessageSize = 1024 * 1024;
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> nodesToRead, _) =
                await CreateReadDispatcherAsync(nodeCount: 127, arrayLength: 1024).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(maxMessageSize);

                (ArrayOf<DataValue> values, _) = await dispatcher.ReadAsync(
                    context, 0, TimestampsToReturn.Both, nodesToRead).ConfigureAwait(false);

                Assert.That(values.Count, Is.EqualTo(127));
                for (int ii = 0; ii < values.Count; ii++)
                {
                    Assert.That(values[ii].StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(values[ii].WrappedValue.TryGetValue(out ArrayOf<double> array), Is.True);
                    Assert.That(array.Count, Is.EqualTo(1024));
                }
                Assert.That(context.Execution.ResponseBudgetExceeded, Is.False);

                using var unlimited = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                var twice = new ReadValueId[2 * nodesToRead.Count];
                for (int ii = 0; ii < twice.Length; ii++)
                {
                    twice[ii] = new ReadValueId
                    {
                        NodeId = nodesToRead[ii % nodesToRead.Count].NodeId,
                        AttributeId = Attributes.Value
                    };
                }
                (ArrayOf<DataValue> all, _) = await dispatcher.ReadAsync(
                    unlimited, 0, TimestampsToReturn.Both, twice).ConfigureAwait(false);
                Assert.That(all.Count, Is.EqualTo(254));
                for (int ii = 0; ii < all.Count; ii++)
                {
                    Assert.That(all[ii].WrappedValue.TryGetValue(out ArrayOf<double> array), Is.True);
                    Assert.That(array.Count, Is.EqualTo(1024));
                }
                Assert.That(unlimited.Execution.ResponseBytesRemaining, Is.EqualTo(-1));
            }
        }

        /// <summary>
        /// A Read of nodes that are not in memory, which the node manager validates while
        /// it reads them, stops at the value that passes the message size limit instead of
        /// reading every value first. The dispatcher charges the values, not the node manager.
        /// </summary>
        [Test]
        public async Task ReadOfValidatedNodesStopsOnceTheValuesExceedTheResponseSizeLimitAsync()
        {
            const int maxMessageSize = 1024 * 1024;
            const int nodeCount = 2500;
            m_mockSession.Setup(s => s.PreferredLocales).Returns([]);
            using var manager = new ValidatedReadNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri);
            ushort ns = manager.NamespaceIndexes[0];
            var nodesToRead = new ReadValueId[nodeCount];
            for (int ii = 0; ii < nodeCount; ii++)
            {
                nodesToRead[ii] = new ReadValueId { NodeId = new NodeId((uint)(ii + 1), ns), AttributeId = Attributes.Value };
            }
            var values = new DataValue[nodeCount];
            var errors = new ServiceResult[nodeCount];
            using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
            context.Execution.StartResponseBudget(maxMessageSize);

            await manager.ReadAsync(context, 0, nodesToRead, values, errors).ConfigureAwait(false);

            Assert.That(context.Execution.ResponseBudgetExceeded, Is.False);
            // each value is 1 + (1 + 4 + 8192) bytes: the 128th passes 1 MiB.
            Assert.That(manager.Validations, Is.EqualTo(128));
        }

        /// <summary>
        /// A started budget is unused until the first charge of a result; an empty charge
        /// does not use it, and a context without a budget is never unused.
        /// </summary>
        [Test]
        public void ResponseBudgetIsUnusedUntilTheFirstCharge()
        {
            using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
            Assert.That(context.Execution.ResponseBudgetUnused, Is.False);

            context.Execution.StartResponseBudget(100);
            Assert.That(context.Execution.ResponseBudgetUnused, Is.True);
            Assert.That(context.Execution.ResponseBytesRemaining, Is.EqualTo(100));
            Assert.That(context.Execution.TryChargeResponse(0), Is.True);
            Assert.That(context.Execution.ResponseBudgetUnused, Is.True);
            Assert.That(context.Execution.TryChargeResponse(10), Is.True);
            Assert.That(context.Execution.ResponseBudgetUnused, Is.False);
            Assert.That(context.Execution.ResponseBytesRemaining, Is.EqualTo(90));

            context.Execution.StartResponseBudget(int.MaxValue);
            Assert.That(context.Execution.ResponseBudgetUnused, Is.True);
            Assert.That(context.Execution.ResponseBytesRemaining, Is.EqualTo(int.MaxValue - 1L));
            Assert.That(context.Execution.TryChargeResponse(long.MaxValue), Is.False);
            Assert.That(context.Execution.ResponseBudgetUnused, Is.False);
            Assert.That(context.Execution.ResponseBudgetExceeded, Is.True);
        }

        /// <summary>
        /// Browses the parent three times with ten references per node, without a response
        /// budget, and returns the three continuation points and the largest page estimate.
        /// </summary>
        private async Task<(ArrayOf<ByteString>, long)> BrowseFirstPagesAsync(
            MasterNodeManager dispatcher,
            BaseObjectState parent,
            RequestEncoding encoding = RequestEncoding.Binary)
        {
            using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
            BrowseDescription node = CreateBrowseDescription(parent.NodeId);
            (ArrayOf<BrowseResult> results, _) = await dispatcher.BrowseAsync(
                context, new ViewDescription(), 10, [node, node, node]).ConfigureAwait(false);
            var points = new ByteString[results.Count];
            long pageSize = 0;
            for (int ii = 0; ii < results.Count; ii++)
            {
                Assert.That(results[ii].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(results[ii].ContinuationPoint.IsEmpty, Is.False);
                points[ii] = results[ii].ContinuationPoint;
                pageSize = System.Math.Max(pageSize, ResponseSizeEstimator.Estimate(results[ii].References, encoding));
            }
            return (points, pageSize);
        }

        /// <summary>
        /// Creates the context of a request that arrived in the encoding.
        /// </summary>
        private OperationContext CreateContext(RequestEncoding encoding)
        {
            m_mockSession.Setup(s => s.PreferredLocales).Returns([]);
            return new OperationContext(
                new RequestHeader(),
                new SecureChannelContext("budget", new EndpointDescription(), encoding),
                RequestType.Unknown,
                RequestLifetime.None,
                m_mockSession.Object);
        }

        private static BrowseDescription CreateBrowseDescription(NodeId nodeId)
        {
            return new BrowseDescription
            {
                NodeId = nodeId,
                BrowseDirection = BrowseDirection.Forward,
                ReferenceTypeId = NodeId.Null,
                IncludeSubtypes = true,
                NodeClassMask = 0,
                ResultMask = (uint)BrowseResultMask.All
            };
        }


        private MasterNodeManager CreateDispatcher(IAsyncNodeManager manager, params IAsyncNodeManager[] others)
        {
            m_mockServer.Setup(server => server.Telemetry).Returns(NUnitTelemetryContext.Create());
            m_mockServer.SetupGet(server => server.MessageContext)
                .Returns(new ServiceMessageContext(m_mockServer.Object.Telemetry, m_mockServer.Object.Factory));
            var serverNodeManager = new Mock<IServerNodeManager>();
            serverNodeManager.Setup(value => value.NamespaceMetadata)
                .Returns(CreateUnrestrictedNamespaceMetadata().Object);
            var factory = new Mock<IMainNodeManagerFactory>();
            factory.Setup(value => value.CreateServerNodeManager())
                .Returns(serverNodeManager.Object);
            m_mockServer.Setup(server => server.MainNodeManagerFactory).Returns(factory.Object);
            var dispatcher = new MasterNodeManager(m_mockServer.Object, m_configuration, [manager, .. others]);
            m_mockServer.Setup(server => server.NodeManager).Returns(dispatcher);
            return dispatcher;
        }

        private async Task<(MasterNodeManager, BaseObjectState, MethodState, Counter)> CreateCallDispatcherAsync()
        {
            ITestNodeManager manager = CreateManager();
            MasterNodeManager dispatcher = CreateDispatcher(manager);
            ushort ns = manager.NamespaceIndexes[0];
            var owner = new BaseObjectState(null)
            {
                NodeId = new NodeId("BudgetOwner", ns),
                BrowseName = new QualifiedName("BudgetOwner", ns)
            };
            var method = new MethodState(owner)
            {
                NodeId = new NodeId("BudgetCall", ns),
                BrowseName = new QualifiedName("BudgetCall", ns)
            };
            method.OutputArguments =
                new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
                {
                    Value =
                    [
                        new Argument
                        {
                            Name = "Values",
                            DataType = DataTypeIds.UInt32,
                            ValueRank = ValueRanks.OneDimension
                        }
                    ]
                };
            var calls = new Counter();
            method.OnCall = (_, call) =>
            {
                calls.Value++;
                ArrayOf<uint> output = new uint[1024];
                return new ValueTask<ServiceResult>(
                    call.Complete(new MethodInvocationResult(ServiceResult.Good, [new Variant(output)])));
            };
            owner.AddChild(method);
            await manager.AddNodeAsync(manager.SystemContext, NodeId.Null, owner).ConfigureAwait(false);
            return (dispatcher, owner, method, calls);
        }

        private async Task<(MasterNodeManager, BaseObjectState)> CreateBrowseDispatcherAsync(
            int childCount, int maxBrowseContinuationPoints = 10)
        {
            // the system contexts share the type table of the server.
            TypeTable typeTree = m_mockServer.Object.TypeTree;
            typeTree.AddSubtype(ReferenceTypeIds.References, NodeId.Null);
            typeTree.AddSubtype(ReferenceTypeIds.HierarchicalReferences, ReferenceTypeIds.References);
            typeTree.AddSubtype(ReferenceTypeIds.NonHierarchicalReferences, ReferenceTypeIds.References);
            typeTree.AddSubtype(ReferenceTypeIds.HasTypeDefinition, ReferenceTypeIds.NonHierarchicalReferences);
            typeTree.AddSubtype(ReferenceTypeIds.HasChild, ReferenceTypeIds.HierarchicalReferences);
            typeTree.AddSubtype(ReferenceTypeIds.Aggregates, ReferenceTypeIds.HasChild);
            typeTree.AddSubtype(ReferenceTypeIds.HasComponent, ReferenceTypeIds.Aggregates);
            var points = new SessionContinuationPoints(() => new NodeId(99, 1), maxBrowseContinuationPoints, 10, null);
            m_mockSession.SetupGet(s => s.ContinuationPoints).Returns(points);
            ITestNodeManager manager = CreateManager();
            MasterNodeManager dispatcher = CreateDispatcher(manager);
            ushort ns = manager.NamespaceIndexes[0];
            var parent = new BaseObjectState(null)
            {
                NodeId = new NodeId("BudgetParent", ns),
                BrowseName = new QualifiedName("BudgetParent", ns),
                DisplayName = new LocalizedText("BudgetParent")
            };
            for (int ii = 0; ii < childCount; ii++)
            {
                string name = "Child" + ii.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
                parent.AddChild(new BaseObjectState(parent)
                {
                    NodeId = new NodeId(name, ns),
                    BrowseName = new QualifiedName(name, ns),
                    DisplayName = new LocalizedText(name),
                    ReferenceTypeId = ReferenceTypeIds.HasComponent
                });
            }
            await manager.AddNodeAsync(manager.SystemContext, NodeId.Null, parent).ConfigureAwait(false);
            return (dispatcher, parent);
        }

        private async Task<(MasterNodeManager, ArrayOf<ReadValueId>, Counter)> CreateReadDispatcherAsync(
            int nodeCount, int arrayLength, bool optionalFirst = false)
        {
            m_mockSession.Setup(s => s.PreferredLocales).Returns([]);
            ITestNodeManager manager = CreateManager();
            MasterNodeManager dispatcher = CreateDispatcher(manager);
            ushort ns = manager.NamespaceIndexes[0];
            var reads = new Counter();
            ArrayOf<double> array = new double[arrayLength];
            var nodesToRead = new ReadValueId[nodeCount];
            for (int ii = 0; ii < nodeCount; ii++)
            {
                string name = "BudgetArray" + ii.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
                var variable = new BaseDataVariableState(null);
                variable.CreateAsPredefinedNode(manager.SystemContext);
                variable.NodeId = new NodeId(name, ns);
                variable.BrowseName = new QualifiedName(name, ns);
                variable.DataType = DataTypeIds.Double;
                variable.ValueRank = ValueRanks.OneDimension;
                variable.AccessLevel = AccessLevels.CurrentRead;
                variable.UserAccessLevel = AccessLevels.CurrentRead;
                variable.OmitValueOnResponseOverflow = optionalFirst && ii == 0;
                variable.Value = array;
                variable.ValueSource = VariableValueSource.Callback((NodeCallbackContext _, BaseVariableState _, ref Variant _) =>
                {
                    reads.Value++;
                    return ServiceResult.Good;
                });
                await manager.AddNodeAsync(manager.SystemContext, NodeId.Null, variable).ConfigureAwait(false);
                nodesToRead[ii] = new ReadValueId { NodeId = variable.NodeId, AttributeId = Attributes.Value };
            }
            return (dispatcher, nodesToRead, reads);
        }

        private sealed class Counter
        {
            public int Value { get; set; }
        }

        /// <summary>
        /// A node manager whose nodes are not in memory: every node is validated, and its
        /// value (a 1024 element Double array) created, when it is read.
        /// </summary>
        private sealed class ValidatedReadNodeManager : AsyncCustomNodeManager
        {
            public ValidatedReadNodeManager(
                IServerInternal server,
                ApplicationConfiguration configuration,
                Microsoft.Extensions.Logging.ILogger logger,
                string namespaceUri)
                : base(server.AsNodeProviderContext(), configuration, logger, namespaceUri)
            {
            }

            public int Validations { get; private set; }

            public bool ReturnUncachedOptionalValue { get; init; }

            protected override ValueTask<NodeHandle> GetManagerHandleAsync(
                ServerSystemContext context,
                NodeId nodeId,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<NodeHandle>(IsNodeIdInNamespace(nodeId)
                    ? new NodeHandle { NodeId = nodeId, Validated = false }
                    : null!);
            }

            protected override ValueTask<NodeState> ValidateNodeAsync(
                ServerSystemContext context,
                NodeHandle handle,
                IDictionary<NodeId, NodeState> cache,
                CancellationToken cancellationToken = default)
            {
                Validations++;
                var variable = new BaseDataVariableState(null)
                {
                    NodeId = handle.NodeId,
                    BrowseName = new QualifiedName("Validated", handle.NodeId.NamespaceIndex),
                    DataType = DataTypeIds.Double,
                    ValueRank = ValueRanks.OneDimension,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    Value = (ArrayOf<double>)new double[1024]
                };
                if (ReturnUncachedOptionalValue)
                {
                    variable.OmitValueOnResponseOverflow = true;
                    return new ValueTask<NodeState>(variable);
                }
                return new ValueTask<NodeState>(ValidationComplete(context, handle, variable, cache));
            }
        }

        /// <summary>
        /// A later required result can force projection of an earlier output that fit on its own.
        /// </summary>
        [Test]
        public Task CallProjectsEarlierOutputForLaterRequiredResultAsync([Values] bool reduced)
        {
            return AssertCallProjectionAsync(reduced, secondProjectionUsable: null);
        }

        /// <summary>
        /// Keep the first result intact unless the second projection fails to save any bytes.
        /// </summary>
        [Test]
        public Task CallPrefersProjectingLaterOutputAsync([Values] bool secondProjectionUsable)
        {
            return AssertCallProjectionAsync(reduced: true, secondProjectionUsable);
        }

        private async Task AssertCallProjectionAsync(bool reduced, bool? secondProjectionUsable)
        {
            ITestNodeManager manager = CreateManager();
            MasterNodeManager dispatcher = CreateDispatcher(manager);
            await using (dispatcher.ConfigureAwait(false))
            {
                ushort ns = manager.NamespaceIndexes[0];
                var owner = new BaseObjectState(null)
                {
                    NodeId = new NodeId("BudgetOwner", ns),
                    BrowseName = new QualifiedName("BudgetOwner", ns)
                };
                var calls = new List<NodeId>();
                var optionalPayload = new uint[1024];
                optionalPayload[0] = 17;
                var laterPayload = new uint[1024];
                laterPayload[0] = 99;
                CallMethodResult original = CallOutput(optionalPayload);
                CallMethodResult projected = CallOutput([42u]);
                CallMethodResult later = CallOutput(laterPayload);
                CallMethodResult laterProjected = CallOutput([84u]);
                MethodState first = AddMethod("First", optionalPayload);
                MethodState second = AddMethod("Second", laterPayload);
                var projections = new List<ArrayOf<Variant>>();
                first.OnResponseBudgetFallback = outputs =>
                {
                    projections.Add(outputs);
                    return projected.OutputArguments;
                };
                if (secondProjectionUsable.HasValue)
                {
                    second.OnResponseBudgetFallback = outputs =>
                    {
                        projections.Add(outputs);
                        return secondProjectionUsable.Value ? laterProjected.OutputArguments : outputs;
                    };
                }
                await manager.AddNodeAsync(manager.SystemContext, NodeId.Null, owner).ConfigureAwait(false);

                bool projectFirst = reduced && secondProjectionUsable != true;
                CallMethodResult expectedFirst = projectFirst ? projected : original;
                CallMethodResult expectedSecond = secondProjectionUsable == true ? laterProjected : later;
                int budget = CallResponseSize([expectedFirst, expectedSecond]);
                if (reduced)
                {
                    Assert.That(CallResponseSize([original]), Is.LessThanOrEqualTo(budget));
                    Assert.That(CallResponseSize([original, later]), Is.GreaterThan(budget));
                }
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(budget);
                (ArrayOf<CallMethodResult> results, ArrayOf<DiagnosticInfo> diagnostics) =
                    await dispatcher.CallAsync(context,
                    [
                        new CallMethodRequest { ObjectId = owner.NodeId, MethodId = first.NodeId },
                        new CallMethodRequest { ObjectId = owner.NodeId, MethodId = second.NodeId }
                    ]).ConfigureAwait(false);

                Assert.That(calls, Is.EquivalentTo(new[] { first.NodeId, second.NodeId }));
                var expectedProjections = new List<ArrayOf<Variant>>();
                if (secondProjectionUsable.HasValue)
                {
                    expectedProjections.Add(later.OutputArguments);
                }
                if (projectFirst)
                {
                    expectedProjections.Add(original.OutputArguments);
                }
                Assert.That(projections, Is.EqualTo(expectedProjections));
                Assert.That(results.Count, Is.EqualTo(2));
                Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(results[0].OutputArguments, Is.EqualTo(expectedFirst.OutputArguments));
                Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(results[1].OutputArguments, Is.EqualTo(expectedSecond.OutputArguments));
                Assert.That(CallResponseSize(results, diagnostics, context.StringTable.ToArray()), Is.EqualTo(budget));

                MethodState AddMethod(string name, ArrayOf<uint> payload)
                {
                    var method = new MethodState(owner)
                    {
                        NodeId = new NodeId(name, ns),
                        BrowseName = new QualifiedName(name, ns)
                    };
                    method.OutputArguments =
                        new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
                        {
                            Value = [new Argument("Values", DataTypeIds.UInt32, ValueRanks.OneDimension, string.Empty)]
                        };
                    method.OnCall = MethodCall.FromSync((_, call) =>
                    {
                        calls.Add(call.Method.NodeId);
                        call.OutputArguments[0] = payload;
                        return ServiceResult.Good;
                    });
                    owner.AddChild(method);
                    return method;
                }
            }
        }

        /// <summary>
        /// The invalid method occupies a result slot and can add an operation diagnostic and a header string.
        /// </summary>
        [TestCaseSource(nameof(s_errorBudgets))]
        public async Task CallChargesInvalidMethodAndDiagnosticsAsync(DiagnosticsMasks mask, ErrorBudget limit)
        {
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                CallMethodResult original = CallOutput(new uint[1024]);
                CallMethodResult projected = CallOutput([42u]);
                var invalid = new CallMethodResult { StatusCode = StatusCodes.BadMethodInvalid };
                int projections = 0;
                method.OnResponseBudgetFallback = _ =>
                {
                    projections++;
                    return projected.OutputArguments;
                };
                ArrayOf<CallMethodRequest> requests =
                [
                    new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId },
                    new CallMethodRequest { ObjectId = owner.NodeId, MethodId = NodeId.Null }
                ];
                const string symbol = nameof(StatusCodes.BadMethodInvalid);
                int budget = GetErrorBudget(mask, limit, symbol, (reduce, infos, strings) =>
                    CallResponseSize([reduce ? projected : original, invalid], infos, strings));
                if (mask == DiagnosticsMasks.None)
                {
                    Assert.That(CallResponseSize([original]), Is.LessThanOrEqualTo(budget));
                }
                using var context = new OperationContext(m_mockSession.Object, mask);
                context.Execution.StartResponseBudget(budget);
                if (limit == ErrorBudget.BelowReduced)
                {
                    ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await dispatcher.CallAsync(context, requests).ConfigureAwait(false));
                    Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                }
                else
                {
                    (ArrayOf<CallMethodResult> results, ArrayOf<DiagnosticInfo> diagnostics) =
                        await dispatcher.CallAsync(context, requests).ConfigureAwait(false);
                    CallMethodResult expected = limit == ErrorBudget.Full ? original : projected;
                    Assert.That(results.Count, Is.EqualTo(2));
                    Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                    Assert.That(results[0].OutputArguments, Is.EqualTo(expected.OutputArguments));
                    Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.BadMethodInvalid));
                    Assert.That(results[1].OutputArguments.IsEmpty, Is.True);
                    AssertErrorDiagnostics(context, diagnostics, symbol);
                    Assert.That(CallResponseSize(results, diagnostics, context.StringTable.ToArray()),
                        Is.LessThanOrEqualTo(budget));
                }
                Assert.That(calls.Value, Is.EqualTo(1));
                Assert.That(projections, Is.EqualTo(limit == ErrorBudget.Full ? 0 : 1));
            }
        }

        /// <summary>
        /// A throwing projection leaves the response too large; the method must not be retried.
        /// </summary>
        [Test]
        public async Task CallReportsResponseTooLargeWhenFallbackThrowsAsync()
        {
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                int projections = 0;
                method.OnResponseBudgetFallback = _ =>
                {
                    projections++;
                    throw new System.InvalidOperationException("Projection failed.");
                };
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(CallResponseSize([CallOutput(new uint[1024])]) - 1);
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.CallAsync(context,
                        [new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId }])
                        .ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                Assert.That(calls.Value, Is.EqualTo(1));
                Assert.That(projections, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task CallRejectsUnencodableProjectionAsync()
        {
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                // A JSON-only body cannot be written by the binary encoder.
                var projected = new CallMethodResult
                {
                    OutputArguments = [Variant.From(new ExtensionObject(new ExpandedNodeId(1u), "{}"))]
                };
                ServiceResultException encoding = Assert.Throws<ServiceResultException>(
                    () => CallResponseSize([projected]));
                Assert.That(encoding.StatusCode, Is.EqualTo(StatusCodes.BadEncodingError));

                int projections = 0;
                method.OnResponseBudgetFallback = _ =>
                {
                    projections++;
                    return projected.OutputArguments;
                };
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(CallResponseSize([CallOutput(new uint[1024])]) - 1);
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.CallAsync(context,
                        [new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId }])
                        .ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                Assert.That(calls.Value, Is.EqualTo(1));
                Assert.That(projections, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task CallStopsLargeBatchWithUnusableFallbackAsync()
        {
            (MasterNodeManager dispatcher, BaseObjectState owner, MethodState method, Counter calls) =
                await CreateCallDispatcherAsync().ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                ArrayOf<uint> large = new uint[ushort.MaxValue];
                method.OnCall = MethodCall.FromSync((_, call) =>
                {
                    calls.Value++;
                    call.OutputArguments[0] = large;
                    return ServiceResult.Good;
                });
                int projections = 0;
                method.OnResponseBudgetFallback = outputs =>
                {
                    projections++;
                    return outputs;
                };
                var requests = new CallMethodRequest[32];
                var small = new CallMethodResult[requests.Length];
                for (int i = 0; i < requests.Length; i++)
                {
                    requests[i] = new CallMethodRequest { ObjectId = owner.NodeId, MethodId = method.NodeId };
                    small[i] = CallOutput([42u]);
                }
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(CallResponseSize(small));
                ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await dispatcher.CallAsync(context, requests).ConfigureAwait(false));
                Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                Assert.That(calls.Value, Is.InRange(1, requests.Length - 1));
                Assert.That(projections, Is.InRange(1, calls.Value));
            }
        }

        [TestCase(514, false)]
        [TestCase(512, false)]
        [TestCase(510, false)]
        [TestCase(512, true)]
        public async Task ReadOmitsLargestSavingFirstAndKeepsEarlierTiesAsync(int middleLength, bool oneByteShort)
        {
            DateTimeUtc stamp = m_timeProvider.GetUtcNow();
            DataValue Sample(Variant value) => new(value, StatusCodes.Good, stamp, stamp);
            DataValue first = Sample(ByteString.From(new byte[512]));
            DataValue middle = Sample(ByteString.From(new byte[middleLength]));
            DataValue small = Sample(ByteString.From(3, 4, 5));
            DataValue flag = Sample(true);
            DataValue required = Sample(ByteString.From(new byte[1024]));
            DataValue[] samples = [first, middle, small, flag, required];
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> requests, Counter reads) =
                await CreateReadDispatcherAsync(samples.Length, 1).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    (NodeHandle? handle, _) = await dispatcher.ResolveManagerHandleAsync(null, requests[i].NodeId)
                        .ConfigureAwait(false);
                    var variable = (BaseVariableState)handle!.Node;
                    variable.DataType = i == 3 ? DataTypeIds.Boolean : DataTypeIds.ByteString;
                    variable.ValueRank = ValueRanks.Scalar;
                    variable.Value = samples[i].WrappedValue;
                    variable.Timestamp = stamp;
                    variable.OmitValueOnResponseOverflow = i < samples.Length - 1;
                }

                // Either fits alone. Keep the smaller one with the small tail, or the first on a tie.
                var omitted = new DataValue(Variant.Null, StatusCodes.BadEncodingLimitsExceeded, stamp, stamp);
                int keepFirst = ReadResponseSize([first, omitted, small, flag, required]);
                int keepMiddle = ReadResponseSize([omitted, middle, small, flag, required]);
                int budget = System.Math.Min(keepFirst, keepMiddle) - (oneByteShort ? 1 : 0);
                Assert.That(ReadResponseSize([first, omitted, omitted, flag, required]), Is.LessThanOrEqualTo(budget));
                Assert.That(ReadResponseSize([omitted, middle, omitted, flag, required]), Is.LessThanOrEqualTo(budget));
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(budget);
                (ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnostics) =
                    await dispatcher.ReadAsync(context, 0, TimestampsToReturn.Both, requests).ConfigureAwait(false);

                Assert.That(reads.Value, Is.EqualTo(samples.Length));
                Assert.That(values.Count, Is.EqualTo(samples.Length));
                AssertBudgetedValue(values[0], first, omitted: oneByteShort || keepFirst > keepMiddle);
                AssertBudgetedValue(values[1], middle, omitted: oneByteShort || keepFirst <= keepMiddle);
                AssertBudgetedValue(values[2], small, omitted: false);
                AssertBudgetedValue(values[3], flag, omitted: false);
                AssertBudgetedValue(values[4], required, omitted: false);
                for (int i = 0; i < samples.Length; i++)
                {
                    Assert.That(values[i].SourceTimestamp, Is.EqualTo(stamp));
                }
                Assert.That(ReadResponseSize(values, diagnostics, context.StringTable.ToArray()),
                    Is.EqualTo(oneByteShort ? ReadResponseSize([omitted, omitted, small, flag, required]) : budget));
            }
        }

        [Test]
        public async Task ReadOmitsOptionalValueReturnedOnlyByValidationAsync([Values] bool reduced)
        {
            var manager = new ValidatedReadNodeManager(
                m_mockServer.Object, m_configuration, m_mockLogger.Object, m_testNamespaceUri)
            {
                ReturnUncachedOptionalValue = true
            };
            MasterNodeManager dispatcher = CreateDispatcher(manager);
            await using (dispatcher.ConfigureAwait(false))
            {
                var request = new ReadValueId
                {
                    NodeId = new NodeId(1u, manager.NamespaceIndexes[0]),
                    AttributeId = Attributes.Value
                };
                DataValue expected = reduced
                    ? DataValue.FromStatusCode(StatusCodes.BadEncodingLimitsExceeded)
                    : new DataValue(ArrayOf.Wrapped(new double[1024]));
                int budget = ReadResponseSize([expected]);
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(budget);
                (ArrayOf<DataValue> values, _) = await dispatcher.ReadAsync(
                    context, 0, TimestampsToReturn.Neither, [request]).ConfigureAwait(false);

                Assert.That(manager.Validations, Is.Positive);
                Assert.That(values.Count, Is.EqualTo(1));
                Assert.That(values[0].StatusCode, Is.EqualTo(expected.StatusCode));
                Assert.That(values[0].WrappedValue, Is.EqualTo(expected.WrappedValue));
                Assert.That(ReadResponseSize(values), Is.EqualTo(budget));
            }
        }

        /// <summary>
        /// An unresolved node costs its final status and server timestamp, not an empty value.
        /// </summary>
        [TestCaseSource(nameof(s_errorBudgets))]
        public async Task ReadChargesFinalUnknownNodeAndDiagnosticsAsync(DiagnosticsMasks mask, ErrorBudget limit)
        {
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> requests, Counter reads) =
                await CreateReadDispatcherAsync(1, 512, optionalFirst: true).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                requests += new ReadValueId
                {
                    NodeId = new NodeId("Missing", requests[0].NodeId.NamespaceIndex),
                    AttributeId = Attributes.Value
                };
                DateTimeUtc stamp = m_timeProvider.GetUtcNow();
                var original = new DataValue(ArrayOf.Wrapped(new double[512]), StatusCodes.Good, stamp, stamp);
                var omitted = new DataValue(Variant.Null, StatusCodes.BadEncodingLimitsExceeded, stamp, stamp);
                var unknown = DataValue.FromStatusCode(StatusCodes.BadNodeIdUnknown, stamp);
                const string symbol = nameof(StatusCodes.BadNodeIdUnknown);
                int budget = GetErrorBudget(mask, limit, symbol, (reduce, infos, strings) =>
                    ReadResponseSize([reduce ? omitted : original, unknown], infos, strings));
                if (mask == DiagnosticsMasks.None)
                {
                    Assert.That(ReadResponseSize([original, DataValue.Null]), Is.LessThanOrEqualTo(budget));
                }
                using var context = new OperationContext(m_mockSession.Object, mask);
                context.Execution.StartResponseBudget(budget);
                if (limit == ErrorBudget.BelowReduced)
                {
                    ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await dispatcher.ReadAsync(context, 0, TimestampsToReturn.Both, requests)
                            .ConfigureAwait(false));
                    Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadResponseTooLarge));
                }
                else
                {
                    (ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnostics) =
                        await dispatcher.ReadAsync(context, 0, TimestampsToReturn.Both, requests).ConfigureAwait(false);
                    Assert.That(values.Count, Is.EqualTo(2));
                    AssertBudgetedValue(values[0], original, limit != ErrorBudget.Full);
                    Assert.That(values[1].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                    Assert.That(values[1].WrappedValue.IsNull, Is.True);
                    Assert.That(values[1].SourceTimestamp.IsNull, Is.True);
                    Assert.That(values[1].ServerTimestamp.IsNull, Is.False);
                    AssertErrorDiagnostics(context, diagnostics, symbol);
                    Assert.That(ReadResponseSize(values, diagnostics, context.StringTable.ToArray()),
                        Is.LessThanOrEqualTo(budget));
                }
                Assert.That(reads.Value, Is.EqualTo(1));
            }
        }

        /// <summary>
        /// A nonzero successful or uncertain read result must not overwrite the omission status.
        /// </summary>
        [Test]
        public async Task ReadKeepsOmissionStatusForNonBadValuesAsync(
            [ValueSource(nameof(s_nonBadReadStatuses))] StatusCode status, [Values] bool reduced)
        {
            (MasterNodeManager dispatcher, ArrayOf<ReadValueId> requests, Counter reads) =
                await CreateReadDispatcherAsync(2, 512, optionalFirst: true).ConfigureAwait(false);
            await using (dispatcher.ConfigureAwait(false))
            {
                (NodeHandle? handle, _) = await dispatcher.ResolveManagerHandleAsync(null, requests[0].NodeId)
                    .ConfigureAwait(false);
                var variable = (BaseVariableState)handle!.Node;
                DateTimeUtc stamp = m_timeProvider.GetUtcNow();
                variable.Value = s_value;
                variable.ValueSource = VariableValueSource.Callback((_, _, request) =>
                {
                    reads.Value++;
                    return new ValueTask<ValueReadResult>(new ValueReadResult(request.CachedValue, status, stamp)
                    {
                        Result = new ServiceResult(status)
                    });
                });
                var original = new DataValue(s_value, status, stamp, stamp);
                var required = new DataValue(ArrayOf.Wrapped(new double[512]), StatusCodes.Good, stamp, stamp);
                int budget = ReadResponseSize([original, required]) - (reduced ? 1 : 0);
                using var context = new OperationContext(m_mockSession.Object, DiagnosticsMasks.None);
                context.Execution.StartResponseBudget(budget);
                (ArrayOf<DataValue> values, ArrayOf<DiagnosticInfo> diagnostics) =
                    await dispatcher.ReadAsync(context, 0, TimestampsToReturn.Both, requests).ConfigureAwait(false);

                Assert.That(reads.Value, Is.EqualTo(2));
                Assert.That(values.Count, Is.EqualTo(2));
                AssertBudgetedValue(values[0], original, reduced);
                Assert.That(values[0].SourceTimestamp, Is.EqualTo(stamp));
                AssertBudgetedValue(values[1], required, omitted: false);
                Assert.That(ReadResponseSize(values, diagnostics, context.StringTable.ToArray()),
                    Is.LessThanOrEqualTo(budget));
            }
        }

        private static CallMethodResult CallOutput(ArrayOf<uint> values)
        {
            return new CallMethodResult { OutputArguments = [Variant.From(values)] };
        }

        private int CallResponseSize(
            ArrayOf<CallMethodResult> results,
            ArrayOf<DiagnosticInfo> diagnostics = default,
            ArrayOf<string> strings = default)
        {
            return BinaryEncoder.EncodeMessage(new CallResponse
            {
                ResponseHeader = new ResponseHeader { StringTable = strings },
                Results = results,
                DiagnosticInfos = diagnostics
            }, m_mockServer.Object.MessageContext).Length;
        }

        private int ReadResponseSize(
            ArrayOf<DataValue> results,
            ArrayOf<DiagnosticInfo> diagnostics = default,
            ArrayOf<string> strings = default)
        {
            return BinaryEncoder.EncodeMessage(new ReadResponse
            {
                ResponseHeader = new ResponseHeader { StringTable = strings },
                Results = results,
                DiagnosticInfos = diagnostics
            }, m_mockServer.Object.MessageContext).Length;
        }

        private static void AssertBudgetedValue(DataValue actual, DataValue original, bool omitted)
        {
            Assert.That(actual.SourceTimestamp.IsNull, Is.False);
            Assert.That(actual.ServerTimestamp.IsNull, Is.False);
            if (omitted)
            {
                Assert.That(actual.WrappedValue.IsNull, Is.True);
                Assert.That(actual.StatusCodeValue, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded.Code));
            }
            else
            {
                Assert.That(actual.StatusCodeValue, Is.EqualTo(original.StatusCodeValue));
                Assert.That(actual.WrappedValue, Is.EqualTo(original.WrappedValue));
            }
        }

        private static void AssertErrorDiagnostics(
            OperationContext context, ArrayOf<DiagnosticInfo> diagnostics, string symbol)
        {
            if (context.DiagnosticsMask == DiagnosticsMasks.None)
            {
                Assert.That(diagnostics.IsEmpty, Is.True);
                Assert.That(context.StringTable.Count, Is.Zero);
                return;
            }
            Assert.That(diagnostics.Count, Is.EqualTo(2));
            Assert.That(diagnostics[0], Is.Null);
            Assert.That(diagnostics[1], Is.Not.Null);
            int index = diagnostics[1].SymbolicId;
            Assert.That(index, Is.GreaterThanOrEqualTo(0));
            Assert.That(context.StringTable.Count, Is.EqualTo(1));
            Assert.That(context.StringTable.GetString((uint)index), Is.EqualTo(symbol));
        }

        /// <summary>
        /// Wire-size boundaries for a successful operation followed by an error.
        /// </summary>
        public enum ErrorBudget
        {
            Full,
            BelowFull,
            WithoutDiagnostics,
            Reduced,
            BelowReduced
        }

        private static int GetErrorBudget(
            DiagnosticsMasks mask,
            ErrorBudget limit,
            string symbol,
            System.Func<bool, ArrayOf<DiagnosticInfo>, ArrayOf<string>, int> measure)
        {
            bool reduced = limit is ErrorBudget.Reduced or ErrorBudget.BelowReduced;
            bool symbolic = mask == DiagnosticsMasks.OperationSymbolicId && limit != ErrorBudget.WithoutDiagnostics;
            ArrayOf<DiagnosticInfo> diagnostics = symbolic ? [null!, new DiagnosticInfo { SymbolicId = 0 }] : default;
            int size = measure(reduced, diagnostics, symbolic ? [symbol] : default);
            if (symbolic && limit == ErrorBudget.BelowFull)
            {
                // The diagnostic slots cost bytes, but they still fit if only the header string is removed.
                int withoutTable = measure(false, diagnostics, default);
                Assert.That(withoutTable, Is.GreaterThan(measure(false, default, default)).And.LessThan(size));
            }
            return limit is ErrorBudget.BelowFull or ErrorBudget.BelowReduced ? size - 1 : size;
        }

        private static readonly TestCaseData[] s_errorBudgets =
        [
            new(DiagnosticsMasks.None, ErrorBudget.Full),
            new(DiagnosticsMasks.None, ErrorBudget.BelowFull),
            new(DiagnosticsMasks.OperationSymbolicId, ErrorBudget.Full),
            new(DiagnosticsMasks.OperationSymbolicId, ErrorBudget.WithoutDiagnostics),
            new(DiagnosticsMasks.OperationSymbolicId, ErrorBudget.BelowFull),
            new(DiagnosticsMasks.OperationSymbolicId, ErrorBudget.Reduced),
            new(DiagnosticsMasks.OperationSymbolicId, ErrorBudget.BelowReduced)
        ];

        private static readonly StatusCode[] s_nonBadReadStatuses =
        [
            StatusCodes.GoodClamped,
            StatusCodes.UncertainLastUsableValue
        ];
    }
}
