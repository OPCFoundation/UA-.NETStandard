// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;
using ManagedSessionType = Opc.Ua.Client.ManagedSession;

// CA2000: integration-test disposables are released by helper cleanup paths.
// CA2016: cleanup intentionally ignores the test cancellation token so it can run after timeouts.
#pragma warning disable CA2000, CA2007, CA2016

namespace Opc.Ua.Sessions.Tests
{
    /// <summary>
    /// Shared live-server infrastructure for channel-manager integration tests.
    /// </summary>
    [NonParallelizable]
    public abstract class ChannelManagerIntegrationTestBase : ClientTestFramework
    {
        /// <summary>
        /// Upper bound for WaitForAsync polls (predicates return as soon as they
        /// are satisfied, so a larger budget never slows a healthy run). Sized to
        /// tolerate a server stop + restart + transparent reconnect on a heavily
        /// loaded CI agent: the macOS runners exceeded the previous 30s ceiling on
        /// the post-restart recovery step. Stays well within the per-test
        /// [CancelAfter(120_000..180_000)] budgets since only one poll per test is
        /// genuinely slow.
        /// </summary>
        protected static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(60);
        protected static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

        [OneTimeSetUp]
        public override Task OneTimeSetUpAsync()
        {
            SupportsExternalServerUrl = false;
            SingleSession = false;
            return OneTimeSetUpCoreAsync(securityNone: true);
        }

        [OneTimeTearDown]
        public override Task OneTimeTearDownAsync()
        {
            return base.OneTimeTearDownAsync();
        }

        protected ClientChannelManager CreateChannelManager(
            IChannelReconnectPolicy? reconnectPolicy = null)
        {
            return new ClientChannelManager(
                ClientFixture.Config,
                Telemetry,
                reconnectPolicy: reconnectPolicy);
        }

        protected Task<ConfiguredEndpoint> GetEndpointAsync(
            string securityPolicy,
            Uri? serverUrl = null)
        {
            return ClientFixture.GetEndpointAsync(
                serverUrl ?? ServerUrl,
                securityPolicy);
        }

        protected Task<ManagedSessionType> ConnectManagedSessionAsync(
            ConfiguredEndpoint endpoint,
            IClientChannelManager manager,
            string sessionName,
            CancellationToken ct)
        {
            return new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithChannelManager(manager)
                .WithSessionName(sessionName)
                .WithSessionTimeout(TimeSpan.FromSeconds(60))
                .WithReconnectPolicy(p => p with
                {
                    Strategy = BackoffStrategy.Constant,
                    InitialDelay = TimeSpan.FromMilliseconds(100),
                    MaxDelay = TimeSpan.FromMilliseconds(500),
                    MaxRetries = 0,
                    JitterFactor = 0.0
                })
                .ConnectAsync(ct);
        }

        protected static IManagedTransportChannel GetManagedChannel(
            ManagedSessionType session)
        {
            IManagedTransportChannel? channel = session.InnerSession.ManagedChannel;
            Assert.That(channel, Is.Not.Null, "Session must be bound to a managed channel.");
            return channel!;
        }

        protected static ManagedChannelDiagnostic GetDiagnostic(
            ClientChannelManager manager,
            ManagedChannelKey key)
        {
            IReadOnlyList<ManagedChannelDiagnostic> diagnostics = manager.GetChannelDiagnostics();
            return diagnostics.Single(d => d.Key.Equals(key));
        }

        protected static async Task AssertReadServerStatusAsync(
            ManagedSessionType session,
            CancellationToken ct)
        {
            DataValue value = await session
                .ReadValueAsync(VariableIds.Server_ServerStatus_State, ct)
                .ConfigureAwait(false);

            Assert.That(value.IsNull, Is.False);
            Assert.That(
                StatusCode.IsGood(value.StatusCode),
                Is.True,
                $"ServerStatus read returned {value.StatusCode}.");
        }

        protected static async Task<bool> WaitForAsync(
            Func<bool> predicate,
            TimeSpan timeout,
            CancellationToken ct)
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                timeoutCts.Token,
                ct);

            while (!linkedCts.IsCancellationRequested)
            {
                if (predicate())
                {
                    return true;
                }

                try
                {
                    await Task.Delay(PollInterval, linkedCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            return predicate();
        }

        protected static async Task<bool> WaitForStateAsync(
            ManagedSessionType session,
            ConnectionState expected,
            TimeSpan timeout,
            CancellationToken ct)
        {
            return await WaitForAsync(
                () => session.StateMachine.State == expected,
                timeout,
                ct).ConfigureAwait(false);
        }

        protected static async Task CloseAndDisposeAsync(
            ManagedSessionType? session)
        {
            if (session == null)
            {
                return;
            }

            try
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup after transport-fault tests.
            }

            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup after transport-fault tests.
            }
        }
    }

    /// <summary>
    /// Live-server tests for channel-manager sharing and lease lifetime semantics.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("ManagedSession")]
    [Category("ChannelManager")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class ChannelManagerSharingIntegrationTests
        : ChannelManagerIntegrationTestBase
    {
        /// <summary>
        /// A built-in structured application value must stay opaque on one session even
        /// though the other session and their shared transport know the codec.
        /// </summary>
        [Test]
        [CancelAfter(120_000)]
        public async Task OppositeDeliveryPoliciesShareOneChannelAsync(CancellationToken ct)
        {
            await using ClientChannelManager manager = CreateChannelManager();
            ConfiguredEndpoint endpoint = await GetEndpointAsync(SecurityPolicies.None).ConfigureAwait(false);
            Task<ManagedSessionType> ConnectAsync(ComplexTypeMode delivery)
            {
                return new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                    .UseEndpoint(endpoint)
                    .WithChannelManager(manager)
                    .WithSessionName(delivery.ToString())
                    .WithComplexTypes(delivery)
                    .ConnectAsync(ct);
            }

            await using ManagedSessionType typed = await ConnectAsync(ComplexTypeMode.OnDemand)
                .ConfigureAwait(false);
            await using ManagedSessionType raw = await ConnectAsync(ComplexTypeMode.Explicit)
                .ConfigureAwait(false);
            Assert.That(GetManagedChannel(raw).Key, Is.EqualTo(GetManagedChannel(typed).Key));
            Assert.That(GetDiagnostic(manager, GetManagedChannel(raw).Key).ParticipantCount, Is.EqualTo(2));

            using ISessionClient binding = await raw.CreateBindingAsync(ct).ConfigureAwait(false);
            DataValue captured = await binding.ReadValueAsync(VariableIds.Server_ServerStatus_BuildInfo, ct)
                .ConfigureAwait(false);
            Assert.That(captured.WrappedValue.GetExtensionObject().TryGetAsBinary(out _), Is.True);
            await binding.CloseAsync(ct).ConfigureAwait(false);

            for (int i = 0; i < 2; i++)
            {
                Task<DataValue> first = typed.ReadValueAsync(VariableIds.Server_ServerStatus_BuildInfo, ct);
                Task<DataValue> second = raw.ReadValueAsync(VariableIds.Server_ServerStatus_BuildInfo, ct);
                DataValue[] values = await Task.WhenAll(first, second).ConfigureAwait(false);
                Assert.That(values[0].WrappedValue.TryGetStructure<BuildInfo>(out BuildInfo? build), Is.True);
                Assert.That(values[1].WrappedValue.TryGetValue(out ExtensionObject body), Is.True);
                Assert.That(body.TryGetAsBinary(out ByteString bytes), Is.True);
                Assert.That(body.TryGetValue(out IEncodeable? _, raw.MessageContext), Is.False);
                ExtensionObject resolved = await body.ResolveAsync(ct).ConfigureAwait(false);
                Assert.That(resolved.TryGetValue(out BuildInfo? converted), Is.True);
                Assert.That(converted!.ProductUri, Is.EqualTo(build!.ProductUri));
                Assert.That(body.TryGetValue(out IEncodeable? _), Is.False);
                Assert.That(body.TryGetAsBinary(out ByteString unchanged), Is.True);
                Assert.That(unchanged, Is.EqualTo(bytes));
            }
        }

        /// <summary>
        /// A managed client honors explicit delivery selected by the returned session and can resolve its raw values.
        /// </summary>
        [Test]
        [CancelAfter(120_000)]
        public async Task ManagedClientAdoptsPolicyFromReturnedSessionAsync(CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await GetEndpointAsync(SecurityPolicies.None).ConfigureAwait(false);
            await using ManagedSessionType session = await new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .UseSessionFactory(new ForwardingSessionFactory(Telemetry))
                .ConnectAsync(ct).ConfigureAwait(false);
            Assert.That(((IApplicationValueDelivery)session).TypedOutputSession, Is.Null);
            DataValue value = await session.ReadValueAsync(VariableIds.Server_ServerStatus_BuildInfo, ct)
                .ConfigureAwait(false);
            ExtensionObject raw = value.WrappedValue.GetExtensionObject();
            Assert.That(raw.TryGetAsBinary(out _), Is.True);
            ExtensionObject resolved = await raw.ResolveAsync(ct).ConfigureAwait(false);
            Assert.That(resolved.TryGetValue(out BuildInfo? _), Is.True);
        }

        /// <summary>
        /// Invalidating type metadata refreshes decoded values without retiring the borrowed request context.
        /// </summary>
        [Test]
        [CancelAfter(120_000)]
        public async Task MetadataInvalidationKeepsBorrowedDispatchUsableAsync(CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await GetEndpointAsync(SecurityPolicies.None).ConfigureAwait(false);
            await using ManagedSessionType session = await new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithComplexTypes(ComplexTypeMode.OnDemand)
                .ConnectAsync(ct).ConfigureAwait(false);
            await using SessionRequestContext context = await SessionRequestContext.CaptureAsync(session, ct)
                .ConfigureAwait(false);
            DataValue first = await context.Session.ReadValueAsync(VariableIds.Server_ServerStatus_BuildInfo, ct)
                .ConfigureAwait(false);
            session.InnerSession.InvalidateTypeMetadata();
            DataValue second = await context.Session.ReadValueAsync(VariableIds.Server_ServerStatus_BuildInfo, ct)
                .ConfigureAwait(false);
            Assert.That(first.WrappedValue.TryGetStructure<BuildInfo>(out BuildInfo? original), Is.True);
            Assert.That(second.WrappedValue.TryGetStructure<BuildInfo>(out BuildInfo? refreshed), Is.True);
            Assert.That(refreshed!.ProductUri, Is.EqualTo(original!.ProductUri));
            Assert.That(context.Invalidated.IsCompleted, Is.False);
        }

        /// <summary>
        /// A conflict with the returned session's delivery policy fails after a single connection attempt.
        /// </summary>
        [Test]
        [CancelAfter(120_000)]
        public async Task ForwardedPolicyConflictDoesNotRetryTheConnectionAsync(CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await GetEndpointAsync(SecurityPolicies.None).ConfigureAwait(false);
            var factory = new ForwardingSessionFactory(Telemetry)
            {
                SubscriptionEngineFactory = DefaultSubscriptionEngineFactory.Instance
            };
            ManagedSessionBuilder builder = new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .UseSessionFactory(factory)
                .WithReconnectPolicy(p => p with { MaxRetries = 2, InitialDelay = TimeSpan.FromMilliseconds(10) })
                .WithComplexTypes(ComplexTypeMode.Full);
            await Assert.ThatAsync(async () =>
            {
                await using ManagedSessionType unexpected = await builder.ConnectAsync(ct).ConfigureAwait(false);
            }, Throws.ArgumentException.With.Message.Contains("different complex type settings")).ConfigureAwait(false);
            Assert.That(factory.Created, Is.EqualTo(1));
        }

        /// <summary>
        /// Managed reads update keep-alive activity and reuse a client that tracks changes to limits and diagnostics.
        /// </summary>
        [Test]
        [CancelAfter(120_000)]
        public async Task LazyManagedCallsUseLiveRequestSettingsAsync(CancellationToken ct)
        {
            ConfiguredEndpoint endpoint = await GetEndpointAsync(SecurityPolicies.None).ConfigureAwait(false);
            await using ManagedSessionType session = await new ManagedSessionBuilder(ClientFixture.Config, Telemetry)
                .UseEndpoint(endpoint)
                .WithComplexTypes(ComplexTypeMode.Explicit)
                .ConnectAsync(ct).ConfigureAwait(false);
            await AssertReadServerStatusAsync(session, ct).ConfigureAwait(false);
            Session application = session.InnerSession.GetApplicationClient(session);
            session.DefaultTimeoutHint = 27_000;
            session.ReturnDiagnostics = DiagnosticsMasks.ServiceSymbolicId;
            session.ActivityTraceFlags = ClientTraceFlags.Traces;
            session.OperationLimits.MaxNodesPerRead = 1;
            session.OperationLimits.MaxNodesPerMethodCall = 2;
            session.OperationLimits.MaxMonitoredItemsPerCall = 3;
            long beforeRead = session.LastKeepAliveTimestamp;
            await AssertReadServerStatusAsync(session, ct).ConfigureAwait(false);
            Assert.That(session.LastKeepAliveTimestamp, Is.GreaterThan(beforeRead));
            Assert.That(session.InnerSession.GetApplicationClient(session), Is.SameAs(application));
            Assert.That(application.OperationLimits.MaxNodesPerRead, Is.EqualTo(1));
            Assert.That(application.OperationLimits.MaxNodesPerMethodCall, Is.EqualTo(2));
            Assert.That(application.OperationLimits.MaxMonitoredItemsPerCall, Is.EqualTo(3));
            Assert.That(application.DefaultTimeoutHint, Is.EqualTo(session.DefaultTimeoutHint));
            Assert.That(application.ReturnDiagnostics, Is.EqualTo(session.ReturnDiagnostics));
            Assert.That(application.ActivityTraceFlags, Is.EqualTo(session.ActivityTraceFlags));
        }

        [Test]
        [CancelAfter(120_000)]
        public async Task TwoManagedSessionsShareOneManagedChannelAsync(
            CancellationToken ct)
        {
            await using ClientChannelManager manager = CreateChannelManager();
            ConfiguredEndpoint endpoint = await GetEndpointAsync(SecurityPolicies.None)
                .ConfigureAwait(false);
            ManagedSessionType? first = null;
            ManagedSessionType? second = null;

            try
            {
                first = await ConnectManagedSessionAsync(
                    endpoint,
                    manager,
                    nameof(TwoManagedSessionsShareOneManagedChannelAsync) + "1",
                    ct).ConfigureAwait(false);
                second = await ConnectManagedSessionAsync(
                    endpoint,
                    manager,
                    nameof(TwoManagedSessionsShareOneManagedChannelAsync) + "2",
                    ct).ConfigureAwait(false);

                IManagedTransportChannel firstChannel = GetManagedChannel(first);
                IManagedTransportChannel secondChannel = GetManagedChannel(second);

                Assert.That(firstChannel.Key, Is.EqualTo(secondChannel.Key));

                ManagedChannelDiagnostic diagnostic = GetDiagnostic(
                    manager,
                    firstChannel.Key);
                Assert.That(diagnostic.Refcount, Is.EqualTo(2));
                Assert.That(diagnostic.ParticipantCount, Is.EqualTo(2));
                Assert.That(diagnostic.State, Is.EqualTo(ChannelState.Ready));
            }
            finally
            {
                await CloseAndDisposeAsync(second).ConfigureAwait(false);
                await CloseAndDisposeAsync(first).ConfigureAwait(false);
            }
        }

        [Test]
        [CancelAfter(120_000)]
        [DependsOnTest(nameof(TwoManagedSessionsShareOneManagedChannelAsync), AllowFailure = true)]
        public async Task ReleasingOneSessionKeepsSharedChannelReadyAsync(
            CancellationToken ct)
        {
            await using ClientChannelManager manager = CreateChannelManager();
            ConfiguredEndpoint endpoint = await GetEndpointAsync(SecurityPolicies.None)
                .ConfigureAwait(false);
            ManagedSessionType? first = null;
            ManagedSessionType? second = null;

            try
            {
                first = await ConnectManagedSessionAsync(
                    endpoint,
                    manager,
                    nameof(ReleasingOneSessionKeepsSharedChannelReadyAsync) + "1",
                    ct).ConfigureAwait(false);
                second = await ConnectManagedSessionAsync(
                    endpoint,
                    manager,
                    nameof(ReleasingOneSessionKeepsSharedChannelReadyAsync) + "2",
                    ct).ConfigureAwait(false);

                ManagedChannelKey key = GetManagedChannel(first).Key;
                await CloseAndDisposeAsync(first).ConfigureAwait(false);
                first = null;

                Assert.That(
                    await WaitForAsync(
                        () => GetDiagnostic(manager, key).Refcount == 1,
                        DefaultWait,
                        ct).ConfigureAwait(false),
                    Is.True,
                    "Refcount should drop to one after releasing one session.");

                ManagedChannelDiagnostic diagnostic = GetDiagnostic(manager, key);
                Assert.That(diagnostic.ParticipantCount, Is.EqualTo(1));
                Assert.That(diagnostic.State, Is.EqualTo(ChannelState.Ready));

                await AssertReadServerStatusAsync(second, ct).ConfigureAwait(false);
            }
            finally
            {
                await CloseAndDisposeAsync(second).ConfigureAwait(false);
                await CloseAndDisposeAsync(first).ConfigureAwait(false);
            }
        }

        [Test]
        [CancelAfter(120_000)]
        [DependsOnTest(nameof(ReleasingOneSessionKeepsSharedChannelReadyAsync), AllowFailure = true)]
        public async Task ReleasingAllSessionsRemovesSharedChannelEntryAsync(
            CancellationToken ct)
        {
            await using ClientChannelManager manager = CreateChannelManager();
            ConfiguredEndpoint endpoint = await GetEndpointAsync(SecurityPolicies.None)
                .ConfigureAwait(false);
            ManagedSessionType? first = null;
            ManagedSessionType? second = null;

            try
            {
                first = await ConnectManagedSessionAsync(
                    endpoint,
                    manager,
                    nameof(ReleasingAllSessionsRemovesSharedChannelEntryAsync) + "1",
                    ct).ConfigureAwait(false);
                second = await ConnectManagedSessionAsync(
                    endpoint,
                    manager,
                    nameof(ReleasingAllSessionsRemovesSharedChannelEntryAsync) + "2",
                    ct).ConfigureAwait(false);

                ManagedChannelKey key = GetManagedChannel(first).Key;
                Assert.That(GetDiagnostic(manager, key).Refcount, Is.EqualTo(2));

                await CloseAndDisposeAsync(second).ConfigureAwait(false);
                second = null;
                await CloseAndDisposeAsync(first).ConfigureAwait(false);
                first = null;

                Assert.That(
                    await WaitForAsync(
                        () => manager.GetChannelDiagnostics().All(d => !d.Key.Equals(key)),
                        DefaultWait,
                        ct).ConfigureAwait(false),
                    Is.True,
                    "The shared channel entry should be removed after the last lease is released.");
            }
            finally
            {
                await CloseAndDisposeAsync(second).ConfigureAwait(false);
                await CloseAndDisposeAsync(first).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Creates sessions with an explicit delivery policy supplied only at session construction time.
        /// </summary>
        private sealed class ForwardingSessionFactory : DefaultSessionFactory
        {
            /// <summary>
            /// Initializes the forwarding factory with the shared channel fixture's telemetry.
            /// </summary>
            public ForwardingSessionFactory(ITelemetryContext telemetry)
                : base(telemetry)
            {
            }

            /// <summary>
            /// Gets the number of session creation attempts, including attempts rejected by the managed client.
            /// </summary>
            public int Created { get; private set; }

            /// <summary>
            /// Counts the attempt and creates a session that retains application bodies for explicit resolution.
            /// </summary>
            public override ISession Create(
                ITransportChannel channel,
                ApplicationConfiguration configuration,
                ConfiguredEndpoint endpoint,
                Certificate? clientCertificate = null,
                CertificateCollection? clientCertificateChain = null,
                ArrayOf<EndpointDescription> availableEndpoints = default,
                ArrayOf<string> discoveryProfileUris = default)
            {
                Created++;
                return new Session(new ClientComplexTypeOptions { Mode = ComplexTypeMode.Explicit },
                    channel, configuration, endpoint, clientCertificate, clientCertificateChain,
                    availableEndpoints, discoveryProfileUris, SubscriptionEngineFactory);
            }
        }
    }
}
