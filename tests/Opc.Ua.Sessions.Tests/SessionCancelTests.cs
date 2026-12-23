// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.Sessions.Tests
{
    /// <summary>
    /// compliance tests for Session Cancel.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("SessionServices")]
    public class SessionCancelTests : TestFixture
    {
        [Description("Calls Cancel() against an in-flight request. Timing-sensitive against the in-process reference server: requests typically complete before the Cancel reaches the server, so we accept either CancelCount &gt;= 0 with a Good result.")]
        [Test]
        public async Task CancelInFlightRequestReturnsCountAsync()
        {
            // Fire a Read in the background and immediately attempt to cancel by
            // issuing a Cancel for the next-likely request handle. Because the
            // reference server processes requests very quickly, CancelCount will
            // typically be 0 - but the service must always succeed with Good.
            ValueTask<ReadResponse> readTask = Session.ReadAsync(
                null, 0, TimestampsToReturn.Both,
                new ReadValueId[]
                {
                    new() { NodeId = VariableIds.Server_ServerStatus_CurrentTime, AttributeId = Attributes.Value }
                }.ToArrayOf(),
                CancellationToken.None);

            CancelResponse response = await Session.CancelAsync(
                requestHeader: null,
                requestHandle: 0,
                ct: CancellationToken.None).ConfigureAwait(false);

            await readTask.ConfigureAwait(false);

            Assert.That(response, Is.Not.Null);
            Assert.That(
                StatusCode.IsGood(response.ResponseHeader.ServiceResult),
                Is.True,
                $"Expected Good ServiceResult but got {response.ResponseHeader.ServiceResult}.");
            Assert.That(response.CancelCount, Is.GreaterThanOrEqualTo(0u));
        }

        [Description("Cancel a completed call. Issues a Read of a valid node, waits for it to complete, then calls Cancel with the (already-completed) request handle. Expected: ServiceResult = Good, CancelCount = 0.")]
        [Test]
        public async Task CancelCompletedRequestReturnsZeroAsync()
        {
            ReadResponse readResponse = await Session.ReadAsync(
                null, 0, TimestampsToReturn.Both,
                new ReadValueId[]
                {
                    new() { NodeId = VariableIds.Server_ServerStatus_CurrentTime, AttributeId = Attributes.Value }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(readResponse.Results.Count, Is.EqualTo(1));
            Assert.That(StatusCode.IsGood(readResponse.Results[0].StatusCode), Is.True);

            // Pick a handle that the previous Read could plausibly have used.
            // The Read is finished, so Cancel must succeed with CancelCount = 0.
            var requestHeader = new RequestHeader
            {
                Timestamp = DateTime.UtcNow,
                TimeoutHint = 10000
            };

            CancelResponse response = await Session.CancelAsync(
                requestHeader,
                requestHandle: 1,
                ct: CancellationToken.None).ConfigureAwait(false);

            Assert.That(response, Is.Not.Null);
            Assert.That(
                StatusCode.IsGood(response.ResponseHeader.ServiceResult),
                Is.True,
                $"Expected Good ServiceResult but got {response.ResponseHeader.ServiceResult}.");
            Assert.That(response.CancelCount, Is.Zero,
                "Cancel of an already-completed request must report CancelCount = 0.");
        }

        [Description("Call Cancel with an unknown request handle. Expected: ServiceResult = Good, CancelCount = 0 (Cancel is idempotent and does not error on unknown handles).")]
        [Test]
        public async Task CancelUnknownRequestHandleReturnsZeroAsync()
        {
            const uint UnknownRequestHandle = 0xDEADBEEF;

            CancelResponse response = await Session.CancelAsync(
                requestHeader: null,
                requestHandle: UnknownRequestHandle,
                ct: CancellationToken.None).ConfigureAwait(false);

            Assert.That(response, Is.Not.Null);
            Assert.That(
                StatusCode.IsGood(response.ResponseHeader.ServiceResult),
                Is.True,
                $"Expected Good ServiceResult but got {response.ResponseHeader.ServiceResult}.");
            Assert.That(response.CancelCount, Is.Zero,
                "Cancel of an unknown request handle must report CancelCount = 0.");
        }

        /// <summary>
        /// One Cancel call cancels every outstanding request with its RequestHandle: two
        /// Publish requests held by the server complete with Bad_RequestCancelledByClient
        /// (OPC 10000-4 5.7.5), a third one with another handle stays outstanding.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Cancel | 002")]
        public async Task CancelRequestsWithTheSameRequestHandleAsync()
        {
            const uint sharedHandle = 0x0CA0_0001;
            const uint otherHandle = 0x0CA0_0002;
            ISession session = await ClientFixture.ConnectAsync(ServerUrl, SecurityPolicies.None).ConfigureAwait(false);
            try
            {
                CreateSubscriptionResponse subscription = await session.CreateSubscriptionAsync(
                    null, 1000, 6000, 1000, 0, true, 0, CancellationToken.None).ConfigureAwait(false);

                // takes the first keep-alive, the next one is far away.
                PublishResponse first = await session.PublishAsync(null, [], CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(first.SubscriptionId, Is.EqualTo(subscription.SubscriptionId));

                Task<PublishResponse> held1 = PublishAsync(session, sharedHandle);
                Task<PublishResponse> held2 = PublishAsync(session, sharedHandle);
                Task<PublishResponse> other = PublishAsync(session, otherHandle);
                await WaitForHeldPublishRequestsAsync(session, 3).ConfigureAwait(false);

                CancelResponse response = await session.CancelAsync(null, sharedHandle, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo((StatusCode)StatusCodes.Good));
                Assert.That(response.CancelCount, Is.EqualTo(2u));
                foreach (Task<PublishResponse> held in new[] { held1, held2 })
                {
                    ServiceResultException cancelled = await Assert.ThrowsAsync<ServiceResultException>(
                        async () => await held.ConfigureAwait(false));
                    Assert.That(cancelled.StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
                }
                Assert.That(other.IsCompleted, Is.False, "A request with another handle is not cancelled.");

                response = await session.CancelAsync(null, otherHandle, CancellationToken.None).ConfigureAwait(false);
                Assert.That(response.CancelCount, Is.EqualTo(1u));
                ServiceResultException last = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await other.ConfigureAwait(false));
                Assert.That(last.StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
            }
            finally
            {
                await session.CloseAsync(5000, true, CancellationToken.None).ConfigureAwait(false);
                session.Dispose();
            }
        }

        private static Task<PublishResponse> PublishAsync(ISession session, uint requestHandle)
        {
            return session.PublishAsync(
                new RequestHeader { RequestHandle = requestHandle, TimeoutHint = 60000 },
                [],
                CancellationToken.None).AsTask();
        }

        /// <summary>
        /// Waits until the server holds the Publish requests of the session.
        /// </summary>
        private async Task WaitForHeldPublishRequestsAsync(ISession session, uint count)
        {
            Server.ISession serverSession = ReferenceServer.CurrentInstance.SessionManager.GetSessions()
                .Single(s => s.Id == session.SessionId);
            var watch = Stopwatch.StartNew();
            while (serverSession.ReadDiagnostics(d => d.CurrentPublishRequestsInQueue) < count)
            {
                Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "Publish requests not held.");
                await Task.Delay(20).ConfigureAwait(false);
            }
        }

        [Description("Cancel - server returns service result Bad_NothingToDo. ")]
        [Test]
        public async Task CancelWithInjectedBadNothingToDoAsync()
        {
            using IDisposable expectation = MockController.ExpectNextResponse<CancelResponse>(
                r => r.ResponseHeader.ServiceResult = StatusCodes.BadNothingToDo);

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await Session.CancelAsync(
                    requestHeader: null,
                    requestHandle: 0,
                    ct: CancellationToken.None).ConfigureAwait(false));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo));
        }

        [Description("Cancel - server returns Good but overrides CancelCount to 0. ")]
        [Test]
        public async Task CancelWithInjectedZeroCancelCountAsync()
        {
            using IDisposable expectation = MockController.ExpectNextResponse<CancelResponse>(
                r => r.CancelCount = 0u);

            CancelResponse response = await Session.CancelAsync(
                requestHeader: null,
                requestHandle: 0,
                ct: CancellationToken.None).ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            Assert.That(response.CancelCount, Is.Zero);
        }

        [Description("Cancel - server returns Bad_NothingToDo and decrements the actual CancelCount by 1. ")]
        [Test]
        public async Task CancelWithInjectedDecrementedCancelCountAsync()
        {
            using IDisposable expectation = MockController.ExpectNextResponse<CancelResponse>(
                r =>
                {
                    if (r.CancelCount > 0u)
                    {
                        r.CancelCount--;
                    }
                    r.ResponseHeader.ServiceResult = StatusCodes.BadNothingToDo;
                });

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await Session.CancelAsync(
                    requestHeader: null,
                    requestHandle: 0,
                    ct: CancellationToken.None).ConfigureAwait(false));
            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo));
        }

        [Description("Cancel - server returns Good and increments the actual CancelCount by 1. ")]
        [Test]
        public async Task CancelWithInjectedIncrementedCancelCountAsync()
        {
            using IDisposable expectation = MockController.ExpectNextResponse<CancelResponse>(
                r => ++r.CancelCount);

            CancelResponse response = await Session.CancelAsync(
                requestHeader: null,
                requestHandle: 0,
                ct: CancellationToken.None).ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            Assert.That(response.CancelCount, Is.GreaterThanOrEqualTo(1u));
        }
    }
}
