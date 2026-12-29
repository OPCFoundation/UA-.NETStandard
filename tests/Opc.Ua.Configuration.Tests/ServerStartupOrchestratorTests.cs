// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Configuration.Tests
{
    /// <summary>
    /// Verifies the order, failure and shutdown behavior of <see cref="ServerStartupOrchestrator"/>.
    /// </summary>
    [TestFixture]
    [Category("ApplicationInstance")]
    [Parallelizable(ParallelScope.All)]
    public sealed class ServerStartupOrchestratorTests
    {
        [Test]
        public void ConstructorThrowsForNullHost()
        {
            Assert.That(
                () => new ServerStartupOrchestrator(null!),
                Throws.ArgumentNullException.With
                    .Property(nameof(ArgumentNullException.ParamName)).EqualTo("host"));
        }

        [Test]
        public async Task RunExecutesTheStepsInOrderUntilCancelledAsync()
        {
            using var host = new TestHost();
            using var cts = new CancellationTokenSource();
            var orchestrator = new ServerStartupOrchestrator(host);

            Task run = orchestrator.RunAsync(cts.Token);
            await host.Listening.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

            Assert.That(run.IsCompleted, Is.False);
            Assert.That(orchestrator.Application, Is.SameAs(host.Application.Object));

            cts.Cancel();
            await run.ConfigureAwait(false);
            await orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(host.Sequence, Is.EqualTo(
                "create configure certificates server start:False " +
                "started:False urls listening:True stopping stop dispose"));
            Assert.That(orchestrator.Application, Is.Null);
        }

        [Test]
        public async Task ServeClientsDuringStartupTasksIsAppliedBeforeStartAsync()
        {
            using var host = new TestHost { ServeClientsDuringStartupTasks = true };
            using var cts = new CancellationTokenSource();
            Task run = new ServerStartupOrchestrator(host).RunAsync(cts.Token);
            await host.Listening.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            cts.Cancel();
            await run.ConfigureAwait(false);

            Assert.That(host.Steps, Has.Member("start:True"));
        }

        [Test]
        public async Task MissingConfigurationFailsBeforeTheServerIsCreatedAsync()
        {
            using var host = new TestHost();
            host.Application.SetupGet(a => a.ApplicationConfiguration)
                .Returns((ApplicationConfiguration?)null);
            var orchestrator = new ServerStartupOrchestrator(host);

            Assert.That(
                () => orchestrator.RunAsync(CancellationToken.None),
                Throws.InvalidOperationException.With.Message.Contains("not assigned"));
            await orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(
                host.Sequence,
                Is.EqualTo("create configure stopping stop dispose"));
        }

        [Test]
        public void InvalidCertificateFailsBeforeTheServerIsCreated()
        {
            using var host = new TestHost { HasCertificate = false };

            Assert.That(
                () => new ServerStartupOrchestrator(host).RunAsync(CancellationToken.None),
                Throws.InvalidOperationException.With.Message.Contains("certificate invalid"));
            Assert.That(host.Sequence, Is.EqualTo("create configure certificates"));
        }

        [TestCase("configure")]
        [TestCase("certificates")]
        [TestCase("server")]
        [TestCase("start:False")]
        [TestCase("started:False")]
        public async Task AFailingStepEndsTheStartupAndTheApplicationIsStillStoppedAsync(string step)
        {
            using var host = new TestHost { FailAt = step };
            var orchestrator = new ServerStartupOrchestrator(host);

            Assert.That(
                () => orchestrator.RunAsync(CancellationToken.None),
                Throws.TypeOf<NotSupportedException>().With.Message.EqualTo(step));
            Assert.That(host.Steps[^1], Is.EqualTo(step));
            Assert.That(host.Server.IsAcceptingConnections, Is.False);

            await orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(host.Sequence, Does.EndWith("stopping stop dispose"));
        }

        [TestCase("configure", "none")]
        [TestCase("start:False", "none")]
        [TestCase("started:False", "none")]
        [TestCase("started:False", "stop")]
        [TestCase("started:False", "dispose")]
        [TestCase("started:False", "serverdisposed")]
        public async Task AFailureIsCleanedUpBeforeItIsReportedAsync(string step, string cleanupFailure)
        {
            using var host = new TestHost { FailAt = step, AlsoFailAt = cleanupFailure };
            var orchestrator = new ServerStartupOrchestrator(host);

            Assert.That(
                () => orchestrator.RunWithFailureCleanupAsync(DisposeServer, CancellationToken.None),
                Throws.TypeOf<NotSupportedException>().With.Message.EqualTo(step));
            Assert.That(host.Sequence, Does.EndWith(cleanupFailure switch
            {
                "stop" => step + " stopping stop stopfailed dispose serverdisposed",
                "dispose" => step + " stopping stop dispose serverdisposed stopfailed",
                "serverdisposed" => step + " stopping stop dispose serverdisposed stopfailed",
                _ => step + " stopping stop dispose serverdisposed"
            }));

            // The host still stops later, which must not repeat the cleanup.
            int steps = host.Steps.Count;
            await orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(host.Steps, Has.Count.EqualTo(steps));

            void DisposeServer()
            {
                host.Steps.Add("serverdisposed");
                if (cleanupFailure == "serverdisposed")
                {
                    throw new InvalidOperationException(cleanupFailure);
                }
            }
        }

        [Test]
        public void ACancelledStartupIsLeftForTheHostToCleanUp()
        {
            using var cts = new CancellationTokenSource();
            using var host = new TestHost { CancelAt = ("started:False", cts) };

            Assert.That(
                () => new ServerStartupOrchestrator(host)
                    .RunWithFailureCleanupAsync(() => host.Steps.Add("serverdisposed"), cts.Token),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(host.Steps[^1], Is.EqualTo("started:False"));
        }

        [Test]
        public void CancellationAfterStartNeverServesClients([Values] bool startupTaskIgnoresIt)
        {
            using var cts = new CancellationTokenSource();
            using var host = new TestHost
            {
                CancelAt = ("started:False", cts),
                IgnoresCancellation = startupTaskIgnoresIt
            };

            Assert.That(
                () => new ServerStartupOrchestrator(host).RunAsync(cts.Token),
                Throws.InstanceOf<OperationCanceledException>());
            Assert.That(host.Steps, Has.No.Member("listening:True"));
            Assert.That(host.Server.IsAcceptingConnections, Is.False);
        }

        [Test]
        public async Task StopWithoutApplicationDoesNothingAsync()
        {
            using var host = new TestHost();
            await new ServerStartupOrchestrator(host).StopAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(host.Steps, Is.Empty);
        }

        [Test]
        public async Task StopReportsAFailureAndDisposesOnlyAnOwnedApplicationOnceAsync(
            [Values] bool ownsApplication)
        {
            using var host = new TestHost
            {
                OwnsApplication = ownsApplication,
                HasCertificate = false,
                FailAt = "stop"
            };
            var orchestrator = new ServerStartupOrchestrator(host);
            Assert.That(
                () => orchestrator.RunAsync(CancellationToken.None),
                Throws.InvalidOperationException);
            host.Steps.Clear();

            await orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);

            Assert.That(host.Sequence, Is.EqualTo(ownsApplication
                ? "stopping stop stopfailed dispose"
                : "stopping stop stopfailed"));
        }

        [Test]
        public async Task OverlappingStopsWaitForTheSameShutdownAsync()
        {
            using var host = new TestHost { HasCertificate = false };
            var stopping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Application.Setup(a => a.StopAsync(It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(stopping.Task));
            var orchestrator = new ServerStartupOrchestrator(host);
            Assert.That(
                () => orchestrator.RunAsync(CancellationToken.None),
                Throws.InvalidOperationException);

            Task first = orchestrator.StopAsync(CancellationToken.None).AsTask();
            Task second = orchestrator.StopAsync(CancellationToken.None).AsTask();
            Assert.That(first.IsCompleted, Is.False);
            Assert.That(second.IsCompleted, Is.False);

            stopping.SetResult(true);
            await Task.WhenAll(first, second).ConfigureAwait(false);
            Assert.That(host.Sequence, Does.EndWith("stopping dispose"));
        }

        [Test]
        public async Task StopWaitsForTheCleanupOfAFailedStartupAsync()
        {
            using var host = new TestHost { FailAt = "started:False" };
            var stopping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Application.Setup(a => a.StopAsync(It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(stopping.Task));
            var orchestrator = new ServerStartupOrchestrator(host);
            bool serverDisposed = false;

            Task run = orchestrator.RunWithFailureCleanupAsync(
                () => serverDisposed = true,
                CancellationToken.None);
            Task stop = orchestrator.StopAsync(CancellationToken.None).AsTask();
            Assert.That(stop.IsCompleted, Is.False);

            stopping.SetResult(true);
            await stop.ConfigureAwait(false);
            Assert.That(serverDisposed, Is.True);
            Assert.That(() => run, Throws.TypeOf<NotSupportedException>());
        }

        [Test]
        public async Task StopCanBeCancelledWhileItWaitsForAnotherShutdownAsync()
        {
            using var host = new TestHost { FailAt = "started:False" };
            var stopping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Application.Setup(a => a.StopAsync(It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(stopping.Task));
            var orchestrator = new ServerStartupOrchestrator(host);
            bool serverDisposed = false;
            Task run = orchestrator.RunWithFailureCleanupAsync(
                () => serverDisposed = true,
                CancellationToken.None);

            using var cts = new CancellationTokenSource();
            Task stop = orchestrator.StopAsync(cts.Token).AsTask();
            Assert.That(stop.IsCompleted, Is.False);
            cts.Cancel();
            Assert.That(() => stop, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(run.IsCompleted, Is.False, "the shared cleanup goes on");

            stopping.SetResult(true);
            await orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(serverDisposed, Is.True);
            Assert.That(() => run, Throws.TypeOf<NotSupportedException>());
        }

        [Test]
        public async Task DisposalWaitsForTheShutdownInProgressAsync(
            [Values] bool failedStartup,
            [Values] bool disposalFails)
        {
            using var host = new TestHost { FailAt = "started:False" };
            var stopping = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.Application.Setup(a => a.StopAsync(It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask(stopping.Task));
            var orchestrator = new ServerStartupOrchestrator(host);
            Task run = failedStartup
                ? orchestrator.RunWithFailureCleanupAsync(DisposeServer, CancellationToken.None)
                : orchestrator.RunAsync(CancellationToken.None);
            Task shutdown = failedStartup ? run : orchestrator.StopAsync(CancellationToken.None).AsTask();

            Assert.That(orchestrator.TryBeginServerDisposal(DisposeServer), Is.False);
            Assert.That(shutdown.IsCompleted, Is.False);
            Assert.That(host.Steps, Has.No.Member("serverdisposed"));

            stopping.SetResult(true);
            await orchestrator.StopAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.That(host.Sequence, Does.EndWith(
                "stopping dispose serverdisposed" + (disposalFails ? " stopfailed" : string.Empty)));
            Assert.That(orchestrator.TryBeginServerDisposal(DisposeServer), Is.True);
            orchestrator.EndServerDisposal();
            Assert.That(() => run, Throws.TypeOf<NotSupportedException>());
            if (!failedStartup)
            {
                await shutdown.ConfigureAwait(false);
            }

            void DisposeServer()
            {
                host.Steps.Add("serverdisposed");
                if (disposalFails)
                {
                    throw new InvalidOperationException("dispose failed");
                }
            }
        }

        [Test]
        public async Task ShutdownWaitsForTheDisposalInProgressAsync()
        {
            using var host = new TestHost { FailAt = "started:False" };
            var orchestrator = new ServerStartupOrchestrator(host);
            Assert.That(
                () => orchestrator.RunAsync(CancellationToken.None),
                Throws.TypeOf<NotSupportedException>());
            host.Steps.Clear();

            Assert.That(orchestrator.TryBeginServerDisposal(DisposeServer), Is.True);
            Assert.That(orchestrator.TryBeginServerDisposal(DisposeServer), Is.False, "one disposal at a time");
            Task stop = orchestrator.StopAsync(CancellationToken.None).AsTask();
            Assert.That(stop.IsCompleted, Is.False);
            Assert.That(host.Steps, Is.Empty);

            orchestrator.EndServerDisposal();
            await stop.ConfigureAwait(false);
            Assert.That(host.Sequence, Is.EqualTo("stopping stop dispose"));

            void DisposeServer()
            {
                host.Steps.Add("serverdisposed");
            }
        }

        /// <summary>
        /// Records each step and fails or cancels at a selected one.
        /// </summary>
        private sealed class TestHost : IServerStartupHost, IDisposable
        {
            public TestHost()
            {
                Application = new Mock<IApplicationInstance>(MockBehavior.Strict);
                Application.SetupGet(a => a.ApplicationConfiguration)
                    .Returns(new ApplicationConfiguration());
                Application.Setup(a => a.StartAsync(It.IsAny<IServerBase>(), It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Record("start:" + Server.AcceptConnectionsOnStart);
                        return Task.CompletedTask;
                    });
                Application.Setup(a => a.StopAsync(It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        Record("stop");
                        return default;
                    });
                Application.Setup(a => a.DisposeAsync())
                    .Returns(() =>
                    {
                        Record("dispose");
                        return default;
                    });
            }

            public Mock<IApplicationInstance> Application { get; }

            public ServerBase Server { get; } = new(NUnitTelemetryContext.Create(isServer: true));

            public List<string> Steps { get; } = [];

            public string Sequence => string.Join(" ", Steps);

            public TaskCompletionSource<bool> Listening { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public string? FailAt { get; init; }

            public string? AlsoFailAt { get; init; }

            public (string Step, CancellationTokenSource Source)? CancelAt { get; init; }

            public bool IgnoresCancellation { get; init; }

            public bool HasCertificate { get; init; } = true;

            public bool OwnsApplication { get; init; } = true;

            public bool ServeClientsDuringStartupTasks { get; init; }

            public void Dispose()
            {
                Server.Dispose();
            }

            public IApplicationInstance CreateApplication()
            {
                Record("create");
                return Application.Object;
            }

            public ValueTask ConfigureApplicationAsync(IApplicationInstance application, CancellationToken ct)
            {
                Record("configure");
                return default;
            }

            public ValueTask<bool> CheckApplicationCertificatesAsync(
                IApplicationInstance application,
                ApplicationConfiguration configuration,
                CancellationToken ct)
            {
                Record("certificates");
                return new ValueTask<bool>(HasCertificate);
            }

            public ServerBase CreateServer(
                IApplicationInstance application,
                ApplicationConfiguration configuration,
                CancellationToken ct)
            {
                Record("server");
                return Server;
            }

            public ValueTask OnServerStartedAsync(CancellationToken ct)
            {
                Record("started:" + Server.IsAcceptingConnections);
                if (!IgnoresCancellation)
                {
                    ct.ThrowIfCancellationRequested();
                }
                return default;
            }

            public IEnumerable<string> GetListenEndpointUrls(ApplicationConfiguration configuration)
            {
                Record("urls");
                return ["opc.tcp://localhost:4840"];
            }

            public void LogListening(string endpointUrl)
            {
                Record("listening:" + Server.IsAcceptingConnections);
                Listening.TrySetResult(true);
            }

            public void LogStopping()
            {
                Record("stopping");
            }

            public void LogStopFailed(Exception exception)
            {
                Record("stopfailed");
            }

            private void Record(string step)
            {
                Steps.Add(step);
                if (CancelAt is { } cancel && cancel.Step == step)
                {
                    cancel.Source.Cancel();
                }
                if (FailAt == step || AlsoFailAt == step)
                {
                    throw new NotSupportedException(step);
                }
            }
        }
    }
}
