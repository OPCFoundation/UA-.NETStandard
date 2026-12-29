// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.Client.Tests
{
    /// <summary>
    /// Sessions created concurrently through one <see cref="ClientChannelManager"/>
    /// share a single channel, exactly as sessions created one after another do.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("Session")]
    public sealed class SharedChannelConcurrentSessionTests : ClientTestFramework
    {
        public SharedChannelConcurrentSessionTests()
            : base(Utils.UriSchemeOpcTcp)
        {
            SingleSession = false;
        }

        [OneTimeSetUp]
        public override Task OneTimeSetUpAsync()
        {
            return base.OneTimeSetUpAsync();
        }

        [OneTimeTearDown]
        public override Task OneTimeTearDownAsync()
        {
            return base.OneTimeTearDownAsync();
        }

        /// <summary>
        /// A session that attached to the shared entry while its creator was
        /// still opening the transport read the entry's certificate before a
        /// transport was installed, failed, and released its lease. The release
        /// dropped the reference count to zero and tore the entry down under the
        /// creator's open, so every session waiting on it failed with
        /// BadSecureChannelClosed. The creator's transport is held until the
        /// second session has attached to the opening entry.
        /// </summary>
        [Test]
        public async Task SessionAttachedWhileChannelOpensWaitsForTransportAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            ConfiguredEndpoint endpoint = await ClientFixture
                .GetEndpointAsync(ServerUrl, SecurityPolicies.Basic256Sha256, Endpoints)
                .ConfigureAwait(false);
            using var bindings = new GatedChannelBindings(
                (ITransportChannelBindings)ClientChannelManager.DefaultChannelBindings);
            await using var manager = new ClientChannelManager(ClientFixture.Config, Telemetry, bindings);

            Task<Client.Session> creating = Task.Run(() => CreateSessionAsync(manager, endpoint, "Creator", timeout.Token));
            Task<Client.Session>? attaching = null;
            try
            {
                Assert.That(bindings.CreateStarted.Wait(TimeSpan.FromSeconds(30)), Is.True);
                attaching = Task.Run(() => CreateSessionAsync(manager, endpoint, "Attached", timeout.Token));

                // The creator holds no lease while it opens, so a reference
                // count of one is the attached session. From its attach to the
                // certificate read the attached session does no I/O; the grace
                // period only lets that synchronous step run before the open is
                // released.
                while (!attaching.IsCompleted &&
                    manager.GetChannelDiagnostics() is not [{ Refcount: 1 }])
                {
                    await Task.Delay(10, timeout.Token).ConfigureAwait(false);
                }
                await Task.WhenAny(attaching, Task.Delay(500, timeout.Token)).ConfigureAwait(false);
                Assert.That(attaching.IsCompleted, Is.False,
                    "The attached session must wait for the opening channel.");

                bindings.Release();
                Client.Session[] sessions = await Task.WhenAll(creating, attaching).ConfigureAwait(false);

                Assert.That(manager.GetChannelDiagnostics(), Has.Count.EqualTo(1));
                Assert.That(manager.GetChannelDiagnostics()[0].Refcount, Is.EqualTo(2));
                foreach (Client.Session session in sessions)
                {
                    DataValue value = await session
                        .ReadValueAsync(VariableIds.Server_ServerStatus_State, timeout.Token)
                        .ConfigureAwait(false);
                    Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                }
            }
            finally
            {
                bindings.Release();
                await CloseCreatedAsync(creating, timeout.Token).ConfigureAwait(false);
                if (attaching != null)
                {
                    await CloseCreatedAsync(attaching, timeout.Token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Many sessions created at once through one manager share one channel.
        /// </summary>
        [Test]
        public async Task ConcurrentlyCreatedSessionsShareOneChannelAsync()
        {
            const int sessionCount = 20;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            ConfiguredEndpoint endpoint = await ClientFixture
                .GetEndpointAsync(ServerUrl, SecurityPolicies.Basic256Sha256, Endpoints)
                .ConfigureAwait(false);
            await using var manager = new ClientChannelManager(ClientFixture.Config, Telemetry);

            using var start = new ManualResetEventSlim(false);
            Task<Client.Session>[] creates = [.. Enumerable.Range(0, sessionCount).Select(i => Task.Run(() =>
            {
                start.Wait(timeout.Token);
                return CreateSessionAsync(manager, endpoint, "Concurrent" + i, timeout.Token);
            }))];
            start.Set();
            try
            {
                Client.Session[] sessions = await Task.WhenAll(creates).ConfigureAwait(false);

                Assert.That(manager.GetChannelDiagnostics(), Has.Count.EqualTo(1));
                Assert.That(manager.GetChannelDiagnostics()[0].Refcount, Is.EqualTo(sessionCount));
                foreach (Client.Session session in sessions)
                {
                    DataValue value = await session
                        .ReadValueAsync(VariableIds.Server_ServerStatus_State, timeout.Token)
                        .ConfigureAwait(false);
                    Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                }
            }
            finally
            {
                foreach (Task<Client.Session> create in creates)
                {
                    await CloseCreatedAsync(create, timeout.Token).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// The server decodes a repeated token only once per channel. The requests of
        /// two sessions on one channel still reach their own session, and a token no
        /// session has is still rejected right after a request with a valid one.
        /// </summary>
        [Test]
        public async Task RequestsOnASharedChannelReachTheSessionOfTheirTokenAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            ConfiguredEndpoint endpoint = await ClientFixture
                .GetEndpointAsync(ServerUrl, SecurityPolicies.Basic256Sha256, Endpoints)
                .ConfigureAwait(false);
            await using var manager = new ClientChannelManager(ClientFixture.Config, Telemetry);
            Task<Client.Session> first = CreateSessionAsync(manager, endpoint, "First", timeout.Token);
            await first.ConfigureAwait(false);
            Task<Client.Session> second = CreateSessionAsync(manager, endpoint, "Second", timeout.Token);
            try
            {
                Client.Session[] sessions = [await first.ConfigureAwait(false), await second.ConfigureAwait(false)];
                Assert.That(manager.GetChannelDiagnostics(), Has.Count.EqualTo(1));
                NodeId[] tokens = [.. sessions.Select(s => s.SaveSessionConfiguration().AuthenticationToken)];
                Assert.That(tokens[0], Is.Not.EqualTo(tokens[1]));

                // a subscription belongs to one session, so its id tells which session
                // the server found for a token.
                var subscriptionIds = new uint[2];
                for (int ii = 0; ii < 2; ii++)
                {
                    CreateSubscriptionResponse created = await sessions[ii]
                        .CreateSubscriptionAsync(null, 10000, 100, 10, 0, false, 0, timeout.Token)
                        .ConfigureAwait(false);
                    subscriptionIds[ii] = created.SubscriptionId;
                }

                ITransportChannel channel = sessions[0].TransportChannel;
                Task<StatusCode>[] requests = [.. Enumerable.Range(0, 200).Select(ii => SetPublishingModeAsync(
                    channel, tokens[ii % 2], subscriptionIds[ii / 2 % 2], timeout.Token))];
                StatusCode[] results = await Task.WhenAll(requests).ConfigureAwait(false);
                for (int ii = 0; ii < results.Length; ii++)
                {
                    bool own = ii % 2 == ii / 2 % 2;
                    Assert.That(
                        results[ii],
                        Is.EqualTo(own ? StatusCodes.Good : StatusCodes.BadSubscriptionIdInvalid),
                        $"Request {ii}");
                }

                var unknown = new NodeId(ByteString.From(new byte[32]));
                for (int ii = 0; ii < 3; ii++)
                {
                    Assert.That(
                        await SetPublishingModeAsync(channel, tokens[0], subscriptionIds[0], timeout.Token)
                            .ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.Good));
                    Assert.That(
                        await SetPublishingModeAsync(channel, unknown, subscriptionIds[0], timeout.Token)
                            .ConfigureAwait(false),
                        Is.EqualTo(StatusCodes.BadSessionIdInvalid));
                }
            }
            finally
            {
                await CloseCreatedAsync(second, timeout.Token).ConfigureAwait(false);
                await CloseCreatedAsync(first, timeout.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Sends a request with the token on the channel and returns the result for the
        /// subscription, or the result of the service if that failed.
        /// </summary>
        private static async Task<StatusCode> SetPublishingModeAsync(
            ITransportChannel channel,
            NodeId token,
            uint subscriptionId,
            CancellationToken ct)
        {
            IServiceResponse response = await channel.SendRequestAsync(
                new SetPublishingModeRequest
                {
                    RequestHeader = new RequestHeader
                    {
                        AuthenticationToken = token,
                        Timestamp = DateTime.UtcNow,
                        TimeoutHint = 30000
                    },
                    PublishingEnabled = false,
                    SubscriptionIds = [subscriptionId]
                },
                ct).ConfigureAwait(false);
            return response is SetPublishingModeResponse { Results.Count: 1 } result
                ? result.Results[0]
                : response.ResponseHeader.ServiceResult;
        }

        private Task<Client.Session> CreateSessionAsync(
            ClientChannelManager manager,
            ConfiguredEndpoint endpoint,
            string sessionName,
            CancellationToken ct)
        {
            return Client.Session.CreateAsync(
                manager,
                ClientFixture.Config,
                endpoint,
                updateBeforeConnect: false,
                sessionName: sessionName,
                ct: ct);
        }

        private static async Task CloseCreatedAsync(Task<Client.Session> create, CancellationToken ct)
        {
            try
            {
                await create.ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
            await create.Result.CloseAsync(ct).ConfigureAwait(false);
            create.Result.Dispose();
        }

        /// <summary>
        /// Holds the first transport the manager creates until released, so a
        /// test can attach further sessions while the shared channel opens.
        /// </summary>
        private sealed class GatedChannelBindings : ITransportChannelBindings, IDisposable
        {
            public GatedChannelBindings(ITransportChannelBindings inner)
            {
                m_inner = inner;
            }

            public ManualResetEventSlim CreateStarted { get; } = new(false);

            public ITransportChannel? Create(string uriScheme, ITelemetryContext telemetry)
            {
                if (Interlocked.Exchange(ref m_created, 1) == 0)
                {
                    CreateStarted.Set();
                    m_release.Wait(TimeSpan.FromSeconds(60));
                }
                return m_inner.Create(uriScheme, telemetry);
            }

            public void Release()
            {
                m_release.Set();
            }

            public void Dispose()
            {
                m_release.Set();
                m_release.Dispose();
                CreateStarted.Dispose();
            }

            private readonly ITransportChannelBindings m_inner;
            private readonly ManualResetEventSlim m_release = new(false);
            private int m_created;
        }
    }
}
