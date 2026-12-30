// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
#if NET6_0_OR_GREATER
using Microsoft.Extensions.Hosting;
#endif
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Transport
{
    [TestFixture]
    [NonParallelizable]
    public sealed class WssAdmissionTests
    {
        [Test]
        public async Task SharedHostReclaimsWebSocketFromRemainingListenerAsync()
        {
            await using HttpsTransportListener removed = CreateListener();
            await using HttpsTransportListener remaining = CreateListener();
            var sharedHost = new SharedKestrelHost(
                new SharedHostKey("localhost", 48443),
                "test-certificate");
            sharedHost.AddListener("/removed", removed);
            sharedHost.AddListener("/remaining", remaining);
            Assert.That(sharedHost.RemoveListener(removed), Is.False);

            var accessor = new SharedHostAccessor { Instance = sharedHost };
            var admission = new UaScConnectionAdmission(1, null);
            Assert.That(admission.TryAcquire(null, out UaScConnectionAdmission.Lease? lease), Is.True);
            using (lease)
            {
                Type activityType = typeof(HttpsTransportListener).GetNestedType(
                    "WebSocketActivity",
                    BindingFlags.NonPublic)!;
                object? activity = null;
                try
                {
                    activity = Activator.CreateInstance(
                        activityType,
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                        binder: null,
                        args: [remaining, lease],
                        culture: null)!;
                    string channelId = (string)activityType.GetProperty("ChannelId")!.GetValue(activity)!;
                    object activities = typeof(HttpsTransportListener)
                        .GetField("m_jsonWebSocketActivity", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(remaining)!;
                    Assert.That(
                        activities.GetType().GetMethod("TryAdd")!.Invoke(activities, [channelId, activity]),
                        Is.True);

                    Assert.That(HttpsTransportListener.TryReclaimSharedCapacity(accessor), Is.True);
                    Assert.That(admission.TryAcquire(null, out UaScConnectionAdmission.Lease? replacement), Is.True);
                    replacement!.Dispose();
                }
                finally
                {
                    (activity as IDisposable)?.Dispose();
                }
            }
        }

        /// <summary>
        /// A response the peer does not read protects a JSON WebSocket without a session
        /// only for a short grace: the peer decides how fast it reads, so it could
        /// otherwise hold every connection slot without a credential. A request that is
        /// still being processed keeps its connection, and a further message the peer
        /// has begun does not extend the grace.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ResponseThePeerDoesNotReadProtectsJsonWebSocketOnlyForAGraceAsync(bool beginsNextMessage)
        {
            var clock = new FakeTimeProvider();
            await using HttpsTransportListener listener = CreateListener(clock: clock, channelLifetime: 600_000);
            var admission = new UaScConnectionAdmission(1, null);
            Assert.That(admission.TryAcquire(null, out UaScConnectionAdmission.Lease? lease), Is.True);
            using (lease)
            using (var activity = new ActivityProbe(listener, lease!))
            using (activity.TrackRequest())
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                Assert.That(activity.TryReclaim(), Is.False, "request still being processed");

                using IDisposable sending = activity.TrackSend();
                if (beginsNextMessage)
                {
                    activity.BeginMessage();
                }
                clock.Advance(TcpListenerChannel.SessionlessWriteGrace);
                Assert.That(activity.TryReclaim(), Is.False, "within the write grace");

                clock.Advance(TimeSpan.FromMilliseconds(1));
                Assert.That(activity.TryReclaim(), Is.True);
                Assert.That(admission.TryAcquire(null, out UaScConnectionAdmission.Lease? replacement), Is.True);
                replacement!.Dispose();
            }
        }

        /// <summary>
        /// A peer that has not read a response for the channel lifetime is closed even
        /// when it has a session, as a stalled write closes a binary channel. A
        /// completed send starts a fresh interval for the next response.
        /// </summary>
        [Test]
        public async Task ResponseNotReadForTheChannelLifetimeClosesJsonWebSocketAsync()
        {
            var clock = new FakeTimeProvider();
            var bindings = new Mock<IServerSessionBindingProvider>();
            bindings.Setup(value => value.HasSession(It.IsAny<string>())).Returns(true);
            await using HttpsTransportListener listener = CreateListener(
                clock: clock, channelLifetime: 1000, sessionBindings: bindings.Object);
            var admission = new UaScConnectionAdmission(1, null);
            Assert.That(admission.TryAcquire(null, out UaScConnectionAdmission.Lease? lease), Is.True);
            using (lease)
            using (var activity = new ActivityProbe(listener, lease!))
            using (activity.TrackRequest())
            using (activity.TrackSend())
            {
                IDisposable answered = activity.TrackRequest();
                IDisposable read = activity.TrackSend();
                clock.Advance(TimeSpan.FromMilliseconds(900));
                read.Dispose();
                answered.Dispose();

                // The first response was read: the second one waits from now on.
                clock.Advance(TimeSpan.FromMilliseconds(900));
                Assert.That(admission.TryAcquire(null, out _), Is.False);
                Assert.That(activity.TryReclaim(), Is.False, "the connection serves a session");

                clock.Advance(TimeSpan.FromMilliseconds(600));
                Assert.That(admission.TryAcquire(null, out UaScConnectionAdmission.Lease? replacement), Is.True);
                replacement!.Dispose();
            }
        }

        /// <summary>
        /// Session membership prevents pressure-based JSON eviction, and server keepalives refresh
        /// only that connection's idle deadline.
        /// </summary>
        [TestCase(Profiles.OpcUaWsSubProtocolUaJson)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi)]
        public async Task JsonSessionKeepaliveAndAdmissionProtectionUseConnectionIdentityAsync(string subProtocol)
        {
            var clock = new FakeTimeProvider();
            var bindings = new Mock<IServerSessionBindingProvider>();
            await using HttpsTransportListener listener = CreateListener(
                clock: clock, channelLifetime: 1000, sessionBindings: bindings.Object);
            using var request = new UpgradeRequest();
            request.Context.Request.Headers["Sec-WebSocket-Protocol"] = subProtocol;
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            try
            {
                await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                var activities = (System.Collections.IDictionary)typeof(HttpsTransportListener)
                    .GetField("m_jsonWebSocketActivity", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(listener)!;
                string channelId = activities.Keys.Cast<string>().Single();
                Assert.That(channelId, Is.Not.EqualTo(listener.ListenerId));
                bindings.Setup(value => value.HasSession(channelId)).Returns(true);

                using var rejected = new UpgradeRequest();
                await listener.AcceptWebSocketAsync(rejected.Context).ConfigureAwait(false);
                Assert.That(rejected.UpgradeCalls, Is.Zero);
                Assert.That(rejected.Context.Response.StatusCode, Is.EqualTo(503));
                bindings.Verify(value => value.HasSession(channelId), Times.Once);

                clock.Advance(TimeSpan.FromMilliseconds(1000));
                listener.UpdateChannelLastActiveTime(channelId);
                clock.Advance(TimeSpan.FromMilliseconds(500));
                Assert.That(handler.IsCompleted, Is.False);
                Assert.That(request.Context.RequestAborted.IsCancellationRequested, Is.False);

                bindings.Setup(value => value.HasSession(channelId)).Returns(false);
                using var replacement = new UpgradeRequest();
                Task replacementHandler = listener.AcceptWebSocketAsync(replacement.Context);
                try
                {
                    await replacement.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    Assert.That(replacement.UpgradeCalls, Is.EqualTo(1));
                }
                finally
                {
                    replacement.Context.Abort();
                    await replacementHandler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
            }
            finally
            {
                request.Context.Abort();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// JSON silence and unfinished frames have a fixed channel-lifetime deadline, not a
        /// WebSocket keepalive or a completed-upgrade lifetime.
        /// </summary>
        [TestCase(Profiles.OpcUaWsSubProtocolUaJson, false)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi, false)]
        [TestCase(Profiles.OpcUaWsSubProtocolUaJson, true)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi, true)]
        public async Task JsonWebSocketIdleDeadlineIncludesPartialMessagesAsync(string subProtocol, bool partial)
        {
            var provider = new CountingIsolationProvider(connectionLimit: long.MaxValue, ownerLimit: long.MaxValue);
            var clock = new FakeTimeProvider();
            await using HttpsTransportListener listener = CreateListener(
                provider: provider, clock: clock, channelLifetime: 1000);
            using var request = new UpgradeRequest(partial ? [123] : null, frameCompleted: false);
            request.Context.Request.Headers["Sec-WebSocket-Protocol"] = subProtocol;
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            try
            {
                await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
                clock.Advance(TimeSpan.FromMilliseconds(1000));
                Assert.That(handler.IsCompleted, Is.False);
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                clock.Advance(TimeSpan.FromMilliseconds(500));
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
                request.Socket.Verify(value => value.Abort(), Times.Once);
                await AssertHealthyUpgradeAsync(listener).ConfigureAwait(false);
            }
            finally
            {
                request.Context.Abort();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Rejects a complete message received after inactivity cleanup closes the JSON connection.
        /// </summary>
        [TestCase(Profiles.OpcUaWsSubProtocolUaJson)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi)]
        public async Task ClosedJsonWebSocketDoesNotDispatchCompletedFrameAsync(string subProtocol)
        {
            var clock = new FakeTimeProvider();
            await using HttpsTransportListener listener = CreateListener(clock: clock, channelLifetime: 1000);
            var callback = new Mock<ITransportListenerCallback>();
            callback.Setup(value => value.ProcessRequestAsync(
                It.IsAny<SecureChannelContext>(), It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new FindServersResponse()));
            SetField(listener, "m_callback", callback.Object);
            using var stream = new MemoryStream();
            IServiceMessageContext messageContext = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using (var encoder = new JsonEncoder(stream, messageContext, JsonEncoderOptions.Compact))
            {
                var discovery = new FindServersRequest();
                encoder.EncodeMessage(discovery, discovery.TypeId);
            }
            using var request = new UpgradeRequest(
                stream.ToArray(),
                deferFrame: true,
                cancelRequestOnAbort: false);
            request.Context.Request.Headers["Sec-WebSocket-Protocol"] = subProtocol;
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            try
            {
                await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                clock.Advance(TimeSpan.FromMilliseconds(1500));
                Assert.That(request.Socket.Object.State, Is.EqualTo(WebSocketState.Aborted));

                request.ReleaseFrame();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                callback.Verify(value => value.ProcessRequestAsync(
                    It.IsAny<SecureChannelContext>(), It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()),
                    Times.Never);
            }
            finally
            {
                request.ReleaseFrame();
                request.Context.Abort();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// In-flight JSON requests, including concurrent OpenAPI long polls, are not idle and
        /// cannot be evicted to admit another physical connection.
        /// </summary>
        [TestCase(Profiles.OpcUaWsSubProtocolUaJson)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi)]
        public async Task JsonPendingRequestSurvivesIdleDeadlineAndAdmissionPressureAsync(string subProtocol)
        {
            var clock = new FakeTimeProvider();
            await using HttpsTransportListener listener = CreateListener(clock: clock, channelLifetime: 1000);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<IServiceResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var callback = new Mock<ITransportListenerCallback>();
            callback.Setup(value => value.ProcessRequestAsync(
                It.IsAny<SecureChannelContext>(), It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    entered.TrySetResult(true);
                    return new ValueTask<IServiceResponse>(release.Task);
                });
            SetField(listener, "m_callback", callback.Object);
            using var stream = new MemoryStream();
            IServiceMessageContext messageContext = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            using (var encoder = new JsonEncoder(stream, messageContext, JsonEncoderOptions.Compact))
            {
                var discovery = new FindServersRequest();
                encoder.EncodeMessage(discovery, discovery.TypeId);
            }
            using var request = new UpgradeRequest(stream.ToArray());
            request.Context.Request.Headers["Sec-WebSocket-Protocol"] = subProtocol;
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                clock.Advance(TimeSpan.FromSeconds(10));
                Assert.That(handler.IsCompleted, Is.False);
                using var rejected = new UpgradeRequest();
                await listener.AcceptWebSocketAsync(rejected.Context).ConfigureAwait(false);
                Assert.That(rejected.UpgradeCalls, Is.Zero);
                Assert.That(rejected.Context.Response.StatusCode, Is.EqualTo(503));
                Assert.That(request.Context.RequestAborted.IsCancellationRequested, Is.False);
            }
            finally
            {
                release.TrySetResult(new FindServersResponse());
                request.Context.Abort();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task AcceptedReverseHelloAllowsPausedHandoffWithoutReleasingConnectionAsync(bool stopListener)
        {
            var provider = new CountingIsolationProvider();
            var clock = new FakeTimeProvider();
            await using HttpsTransportListener listener = CreateListener(
                reverse: true, provider: provider, clock: clock);
            var adopted = new TaskCompletionSource<IUaSCByteTransport>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            listener.ConnectionWaiting += (_, args) =>
            {
                args.Accepted = true;
                adopted.TrySetResult(((TcpConnectionWaitingEventArgs)args).Transport);
                return Task.CompletedTask;
            };
            using var request = new UpgradeRequest(CreateReverseHello());
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            IUaSCByteTransport transport = await adopted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            try
            {
                await provider.WaitForHandshakeCompletionAsync().ConfigureAwait(false);
                clock.Advance(TimeSpan.FromMinutes(3));
                Assert.That(handler.IsCompleted, Is.False);
                Assert.That(request.Context.RequestAborted.IsCancellationRequested, Is.False);
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
                if (stopListener)
                {
                    await listener.StopAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                transport.Close();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
        }

        [Test]
        public async Task ReverseConnectionWithoutReverseHelloStillExpiresAsync()
        {
            var provider = new CountingIsolationProvider();
            var clock = new FakeTimeProvider();
            await using HttpsTransportListener listener = CreateListener(
                reverse: true, provider: provider, clock: clock);
            using var request = new UpgradeRequest();
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            try
            {
                await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                clock.Advance(TimeSpan.FromSeconds(119));
                Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.EqualTo(1));
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.EqualTo(1));
                clock.Advance(TimeSpan.FromSeconds(1));
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
                Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            }
            finally
            {
                request.Context.Abort();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task RejectAllLimiterPreventsUacpUpgradeAsync()
        {
            var limiter = new UaScConnectionAdmissionTests.SwitchableLimiter { Allow = false };
            await using HttpsTransportListener listener = CreateListener(limiter);
            for (int i = 0; i < 2; i++)
            {
                using var request = new UpgradeRequest();
                await listener.AcceptWebSocketAsync(request.Context).ConfigureAwait(false);
                Assert.That(request.Context.Response.StatusCode, Is.EqualTo(503));
                Assert.That(request.UpgradeCalls, Is.Zero);
            }
            Assert.That(limiter.Calls, Is.EqualTo(2));
            Assert.That(limiter.LastEndpoint, Is.EqualTo(new IPEndPoint(IPAddress.Loopback, 12345)));
            Assert.That(limiter.Disposed, Is.False);
        }

        [Test]
        public async Task CapacityIncludesPendingUpgradesAndRecoversAfterUpgradeFailureAsync()
        {
            await using HttpsTransportListener listener = CreateListener();
            using var first = new UpgradeRequest
            {
                HoldUpgrade = true,
                UpgradeError = new IOException("upgrade failed")
            };
            Task firstHandler = listener.AcceptWebSocketAsync(first.Context);
            try
            {
                await first.UpgradeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                using var rejected = new UpgradeRequest();
                await listener.AcceptWebSocketAsync(rejected.Context).ConfigureAwait(false);
                Assert.That(rejected.UpgradeCalls, Is.Zero);
                Assert.That(rejected.Context.Response.StatusCode, Is.EqualTo(503));
                first.ReleaseUpgrade.TrySetResult(true);
                await Assert.ThrowsAsync<IOException>(async () =>
                    await firstHandler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
                await AssertHealthyUpgradeAsync(listener).ConfigureAwait(false);
            }
            finally
            {
                first.Context.Abort();
                first.ReleaseUpgrade.TrySetResult(true);
            }
        }

        [Test]
        public async Task RequestCancellationReturnsCapacityAsync()
        {
            await using HttpsTransportListener listener = CreateListener();
            await AssertHealthyUpgradeAsync(listener).ConfigureAwait(false);
            await AssertHealthyUpgradeAsync(listener).ConfigureAwait(false);
        }

        /// <summary>
        /// On .NET Framework the wait for the channel close continued inside the abort and
        /// kept the aborting thread busy until the channel lifetime ended it.
        /// </summary>
        [Test]
        public async Task RequestAbortReturnsWithoutWaitingForTheChannelLifetimeAsync()
        {
            await using HttpsTransportListener listener = CreateListener();
            using var request = new UpgradeRequest();
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            // Hosts abort on a pool thread. It has no synchronization context,
            // so continuations of the cancelled token may run inline.
            var abort = Task.Run(request.Context.Abort);
            try
            {
                await abort.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            finally
            {
                // Closes the connection, which also ends a wait that is still busy.
                await listener.StopAsync().ConfigureAwait(false);
                await abort.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The abort must only end the wait for the channel close. If it also cancelled the
        /// pending inactivity check, the wait would repeat cancelled checks without a pause
        /// until the abort has reached the callback that ends it.
        /// </summary>
        [Test]
        public async Task RequestAbortDoesNotCancelThePendingInactivityCheckAsync()
        {
            var clock = new InactivityCheckClock(
                TimeSpan.FromMilliseconds(TcpMessageLimits.DefaultChannelLifetime / 2));
            await using HttpsTransportListener listener = CreateListener(clock: clock);
            using var request = new UpgradeRequest();
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            Assert.That(clock.StartedChecks, Is.EqualTo(1));

            bool cancelledByAbort = await Task.Run(() =>
            {
                request.Context.Abort();
                return clock.EndedCheckOnCurrentThread;
            }).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            Assert.That(cancelledByAbort, Is.False);
            Assert.That(clock.StartedChecks, Is.EqualTo(1));
        }

        [Test]
        public async Task ListenerStopAbortsPendingUpgradeAsync()
        {
            await using HttpsTransportListener listener = CreateListener();
            using var request = new UpgradeRequest { HoldUpgrade = true };
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            await request.UpgradeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await listener.StopAsync().ConfigureAwait(false);
            Assert.That(request.Context.RequestAborted.IsCancellationRequested, Is.True);
            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false));
            using var rejected = new UpgradeRequest();
            await listener.AcceptWebSocketAsync(rejected.Context).ConfigureAwait(false);
            Assert.That(rejected.UpgradeCalls, Is.Zero);
            Assert.That(rejected.Context.Response.StatusCode, Is.EqualTo(503));
        }

        /// <summary>
        /// A handed-off reverse connection keeps its physical connection alive
        /// but, as on the opc.tcp listeners, no longer holds one of the
        /// MaxChannelCount slots, which bound only pending reverse connections.
        /// </summary>
        [Test]
        public async Task ReverseHandoffKeepsConnectionButReleasesPendingCapacityAsync()
        {
            await using HttpsTransportListener listener = CreateListener(reverse: true);
            var adopted = new TaskCompletionSource<IUaSCByteTransport>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            listener.ConnectionWaiting += (_, args) =>
            {
                args.Accepted = true;
                adopted.TrySetResult(((TcpConnectionWaitingEventArgs)args).Transport);
                return Task.CompletedTask;
            };

            // a reverse connection still waiting for its ReverseHello holds the slot.
            using (var pending = new UpgradeRequest())
            {
                Task pendingHandler = listener.AcceptWebSocketAsync(pending.Context);
                await pending.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                using var rejected = new UpgradeRequest();
                await listener.AcceptWebSocketAsync(rejected.Context).ConfigureAwait(false);
                Assert.That(rejected.UpgradeCalls, Is.Zero);
                Assert.That(rejected.Context.Response.StatusCode, Is.EqualTo(503));
                pending.Context.Abort();
                await pendingHandler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }

            using var request = new UpgradeRequest(CreateReverseHello());
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            IUaSCByteTransport transport = await adopted.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            try
            {
                Assert.That(handler.IsCompleted, Is.False);
                Assert.That(request.Context.RequestAborted.IsCancellationRequested, Is.False);
                await AssertHealthyUpgradeAsync(listener).ConfigureAwait(false);
                Assert.That(handler.IsCompleted, Is.False, "The adopted connection stays open.");
            }
            finally
            {
                transport.Close();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            await AssertHealthyUpgradeAsync(listener).ConfigureAwait(false);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RejectedOrFailedReverseHandoffReturnsCapacityAsync(bool throwCallback)
        {
            var provider = new CountingIsolationProvider();
            await using HttpsTransportListener listener = CreateListener(reverse: true, provider: provider);
            listener.ConnectionWaiting += (_, _) => throwCallback
                ? throw new InvalidOperationException("handoff failed")
                : Task.CompletedTask;
            using var request = new UpgradeRequest(CreateReverseHello());
            await listener.AcceptWebSocketAsync(request.Context).WaitAsync(TimeSpan.FromSeconds(5))
                .ConfigureAwait(false);
            request.Socket.Verify(value => value.Abort(), Times.Once);
            Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            await AssertHealthyUpgradeAsync(listener).ConfigureAwait(false);
        }

        [TestCase(Profiles.OpcUaWsSubProtocolUaJson)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi)]
        public async Task JsonUpgradeUsesPhysicalConnectionAdmissionBeforeUpgradeAsync(string subProtocol)
        {
            var limiter = new UaScConnectionAdmissionTests.SwitchableLimiter { Allow = false };
            await using HttpsTransportListener listener = CreateListener(limiter);
            using var request = new UpgradeRequest { UpgradeError = new IOException("upgrade reached") };
            request.Context.Request.Headers["Sec-WebSocket-Protocol"] = subProtocol;
            await listener.AcceptWebSocketAsync(request.Context).ConfigureAwait(false);
            Assert.That(request.UpgradeCalls, Is.Zero);
            Assert.That(request.Context.Response.StatusCode, Is.EqualTo(503));
            Assert.That(limiter.Calls, Is.EqualTo(1));
        }

        [TestCase(Profiles.OpcUaWsSubProtocolUacp)]
        [TestCase(Profiles.OpcUaWsSubProtocolUaJson)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi)]
        public async Task RuntimeRejectionPrecedesUpgradeAndLegacyLimiterForEveryProfileAsync(string subProtocol)
        {
            var provider = new CountingIsolationProvider(rejectedStage: ResourceIsolationStage.Handshake);
            var limiter = new UaScConnectionAdmissionTests.SwitchableLimiter();
            await using HttpsTransportListener listener = CreateListener(limiter, provider: provider);
            using var request = new UpgradeRequest();
            request.Context.Request.Headers["Sec-WebSocket-Protocol"] = subProtocol;
            await listener.AcceptWebSocketAsync(request.Context).ConfigureAwait(false);
            Assert.That(request.UpgradeCalls, Is.Zero);
            Assert.That(request.Context.Response.StatusCode, Is.EqualTo(503));
            Assert.That(limiter.Calls, Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
        }

        [Test]
        public async Task UpgradeFailureReleasesRuntimeStagesAsync()
        {
            var provider = new CountingIsolationProvider();
            await using HttpsTransportListener listener = CreateListener(provider: provider);
            using var request = new UpgradeRequest { UpgradeError = new IOException("upgrade failed") };
            await Assert.ThrowsAsync<IOException>(async () =>
                await listener.AcceptWebSocketAsync(request.Context).ConfigureAwait(false));
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task HttpBodiesAreRejectedBeforeReadWithoutPretendingToBeConnectionsAsync(bool json)
        {
            var provider = new CountingIsolationProvider(rejectedStage: ResourceIsolationStage.ReassemblyBytes);
            await using HttpsTransportListener listener = CreateListener(provider: provider);
            var context = new DefaultHttpContext();
            using var response = new MemoryStream();
            context.Response.Body = response;
            var body = new Mock<Stream>();
            body.SetupGet(value => value.CanRead).Returns(true);
            context.Request.Body = body.Object;
            context.Request.ContentType = json ? "application/opcua+uajson" : "application/octet-stream";
            if (json)
            {
                await listener.SendJsonAsync(context).ConfigureAwait(false);
            }
            else
            {
                await listener.SendBinaryAsync(context).ConfigureAwait(false);
            }
            Assert.That(context.Response.StatusCode, Is.EqualTo(503));
            Assert.That(provider.Active(ResourceIsolationStage.Connection), Is.Zero);
            Assert.That(provider.Active(ResourceIsolationStage.Handshake), Is.Zero);
            body.VerifyNoOtherCalls();
        }

        /// <summary>
        /// The registry of the listener is replaced while a channel is still being set
        /// up, accepted and waiting for Hello or outbound and connecting: the channel
        /// opens with the new registry, whether or not a cut sees it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task PendingChannelOpensWithTheReplacedRegistryAsync(bool outbound)
        {
            const string endpointUrl = "opc.wss://localhost:4843/pending";
            using Certificate replaced = CertificateBuilder.Create("CN=WssPendingReplaced").CreateForRSA();
            using Certificate current = CertificateBuilder.Create("CN=WssPendingCurrent").CreateForRSA();
            await using HttpsTransportListener listener = CreateListener();
            var descriptions = new List<EndpointDescription>
            {
                new()
                {
                    EndpointUrl = endpointUrl,
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                }
            };
            SetField(listener, "m_descriptions", descriptions);
            typeof(HttpsTransportListener).GetProperty(nameof(HttpsTransportListener.EndpointUrl))!
                .SetValue(listener, new Uri(endpointUrl));
            SetField(listener, "m_serverCertProvider", CreateRegistry(() => replaced));
            using var request = new UpgradeRequest();
            var peer = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            peer.Start();
            Task handler = Task.CompletedTask;
            try
            {
                TcpListenerChannel channel;
                if (outbound)
                {
                    // The peer accepts the connection and never answers the upgrade.
                    listener.CreateReverseConnection(
                        new Uri($"opc.wss://127.0.0.1:{((IPEndPoint)peer.LocalEndpoint).Port}/"), 60_000);
                    channel = GetField<ConcurrentDictionary<TcpServerChannel, byte>>(
                        listener, "m_reverseConnectChannels").Keys.Single();
                }
                else
                {
                    handler = listener.AcceptWebSocketAsync(request.Context);
                    await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    channel = GetField<ConcurrentDictionary<uint, TcpListenerChannel>>(
                        listener, "m_wssChannels").Values.Single();
                }

                SetField(listener, "m_serverCertProvider", CreateRegistry(() => current));

                // Selects the endpoint as the Hello message does.
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                Assert.That(
                    typeof(UaSCUaBinaryChannel).GetMethod("SetEndpointUrl", flags)!.Invoke(channel, [endpointUrl]),
                    Is.True);
                var certificate = (Certificate?)typeof(UaSCUaBinaryChannel)
                    .GetProperty("ServerCertificate", flags)!.GetValue(channel);
                Assert.That(certificate?.Thumbprint, Is.EqualTo(current.Thumbprint));
            }
            finally
            {
                peer.Stop();
                request.Context.Abort();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }

#if HAS_KESTREL_TCP_LISTENER
        /// <summary>
        /// A shared host may already serve a certificate that this listener has not
        /// followed to yet: requests report the certificate of their TLS connection.
        /// </summary>
        [TestCase(Profiles.OpcUaWsSubProtocolUaJson)]
        [TestCase(Profiles.OpcUaWsSubProtocolOpenApi)]
        public async Task JsonWebSocketReportsTheCertificateOfItsTlsConnectionAsync(string subProtocol)
        {
            byte[] previous = [1];
            byte[] served = [2];
            await using HttpsTransportListener listener = CreateListener();
            listener.ServerChannelCertificate = previous;
            var reported = new TaskCompletionSource<ByteString>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callback = new Mock<ITransportListenerCallback>();
            callback.Setup(value => value.ProcessRequestAsync(
                It.IsAny<SecureChannelContext>(), It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()))
                .Returns((SecureChannelContext channel, IServiceRequest _, CancellationToken _) =>
                {
                    reported.TrySetResult(channel.ServerChannelCertificate);
                    return new ValueTask<IServiceResponse>(new FindServersResponse());
                });
            SetField(listener, "m_callback", callback.Object);
            using var stream = new MemoryStream();
            using (var encoder = new JsonEncoder(
                stream, ServiceMessageContext.Create(NUnitTelemetryContext.Create()), JsonEncoderOptions.Compact))
            {
                var discovery = new FindServersRequest();
                encoder.EncodeMessage(discovery, discovery.TypeId);
            }
            using var request = new UpgradeRequest(stream.ToArray());
            request.Context.Request.Protocol = "HTTP/1.1";
            request.Context.Request.Headers["Sec-WebSocket-Protocol"] = subProtocol;
            await using var connection = new KestrelAdmissionTests.TestConnectionContext();

            await HttpsTransportListener.RunHttpsConnectionAsync(
                connection,
                async physical =>
                {
                    foreach (KeyValuePair<Type, object> feature in physical.Features)
                    {
                        request.Context.Features[feature.Key] = feature.Value;
                    }
                    Task handler = listener.AcceptWebSocketAsync(request.Context);
                    try
                    {
                        Assert.That(
                            await reported.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false),
                            Is.EqualTo(ByteString.From(served)));
                    }
                    finally
                    {
                        request.Context.Abort();
                        await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                    }
                },
                new UaScConnectionAdmission(1, null),
                serverCertificate: served).ConfigureAwait(false);
        }
#endif

#if NET6_0_OR_GREATER
        /// <summary>
        /// Rotating an application certificate that is not the TLS certificate
        /// (e.g. ECC) leaves the shared host on the same TLS certificate; the
        /// listener must still cut the WSS SecureChannels that use the rotated
        /// certificate (Part 12 7.10.9).
        /// </summary>
        [Test]
        public async Task SharedHostRotationWithUnchangedTlsCertificateClosesWssChannelsAsync()
        {
            using Certificate tlsCertificate = CertificateBuilder.Create("CN=WssRotationTls").CreateForRSA();
            using Certificate rotatedCertificate = CertificateBuilder.Create("CN=WssRotationEcc").CreateForRSA();
            await using HttpsTransportListener listener = CreateListener();
            var registry = new Mock<ICertificateRegistry>();
            registry.Setup(value => value.AcquireApplicationCertificateBySecurityPolicy(SecurityPolicies.Https))
                .Returns(() => new CertificateEntry(
                    tlsCertificate, new CertificateCollection(), ObjectTypeIds.RsaSha256ApplicationCertificateType));
            SetField(listener, "m_serverCertProvider", registry.Object);
            var key = new SharedHostKey($"wss-rotation-{Guid.NewGuid():N}", 4843);
            typeof(HttpsTransportListener).GetProperty(nameof(HttpsTransportListener.EndpointUrl))!
                .SetValue(listener, new Uri($"opc.wss://{key.Host}:{key.Port}/a"));
            SharedHostLease hostLease = await SharedKestrelHostRegistry.Instance.AcquireAsync(
                key, listener, "/a", _ => new HostBuilder().Build(), tlsCertificate.Thumbprint)
                .ConfigureAwait(false);
            SetField(listener, "m_sharedHostLease", hostLease);
            SetField(listener, "m_pinnedServerCert", tlsCertificate.AddRef());

            using var request = new UpgradeRequest();
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            // The channel negotiated the certificate that is rotated now.
            var channels = (ConcurrentDictionary<uint, TcpListenerChannel>)typeof(HttpsTransportListener)
                .GetField("m_wssChannels", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(listener)!;
            TcpListenerChannel channel = channels.Values.Single();
            typeof(UaSCUaBinaryChannel)
                .GetProperty("ServerCertificate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(channel, rotatedCertificate.AddRef());

            await listener.CloseChannelsForCertificateAsync(rotatedCertificate).ConfigureAwait(false);

            await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            Assert.That(SharedKestrelHostRegistry.Instance.ListenerCount(key), Is.EqualTo(1),
                "The listener stays on the shared host.");
            await AssertHealthyUpgradeAsync(listener).ConfigureAwait(false);
        }

        /// <summary>
        /// Another listener of the shared host rotated the TLS certificate already.
        /// This listener follows with its pinned certificate and keeps the
        /// connections that were accepted with the new one.
        /// </summary>
        [Test]
        public async Task SharedHostRotatedByAnotherListenerKeepsNewWssChannelsAsync()
        {
            using Certificate previous = CertificateBuilder.Create("CN=WssPreviousTls").CreateForRSA();
            using Certificate current = CertificateBuilder.Create("CN=WssCurrentTls").CreateForRSA();
            await using HttpsTransportListener listener = CreateListener();
            var registry = new Mock<ICertificateRegistry>();
            registry.Setup(value => value.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()))
                .Returns(() => new CertificateEntry(
                    current, new CertificateCollection(), ObjectTypeIds.RsaSha256ApplicationCertificateType));
            SetField(listener, "m_serverCertProvider", registry.Object);
            var key = new SharedHostKey($"wss-rotated-{Guid.NewGuid():N}", 4843);
            typeof(HttpsTransportListener).GetProperty(nameof(HttpsTransportListener.EndpointUrl))!
                .SetValue(listener, new Uri($"opc.wss://{key.Host}:{key.Port}/a"));
            SharedHostLease hostLease = await SharedKestrelHostRegistry.Instance.AcquireAsync(
                key, listener, "/a", _ => new HostBuilder().Build(), current.Thumbprint)
                .ConfigureAwait(false);
            SetField(listener, "m_sharedHostLease", hostLease);
            SetField(listener, "m_pinnedServerCert", previous.AddRef());

            using var request = new UpgradeRequest();
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            await listener.CloseChannelsForCertificateAsync(previous).ConfigureAwait(false);

            request.Socket.Verify(value => value.Abort(), Times.Never);
            Assert.That(handler.IsCompleted, Is.False);
            var pinned = (Certificate)typeof(HttpsTransportListener)
                .GetField("m_pinnedServerCert", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(listener)!;
            Assert.That(pinned.Thumbprint, Is.EqualTo(current.Thumbprint));

            request.Context.Abort();
            await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }

        /// <summary>
        /// Another listener moved the shared host to a certificate and was removed. When
        /// the previous certificate is current again, it matches the pinned one of this
        /// listener, but the host still has to be moved back to it.
        /// </summary>
        [Test]
        public async Task SharedHostServingAnotherCertificateIsRotatedToThePinnedOneAsync()
        {
            using Certificate pinned = CertificateBuilder.Create("CN=WssPinnedTls").CreateForRSA();
            using Certificate served = CertificateBuilder.Create("CN=WssServedTls").CreateForRSA();
            await using HttpsTransportListener listener = CreateListener();
            SetField(listener, "m_serverCertProvider", CreateRegistry(() => pinned));
            SharedHostKey key = await JoinSharedHostAsync(listener, pinned, served).ConfigureAwait(false);

            await listener.CloseChannelsForCertificateAsync(served).ConfigureAwait(false);

            Assert.That(
                await SharedKestrelHostRegistry.Instance.IsServingCertificateAsync(
                    key, listener, pinned.Thumbprint).ConfigureAwait(false),
                Is.True);
        }

        /// <summary>
        /// A failed rotation leaves the shared host on the previous certificate, while the
        /// listener has pinned the new one already. The next cut rotates the host again. When
        /// it fails too, the host is restored with the certificate it served, not the pinned one.
        /// </summary>
        [Test]
        public async Task FailedSharedHostRotationIsRetriedByTheNextCutAsync()
        {
            using Certificate previous = CertificateBuilder.Create("CN=WssRetryPrevious").CreateForRSA();
            using Certificate current = CertificateBuilder.Create("CN=WssRetryCurrent").CreateForRSA();
            await using HttpsTransportListener listener = CreateListener();
            SetField(listener, "m_serverCertProvider", CreateRegistry(() => current));
            listener.StartupContributors = [new FailNewHostContributor()];
            SharedHostKey key = await JoinSharedHostAsync(
                listener, previous, previous).ConfigureAwait(false);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.That(
                    async () => await listener.CloseChannelsForCertificateAsync(previous).ConfigureAwait(false),
                    Throws.InvalidOperationException.With.Message.EqualTo(FailNewHostContributor.Error));
                Assert.That(
                    await GetServedThumbprintAsync(key).ConfigureAwait(false),
                    Is.EqualTo(previous.Thumbprint).IgnoreCase,
                    "The host was restored.");
            }

            await listener.CloseChannelsForCertificateAsync(previous).ConfigureAwait(false);

            Assert.That(
                await GetServedThumbprintAsync(key).ConfigureAwait(false),
                Is.EqualTo(current.Thumbprint).IgnoreCase);
        }

        /// <summary>
        /// Connects to the host and returns the thumbprint of the TLS certificate it presents.
        /// </summary>
        private static async Task<string> GetServedThumbprintAsync(SharedHostKey key)
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, key.Port).ConfigureAwait(false);
            string thumbprint = string.Empty;
#pragma warning disable CA5359 // The test only reads the certificate.
            using var tls = new System.Net.Security.SslStream(
                client.GetStream(),
                false,
                (_, certificate, _, _) =>
                {
                    thumbprint = certificate!.GetCertHashString();
                    return true;
                });
#pragma warning restore CA5359
            await tls.AuthenticateAsClientAsync("localhost").ConfigureAwait(false);
            return thumbprint;
        }

        /// <summary>
        /// Registers the listener on a stub shared host. A rotation then starts a real one.
        /// </summary>
        private static async Task<SharedHostKey> JoinSharedHostAsync(
            HttpsTransportListener listener,
            Certificate pinned,
            Certificate served)
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var key = new SharedHostKey("127.0.0.1", ((IPEndPoint)probe.LocalEndpoint).Port);
            probe.Stop();
            typeof(HttpsTransportListener).GetProperty(nameof(HttpsTransportListener.EndpointUrl))!
                .SetValue(listener, new Uri($"opc.wss://{key.Host}:{key.Port}/a"));
            SharedHostLease hostLease = await SharedKestrelHostRegistry.Instance.AcquireAsync(
                key,
                listener,
                "/a",
                accessor =>
                {
                    accessor.Instance!.OwnCertificate(served.AsX509Certificate2(), served);
                    return new HostBuilder().Build();
                },
                served.Thumbprint).ConfigureAwait(false);
            SetField(listener, "m_sharedHostLease", hostLease);
            SetField(listener, "m_pinnedServerCert", pinned.AddRef());
            return key;
        }

        /// <summary>
        /// Fails the first two hosts for the new certificate. Each of them is followed by
        /// the host that restores the previous certificate, which starts.
        /// </summary>
        private sealed class FailNewHostContributor :
            IHttpsListenerStartupContributor, IHttpsListenerServiceContributor
        {
            public const string Error = "The new host does not start.";

            public void Configure(
                Microsoft.AspNetCore.Builder.IApplicationBuilder appBuilder, HttpsTransportListener listener)
            {
            }

            public void ConfigureServices(
                Microsoft.Extensions.DependencyInjection.IServiceCollection services,
                HttpsTransportListener listener)
            {
                if (m_builds++ is 0 or 2)
                {
                    throw new InvalidOperationException(Error);
                }
            }

            private int m_builds;
        }
#endif

        private static ICertificateRegistry CreateRegistry(Func<Certificate> certificate)
        {
            var registry = new Mock<ICertificateRegistry>();
            registry.Setup(value => value.AcquireApplicationCertificateBySecurityPolicy(It.IsAny<string>()))
                .Returns(() =>
                {
                    using var issuers = new CertificateCollection();
                    return new CertificateEntry(
                        certificate(), issuers, ObjectTypeIds.RsaSha256ApplicationCertificateType);
                });
            return registry.Object;
        }

        private static async Task AssertHealthyUpgradeAsync(HttpsTransportListener listener)
        {
            using var request = new UpgradeRequest();
            Task handler = listener.AcceptWebSocketAsync(request.Context);
            try
            {
                await request.ReceiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.That(request.UpgradeCalls, Is.EqualTo(1));
                Assert.That(handler.IsCompleted, Is.False);
            }
            finally
            {
                request.Context.Abort();
                await handler.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            request.Socket.Verify(value => value.Abort(), Times.Once);
        }

        private static HttpsTransportListener CreateListener(
            IConnectionRateLimiter? limiter = null,
            bool reverse = false,
            IServerResourceIsolationProvider? provider = null,
            TimeProvider? clock = null,
            int channelLifetime = TcpMessageLimits.DefaultChannelLifetime,
            IServerSessionBindingProvider? sessionBindings = null)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var listener = new HttpsTransportListener(Utils.UriSchemeWss, telemetry)
            {
                TimeProvider = clock ?? TimeProvider.System
            };
            SetField(listener, "m_admission", new UaScConnectionAdmission(
                1, limiter, provider, timeProvider: clock, limitPendingHandshakesOnly: reverse));
            SetField(listener, "m_quotas", new ChannelQuotas(ServiceMessageContext.Create(telemetry))
            {
                ResourceIsolationProvider = provider,
                ChannelLifetime = channelLifetime,
                SessionBindingProvider = sessionBindings
            });
            SetField(listener, "m_bufferManager", new BufferManager(DefaultBufferManagerFactory.Instance
                .Create("wss-admission", 65536, telemetry)));
            SetField(listener, "m_descriptions", new List<EndpointDescription>());
            SetField(listener, "m_callback", Mock.Of<ITransportListenerCallback>());
            SetField(listener, "m_serverCertProvider", Mock.Of<ICertificateRegistry>());
            SetField(listener, "m_reverseConnectListener", reverse);
            return listener;
        }

        private static T GetField<T>(HttpsTransportListener listener, string name)
        {
            return (T)typeof(HttpsTransportListener)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(listener)!;
        }

        private static void SetField<T>(HttpsTransportListener listener, string name, T value)
        {
            typeof(HttpsTransportListener).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(listener, value);
        }

        internal static byte[] CreateReverseHello()
        {
            IServiceMessageContext context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            byte[] buffer = new byte[256];
            using var encoder = new BinaryEncoder(buffer, 0, buffer.Length, context);
            encoder.WriteUInt32(null, TcpMessageType.ReverseHello);
            encoder.WriteUInt32(null, 0);
            encoder.WriteString(null, "urn:test:server");
            encoder.WriteString(null, "opc.tcp://localhost:4840");
            int length = encoder.Close();
            BitConverter.GetBytes(length).CopyTo(buffer, 4);
            return buffer.AsSpan(0, length).ToArray();
        }

        private sealed class UpgradeRequest : IDisposable
        {
            public UpgradeRequest(
                byte[]? frame = null,
                bool frameCompleted = true,
                bool deferFrame = false,
                bool cancelRequestOnAbort = true)
            {
                m_frame = frame;
                m_frameCompleted = frameCompleted;
                m_deferFrame = deferFrame;
                m_cancelRequestOnAbort = cancelRequestOnAbort;
                Context = new DefaultHttpContext();
                Context.Response.Body = new MemoryStream();
                Context.Request.Headers["Sec-WebSocket-Protocol"] = Profiles.OpcUaWsSubProtocolUacp;
                Context.Connection.RemoteIpAddress = IPAddress.Loopback;
                Context.Connection.RemotePort = 12345;
                var lifetime = new Mock<IHttpRequestLifetimeFeature>();
                lifetime.SetupGet(value => value.RequestAborted).Returns(m_aborted.Token);
                lifetime.Setup(value => value.Abort()).Callback(m_aborted.Cancel);
                Context.Features.Set(lifetime.Object);
                var feature = new Mock<IHttpWebSocketFeature>();
                feature.SetupGet(value => value.IsWebSocketRequest).Returns(true);
                feature.Setup(value => value.AcceptAsync(It.IsAny<WebSocketAcceptContext>()))
                    .Returns(AcceptAsync);
                Context.Features.Set(feature.Object);
                Socket.SetupGet(value => value.State).Returns(WebSocketState.Open);
                Socket.Setup(value => value.Abort()).Callback(() =>
                {
                    if (Context.Request.Headers["Sec-WebSocket-Protocol"] != Profiles.OpcUaWsSubProtocolUacp)
                    {
                        Socket.SetupGet(value => value.State).Returns(WebSocketState.Aborted);
                        if (m_cancelRequestOnAbort && !m_aborted.IsCancellationRequested)
                        {
                            m_aborted.Cancel();
                        }
                    }
                });
                Socket.Setup(value => value.ReceiveAsync(
                    It.IsAny<ArraySegment<byte>>(), It.IsAny<CancellationToken>())).Returns(ReceiveAsync);
                Socket.Setup(value => value.SendAsync(
                    It.IsAny<ArraySegment<byte>>(), It.IsAny<WebSocketMessageType>(),
                    It.IsAny<bool>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            }

            public DefaultHttpContext Context { get; }
            public Mock<WebSocket> Socket { get; } = new() { CallBase = true };

            public TaskCompletionSource<bool> UpgradeEntered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> ReleaseUpgrade { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> ReceiveEntered { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public int UpgradeCalls { get; private set; }
            public bool HoldUpgrade { get; set; }
            public Exception? UpgradeError { get; set; }

            /// <summary>
            /// Releases a test frame after the receive operation has begun.
            /// </summary>
            public void ReleaseFrame()
            {
                m_releaseFrame.TrySetResult(true);
            }

            public void Dispose()
            {
                m_aborted.Cancel();
                m_aborted.Dispose();
                Context.Response.Body.Dispose();
            }

            private async Task<WebSocket> AcceptAsync(WebSocketAcceptContext _)
            {
                UpgradeCalls++;
                UpgradeEntered.TrySetResult(true);
                if (HoldUpgrade)
                {
                    await ReleaseUpgrade.Task.WaitAsync(Context.RequestAborted).ConfigureAwait(false);
                }
                if (UpgradeError != null)
                {
                    throw UpgradeError;
                }
                return Socket.Object;
            }

            private async Task<WebSocketReceiveResult> ReceiveAsync(
                ArraySegment<byte> buffer, CancellationToken ct)
            {
                byte[]? frame = Interlocked.Exchange(ref m_frame, null);
                if (frame != null)
                {
                    if (m_deferFrame)
                    {
                        ReceiveEntered.TrySetResult(true);
                        await m_releaseFrame.Task.ConfigureAwait(false);
                    }
                    frame.CopyTo(buffer.Array!, buffer.Offset);
                    return new WebSocketReceiveResult(frame.Length, WebSocketMessageType.Binary, m_frameCompleted);
                }
                ReceiveEntered.TrySetResult(true);
                var pending = new TaskCompletionSource<WebSocketReceiveResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                using (ct.Register(() => pending.TrySetCanceled()))
                {
                    return await pending.Task.ConfigureAwait(false);
                }
            }

            private readonly CancellationTokenSource m_aborted = new();
            private byte[]? m_frame;
            private readonly bool m_deferFrame;
            private readonly bool m_cancelRequestOnAbort;

            private readonly TaskCompletionSource<bool> m_releaseFrame =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            /// <summary>
            /// Whether the supplied test frame completes its message.
            /// </summary>
            private readonly bool m_frameCompleted;
        }

        /// <summary>
        /// Observes the timers of the periodic inactivity check of a binary WebSocket.
        /// </summary>
        private sealed class InactivityCheckClock(TimeSpan checkPeriod) : FakeTimeProvider
        {
            public int StartedChecks => Volatile.Read(ref m_startedChecks);

            /// <summary>
            /// Whether the current thread ended a check. Read it on the observed
            /// thread before other work can run there.
            /// </summary>
            public bool EndedCheckOnCurrentThread =>
                Volatile.Read(ref m_endingThread) == Environment.CurrentManagedThreadId;

            public override ITimer CreateTimer(
                TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                ITimer timer = base.CreateTimer(callback, state, dueTime, period);
                if (dueTime != checkPeriod || period != Timeout.InfiniteTimeSpan)
                {
                    return timer;
                }
                Interlocked.Increment(ref m_startedChecks);
                return new CheckTimer(this, timer);
            }

            private sealed class CheckTimer(InactivityCheckClock clock, ITimer timer) : ITimer
            {
                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    return timer.Change(dueTime, period);
                }

                public void Dispose()
                {
                    Volatile.Write(ref clock.m_endingThread, Environment.CurrentManagedThreadId);
                    timer.Dispose();
                }

                public ValueTask DisposeAsync()
                {
                    Dispose();
                    return default;
                }
            }

            private int m_startedChecks;
            private int m_endingThread;
        }

        /// <summary>
        /// Drives the listener's private per-socket activity tracker.
        /// </summary>
        private sealed class ActivityProbe : IDisposable
        {
            public ActivityProbe(HttpsTransportListener listener, UaScConnectionAdmission.Lease lease)
            {
                m_type = typeof(HttpsTransportListener).GetNestedType("WebSocketActivity", BindingFlags.NonPublic)!;
                m_activity = Activator.CreateInstance(
                    m_type,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null,
                    args: [listener, lease],
                    culture: null)!;
            }

            public IDisposable TrackRequest()
            {
                object?[] args = [null];
                Assert.That(m_type.GetMethod("TryTrackRequest")!.Invoke(m_activity, args), Is.True);
                return (IDisposable)args[0]!;
            }

            public IDisposable TrackSend()
            {
                return (IDisposable)m_type.GetMethod("TrackSend")!.Invoke(m_activity, null)!;
            }

            public void BeginMessage()
            {
                m_type.GetMethod("BeginMessage")!.Invoke(m_activity, null);
            }

            public bool TryReclaim()
            {
                return (bool)m_type.GetMethod("TryReclaim")!.Invoke(m_activity, null)!;
            }

            public void Dispose()
            {
                ((IDisposable)m_activity).Dispose();
            }

            private readonly Type m_type;
            private readonly object m_activity;
        }
    }
}
