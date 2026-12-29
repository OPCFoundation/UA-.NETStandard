// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Configuration;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.TestFramework
{
    /// <summary>
    /// Server fixture for testing.
    /// </summary>
    /// <typeparam name="T">A server class T used for testing.</typeparam>
    // CA1001: test fixture; lifecycle is handled via async StopAsync
    // (Application.DisposeAsync at line 445), not the IDisposable pattern.
#pragma warning disable CA1001
    public class ServerFixture<T>
#pragma warning restore CA1001
        where T : ServerBase
    {
        public IApplicationInstance Application { get; private set; } = null!;
        public ApplicationConfiguration Config { get; private set; } = null!;
        public T Server { get; private set; } = null!;
        public bool AutoAccept { get; set; }
        public bool OperationLimits { get; set; }
        // Keep room for the default 100 Sessions, one replacement channel and two protected startup floors.
        public int MaxChannelCount { get; set; } = 103;
        public int ReverseConnectTimeout { get; set; }
        public bool AllNodeManagers { get; set; }

        /// <summary>
        /// Whether the fixture's server refuses to mint a NodeId it already
        /// gave a different browse path. On by default, so a test run
        /// exercises the check whatever configuration the stack was built in.
        /// </summary>
        public bool DetectNodeIdCollisions { get; set; } = true;

        /// <summary>
        /// Whether an empty PKI folder is seeded with the application
        /// certificates an identical server fixture created earlier in this
        /// process (see <see cref="TestCertificateCache"/>). Off by default:
        /// fixtures that build several applications of one identity may rely
        /// on distinct key pairs. Harnesses that own one server and one client
        /// per private PKI folder (ClientTestFramework, TestFixture) turn it on.
        /// </summary>
        public bool ReuseCachedCertificates { get; set; }

        public int TraceMasks { get; set; } =
            Utils.TraceMasks.Error |
            Utils.TraceMasks.StackTrace |
            Utils.TraceMasks.Security |
            Utils.TraceMasks.Information;

        public bool SecurityNone { get; set; }
        public string UriScheme { get; set; } = Utils.UriSchemeOpcTcp;

        /// <summary>
        /// A token that cancels the server startup in <see cref="StartAsync(int)"/>.
        /// </summary>
        public CancellationToken StartupCancellationToken { get; set; }

        /// <summary>
        /// When <c>true</c> (default), HTTPS / WSS endpoints require client
        /// TLS authentication and the listener emits the configured
        /// secure security policy. When <c>false</c>, mutual TLS is off and
        /// the listener emits a <see cref="MessageSecurityMode.None"/>
        /// endpoint - required for the JSON sub-protocols
        /// (HTTPS-JSON, WSS-JSON) which do not use UA Secure Conversation.
        /// </summary>
        public bool HttpsMutualTls { get; set; } = true;

        public int Port { get; private set; }

        public bool UseTracing { get; }
        public bool DurableSubscriptionsEnabled { get; set; }
        public ValueSamplingPolicy ReferenceNodeManagerSamplingPolicy { get; set; }
        public bool ProvisioningMode { get; set; }
        public ActivityListener ActivityListener { get; private set; } = null!;

        /// <summary>
        /// Optional <see cref="Bindings.ITransportBindingRegistry"/>
        /// assigned to the server immediately after construction (before
        /// <c>StartAsync</c>). Used by integration tests that swap a
        /// listener / channel factory for a binding under test - e.g. the
        /// Kestrel-TCP listener fixture - without touching the
        /// process-wide static state.
        /// </summary>
        public Bindings.ITransportBindingRegistry TransportBindingRegistry { get; set; } = null!;

        public ServerFixture(
            Func<ITelemetryContext, T> factory,
            bool useTracing,
            bool disableActivityLogging)
            : this(factory)
        {
            UseTracing = useTracing;
            if (UseTracing)
            {
                StartActivityListenerInternal(disableActivityLogging);
            }
        }

        public ServerFixture(Func<ITelemetryContext, T> factory)
        {
            m_factory = factory;
            m_telemetry = NUnitTelemetryContext.Create(true);
            m_logger = m_telemetry.CreateLogger<ServerFixture<T>>();
        }

        public async Task LoadConfigurationAsync(string? pkiRoot = null)
        {
            Application = new ApplicationInstance(m_telemetry)
            {
                ApplicationName = typeof(T).Name,
                ApplicationType = ApplicationType.Server
            };

            // create the application configuration. Use temp path for cert stores.
            pkiRoot ??= Path.GetTempPath() + Path.GetRandomFileName();
            string endpointUrl = $"{UriScheme}://localhost:0/" + typeof(T).Name;
            IApplicationConfigurationBuilderServerSelected serverConfig = Application
                .Build(
                    "urn:localhost:UA:" + typeof(T).Name,
                    "uri:opcfoundation.org:" + typeof(T).Name)
                .SetMaxByteStringLength(4 * 1024 * 1024)
                .SetMaxArrayLength(1024 * 1024)
                .SetMaxMessageSize(16 * 1024 * 1024)
                .SetChannelLifetime(30000)
                .AsServer([endpointUrl]);

            if (SecurityNone)
            {
                serverConfig.AddUnsecurePolicyNone();
            }
            if (Utils.IsUriHttpsScheme(endpointUrl) || Utils.IsUriWssScheme(endpointUrl))
            {
                serverConfig.AddPolicy(
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.Basic256Sha256);
            }
            else if (endpointUrl.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal))
            {
                // add deprecated policies for opc.tcp tests
                serverConfig
                    .AddSignPolicies()
                    .AddSignAndEncryptPolicies()
                    .AddEccSignPolicies()
                    .AddEccSignAndEncryptPolicies();

                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.Basic128Rsa15);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.Basic128Rsa15);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.Basic256);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.Basic256);

                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.RSA_DH_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.RSA_DH_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.RSA_DH_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.RSA_DH_ChaChaPoly);

                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_nistP256_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_nistP256_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_nistP256_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_nistP256_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_nistP384_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_nistP384_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_nistP384_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_nistP384_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ML_DSA_ML_KEM_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ML_DSA_ML_KEM_AesGcm);

                foreach (string pqcPolicyUri in new[]
                {
                    SecurityPolicies.ML_DSA_ML_KEM_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_nistP256_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_nistP256_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_nistP384_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP256r1_ChaChaPoly,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_AesGcm,
                    SecurityPolicies.ECC_ML_KEM_brainpoolP384r1_ChaChaPoly
                })
                {
                    AddPolicyIfSupported(serverConfig, MessageSecurityMode.Sign, pqcPolicyUri);
                    AddPolicyIfSupported(serverConfig, MessageSecurityMode.SignAndEncrypt, pqcPolicyUri);
                }
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_brainpoolP256r1_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_brainpoolP256r1_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_brainpoolP256r1_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_brainpoolP384r1_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_brainpoolP384r1_AesGcm);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.Sign,
                    SecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly);
                AddPolicyIfSupported(
                    serverConfig,
                    MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicies.ECC_brainpoolP384r1_ChaChaPoly);
            }

            if (OperationLimits)
            {
                serverConfig.SetOperationLimits(
                    new OperationLimits
                    {
                        MaxNodesPerBrowse = 2500,
                        MaxNodesPerRead = 1000,
                        MaxNodesPerWrite = 1000,
                        MaxNodesPerMethodCall = 1000,
                        MaxMonitoredItemsPerCall = 1000,
                        MaxNodesPerHistoryReadData = 1000,
                        MaxNodesPerHistoryReadEvents = 1000,
                        MaxNodesPerHistoryUpdateData = 1000,
                        MaxNodesPerHistoryUpdateEvents = 1000,
                        MaxNodesPerNodeManagement = 1000,
                        MaxNodesPerRegisterNodes = 1000,
                        MaxNodesPerTranslateBrowsePathsToNodeIds = 1000
                    });
            }

            serverConfig
                .SetMaxChannelCount(MaxChannelCount)
                .SetMaxMessageQueueSize(20)
                .SetDiagnosticsEnabled(true)
                .SetAuditingEnabled(true)
                .SetHttpsMutualTls(HttpsMutualTls)
                // Tests always close the session explicitly before stopping the server,
                // so no real client needs the shutdown-delay grace period. Setting to 0
                // skips the shutdown countdown of StandardServer.StopAsync, which
                // otherwise races with the ServerFixture teardown watchdog (both
                // default to 5 s).
                .SetShutdownDelay(0);

            if (ReverseConnectTimeout != 0)
            {
                serverConfig.SetReverseConnect(
                    new ReverseConnectServerConfiguration
                    {
                        ConnectInterval = ReverseConnectTimeout / 4,
                        ConnectTimeout = ReverseConnectTimeout,
                        RejectTimeout = ReverseConnectTimeout / 4
                    });
            }

            ArrayOf<CertificateIdentifier> applicationCerts =
                ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                    "CN=" + typeof(T).Name + ", C=US, S=Arizona, O=OPC Foundation, DC=localhost",
                    CertificateStoreType.Directory,
                    pkiRoot);

            // The default application certificates have no ML-DSA certificate.
            if (SecurityPolicies.Default.GetInfo(SecurityPolicies.ML_DSA_ML_KEM_AesGcm) != null)
            {
                applicationCerts = applicationCerts.AddItem(
                    new CertificateIdentifier
                    {
                        StoreType = CertificateStoreType.Directory,
                        StorePath = pkiRoot,
                        SubjectName = "CN=" + typeof(T).Name + ", C=US, S=Arizona, O=OPC Foundation, DC=localhost",
                        CertificateType = ObjectTypeIds.PqcMlDsaApplicationCertificateType
                    });
            }

            if (DurableSubscriptionsEnabled)
            {
                serverConfig
                    .SetDurableSubscriptionsEnabled(true)
                    .SetMaxDurableEventQueueSize(10000)
                    .SetMaxDurableNotificationQueueSize(1000)
                    .SetMaxDurableSubscriptionLifetime(3600);
            }

            Config = await serverConfig
                .AddSecurityConfiguration(applicationCerts, pkiRoot)
                .SetAutoAcceptUntrustedCertificates(AutoAccept)
                .CreateAsync()
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Start server fixture on random or fixed port.
        /// </summary>
        public Task<T> StartAsync(int port = 0)
        {
            return StartAsync(null!, port);
        }

        /// <summary>
        /// Start server fixture on random or fixed port with dedicated PKI.
        /// </summary>
        public async Task<T> StartAsync(string pkiRoot, int port = 0)
        {
            int testPort = port;
            int serverStartRetries = 25;

            if (Application == null)
            {
                await LoadConfigurationAsync(pkiRoot).ConfigureAwait(false);
            }

            if (port <= 0)
            {
                testPort = ServerFixtureUtils.GetNextFreeIPPort();
            }

            bool retryStartServer;
            do
            {
                retryStartServer = false;
                try
                {
                    await InternalStartServerAsync(testPort).ConfigureAwait(false);
                }
                catch (Exception ex)
                    when (serverStartRetries > 0 && ServerFixtureUtils.IsPortUnavailable(ex))
                {
                    serverStartRetries--;
                    // A fallback port can race too, including after an explicit initial port.
                    testPort = ServerFixtureUtils.GetNextFreeIPPort();
                    retryStartServer = true;
                }

                if (retryStartServer)
                {
                    await Task.Delay(UnsecureRandom.Shared.Next(100, 1000)).ConfigureAwait(false);
                }
            } while (retryStartServer);

            return Server;
        }

        /// <summary>
        /// Create the configuration and start the server.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        private async Task InternalStartServerAsync(int port)
        {
            Config.ServerConfiguration!.BaseAddresses
                = [$"{UriScheme}://localhost:{port}/{typeof(T).Name}"];

            // check the application certificate.
            bool haveAppCertificate = await TestCertificateCache
                .CheckApplicationInstanceCertificatesAsync(
                    Application,
                    CertificateFactory.DefaultLifeTime,
                    ReuseCachedCertificates,
                    m_telemetry)
                .ConfigureAwait(false);
            if (!haveAppCertificate)
            {
                throw new InvalidOperationException("Application instance certificate invalid!");
            }

            // start the server.
            T server = m_factory(m_telemetry);
            server.TransportBindings = TransportBindingRegistry
                ?? TestTransportBindings.WithAllSchemes();
            if (server is StandardServer nodeIdCollisionServer)
            {
                // On for every test server whatever configuration the stack
                // was built in. Off is the release default, so leaving it
                // alone would mean a release test run never exercises the
                // check and a collision would surface as a silently replaced
                // node instead of a failing test.
                nodeIdCollisionServer.DetectNodeIdCollisions = DetectNodeIdCollisions;
            }
            if (AllNodeManagers && server is StandardServer standardServer)
            {
                Quickstarts.Servers.Utils.AddDefaultNodeManagers(standardServer);
            }
            if (ReferenceNodeManagerSamplingPolicy != ValueSamplingPolicy.Auto &&
                server is ReferenceServer referenceServer)
            {
                Quickstarts.Servers.Utils.SetReferenceNodeManagerSamplingPolicy(referenceServer, ReferenceNodeManagerSamplingPolicy);
            }
            if (ProvisioningMode &&
                server is ReferenceServer provisioningReferenceServer)
            {
                Quickstarts.Servers.Utils.EnableProvisioningMode(provisioningReferenceServer);
            }
            m_startupCts = StartupCancellationToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(StartupCancellationToken)
                : new CancellationTokenSource();
            await Application.StartAsync(server, m_startupCts.Token).ConfigureAwait(false);
            Server = server;
            Port = port;
        }

        /// <summary>
        /// Configures Activity Listener and registers with Activity Source.
        /// </summary>
        public void StartActivityListenerInternal(bool disableActivityLogging = false)
        {
            // Source construction invokes ShouldListenTo synchronously, so resolve before registration.
            ActivitySource activitySource = m_telemetry.GetActivitySource();
            string expectedName = activitySource.Name;

            if (disableActivityLogging)
            {
                // Create an instance of ActivityListener without logging
                ActivityListener = new ActivityListener
                {
                    ShouldListenTo = source => source.Name == expectedName,
                    Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
                    ActivityStarted = _ => { },
                    ActivityStopped = _ => { }
                };
            }
            else
            {
                // Create an instance of ActivityListener and configure its properties with logging
                ActivityListener = new ActivityListener
                {
                    ShouldListenTo = source => source.Name == expectedName,
                    Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
                    ActivityStarted = activity =>
                    {
                        if (m_logger.IsEnabled(LogLevel.Information))
                        {
                            m_logger.LogInformation(
                                "Server Started: {OperationName,-15} - TraceId: {TraceId,-32} SpanId: {SpanId,-16} ParentId: {ParentId,-32}",
                                activity.OperationName,
                                activity.TraceId,
                                activity.SpanId,
                                activity.ParentId);
                        }
                    },
                    ActivityStopped = activity =>
                    {
                        if (m_logger.IsEnabled(LogLevel.Information))
                        {
                            m_logger.LogInformation(
                                "Server Stopped: {OperationName,-15} - TraceId: {TraceId,-32} SpanId: {SpanId,-16} ParentId: {ParentId,-32} Duration: {Duration}",
                                activity.OperationName,
                                activity.TraceId,
                                activity.SpanId,
                                activity.ParentId,
                                activity.Duration);
                        }
                    }
                };
            }
            ActivitySource.AddActivityListener(ActivityListener);
        }

        /// <summary>
        /// Stop the server.
        /// </summary>
        public async Task StopAsync()
        {
            // Cancel any in-progress startup (e.g., address space creation)
            m_startupCts?.Dispose();
            m_startupCts = null!;

            // Watchdog around server / application teardown. Without it, a
            // stuck Server.StopAsync() or Application.DisposeAsync() blocks
            // the per-fixture OneTimeTearDown indefinitely, and the entire
            // dotnet test host hangs until the --blame-hang-timeout fires
            // (observed in macOS net10.0 CI runs of Opc.Ua.History.Tests:
            // all 466+ tests pass, then a 10-minute teardown hang followed
            // by a hang dump and exit code 1). Mirrors the bounded-thread
            // pattern in LeakDetectionHelpers.TryRunFinalizerSweep so a
            // process-killing hang becomes an observable per-fixture
            // warning while subsequent fixtures' teardowns and the dotnet
            // host shutdown can still complete.
            //
            // The per-call timeout is kept tight (5s) because each test
            // project has up to 27 fixtures; a 30s budget per call would
            // exceed the 10-minute dotnet test hang timeout once even a
            // handful of fixtures hit the watchdog in series. A graceful
            // shutdown in the healthy case completes in well under 5s.
            // The same timeout is propagated as a CancellationToken so the
            // server can short-circuit instead of being abandoned (the
            // server StopAsync overload threads the token through
            // RegisterWithDiscoveryServerAsync, the shutdown semaphore,
            // SubscriptionManager.ShutdownAsync and
            // NodeManager.ShutdownAsync).
            //
            // A timed-out fixture may bound its own repeated teardown, but
            // independent fixtures still need to release their live servers.
            if (m_skipRemainingTeardown)
            {
                m_logger.FixtureTeardownSkipped();
                DisposeCertificateManagers();
                Server = null!;
                Application = null!;
                Config = null!;
                ActivityListener?.Dispose();
                ActivityListener = null!;
                return;
            }

            if (Server != null)
            {
                using var serverStopCts = new CancellationTokenSource(s_teardownTimeout);
                await RunWithTeardownWatchdogAsync(
                    () => Server.StopAsync(serverStopCts.Token).AsTask(),
                    nameof(Server) + "." + nameof(Server.StopAsync)).ConfigureAwait(false);
                RunSyncWithTeardownWatchdog(
                    () => Server.Dispose(),
                    nameof(Server) + "." + nameof(Server.Dispose));
                DisposeCertificateManagers();
                Server = null!;
            }
            if (Application != null)
            {
                try
                {
                    await RunWithTeardownWatchdogAsync(
                        () => Application.DisposeAsync().AsTask(),
                        nameof(Application) + "." + nameof(Application.DisposeAsync)).ConfigureAwait(false);
                }
                finally
                {
                    DisposeCertificateManagers();
                    Application = null!;
                }
            }
            Config = null!;
            ActivityListener?.Dispose();
            ActivityListener = null!;
        }

        private void DisposeCertificateManagers()
        {
            var applicationManager = Application?.ApplicationConfiguration?.CertificateManager as IDisposable;
            applicationManager?.Dispose();

            var configManager = Config?.CertificateManager as IDisposable;
            if (configManager != null &&
                !ReferenceEquals(configManager, applicationManager))
            {
                configManager.Dispose();
            }

            if (Server?.CertificateManager is IDisposable serverManager &&
                !ReferenceEquals(serverManager, applicationManager) &&
                !ReferenceEquals(serverManager, configManager))
            {
                serverManager.Dispose();
            }
        }

        /// <summary>
        /// Runs <paramref name="taskFactory"/> bounded by
        /// <see cref="s_teardownTimeout"/>. If the task does not complete
        /// in time, logs a warning, sets <see cref="m_skipRemainingTeardown"/>
        /// so this fixture's repeated teardown short-circuits, and returns; the
        /// underlying task is abandoned (it is a background continuation
        /// in the runtime thread pool, so it does not block process
        /// exit). Cross-TFM compatible: avoids
        /// <c>Task.WaitAsync(TimeSpan)</c> which is .NET 6+; the test
        /// framework targets net48 and netstandard2.0 among others.
        /// </summary>
        private async Task RunWithTeardownWatchdogAsync(
            Func<Task> taskFactory,
            string operationName)
        {
            Task work;
            try
            {
                work = taskFactory();
            }
            catch (Exception ex)
            {
                m_logger.LogWarning(
                    ex,
                    "ServerFixture.StopAsync: {Operation} threw synchronously.",
                    operationName);
                return;
            }

            Task winner = await Task
                .WhenAny(work, Task.Delay(s_teardownTimeout))
                .ConfigureAwait(false);
            if (winner != work)
            {
                m_skipRemainingTeardown = true;
                m_logger.FixtureAsyncTeardownTimedOut(operationName, s_teardownTimeout.TotalSeconds);
                return;
            }

            try
            {
                await work.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m_logger.LogWarning(
                    ex,
                    "ServerFixture.StopAsync: {Operation} faulted.",
                    operationName);
            }
        }

        /// <summary>
        /// Runs a synchronous <paramref name="action"/> on a background
        /// thread bounded by <see cref="s_teardownTimeout"/>. Used for
        /// synchronous <c>Dispose()</c> calls that can block on socket
        /// shutdown or thread joins; the async watchdog above only
        /// bounds <see cref="Task"/>-returning calls and cannot interrupt
        /// a sync method that ignores cancellation.
        /// </summary>
        private void RunSyncWithTeardownWatchdog(Action action, string operationName)
        {
            using var done = new ManualResetEventSlim(false);
            Exception? captured = null;
            var worker = new Thread(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
                finally
                {
                    done.Set();
                }
            })
            {
                IsBackground = true,
                Name = "ServerFixture.SyncTeardown." + operationName
            };
            worker.Start();

            if (!done.Wait(s_teardownTimeout))
            {
                m_skipRemainingTeardown = true;
                m_logger.FixtureSyncTeardownTimedOut(operationName, s_teardownTimeout.TotalSeconds);
                return;
            }

            if (captured != null)
            {
                m_logger.LogWarning(
                    captured,
                    "ServerFixture.StopAsync: {Operation} threw.",
                    operationName);
            }
        }

        private static void AddPolicyIfSupported(
            IApplicationConfigurationBuilderServerSelected serverConfig,
            MessageSecurityMode securityMode,
            string securityPolicyUri)
        {
            if (SecurityPolicies.Default.GetInfo(securityPolicyUri) != null)
            {
                serverConfig.AddPolicy(securityMode, securityPolicyUri);
            }
        }

        private CancellationTokenSource m_startupCts = null!;
        private readonly Func<ITelemetryContext, T> m_factory;
        private readonly ITelemetryContext m_telemetry;
        private readonly ILogger m_logger;
        private static readonly TimeSpan s_teardownTimeout = TimeSpan.FromSeconds(5);

        /// <summary>Whether this fixture already exhausted its bounded teardown attempt.</summary>
        private volatile bool m_skipRemainingTeardown;
    }

    /// <summary>
    /// Reports bounded teardown outcomes without changing other fixtures' ownership.
    /// </summary>
    internal static partial class ServerFixtureLog
    {
        /// <summary>
        /// Reports that this fixture already exhausted its teardown budget.
        /// </summary>
        [LoggerMessage(
            EventId = ServerTestFrameworkEventIds.ServerFixture + 0,
            Level = LogLevel.Warning,
            Message = "ServerFixture.StopAsync: this fixture's prior teardown timed out; " +
                "skipping its repeated server / application disposal. Other fixtures still run their cleanup.")]
        public static partial void FixtureTeardownSkipped(this ILogger logger);

        /// <summary>
        /// Reports an asynchronous operation that exceeded this fixture's teardown budget.
        /// </summary>
        [LoggerMessage(
            EventId = ServerTestFrameworkEventIds.ServerFixture + 1,
            Level = LogLevel.Warning,
            Message = "ServerFixture.StopAsync: {Operation} exceeded the {TimeoutSeconds}s teardown watchdog. " +
                "Continuing this fixture's teardown without disabling cleanup of other fixtures.")]
        public static partial void FixtureAsyncTeardownTimedOut(
            this ILogger logger,
            string operation,
            double timeoutSeconds);

        /// <summary>
        /// Reports a synchronous operation that exceeded this fixture's teardown budget.
        /// </summary>
        [LoggerMessage(
            EventId = ServerTestFrameworkEventIds.ServerFixture + 2,
            Level = LogLevel.Warning,
            Message = "ServerFixture.StopAsync: {Operation} exceeded the {TimeoutSeconds}s teardown watchdog (sync). " +
                "Continuing this fixture's teardown without disabling cleanup of other fixtures.")]
        public static partial void FixtureSyncTeardownTimedOut(
            this ILogger logger,
            string operation,
            double timeoutSeconds);
    }
}
