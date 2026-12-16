// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client.Historian;
using Opc.Ua.Client.Tests.SessionContexts;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests.Historian
{
    /// <summary>
    /// Verifies retained history cursor ownership and failure-preserving cleanup.
    /// </summary>
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public sealed class HistoryClientGenerationTests
    {
        /// <summary>
        /// A normal cursor reuses the original token and consumes the server's point exactly once.
        /// </summary>
        [Test]
        public async Task PagingUsesOriginalContextAcrossMoveNextCalls()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (request, _) =>
            {
                var history = (HistoryReadRequest)request;
                return new ValueTask<IServiceResponse>(history.NodesToRead[0].ContinuationPoint.IsEmpty
                    ? Page(1, s_point) : Page(2));
            };
            await using SessionRequestContext context =
                await SessionRequestContext.CaptureAsync(fixture.ManagedSession).ConfigureAwait(false);
            var client = new HistoryClient(context.Session, new HistoryClientOptions { BindSessionGeneration = true });
            await using IAsyncEnumerator<DataValue> cursor = Read(client).GetAsyncEnumerator();
            Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            Assert.That(cursor.Current.WrappedValue.TryGetValue(out int first), Is.True);
            Assert.That(first, Is.EqualTo(1));
            Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            Assert.That(cursor.Current.WrappedValue.TryGetValue(out int second), Is.True);
            Assert.That(second, Is.EqualTo(2));
            Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.False);
            Assert.That(fixture.Requests, Has.Count.EqualTo(2));
            Assert.That(((HistoryReadRequest)fixture.Requests[1]).NodesToRead[0].ContinuationPoint,
                Is.EqualTo(s_point));
            Assert.That(fixture.Requests.All(request =>
                request.RequestHeader.AuthenticationToken == NodeId.Parse("s=original-token")), Is.True);
        }

        /// <summary>
        /// Replacement between pages prevents both the next read and old-point cleanup from reaching the server.
        /// </summary>
        [Test]
        public async Task OptInPagingNeverSendsOldPointToReplacement()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (_, _) => new ValueTask<IServiceResponse>(Page(1, s_point));
            var client = new HistoryClient(fixture.ManagedSession,
                new HistoryClientOptions { BindSessionGeneration = true });
            await using IAsyncEnumerator<DataValue> cursor = Read(client).GetAsyncEnumerator();
            Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            fixture.Recreate();
            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await cursor.MoveNextAsync().ConfigureAwait(false)))!;
            Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(fixture.Requests, Has.Count.EqualTo(1));
            Assert.That(fixture.ManagedSession.SessionId, Is.EqualTo(NodeId.Parse("s=replacement-session")));
        }

        /// <summary>
        /// Early disposal still releases the original point after cancellation of the read token.
        /// </summary>
        [Test]
        public async Task EarlyDisposeReleasesOriginalPointWithoutCancelledToken()
        {
            await using var fixture = new SessionRequestContextTestContext();
            using var cancellation = new CancellationTokenSource();
            CancellationToken releaseToken = cancellation.Token;
            fixture.Handler = (request, token) =>
            {
                var history = (HistoryReadRequest)request;
                if (history.ReleaseContinuationPoints)
                {
                    releaseToken = token;
                }
                return new ValueTask<IServiceResponse>(history.ReleaseContinuationPoints ? Page(0) : Page(1, s_point));
            };
            var client = new HistoryClient(fixture.ManagedSession,
                new HistoryClientOptions { BindSessionGeneration = true });
            IAsyncEnumerator<DataValue> cursor = Read(client, cancellation.Token).GetAsyncEnumerator();
            try
            {
                Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
                await cancellation.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                await cursor.DisposeAsync().ConfigureAwait(false);
            }
            Assert.That(fixture.Requests, Has.Count.EqualTo(2));
            var release = (HistoryReadRequest)fixture.Requests[1];
            Assert.That(release.ReleaseContinuationPoints, Is.True);
            Assert.That(release.NodesToRead[0].ContinuationPoint, Is.EqualTo(s_point));
            Assert.That(release.NodesToRead[0].NodeId, Is.EqualTo(new NodeId(10u, 1)));
            Assert.That(release.RequestHeader.AuthenticationToken, Is.EqualTo(NodeId.Parse("s=original-token")));
            Assert.That(releaseToken, Is.EqualTo(CancellationToken.None));
            Assert.That(fixture.InnerSession.Connected, Is.True);
        }

        /// <summary>
        /// A failed release is logged while the original page failure remains the thrown exception.
        /// </summary>
        [Test]
        public async Task CleanupFailureIsLoggedWithoutMaskingPrimaryReadFailure()
        {
            using var logs = new RecordingLoggerProvider();
            ITelemetryContext telemetry = DefaultTelemetry.Create(
                builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            await using var fixture = new SessionRequestContextTestContext(telemetry);
            var primary = new ServiceResultException(StatusCodes.BadHistoryOperationUnsupported);
            var cleanup = new InvalidOperationException("scripted cleanup failure");
            fixture.Handler = (request, _) =>
            {
                var history = (HistoryReadRequest)request;
                if (history.ReleaseContinuationPoints)
                {
                    throw cleanup;
                }
                if (!history.NodesToRead[0].ContinuationPoint.IsEmpty)
                {
                    throw primary;
                }
                return new ValueTask<IServiceResponse>(Page(1, s_point));
            };
            var client = new HistoryClient(fixture.ManagedSession,
                new HistoryClientOptions { BindSessionGeneration = true });
            await using IAsyncEnumerator<DataValue> cursor = Read(client).GetAsyncEnumerator();
            Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await cursor.MoveNextAsync().ConfigureAwait(false)))!;
            Assert.That(failure, Is.SameAs(primary));
            RecordedLogRecord record = logs.Records.Single(value => value.EventId.Id == ClientEventIds.HistoryClient);
            Assert.That(record.Exception, Is.SameAs(cleanup));
            Assert.That(record.LogLevel, Is.EqualTo(LogLevel.Warning));
            Assert.That(record.Message, Does.Not.Contain("retained-point"));
            Assert.That(fixture.Requests, Has.Count.EqualTo(3));
        }

        /// <summary>
        /// The release timeout bounds a release that the server does not answer, and the
        /// callback learns that the point may still be held.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task ReleaseTimeoutBoundsTheReleaseAndReportsBadTimeout(CancellationToken testCt)
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = async (request, token) =>
            {
                if (((HistoryReadRequest)request).ReleaseContinuationPoints)
                {
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                return Page(1, s_point);
            };
            var released = new List<(NodeId NodeId, ServiceResult Result)>();
            var client = new HistoryClient(fixture.ManagedSession, new HistoryClientOptions
            {
                ContinuationPointReleaseTimeout = TimeSpan.FromMilliseconds(50),
                ContinuationPointReleased = (nodeId, result) => released.Add((nodeId, result))
            });

            IAsyncEnumerator<DataValue> cursor = Read(client, testCt).GetAsyncEnumerator(testCt);
            Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            await cursor.DisposeAsync().AsTask().WaitAsync(testCt).ConfigureAwait(false);

            Assert.That(released, Has.Count.EqualTo(1));
            Assert.That(released[0].NodeId, Is.EqualTo(new NodeId(10u, 1)));
            Assert.That(released[0].Result.StatusCode, Is.EqualTo(StatusCodes.BadTimeout));
        }

        /// <summary>
        /// The release token cancels a pending release, independently of the token of the
        /// enumeration, which is already cancelled.
        /// </summary>
        [Test]
        [CancelAfter(10_000)]
        public async Task ReleaseTokenCancelsThePendingReleaseAndReportsBadRequestCancelledByClient(
            CancellationToken testCt)
        {
            await using var fixture = new SessionRequestContextTestContext();
            using var shutdown = new CancellationTokenSource();
            using var enumeration = new CancellationTokenSource();
            var releaseStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Handler = async (request, token) =>
            {
                if (((HistoryReadRequest)request).ReleaseContinuationPoints)
                {
                    Assert.That(token.IsCancellationRequested, Is.False);
                    releaseStarted.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
                }
                return Page(1, s_point);
            };
            var released = new List<ServiceResult>();
            var client = new HistoryClient(fixture.ManagedSession, new HistoryClientOptions
            {
                ContinuationPointReleaseToken = shutdown.Token,
                ContinuationPointReleased = (_, result) => released.Add(result)
            });

            IAsyncEnumerator<DataValue> cursor = Read(client, enumeration.Token)
                .GetAsyncEnumerator(CancellationToken.None);
            Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            await enumeration.CancelAsync().ConfigureAwait(false);
            ValueTask disposal = cursor.DisposeAsync();
            await releaseStarted.Task.WaitAsync(testCt).ConfigureAwait(false);
            await shutdown.CancelAsync().ConfigureAwait(false);
            await disposal.AsTask().WaitAsync(testCt).ConfigureAwait(false);

            Assert.That(released, Has.Count.EqualTo(1));
            Assert.That(released[0].StatusCode, Is.EqualTo(StatusCodes.BadRequestCancelledByClient));
        }

        /// <summary>
        /// The callback receives the outcome of every attempt: Good when the server released
        /// the point, and the status of the node when it did not.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task ReleaseCallbackReceivesTheStatusOfTheNode(bool released)
        {
            StatusCode statusCode = released ? StatusCodes.Good : StatusCodes.BadContinuationPointInvalid;
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (request, _) => new ValueTask<IServiceResponse>(
                ((HistoryReadRequest)request).ReleaseContinuationPoints
                    ? new HistoryReadResponse { Results = [new HistoryReadResult { StatusCode = statusCode }] }
                    : Page(1, s_point));
            var outcomes = new List<(NodeId NodeId, ServiceResult Result)>();
            var client = new HistoryClient(fixture.ManagedSession, new HistoryClientOptions
            {
                ContinuationPointReleased = (nodeId, result) => outcomes.Add((nodeId, result))
            });

            await using (IAsyncEnumerator<DataValue> cursor = Read(client).GetAsyncEnumerator())
            {
                Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            }

            Assert.That(outcomes, Has.Count.EqualTo(1));
            Assert.That(outcomes[0].NodeId, Is.EqualTo(new NodeId(10u, 1)));
            Assert.That(outcomes[0].Result.StatusCode, Is.EqualTo(statusCode));
            var release = (HistoryReadRequest)fixture.Requests[1];
            Assert.That(release.ReleaseContinuationPoints, Is.True);
            Assert.That(release.NodesToRead[0].ContinuationPoint, Is.EqualTo(s_point));
        }

        /// <summary>
        /// A callback that throws is logged, and the primary failure of the enumeration is
        /// still the exception the caller sees.
        /// </summary>
        [Test]
        public async Task ReleaseCallbackFailureIsLoggedWithoutMaskingPrimaryReadFailure()
        {
            using var logs = new RecordingLoggerProvider();
            ITelemetryContext telemetry = DefaultTelemetry.Create(
                builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
            await using var fixture = new SessionRequestContextTestContext(telemetry);
            var primary = new ServiceResultException(StatusCodes.BadHistoryOperationUnsupported);
            var callbackFailure = new InvalidOperationException("scripted callback failure");
            fixture.Handler = (request, _) =>
            {
                var history = (HistoryReadRequest)request;
                if (history.ReleaseContinuationPoints)
                {
                    return new ValueTask<IServiceResponse>(Page(0));
                }
                if (!history.NodesToRead[0].ContinuationPoint.IsEmpty)
                {
                    throw primary;
                }
                return new ValueTask<IServiceResponse>(Page(1, s_point));
            };
            int calls = 0;
            var client = new HistoryClient(fixture.ManagedSession, new HistoryClientOptions
            {
                ContinuationPointReleased = (_, _) =>
                {
                    calls++;
                    throw callbackFailure;
                }
            });
            await using IAsyncEnumerator<DataValue> cursor = Read(client).GetAsyncEnumerator();
            Assert.That(await cursor.MoveNextAsync().ConfigureAwait(false), Is.True);
            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(
                async () => await cursor.MoveNextAsync().ConfigureAwait(false)))!;

            Assert.That(failure, Is.SameAs(primary));
            Assert.That(calls, Is.EqualTo(1));
            RecordedLogRecord record = logs.Records.Single(
                value => value.EventId.Id == ClientEventIds.HistoryClient + 1);
            Assert.That(record.Exception, Is.SameAs(callbackFailure));
            Assert.That(record.LogLevel, Is.EqualTo(LogLevel.Warning));
        }

        /// <summary>
        /// Annotation-node resolution cannot silently become the first history read on another server session.
        /// </summary>
        [Test]
        public async Task AnnotationResolutionAndPagingShareTheCapturedGeneration()
        {
            await using var fixture = new SessionRequestContextTestContext();
            fixture.Handler = (_, _) =>
            {
                fixture.Recreate();
                return new ValueTask<IServiceResponse>(new TranslateBrowsePathsToNodeIdsResponse
                {
                    Results =
                    [
                        new BrowsePathResult
                        {
                            Targets =
                            [
                                new BrowsePathTarget
                                {
                                    TargetId = new ExpandedNodeId(12u, 1),
                                    RemainingPathIndex = uint.MaxValue
                                }
                            ]
                        }
                    ]
                });
            };
            var client = new HistoryClient(fixture.ManagedSession,
                new HistoryClientOptions { BindSessionGeneration = true });
            ServiceResultException failure = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                await foreach (Annotation annotation in client.ReadAnnotationsAsync(
                    new NodeId(10u, 1), s_start, s_start.AddHours(1)).ConfigureAwait(false))
                {
                    Assert.Fail($"Unexpected annotation: {annotation.Message}");
                }
            }))!;
            Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadSessionIdInvalid));
            Assert.That(fixture.Requests, Has.Count.EqualTo(1));
            Assert.That(fixture.Requests[0], Is.TypeOf<TranslateBrowsePathsToNodeIdsRequest>());
        }

        /// <summary>
        /// Creates one small historical response.
        /// </summary>
        private static HistoryReadResponse Page(int value, ByteString point = default)
        {
            return new HistoryReadResponse
            {
                Results =
                [
                    new HistoryReadResult
                    {
                        ContinuationPoint = point,
                        HistoryData = new ExtensionObject(new HistoryData
                        {
                            DataValues = [new DataValue(Variant.From(value))]
                        })
                    }
                ]
            };
        }

        /// <summary>
        /// Starts a deterministic time-range query.
        /// </summary>
        private static IAsyncEnumerable<DataValue> Read(HistoryClient client, CancellationToken ct = default)
        {
            return client.ReadRawAsync(new NodeId(10u, 1), s_start, s_start.AddHours(1), cancellationToken: ct);
        }

        private static readonly DateTime s_start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly ByteString s_point = ByteString.From("retained-point"u8);
    }
}
