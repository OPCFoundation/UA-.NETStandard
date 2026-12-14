// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Regression tests for Issue #4863: reverse connect connection admission must not
    /// be blocked by unrelated server sessions or an existing connection.
    /// </summary>
    [TestFixture]
    [Category("ReverseConnect")]
    [NonParallelizable]
    public class ReverseConnectServerSessionAccountingTests
    {
        private static readonly Uri s_reverseClientUri = new("opc.tcp://reverseclient.local:4840");

        private sealed class TestableReverseConnectServer : ReverseConnectServer
        {
            public TestableReverseConnectServer(ITelemetryContext telemetry)
                : this(telemetry, new FakeTimeProvider())
            {
            }

            public TestableReverseConnectServer(ITelemetryContext telemetry, TimeProvider timeProvider)
                : base(telemetry, timeProvider)
            {
            }

            /// <summary>
            /// Number of calls dispatched to the legacy overload.
            /// </summary>
            public int LegacyAddReverseConnectionCallCount { get; private set; }

            [Obsolete]
            public override void AddReverseConnection(
                Uri url,
                int timeout = 0,
                int maxSessionCount = 0,
                bool enabled = true)
            {
                LegacyAddReverseConnectionCallCount++;
                base.AddReverseConnection(url, timeout, maxSessionCount, enabled);
            }

            public async Task InvokeOnReverseConnectAsync(long version)
            {
                // A started server accepts connections before its reverse
                // connect timer runs; this one is driven without a start.
                await StartAcceptingConnectionsAsync().ConfigureAwait(false);
                MethodInfo method = typeof(ReverseConnectServer).GetMethod(
                    "OnReverseConnect",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                method.Invoke(this, [version]);
            }

            /// <summary>
            /// The number of status changes reported for the reverse client,
            /// counted before the reverse connect component updates its state.
            /// </summary>
            public int ReverseClientStatusChanges => Volatile.Read(ref m_reverseClientStatusChanges);

            protected override void OnConnectionStatusChanged(object? sender, ConnectionStatusEventArgs e)
            {
                if (e.EndpointUrl == s_reverseClientUri)
                {
                    Interlocked.Increment(ref m_reverseClientStatusChanges);
                }
                base.OnConnectionStatusChanged(sender, e);
            }

            private int m_reverseClientStatusChanges;
        }

        /// <summary>
        /// Asserts that the reverse connect timer started a connection attempt. The
        /// attempt to the unreachable client can fail before the assertion runs (a
        /// refused connect completes quickly on Linux), so besides the transient
        /// Connecting state a later state is accepted once an outcome was reported.
        /// </summary>
        private static void AssertConnectionAttempted(
            TestableReverseConnectServer server,
            ReverseConnectProperty property,
            string message)
        {
            // The outcome is counted before the state leaves Connecting, so
            // reading the state first cannot miss a completed attempt.
            ReverseConnectState state = property.LastState;
            if (state == ReverseConnectState.Connecting)
            {
                return;
            }
            Assert.That(
                server.ReverseClientStatusChanges,
                Is.GreaterThan(0),
                $"{message} The state was {state} and no connection outcome was reported.");
        }

        /// <summary>
        /// Verifies that the new overload still dispatches through the legacy virtual overload.
        /// </summary>
        [Test]
        public void AddReverseConnectionPreservesLegacyVirtualDispatch()
        {
            using var server = new TestableReverseConnectServer(NUnitTelemetryContext.Create());

            server.AddReverseConnection(s_reverseClientUri);

            Assert.That(server.LegacyAddReverseConnectionCallCount, Is.EqualTo(1));
            Assert.That(server.GetReverseConnections(), Contains.Key(s_reverseClientUri));
        }

        [Test]
        public async Task ConnectedReverseConnection_CanBeReconnectedAsync()
        {
            var fakeTime = new FakeTimeProvider();
            using var server = new TestableReverseConnectServer(NUnitTelemetryContext.Create(), fakeTime);

            server.AddReverseConnection(s_reverseClientUri, timeout: 5000, enabled: true);
            ReverseConnectProperty property = server.GetReverseConnections()[s_reverseClientUri];

            // Simulate the reverse connection has successfully established
            property.LastState = ReverseConnectState.Connected;

            // Trigger the reverse connect tick
            await server.InvokeOnReverseConnectAsync(0).ConfigureAwait(false);

            // A new connection is required to recreate a session without outbound discovery.
            Assert.That(
                property.LastState,
                Is.EqualTo(ReverseConnectState.Errored),
                "A Connected reverse connection must allow another connection attempt.");
            Assert.That(property.ServiceResult?.AdditionalInfo, Does.Contain("No suitable listener found"));
        }

        /// <summary>
        /// Verifies that an established reverse connection can be replaced when the server has no sessions.
        /// </summary>
        [Test]
        public async Task ConnectedReverseConnectionCanBeReplacedWhenStartedServerHasZeroSessionsAsync()
        {
            var fakeTime = new FakeTimeProvider();
            var fixture = new ServerFixture<TestableReverseConnectServer>(
                telemetry => new TestableReverseConnectServer(telemetry, fakeTime));
            try
            {
                await fixture.LoadConfigurationAsync().ConfigureAwait(false);
                fixture.Config.ServerConfiguration!.ReverseConnect = new ReverseConnectServerConfiguration
                {
                    Clients = []
                };
                TestableReverseConnectServer server = await fixture.StartAsync().ConfigureAwait(false);

                server.AddReverseConnection(s_reverseClientUri, timeout: 5000, enabled: true);
                ReverseConnectProperty property = server.GetReverseConnections()[s_reverseClientUri];

                // Connection is already established, but server has 0 active sessions
                property.LastState = ReverseConnectState.Connected;

                // Fire the server's current timer (initial delay is one second)
                fakeTime.Advance(TimeSpan.FromSeconds(2));

                AssertConnectionAttempted(
                    server,
                    property,
                    "A Connected reverse connection must allow a replacement connection attempt.");
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Verifies that reverse connections are attempted with a full legacy session threshold.
        /// </summary>
        [TestCase(ReverseConnectState.Closed)]
        [TestCase(ReverseConnectState.Errored)]
        [TestCase(ReverseConnectState.Connected)]
        public async Task ReverseConnectionIsAttemptedWhenLegacySessionThresholdIsReachedAsync(
            ReverseConnectState initialState)
        {
            var fakeTime = new FakeTimeProvider();
            var fixture = new ServerFixture<TestableReverseConnectServer>(
                telemetry => new TestableReverseConnectServer(telemetry, fakeTime));
            try
            {
                await fixture.LoadConfigurationAsync().ConfigureAwait(false);
                fixture.Config.ServerConfiguration!.ReverseConnect = new ReverseConnectServerConfiguration
                {
                    Clients = []
                };
                TestableReverseConnectServer server = await fixture.StartAsync().ConfigureAwait(false);
                await server.CreateAndActivateSessionAsync("reverse-connect-session-1").ConfigureAwait(false);
                await server.CreateAndActivateSessionAsync("reverse-connect-session-2").ConfigureAwait(false);

                server.AddReverseConnection(s_reverseClientUri, timeout: 5000, enabled: true);
                ReverseConnectProperty property = server.GetReverseConnections()[s_reverseClientUri];
#pragma warning disable CS0618
                property.MaxSessionCount = 2;
#pragma warning restore CS0618
                property.LastState = initialState;

                Assert.That(server.CurrentInstance.SessionManager.GetSessions(), Has.Count.EqualTo(2));

                // Fire the current timer after its one-second initial delay.
                fakeTime.Advance(TimeSpan.FromSeconds(2));

                AssertConnectionAttempted(
                    server,
                    property,
                    $"A {initialState} connection must be attempted even when the legacy session threshold is reached.");
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        [Test]
        public async Task ConnectingReverseConnection_IsNotReconnected_WhileConnectionInProgressAsync()
        {
            var fakeTime = new FakeTimeProvider();
            using var server = new TestableReverseConnectServer(NUnitTelemetryContext.Create(), fakeTime);

            server.AddReverseConnection(s_reverseClientUri, timeout: 5000, enabled: true);
            ReverseConnectProperty property = server.GetReverseConnections()[s_reverseClientUri];

            // Simulate connection attempt in flight
            property.LastState = ReverseConnectState.Connecting;

            await server.InvokeOnReverseConnectAsync(0).ConfigureAwait(false);

            Assert.That(
                property.LastState,
                Is.EqualTo(ReverseConnectState.Connecting),
                "A reverse connection that is currently Connecting must not trigger a redundant connection attempt.");
        }

        [Test]
        public async Task ClosedReverseConnection_InitiatesConnection_RegardlessOfServerSessionsAsync()
        {
            var fakeTime = new FakeTimeProvider();
            using var server = new TestableReverseConnectServer(NUnitTelemetryContext.Create(), fakeTime);

            server.AddReverseConnection(s_reverseClientUri, timeout: 5000, enabled: true);
            ReverseConnectProperty property = server.GetReverseConnections()[s_reverseClientUri];

            Assert.That(property.LastState, Is.EqualTo(ReverseConnectState.Closed));

            // Tick should attempt connection (which throws ArgumentException because no listener is configured in unit test)
            await server.InvokeOnReverseConnectAsync(0).ConfigureAwait(false);

            Assert.That(
                property.LastState,
                Is.EqualTo(ReverseConnectState.Errored),
                "A Closed connection must attempt connection on tick.");
            Assert.That(
                property.ServiceResult?.AdditionalInfo,
                Does.Contain("No suitable listener found"));
        }

        [Test]
        public async Task ErroredReverseConnection_IsRetried_OnSubsequentTickAsync()
        {
            var fakeTime = new FakeTimeProvider();
            using var server = new TestableReverseConnectServer(NUnitTelemetryContext.Create(), fakeTime);

            server.AddReverseConnection(s_reverseClientUri, timeout: 5000, enabled: true);
            ReverseConnectProperty property = server.GetReverseConnections()[s_reverseClientUri];

            // Simulate that an earlier connection attempt errored
            property.LastState = ReverseConnectState.Errored;
            property.ServiceResult = new ServiceResult(StatusCodes.BadCommunicationError);

            // On the next tick, it should attempt to reconnect (which updates ServiceResult)
            await server.InvokeOnReverseConnectAsync(0).ConfigureAwait(false);

            Assert.That(property.ServiceResult, Is.Not.Null);
            Assert.That(
                property.ServiceResult!.AdditionalInfo,
                Does.Contain("No suitable listener found"),
                "An Errored reverse connection should be retried on subsequent ticks.");
        }

        [Test]
        public async Task RejectedReverseConnection_DoesNotConnect_UntilRejectTimeoutExpiresAsync()
        {
            var fakeTime = new FakeTimeProvider();
            using var server = new TestableReverseConnectServer(NUnitTelemetryContext.Create(), fakeTime);

            server.AddReverseConnection(s_reverseClientUri, timeout: 5000, enabled: true);
            ReverseConnectProperty property = server.GetReverseConnections()[s_reverseClientUri];

            property.LastState = ReverseConnectState.Rejected;
            property.RejectTime = fakeTime.GetUtcNow().UtcDateTime;

            // Advance time only by 10s (default reject timeout is 60s)
            fakeTime.Advance(TimeSpan.FromSeconds(10));
            await server.InvokeOnReverseConnectAsync(0).ConfigureAwait(false);

            Assert.That(
                property.LastState,
                Is.EqualTo(ReverseConnectState.Rejected),
                "Rejected connection must not connect before reject timeout elapses.");

            // Advance time past the 60s reject timeout
            fakeTime.Advance(TimeSpan.FromSeconds(51));
            await server.InvokeOnReverseConnectAsync(0).ConfigureAwait(false);

            // It should now have recharged to Closed and attempted connect (becoming Errored due to no listener in test)
            Assert.That(
                property.LastState,
                Is.EqualTo(ReverseConnectState.Errored),
                "Rejected connection should attempt connect once reject timeout expires.");
        }

        [Test]
        public async Task DisabledReverseConnection_DoesNotConnectAsync()
        {
            var fakeTime = new FakeTimeProvider();
            using var server = new TestableReverseConnectServer(NUnitTelemetryContext.Create(), fakeTime);

            server.AddReverseConnection(s_reverseClientUri, timeout: 5000, enabled: false);
            ReverseConnectProperty property = server.GetReverseConnections()[s_reverseClientUri];

            Assert.That(property.LastState, Is.EqualTo(ReverseConnectState.Closed));

            await server.InvokeOnReverseConnectAsync(0).ConfigureAwait(false);

            Assert.That(
                property.LastState,
                Is.EqualTo(ReverseConnectState.Closed),
                "Disabled reverse connection must not attempt connection.");
        }
    }
}
