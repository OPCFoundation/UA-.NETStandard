// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Lds.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Lds.Tests
{
    /// <summary>
    /// Compliance tests of how a Server registers with a Local Discovery Server
    /// (Discovery Configuration, Discovery Register Behavior-*, Discovery Register2
    /// 001-005). A <see cref="StandardServer"/> registers with an in-process
    /// <see cref="LdsServer"/> that records every registration call; the LDS can be
    /// stopped, restarted, made to fail or made to hang.
    /// </summary>
    /// <remarks>
    /// The server registers on real time: its first attempt starts 1 s after it is
    /// running, a failed attempt doubles the retry delay up to
    /// MaxRegistrationInterval (Part 4 §5.5.5.1), so the intervals here are a few
    /// seconds.
    /// </remarks>
    [TestFixture]
    [Category("Conformance")]
    [Category("DiscoveryServices")]
    [NonParallelizable]
    public sealed class DiscoveryRegistrationBehaviorTests
    {
        private const int RegistrationInterval = 2000;
        private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(20);

        [Description("With the LDS running, start the Server: it registers online with RegisterServer2, over the secure endpoint it selected after GetEndpoints, and repeats the registration periodically.")]
        [Test]
        [Property("Compliance", "Discovery Register | Behavior-001")]
        [Property("Compliance", "Discovery Register2 | 001")]
        [Property("Compliance", "Discovery Register2 | 003")]
        [Property("Compliance", "Discovery Configuration | 001")]
        public async Task ServerRegistersOnStartAndPeriodicallyAsync()
        {
            await using var harness = new RegistrationHarness();
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.StartServerAsync(RegistrationInterval).ConfigureAwait(false);

            await harness.WaitForAsync(r => r.Count(c => c.IsOnline && c.Succeeded) >= 3,
                TimeSpan.FromSeconds(RegistrationInterval * 3 / 1000 + 10)).ConfigureAwait(false);

            RegistrationCall[] calls = harness.Recorder.Snapshot();
            RegistrationCall first = calls[0];
            Assert.That(first.Service, Is.EqualTo(nameof(LdsServer.RegisterServer2Async)), "the first registration uses RegisterServer2");
            Assert.That(first.IsOnline, Is.True);
            Assert.That(first.ServerUri, Is.EqualTo(harness.ServerUri));
            Assert.That(harness.Recorder.GetEndpointsBefore(first), Is.GreaterThan(0),
                "the Server reads the endpoints of the LDS before it registers");
            Assert.That(calls.All(c => c.SecurityMode == MessageSecurityMode.SignAndEncrypt), Is.True,
                "the Server registers over the secure endpoint, never over None");

            RegistrationCall[] online = [.. calls.Where(c => c.IsOnline && c.Succeeded)];
            for (int ii = 1; ii < online.Length; ii++)
            {
                TimeSpan gap = online[ii].Time - online[ii - 1].Time;
                Assert.That(gap.TotalMilliseconds, Is.InRange(RegistrationInterval * 0.75, RegistrationInterval * 2.5),
                    "registrations repeat at the configured interval");
            }

            Assert.That(harness.IsRegistered, Is.True, "FindServers of the LDS lists the Server");
        }

        [Description("With the LDS running, shut the Server down in an orderly manner: it registers once more with isOnline=false and the LDS no longer lists it.")]
        [Test]
        [Property("Compliance", "Discovery Register | Behavior-002")]
        [Property("Compliance", "Discovery Register2 | 002")]
        public async Task ServerUnregistersOnOrderlyShutdownAsync()
        {
            await using var harness = new RegistrationHarness();
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.StartServerAsync(RegistrationInterval).ConfigureAwait(false);
            // a second registration proves the Server processed the response to the first.
            await harness.WaitForAsync(r => r.Count(c => c.IsOnline && c.Succeeded) >= 2, s_wait).ConfigureAwait(false);
            Assert.That(harness.IsRegistered, Is.True);

            await harness.StopServerAsync().ConfigureAwait(false);

            RegistrationCall last = harness.Recorder.Snapshot()[^1];
            Assert.That(last.IsOnline, Is.False, "the last registration announces that the Server goes offline");
            Assert.That(last.Succeeded, Is.True);
            Assert.That(last.Service, Is.EqualTo(nameof(LdsServer.RegisterServer2Async)));
            Assert.That(harness.IsRegistered, Is.False, "FindServers of the LDS no longer lists the Server");
        }

        [Description("Configure the Server not to register (MaxRegistrationInterval = 0): it does not call RegisterServer or RegisterServer2.")]
        [Test]
        [Property("Compliance", "Discovery Configuration | 002")]
        public async Task ServerConfiguredNotToRegisterDoesNotRegisterAsync()
        {
            await using var harness = new RegistrationHarness();
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.StartServerAsync(maxRegistrationInterval: 0).ConfigureAwait(false);

            // registration would start 1 s after the server runs.
            await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            await harness.StopServerAsync().ConfigureAwait(false);

            Assert.That(harness.Recorder.Snapshot(), Is.Empty);
            Assert.That(harness.IsRegistered, Is.False);
        }

        [Description("The LDS does not support RegisterServer2 (an LDS 1.02): the Server falls back to RegisterServer and is registered.")]
        [Test]
        [Property("Compliance", "Discovery Register2 | 004")]
        [Property("Compliance", "Discovery Register2 | 005")]
        public async Task ServerFallsBackToRegisterServerWhenRegisterServer2IsUnsupportedAsync()
        {
            await using var harness = new RegistrationHarness();
            harness.Recorder.Mode = LdsMode.RegisterServer2Unsupported;
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.StartServerAsync(RegistrationInterval).ConfigureAwait(false);

            await harness.WaitForAsync(r => r.Any(c => c.Succeeded), s_wait).ConfigureAwait(false);

            RegistrationCall[] calls = harness.Recorder.Snapshot();
            Assert.That(calls[0].Service, Is.EqualTo(nameof(LdsServer.RegisterServer2Async)), "the Server tries RegisterServer2 first");
            Assert.That(calls[0].Succeeded, Is.False);
            RegistrationCall success = calls.First(c => c.Succeeded);
            Assert.That(success.Service, Is.EqualTo(nameof(LdsServer.RegisterServerAsync)));
            Assert.That(success.IsOnline, Is.True);
            Assert.That(harness.IsRegistered, Is.True);
        }

        [Description("Registration fails (LDS not available): the Server retries, starting after about 1 s and doubling the interval up to the configured interval, and registers once the LDS is available again.")]
        [Test]
        [Property("Compliance", "Discovery Register | Behavior-003")]
        [Property("Compliance", "Discovery Register | Behavior-004")]
        public async Task ServerRetriesWithBackOffWhileRegistrationFailsAsync()
        {
            const int maxInterval = 4000;
            await using var harness = new RegistrationHarness();
            harness.Recorder.Mode = LdsMode.Fail;
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.StartServerAsync(maxInterval).ConfigureAwait(false);

            // attempts at ~1 s, +2 s, +4 s, +4 s; each attempt tries RegisterServer2 and RegisterServer.
            await harness.WaitForAsync(r => Attempts(r).Count >= 4, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            List<DateTime> attempts = Attempts(harness.Recorder.Snapshot());
            double gap1 = (attempts[1] - attempts[0]).TotalMilliseconds;
            double gap2 = (attempts[2] - attempts[1]).TotalMilliseconds;
            double gap3 = (attempts[3] - attempts[2]).TotalMilliseconds;
            // a loaded machine only makes the gaps longer; without the cap the last one is at least 8 s.
            Assert.That(gap1, Is.GreaterThan(1500), "first retry after about 2 s");
            Assert.That(gap2, Is.GreaterThan(3000), "retry interval doubles");
            Assert.That(gap3, Is.InRange(3000, 7500), "retry interval is capped at the registration interval");

            harness.Recorder.Mode = LdsMode.Accept;
            await harness.WaitForAsync(r => r.Any(c => c.Succeeded && c.IsOnline),
                TimeSpan.FromMilliseconds(maxInterval + 6000)).ConfigureAwait(false);
            Assert.That(harness.IsRegistered, Is.True);
        }

        [Description("With the LDS running, start the Server; shut the LDS down and start it again later: the Server registers again with the new LDS instance.")]
        [Test]
        [Property("Compliance", "Discovery Register | Behavior-003")]
        public async Task ServerRegistersAgainAfterLdsRestartAsync()
        {
            const int maxInterval = 3000;
            await using var harness = new RegistrationHarness();
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.StartServerAsync(maxInterval).ConfigureAwait(false);
            await harness.WaitForAsync(r => r.Any(c => c.Succeeded && c.IsOnline), s_wait).ConfigureAwait(false);

            await harness.StopLdsAsync().ConfigureAwait(false);
            int before = harness.Recorder.Snapshot().Length;
            await Task.Delay(TimeSpan.FromMilliseconds(maxInterval * 2)).ConfigureAwait(false);

            // the restarted LDS starts without registrations; a retry may register at once.
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.WaitForAsync(r => r.Skip(before).Any(c => c.Succeeded && c.IsOnline),
                TimeSpan.FromMilliseconds(maxInterval * 2 + 10000)).ConfigureAwait(false);
            Assert.That(harness.IsRegistered, Is.True);
        }

        [Description("Both the LDS and the Server are not running. Start the Server only, then start the LDS: the Server registers once the LDS runs.")]
        [Test]
        [Property("Compliance", "Discovery Register | Behavior-004")]
        public async Task ServerStartedBeforeLdsRegistersOnceLdsRunsAsync()
        {
            const int maxInterval = 3000;
            await using var harness = new RegistrationHarness();
            await harness.StartServerAsync(maxInterval).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            Assert.That(harness.Server.CurrentState, Is.EqualTo(ServerState.Running),
                "the Server runs although it cannot register");

            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.WaitForAsync(r => r.Any(c => c.Succeeded && c.IsOnline),
                TimeSpan.FromMilliseconds(maxInterval + 10000)).ConfigureAwait(false);
            Assert.That(harness.IsRegistered, Is.True);
        }

        [Description("With the LDS running, start the Server; shut the LDS down, then shut the Server down: the Server shuts down promptly.")]
        [Test]
        [Property("Compliance", "Discovery Register | Behavior-005")]
        public async Task ServerShutsDownPromptlyAfterLdsIsGoneAsync()
        {
            await using var harness = new RegistrationHarness();
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.StartServerAsync(RegistrationInterval).ConfigureAwait(false);
            // a second registration proves the Server is registered, so shutdown must unregister.
            await harness.WaitForAsync(r => r.Count(c => c.Succeeded && c.IsOnline) >= 2, s_wait).ConfigureAwait(false);
            await harness.StopLdsAsync().ConfigureAwait(false);

            var stopwatch = Stopwatch.StartNew();
            await harness.StopServerAsync().ConfigureAwait(false);
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)));
        }

        [Description("The LDS is available but does not respond to the registration: the Server keeps running and still shuts down promptly.")]
        [Test]
        [Property("Compliance", "Discovery Register | Behavior-006")]
        public async Task ServerKeepsRunningWhenLdsDoesNotRespondAsync()
        {
            await using var harness = new RegistrationHarness();
            harness.Recorder.Mode = LdsMode.Hang;
            await harness.StartLdsAsync().ConfigureAwait(false);
            await harness.StartServerAsync(RegistrationInterval).ConfigureAwait(false);

            await harness.WaitForAsync(r => r.Length > 0, s_wait).ConfigureAwait(false);
            Assert.That(harness.Server.CurrentState, Is.EqualTo(ServerState.Running));

            var stopwatch = Stopwatch.StartNew();
            await harness.StopServerAsync().ConfigureAwait(false);
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(15)),
                "a pending registration does not block the shutdown");
        }

        /// <summary>
        /// Start times of the registration attempts: an attempt starts with
        /// RegisterServer2 (a failing RegisterServer2 is followed by RegisterServer).
        /// </summary>
        private static List<DateTime> Attempts(RegistrationCall[] calls)
        {
            return [.. calls
                .Where(c => c.Service == nameof(LdsServer.RegisterServer2Async))
                .Select(c => c.Time)];
        }

        private enum LdsMode
        {
            Accept,
            RegisterServer2Unsupported,
            Fail,
            Hang
        }

        private sealed record RegistrationCall(
            string Service,
            string? ServerUri,
            bool IsOnline,
            MessageSecurityMode SecurityMode,
            DateTime Time,
            bool Succeeded,
            int GetEndpointsCalls);

        /// <summary>
        /// Records the calls that reach the LDS; it outlives LDS restarts.
        /// </summary>
        private sealed class RegistrationRecorder
        {
            public volatile LdsMode Mode;

            public TaskCompletionSource<bool> HangRelease { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Add(RegistrationCall call)
            {
                lock (m_lock)
                {
                    m_calls.Add(call);
                }
            }

            public RegistrationCall[] Snapshot()
            {
                lock (m_lock)
                {
                    return [.. m_calls];
                }
            }

            public int GetEndpointsCalls => Volatile.Read(ref m_getEndpoints);

            public void CountGetEndpoints()
            {
                Interlocked.Increment(ref m_getEndpoints);
            }

            public int GetEndpointsBefore(RegistrationCall call)
            {
                return call.GetEndpointsCalls;
            }

            private readonly Lock m_lock = new();
            private readonly List<RegistrationCall> m_calls = [];
            private int m_getEndpoints;
        }

        /// <summary>
        /// An LDS that records registrations and fails or hangs on request.
        /// </summary>
        private sealed class RecordingLdsServer : LdsServer
        {
            public RecordingLdsServer(ITelemetryContext telemetry, RegistrationRecorder recorder)
                : base(telemetry)
            {
                m_recorder = recorder;
            }

            public override ValueTask<GetEndpointsResponse> GetEndpointsAsync(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                string? endpointUrl,
                ArrayOf<string> localeIds,
                ArrayOf<string> profileUris,
                RequestLifetime requestLifetime)
            {
                m_recorder.CountGetEndpoints();
                return base.GetEndpointsAsync(
                    secureChannelContext, requestHeader, endpointUrl, localeIds, profileUris, requestLifetime);
            }

            public override async ValueTask<RegisterServerResponse> RegisterServerAsync(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                RegisteredServer? server,
                RequestLifetime requestLifetime)
            {
                LdsMode mode = m_recorder.Mode;
                await ApplyModeAsync(mode, unsupported: false, requestLifetime, () =>
                    Record(nameof(RegisterServerAsync), secureChannelContext, server, false)).ConfigureAwait(false);
                try
                {
                    RegisterServerResponse response = await base.RegisterServerAsync(
                        secureChannelContext, requestHeader, server, requestLifetime).ConfigureAwait(false);
                    Record(nameof(RegisterServerAsync), secureChannelContext, server, true);
                    return response;
                }
                catch
                {
                    Record(nameof(RegisterServerAsync), secureChannelContext, server, false);
                    throw;
                }
            }

            public override async ValueTask<RegisterServer2Response> RegisterServer2Async(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                RegisteredServer? server,
                ArrayOf<ExtensionObject> discoveryConfiguration,
                RequestLifetime requestLifetime)
            {
                LdsMode mode = m_recorder.Mode;
                await ApplyModeAsync(mode, unsupported: true, requestLifetime, () =>
                    Record(nameof(RegisterServer2Async), secureChannelContext, server, false)).ConfigureAwait(false);
                try
                {
                    RegisterServer2Response response = await base.RegisterServer2Async(
                        secureChannelContext, requestHeader, server, discoveryConfiguration, requestLifetime)
                        .ConfigureAwait(false);
                    Record(nameof(RegisterServer2Async), secureChannelContext, server, true);
                    return response;
                }
                catch
                {
                    Record(nameof(RegisterServer2Async), secureChannelContext, server, false);
                    throw;
                }
            }

            private async Task ApplyModeAsync(
                LdsMode mode,
                bool unsupported,
                RequestLifetime requestLifetime,
                Action recordFailure)
            {
                switch (mode)
                {
                    case LdsMode.Fail:
                        recordFailure();
                        throw new ServiceResultException(StatusCodes.BadInternalError);
                    case LdsMode.RegisterServer2Unsupported when unsupported:
                        recordFailure();
                        throw new ServiceResultException(StatusCodes.BadServiceUnsupported);
                    case LdsMode.Hang:
                        recordFailure();
                        await m_recorder.HangRelease.Task
                            .WaitAsync(TimeSpan.FromSeconds(60), requestLifetime.CancellationToken)
                            .ConfigureAwait(false);
                        throw new ServiceResultException(StatusCodes.BadTimeout);
                }
            }

            private void Record(
                string service,
                SecureChannelContext secureChannelContext,
                RegisteredServer? server,
                bool succeeded)
            {
                m_recorder.Add(new RegistrationCall(
                    service,
                    server?.ServerUri,
                    server?.IsOnline ?? false,
                    secureChannelContext?.EndpointDescription?.SecurityMode ?? MessageSecurityMode.Invalid,
                    DateTime.UtcNow,
                    succeeded,
                    m_recorder.GetEndpointsCalls));
            }

            private readonly RegistrationRecorder m_recorder;
        }

        /// <summary>
        /// Hosts the recording LDS (on a fixed port, so it can be restarted) and
        /// a <see cref="StandardServer"/> that registers with it.
        /// </summary>
        private sealed class RegistrationHarness : IAsyncDisposable
        {
            public RegistrationHarness()
            {
                m_ldsPort = ServerFixtureUtils.GetNextFreeIPPort();
                m_ldsPkiRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            }

            public RegistrationRecorder Recorder { get; } = new();

            public StandardServer Server => m_server?.Server ??
                throw new InvalidOperationException("The Server is not started.");

            public string ServerUri => m_server!.Config.ApplicationUri!;

            /// <summary>
            /// Whether the running LDS lists the Server (the FindServers store).
            /// </summary>
            public bool IsRegistered => m_lds?.Server.RegistrationStore
                .Find(Array.Empty<string>(), Array.Empty<string>())
                .Any(s => s.ApplicationUri == ServerUri) ??
                false;

            public async Task StartLdsAsync()
            {
                m_lds = new ServerFixture<RecordingLdsServer>(t => new RecordingLdsServer(t, Recorder))
                {
                    AutoAccept = true,
                    SecurityNone = true,
                    ReuseCachedCertificates = true
                };
                await m_lds.LoadConfigurationAsync(m_ldsPkiRoot).ConfigureAwait(false);
                await m_lds.StartAsync(m_ldsPkiRoot, m_ldsPort).ConfigureAwait(false);
                Assert.That(m_lds.Port, Is.EqualTo(m_ldsPort), "the LDS must keep its port across restarts");
            }

            public async Task StopLdsAsync()
            {
                if (m_lds != null)
                {
                    await m_lds.StopAsync().ConfigureAwait(false);
                    m_lds = null;
                }
            }

            public async Task StartServerAsync(int maxRegistrationInterval)
            {
                m_server = new ServerFixture<StandardServer>(t => new StandardServer(t))
                {
                    AutoAccept = true
                };
                await m_server.LoadConfigurationAsync().ConfigureAwait(false);
                ServerConfiguration configuration = m_server.Config.ServerConfiguration!;
                configuration.MaxRegistrationInterval = maxRegistrationInterval;
                var endpoint = new EndpointDescription
                {
                    EndpointUrl = $"opc.tcp://localhost:{m_ldsPort}/{nameof(RecordingLdsServer)}",
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                };
                endpoint.Server.ApplicationType = ApplicationType.DiscoveryServer;
                configuration.RegistrationEndpoint = endpoint;
                await m_server.StartAsync().ConfigureAwait(false);
            }

            public async Task StopServerAsync()
            {
                if (m_server != null)
                {
                    await m_server.Server.StopAsync(CancellationToken.None).AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    await m_server.StopAsync().ConfigureAwait(false);
                    m_server = null;
                }
            }

            public async Task WaitForAsync(Func<RegistrationCall[], bool> condition, TimeSpan timeout)
            {
                var stopwatch = Stopwatch.StartNew();
                while (!condition(Recorder.Snapshot()))
                {
                    if (stopwatch.Elapsed > timeout)
                    {
                        Assert.Fail($"Timed out after {timeout}; calls: " +
                            string.Join(", ", Recorder.Snapshot().Select(c =>
                                $"{c.Service}(online={c.IsOnline}, ok={c.Succeeded}, {c.Time:HH:mm:ss.fff})")));
                    }
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }

            public async ValueTask DisposeAsync()
            {
                Recorder.HangRelease.TrySetResult(true);
                try
                {
                    await StopServerAsync().ConfigureAwait(false);
                }
                finally
                {
                    await StopLdsAsync().ConfigureAwait(false);
                    try
                    {
                        Directory.Delete(m_ldsPkiRoot, true);
                    }
                    catch (IOException)
                    {
                        // best effort
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // best effort
                    }
                }
            }

            private readonly int m_ldsPort;
            private readonly string m_ldsPkiRoot;
            private ServerFixture<RecordingLdsServer>? m_lds;
            private ServerFixture<StandardServer>? m_server;
        }
    }
}
