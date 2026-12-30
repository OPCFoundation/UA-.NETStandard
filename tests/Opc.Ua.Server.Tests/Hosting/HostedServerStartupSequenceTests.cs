// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Configuration;
using Opc.Ua.Lds.Server;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.Hosting
{
    /// <summary>
    /// Verifies that the hosted regular server, GDS and LDS run the same startup
    /// sequence, and clean up after a failure or a cancellation during the startup.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Hosting")]
    [NonParallelizable]
    public sealed class HostedServerStartupSequenceTests
    {
        /// <summary>
        /// The hosted server types.
        /// </summary>
        public enum HostKind
        {
            Server,
            Gds,
            Lds
        }

        [SetUp]
        public void SetUp()
        {
            m_testRoot = Path.Combine(
                TestContext.CurrentContext.WorkDirectory,
                "startup",
                Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(m_testRoot);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(m_testRoot))
            {
                Directory.Delete(m_testRoot, recursive: true);
            }
        }

        [Test]
        public async Task HostStartsServesClientsAndStopsAsync([Values] HostKind kind)
        {
            var factory = new TestApplicationFactory();
            await using ServiceProvider provider = CreateProvider(kind, factory);
            BackgroundService service = GetService(provider);

            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
            TestApplication application = await WaitForServingAsync(factory, service).ConfigureAwait(false);

            // The LDS has no startup tasks, so it serves clients from the start.
            Assert.That(application.AcceptConnectionsOnStart, Is.EqualTo(kind == HostKind.Lds));

            await StopAsync(service).ConfigureAwait(false);

            Assert.That(
                application.Sequence,
                Is.EqualTo("certificates start stop dispose"));
            Assert.That(service.ExecuteTask!.Status, Is.EqualTo(TaskStatus.RanToCompletion));
        }

        [Test]
        public async Task StartupTaskRunsBeforeClientsAreServedAsync(
            [Values(HostKind.Server, HostKind.Gds)] HostKind kind)
        {
            var factory = new TestApplicationFactory();
            bool? accepting = null;
            await using ServiceProvider provider = CreateProvider(kind, factory, _ =>
            {
                accepting = factory.Application!.StartedServer!.IsAcceptingConnections;
                return default;
            });
            BackgroundService service = GetService(provider);

            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
            await WaitForServingAsync(factory, service).ConfigureAwait(false);
            await StopAsync(service).ConfigureAwait(false);

            Assert.That(accepting, Is.False);
        }

        [Test]
        public async Task InvalidCertificateFailsTheStartupAsync([Values] HostKind kind)
        {
            var factory = new TestApplicationFactory { HasCertificate = false };
            await using ServiceProvider provider = CreateProvider(kind, factory);
            BackgroundService service = GetService(provider);

            Exception? failure = await StartAndGetFailureAsync(service).ConfigureAwait(false);
            AssertCleanedUp(service, factory.Application!, "certificates stop dispose");
            await StopAsync(service).ConfigureAwait(false);

            Assert.That(
                failure,
                Is.TypeOf<InvalidOperationException>().With.Message.Contains("certificate invalid"));
            Assert.That(
                factory.Application!.Sequence,
                Is.EqualTo("certificates stop dispose"));
        }

        [Test]
        public async Task TransientCertificateManagerIsCheckedWhereItIsConfiguredAsync()
        {
            var factory = new TestApplicationFactory();
            ICertificateManager? configured = null;
            ICertificateManager? @checked = null;
            await using ServiceProvider provider = CreateProvider(
                HostKind.Server,
                factory,
                configure: services => services.AddTransient(_ =>
                {
                    var manager = new Mock<ICertificateManager>();
                    manager.Setup(m => m.SnapshotApplicationCertificates()).Returns(() =>
                    {
                        @checked = manager.Object;
                        configured = factory.Application!.ApplicationConfiguration!.CertificateManager;
                        return new CertificateEntryCollection([]);
                    });
                    return manager.Object;
                }));
            BackgroundService service = GetService(provider);

            Exception? failure = await StartAndGetFailureAsync(service).ConfigureAwait(false);
            await StopAsync(service).ConfigureAwait(false);

            Assert.That(
                failure,
                Is.TypeOf<InvalidOperationException>().With.Message.Contains("certificate invalid"));
            Assert.That(@checked, Is.Not.Null);
            Assert.That(@checked, Is.SameAs(configured));
        }

        [Test]
        public async Task FailedServerStartIsReportedAndCleanedUpAsync([Values] HostKind kind)
        {
            var expected = new NotSupportedException("start failed");
            var factory = new TestApplicationFactory { OnStart = _ => Task.FromException(expected) };
            await using ServiceProvider provider = CreateProvider(kind, factory);
            BackgroundService service = GetService(provider);

            Exception? failure = await StartAndGetFailureAsync(service).ConfigureAwait(false);
            AssertCleanedUp(service, factory.Application!, "certificates start stop dispose");
            await StopAsync(service).ConfigureAwait(false);

            Assert.That(failure, Is.SameAs(expected));
            Assert.That(
                factory.Application!.Sequence,
                Is.EqualTo("certificates start stop dispose"));
        }

        [TestCase("nobody", 1)]
        [TestCase("application", 0)]
        [TestCase("otherhost", 0)]
        public async Task FailedLdsStartupStopsPruningUnlessSomeoneElseNeedsItAsync(
            string otherUser,
            int expectedAfterFailure)
        {
            var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
            using var store = new RegisteredServerStore(logger: null, time);
            var registration = new RegisteredServer
            {
                ServerUri = "urn:localhost:registered",
                IsOnline = true
            };
            var otherFactory = new TestApplicationFactory();
            await using ServiceProvider otherProvider = CreateProvider(
                HostKind.Lds,
                otherFactory,
                configure: UseSharedStore);
            BackgroundService otherService = GetService(otherProvider);
            int whileRunning = -1;
            var factory = new TestApplicationFactory
            {
                OnStart = async ct =>
                {
                    if (otherUser == "application")
                    {
                        store.StartPruneTimer();
                    }
                    else if (otherUser == "otherhost")
                    {
                        await otherService.StartAsync(CancellationToken.None).ConfigureAwait(false);
                        await WaitForServingAsync(otherFactory, otherService).ConfigureAwait(false);
                    }
                    await store.RegisterAsync(registration, null, ct).ConfigureAwait(false);
                    time.Advance(store.RegistrationLifetime + TimeSpan.FromMinutes(1));
                    whileRunning = store.Snapshot().Count;
                    await store.RegisterAsync(registration, null, ct).ConfigureAwait(false);
                    throw new NotSupportedException("start failed");
                }
            };
            await using ServiceProvider provider = CreateProvider(
                HostKind.Lds,
                factory,
                configure: UseSharedStore);
            BackgroundService service = GetService(provider);

            Exception? failure = await StartAndGetFailureAsync(service).ConfigureAwait(false);
            time.Advance(store.RegistrationLifetime + TimeSpan.FromMinutes(1));
            int afterFailure = store.Snapshot().Count;
            await StopAsync(service).ConfigureAwait(false);
            await StopAsync(otherService).ConfigureAwait(false);

            Assert.That(failure, Is.TypeOf<NotSupportedException>());
            Assert.That(whileRunning, Is.Zero, "the timer runs until the startup fails");
            Assert.That(afterFailure, Is.EqualTo(expectedAfterFailure));

            void UseSharedStore(IServiceCollection services)
            {
                services.Replace(ServiceDescriptor.Singleton<IRegisteredServerStore>(store));
            }
        }

        [Test]
        public async Task CancellationDuringServerStartIsCleanedUpAsync([Values] HostKind kind)
        {
            var starting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var factory = new TestApplicationFactory
            {
                OnStart = async ct =>
                {
                    starting.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                }
            };
            await using ServiceProvider provider = CreateProvider(kind, factory);
            BackgroundService service = GetService(provider);

            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
            await starting.Task.WaitAsync(s_timeout).ConfigureAwait(false);
            await StopAsync(service).ConfigureAwait(false);

            Assert.That(service.ExecuteTask!.IsCanceled, Is.True);
            Assert.That(factory.Application!.StartedServer!.IsAcceptingConnections, Is.False);
            Assert.That(
                factory.Application.Sequence,
                Is.EqualTo("certificates start stop dispose"));
        }

        [Test]
        public async Task FailedStartupTaskNeverServesClientsAsync(
            [Values(HostKind.Server, HostKind.Gds)] HostKind kind)
        {
            var expected = new NotSupportedException("task failed");
            var factory = new TestApplicationFactory();
            await using ServiceProvider provider = CreateProvider(kind, factory, _ => throw expected);
            BackgroundService service = GetService(provider);

            Exception? failure = await StartAndGetFailureAsync(service).ConfigureAwait(false);
            bool accepting = factory.Application!.StartedServer!.IsAcceptingConnections;
            AssertCleanedUp(service, factory.Application, "certificates start stop dispose");
            await StopAsync(service).ConfigureAwait(false);

            Assert.That(failure, Is.SameAs(expected));
            Assert.That(accepting, Is.False);
            Assert.That(
                factory.Application.Sequence,
                Is.EqualTo("certificates start stop dispose"));
        }

        [Test]
        public async Task CancellationDuringStartupTaskNeverServesClientsAsync(
            [Values(HostKind.Server, HostKind.Gds)] HostKind kind)
        {
            var running = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var factory = new TestApplicationFactory();
            await using ServiceProvider provider = CreateProvider(kind, factory, async ct =>
            {
                running.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            });
            BackgroundService service = GetService(provider);

            await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
            await running.Task.WaitAsync(s_timeout).ConfigureAwait(false);
            await StopAsync(service).ConfigureAwait(false);

            Assert.That(service.ExecuteTask!.IsCanceled, Is.True);
            Assert.That(factory.Application!.StartedServer!.IsAcceptingConnections, Is.False);
        }

        private ServiceProvider CreateProvider(
            HostKind kind,
            TestApplicationFactory factory,
            Func<CancellationToken, ValueTask>? startupTask = null,
            Action<IServiceCollection>? configure = null)
        {
            string name = "Startup" + kind;
            string url = $"opc.tcp://localhost:{ServerFixtureUtils.GetNextFreeIPPort()}/{name}";
            string pkiRoot = Path.Combine(m_testRoot, "pki");
            var services = new ServiceCollection();
            services.AddLogging();
            if (startupTask != null)
            {
                services.AddSingleton<IServerStartupTask>(new DelegateStartupTask(startupTask));
            }

            IOpcUaBuilder builder = services.AddOpcUa();
            switch (kind)
            {
                case HostKind.Server:
                    builder.AddServer(options =>
                    {
                        options.ApplicationName = name;
                        options.ApplicationUri = "urn:localhost:" + name;
                        options.ProductUri = "uri:test:" + name;
                        options.PkiRoot = pkiRoot;
                        options.EndpointUrls.Add(url);
                    });
                    break;
                case HostKind.Gds:
                    builder.AddGdsServer(options =>
                    {
                        options.ApplicationName = name;
                        options.ApplicationUri = "urn:localhost:" + name;
                        options.ProductUri = "uri:test:" + name;
                        options.PkiRoot = pkiRoot;
                        options.EndpointUrls.Add(url);
                    }).AddInMemoryStores();
                    break;
                default:
                    builder.AddLdsServer(options =>
                    {
                        options.ApplicationName = name;
                        options.ApplicationUri = "urn:localhost:" + name;
                        options.ProductUri = "uri:test:" + name;
                        options.PkiRoot = pkiRoot;
                        options.EnableMulticast = false;
                        options.EndpointUrls.Add(url);
                    });
                    break;
            }
            services.Replace(ServiceDescriptor.Singleton<IApplicationInstanceFactory>(factory));
            configure?.Invoke(services);
            return services.BuildServiceProvider();
        }

        private static BackgroundService GetService(ServiceProvider provider)
        {
            return (BackgroundService)provider.GetServices<IHostedService>().Single();
        }

        private static async Task<TestApplication> WaitForServingAsync(
            TestApplicationFactory factory,
            BackgroundService service)
        {
            DateTime deadline = DateTime.UtcNow + s_timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (service.ExecuteTask is { IsFaulted: true } execution)
                {
                    await execution.ConfigureAwait(false);
                }
                if (factory.Application?.StartedServer is { IsAcceptingConnections: true })
                {
                    return factory.Application;
                }
                await Task.Delay(20).ConfigureAwait(false);
            }
            throw new TimeoutException("The hosted server does not serve clients.");
        }

        private static async Task<Exception?> StartAndGetFailureAsync(BackgroundService service)
        {
            try
            {
                await service.StartAsync(CancellationToken.None).ConfigureAwait(false);
                await service.ExecuteTask!.WaitAsync(s_timeout).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// Asserts that a failed startup released everything before the host stops.
        /// </summary>
        private static void AssertCleanedUp(
            BackgroundService service,
            TestApplication application,
            string sequence)
        {
            FieldInfo server = service.GetType().GetField(
                "m_server",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.That(server.GetValue(service), Is.Null);
            Assert.That(application.Sequence, Is.EqualTo(sequence));
        }

        private static async Task StopAsync(BackgroundService service)
        {
            using var cts = new CancellationTokenSource(s_timeout);
            await service.StopAsync(cts.Token).ConfigureAwait(false);
        }

        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);
        private string m_testRoot = null!;

        private sealed class DelegateStartupTask : IServerStartupTask
        {
            public DelegateStartupTask(Func<CancellationToken, ValueTask> run)
            {
                m_run = run;
            }

            public ValueTask OnServerStartedAsync(
                IServerContext server,
                CancellationToken cancellationToken = default)
            {
                return m_run(cancellationToken);
            }

            private readonly Func<CancellationToken, ValueTask> m_run;
        }

        private sealed class TestApplicationFactory : IApplicationInstanceFactory
        {
            public TestApplication? Application { get; private set; }

            public bool HasCertificate { get; init; } = true;

            public Func<CancellationToken, Task>? OnStart { get; init; }

            public IApplicationInstance Create(ITelemetryContext telemetry)
            {
                return Application = new TestApplication(
                    new ApplicationInstance(telemetry),
                    HasCertificate,
                    OnStart);
            }
        }

        /// <summary>
        /// Records the lifecycle calls on a real application and can fail them.
        /// </summary>
        private sealed class TestApplication : IApplicationInstance
        {
            public TestApplication(
                ApplicationInstance inner,
                bool hasCertificate,
                Func<CancellationToken, Task>? onStart)
            {
                m_inner = inner;
                m_hasCertificate = hasCertificate;
                m_onStart = onStart;
            }

            public ConcurrentQueue<string> Steps { get; } = new();

            public string Sequence => string.Join(" ", Steps);

            public ServerBase? StartedServer { get; private set; }

            public bool? AcceptConnectionsOnStart { get; private set; }

            public ApplicationConfiguration? ApplicationConfiguration
            {
                get => m_inner.ApplicationConfiguration;
                set => m_inner.ApplicationConfiguration = value;
            }

            public string? ApplicationName
            {
                get => m_inner.ApplicationName;
                set => m_inner.ApplicationName = value;
            }

            public ApplicationType ApplicationType
            {
                get => m_inner.ApplicationType;
                set => m_inner.ApplicationType = value;
            }

            public ICertificatePasswordProvider? CertificatePasswordProvider
            {
                get => m_inner.CertificatePasswordProvider;
                set => m_inner.CertificatePasswordProvider = value;
            }

            public string? ConfigSectionName
            {
                get => m_inner.ConfigSectionName;
                set => m_inner.ConfigSectionName = value;
            }

            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
            public Type? ConfigurationType
            {
                get => m_inner.ConfigurationType;
                set => m_inner.ConfigurationType = value;
            }

            public bool DisableCertificateAutoCreation
            {
                get => m_inner.DisableCertificateAutoCreation;
                set => m_inner.DisableCertificateAutoCreation = value;
            }

            public IServerBase? Server => m_inner.Server;

            public Task AddOwnCertificateToTrustedStoreAsync(Certificate certificate, CancellationToken ct)
            {
                return m_inner.AddOwnCertificateToTrustedStoreAsync(certificate, ct);
            }

            public IApplicationConfigurationBuilderTypes Build(string applicationUri, string productUri)
            {
                return m_inner.Build(applicationUri, productUri);
            }

            public async ValueTask<bool> CheckApplicationInstanceCertificatesAsync(
                bool silent,
                ushort? lifeTimeInMonths = null,
                CancellationToken ct = default)
            {
                Steps.Enqueue("certificates");
                return m_hasCertificate &&
                    await m_inner
                        .CheckApplicationInstanceCertificatesAsync(silent, lifeTimeInMonths, ct)
                        .ConfigureAwait(false);
            }

            public ValueTask DeleteApplicationInstanceCertificateAsync(
                string[]? profileIds = null,
                CancellationToken ct = default)
            {
                return m_inner.DeleteApplicationInstanceCertificateAsync(profileIds, ct);
            }

            public ValueTask<ApplicationConfiguration> LoadApplicationConfigurationAsync(
                bool silent,
                CancellationToken ct = default)
            {
                return m_inner.LoadApplicationConfigurationAsync(silent, ct);
            }

            public Task<ApplicationConfiguration> LoadApplicationConfigurationAsync(
                Stream stream,
                bool silent,
                CancellationToken ct = default)
            {
                return m_inner.LoadApplicationConfigurationAsync(stream, silent, ct);
            }

            public ValueTask<ApplicationConfiguration> LoadApplicationConfigurationAsync(
                string filePath,
                bool silent,
                CancellationToken ct = default)
            {
                return m_inner.LoadApplicationConfigurationAsync(filePath, silent, ct);
            }

            public Task StartAsync(IServerBase server, CancellationToken ct = default)
            {
                Steps.Enqueue("start");
                AcceptConnectionsOnStart = ((ServerBase)server).AcceptConnectionsOnStart;
                StartedServer = (ServerBase)server;
                return m_onStart != null ? m_onStart(ct) : m_inner.StartAsync(server, ct);
            }

            public ValueTask StopAsync(CancellationToken ct = default)
            {
                Steps.Enqueue("stop");
                return m_inner.StopAsync(ct);
            }

            public ValueTask DisposeAsync()
            {
                Steps.Enqueue("dispose");
                return m_inner.DisposeAsync();
            }

            private readonly ApplicationInstance m_inner;
            private readonly bool m_hasCertificate;
            private readonly Func<CancellationToken, Task>? m_onStart;
        }
    }
}
