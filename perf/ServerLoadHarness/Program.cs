// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// Server load / profiling harness. Not part of the product; see perf/README.md.
// Modes:
//   server  --port P [--diag 0|1] [--audit 0|1] [--threads N]
//           Starts a ReferenceServer and reads commands from stdin: mark | report | quit
//   run     --scenario read|write|sub|browse|churn [--sessions N] [--nodes K] [--inflight I]
//           [--duration S] [--warmup S] [--security none|sign|encrypt] [--diag 0|1] [--audit 0|1]
//           [--subs S] [--pub ms] [--write-interval ms] [--write-nodes K]
//           [--trace file] [--trace-profile p] [--out file]
//           [--client managed|classic|shared] [--callback fast|item] [--trace-side server|client]
//           [--complex-types manual|full|ondemand|explicit] [--node-type structure] [--resolve 0|1]
//           [--security-policy name|uri] [--security-mode None|Sign|SignAndEncrypt]
//           [--identity anonymous|username|issued] [--password-length B] [--token-length B]
//           [--token-encryption auto|legacy|secret] [--wrong-credentials 0|1]
//           [--connection-rate off|server|N]
//           Spawns the server child, drives the load and prints a report of client latency
//           and the CPU / GC / allocation deltas of both processes for the measurement window.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Configuration;
using Opc.Ua.Server.TestFramework;
using Quickstarts.ReferenceServer;
using V2 = Opc.Ua.Client.Subscriptions;

namespace Opc.Ua.Perf.ServerLoadHarness
{
    /// <summary>
    /// Entry point of the harness.
    /// </summary>
    public static class Program
    {
        private static readonly Dictionary<string, string> s_args = new(StringComparer.OrdinalIgnoreCase);

        // client GC events of the window (--gc-events 0 turns the listener off)
        private static GcListener? s_gcListener;

        // processor masks of a constrained client run (--client-cores), set by RunConstrainedAsync
        private const string kClientAffinityVariable = "PERF_CLIENT_AFFINITY";
        private const string kServerAffinityVariable = "PERF_SERVER_AFFINITY";
        private const string kConstrainedVariable = "PERF_CONSTRAINED";

        /// <summary>
        /// Runs the server or the load driver.
        /// </summary>
        public static async Task<int> Main(string[] args)
        {
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    string key = args[i][2..];
                    // --server-args takes the next argument verbatim, which may start with "--"
                    string value = i + 1 < args.Length &&
                        (key == "server-args" || !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        ? args[++i]
                        : "1";
                    s_args[key] = value;
                }
            }
            string mode = args.Length > 0 ? args[0] : "run";
            if (mode == "server")
            {
                return await RunServerAsync().ConfigureAwait(false);
            }
            if ((s_args.ContainsKey("client-cores") || s_args.ContainsKey("client-memory")) &&
                NativeWorkerBenchmark.IsScenario(Arg("scenario", "read")))
            {
                // the native workers are not .NET processes; they use --client-affinity
                Console.WriteLine(
                    "--client-cores and --client-memory apply to the .NET client scenarios; " +
                    "use --client-affinity and --server-affinity with the native workers.");
                return 2;
            }
            if ((s_args.ContainsKey("client-cores") || s_args.ContainsKey("client-memory")) &&
                Environment.GetEnvironmentVariable(kConstrainedVariable) == null)
            {
                return await RunConstrainedAsync(args).ConfigureAwait(false);
            }
            return NativeWorkerBenchmark.IsScenario(Arg("scenario", "read"))
                ? await NativeWorkerBenchmark.RunAsync(args).ConfigureAwait(false)
                : await RunDriverAsync(args).ConfigureAwait(false);
        }

        /// <summary>
        /// Runs the harness again as a client confined like a container: <c>--client-cores N</c>
        /// gives it the last N of the processors this process may use (the runtime sizes the
        /// thread pool and GC for N through <c>DOTNET_PROCESSOR_COUNT</c>) and the server the
        /// others; <c>--client-memory MB</c> sets the GC heap hard limit to 75 % of MB, the limit
        /// .NET derives from a container memory limit.
        /// </summary>
        /// <remarks>
        /// Processor confinement uses the process affinity mask, which on Windows applies to all
        /// threads of a process. On Linux it applies only to the main thread, so there the
        /// client belongs in a cgroup (for example <c>docker --cpuset-cpus</c>) or under
        /// <c>taskset</c> instead.
        /// </remarks>
        private static async Task<int> RunConstrainedAsync(string[] args)
        {
            var startInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (string arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }
            startInfo.Environment[kConstrainedVariable] = "1";
            if (TryGetArg("client-cores", out string? coresArg))
            {
                if (!OperatingSystem.IsWindows())
                {
                    Console.WriteLine(
                        "--client-cores is supported on Windows only, where the affinity mask applies to all threads; " +
                        "on Linux run the client in a cgroup (docker --cpuset-cpus) or under taskset.");
                    return 2;
                }
                // the processors this process may use, which can be a subset of the machine,
                // within the processor group of the process (at most 64)
                using Process self = Process.GetCurrentProcess();
                long allowed = self.ProcessorAffinity;
                var processors = new List<int>();
                for (int bit = 0; bit < 64; bit++)
                {
                    if ((allowed & (1L << bit)) != 0)
                    {
                        processors.Add(bit);
                    }
                }
                int cores = Math.Clamp(int.Parse(coresArg!, CultureInfo.InvariantCulture), 1, processors.Count);
                long clientMask = 0;
                foreach (int bit in processors.Skip(processors.Count - cores))
                {
                    clientMask |= 1L << bit;
                }
                startInfo.Environment[kClientAffinityVariable] = clientMask.ToString("X", CultureInfo.InvariantCulture);
                startInfo.Environment["DOTNET_PROCESSOR_COUNT"] = cores.ToString(CultureInfo.InvariantCulture);
                if (cores < processors.Count)
                {
                    startInfo.Environment[kServerAffinityVariable] =
                        (allowed & ~clientMask).ToString("X", CultureInfo.InvariantCulture);
                }
            }
            if (TryGetArg("client-memory", out string? memory))
            {
                long limit = long.Parse(memory!, CultureInfo.InvariantCulture) * 1048576 * 3 / 4;
                startInfo.Environment["DOTNET_GCHeapHardLimit"] = "0x" + limit.ToString("X", CultureInfo.InvariantCulture);
            }
            using Process child = Process.Start(startInfo)!;
            await child.WaitForExitAsync().ConfigureAwait(false);
            return child.ExitCode;
        }
        internal static bool TryGetArg(string name, [NotNullWhen(true)] out string? value)
        {
            return s_args.TryGetValue(name, out value);
        }

        internal static string Arg(string name, string defaultValue)
        {
            return s_args.TryGetValue(name, out string? value) ? value : defaultValue;
        }

        internal static int ArgInt(string name, int defaultValue)
        {
            return int.Parse(
                Arg(name, defaultValue.ToString(CultureInfo.InvariantCulture)),
                CultureInfo.InvariantCulture);
        }

        internal static List<NodeId> GetNodes(ISession session, int count, Type? onlyType = null)
        {
            var result = new List<NodeId>();
            foreach ((Type type, ExpandedNodeId[] ids) in CommonTestWorkers.NodeIdTestSetStaticMassNumeric)
            {
                if (onlyType != null && type != onlyType)
                {
                    continue;
                }
                foreach (ExpandedNodeId id in ids)
                {
                    if (result.Count == count)
                    {
                        return result;
                    }
                    result.Add(ExpandedNodeId.ToNodeId(id, session.NamespaceUris));
                }
            }
            return result;
        }

        private static string IdentityLabel(string kind, int passwordLength, int tokenLength, string tokenEncryption)
        {
            return kind switch
            {
                "username" => FormattableString.Invariant($"username/{passwordLength}B/{tokenEncryption}"),
                "issued" => FormattableString.Invariant($"issued/{tokenLength}B/{tokenEncryption}"),
                _ => kind
            };
        }

        private static ITelemetryContext CreateTelemetry(LogLevel level)
        {
            return DefaultTelemetry.Create(b => b.SetMinimumLevel(level).AddSimpleConsole(o => o.SingleLine = true));
        }

        private static async Task<int> RunServerAsync()
        {
            ITelemetryContext telemetry = CreateTelemetry(LogLevel.Error);
            var application = new ApplicationInstance(telemetry)
            {
                ApplicationName = "PerfReferenceServer",
                ApplicationType = ApplicationType.Server
            };
            try
            {
                return await RunServerAsync(application, telemetry).ConfigureAwait(false);
            }
            finally
            {
                await application.DisposeAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Writes false to the reference server's Scalar_Simulation_Enabled variable, as a client
        /// Write would, so its simulation loop stops assigning values.
        /// </summary>
        private static async Task DisableSimulationAsync(Opc.Ua.Server.IServerInternal server)
        {
            int namespaceIndex = server.NamespaceUris.GetIndex(Quickstarts.ReferenceServer.Namespaces.ReferenceServer);
            NodeState? node = namespaceIndex < 0
                ? null
                : await server.NodeManager.FindNodeInAddressSpaceAsync(
                    new NodeId("Scalar_Simulation_Enabled", (ushort)namespaceIndex)).ConfigureAwait(false);
            ServiceResult? result = node?.WriteAttribute(
                server.DefaultSystemContext,
                Attributes.Value,
                NumericRange.Null,
                new DataValue(new Variant(false)));
            if (result == null || ServiceResult.IsBad(result))
            {
                throw new InvalidOperationException(
                    $"--simulation 0: cannot write Scalar_Simulation_Enabled ({result?.StatusCode.ToString() ?? "node not found"}).");
            }
        }

        private static async Task<int> RunServerAsync(ApplicationInstance application, ITelemetryContext telemetry)
        {
            int port = ArgInt("port", 62555);
            bool diagnostics = ArgInt("diag", 0) != 0;
            bool auditing = ArgInt("audit", 0) != 0;
            // the contract of the o6-automation opcua-benchmarks servers (see NativeWorkerBenchmark)
            bool contract = ArgInt("contract", 0) != 0;
            string pkiRoot = Path.Combine(Path.GetTempPath(), contract ? "uaperf-pki-contractserver" : "uaperf-pki-server");
            string endpointUrl = contract
                ? FormattableString.Invariant($"opc.tcp://127.0.0.1:{port}")
                : FormattableString.Invariant($"opc.tcp://localhost:{port}/PerfReferenceServer");
            ArrayOf<CertificateIdentifier> certificates =
                ApplicationConfigurationBuilder.CreateDefaultApplicationCertificates(
                    "CN=PerfReferenceServer, O=OPC Foundation, DC=localhost",
                    CertificateStoreType.Directory,
                    pkiRoot);
            ApplicationConfiguration config = await application
                .Build(contract ? NativeWorkerBenchmark.ContractServerUri : "urn:localhost:UA:PerfReferenceServer", "uri:opcfoundation.org:PerfReferenceServer")
                .SetMaxByteStringLength(4 * 1024 * 1024)
                .SetMaxArrayLength(1024 * 1024)
                .SetMaxMessageSize(16 * 1024 * 1024)
                .AsServer([endpointUrl])
                .AddUnsecurePolicyNone()
                .AddSignPolicies()
                .AddSignAndEncryptPolicies()
                .SetMaxChannelCount(2100)
                .SetDiagnosticsEnabled(diagnostics)
                .SetAuditingEnabled(auditing)
                .SetShutdownDelay(0)
                .AddSecurityConfiguration(certificates, pkiRoot)
                .SetAutoAcceptUntrustedCertificates(true)
                .CreateAsync()
                .ConfigureAwait(false);
            config.ServerConfiguration!.MaxSessionCount = 2000;
            config.ServerConfiguration.MaxSubscriptionCount = 20000;
            config.ServerConfiguration.MaxFailedAuthenticationAttempts = 0;
            config.ServerConfiguration.MaxRequestThreadCount = ArgInt("threads", 200);
            config.ServerConfiguration.MinRequestThreadCount = Math.Min(50, config.ServerConfiguration.MaxRequestThreadCount);
            // sized for the largest pipeline (sessions x inflight), as the o6-automation benchmarks do
            config.ServerConfiguration.MaxQueuedRequestCount = ArgInt("queue", 2000);
            HarnessAuthenticator? authenticator = null;
            if (!contract)
            {
                // UserName and JWT tokens of the connect scenario, checked against the harness
                // credentials of --password-length and --token-length (see HarnessIdentity)
                foreach (UserTokenPolicy policy in HarnessIdentity.ServerPolicies())
                {
                    config.ServerConfiguration.UserTokenPolicies += policy;
                }
                authenticator = new HarnessAuthenticator(ArgInt("password-length", 16), ArgInt("token-length", 1024));
            }
            int counters = ArgInt("counters", 0);
            // simulated regressions for validating the load floors (perf/regression)
            FaultInjection.AllocBytes = ArgInt("inject-alloc", 0);
            FaultInjection.SpinMicroseconds = ArgInt("inject-spin-us", 0);
            int sampling = ArgInt("sampling", 10);
            if (counters > 0)
            {
                // the subscription capacity workload of o6-automation/opcua-benchmarks
                config.ServerConfiguration.MinPublishingInterval = 1;
                config.ServerConfiguration.PublishingResolution = 1;
                config.ServerConfiguration.MaxPublishingInterval = 86400_000;
                config.ServerConfiguration.MaxNotificationQueueSize = 1;
                config.ServerConfiguration.MaxNotificationsPerPublish = int.MaxValue;
                config.ServerConfiguration.MaxPublishRequestCount = ArgInt("publish-requests", 4);
                config.ServerConfiguration.AvailableSamplingRates = [new SamplingRateGroup(sampling, 1, 0)];
            }

            if (!await application
                .CheckApplicationInstanceCertificatesAsync(true, CertificateFactory.DefaultLifeTime)
                .ConfigureAwait(false))
            {
                Console.WriteLine("ERROR cert");
                return 1;
            }

            using Opc.Ua.Server.StandardServer server = counters > 0
                ? new CounterServer(
                    telemetry,
                    counters,
                    contract ? NativeWorkerBenchmark.ContractServerUri : AsyncCounterNodeManager.Namespace,
                    ArgInt("counter-lock", 0) != 0)
                : contract
                ? new BenchmarkContractServer(telemetry)
                : FaultInjection.Enabled
                ? new FaultInjectingReferenceServer(telemetry)
                : new ReferenceServer(telemetry);
            // lifecycle-reload --lc-polled N: unchanged variables on a sampling-group manager
            if (ArgInt("lc-polled", 0) > 0)
            {
                server.AddNodeManager(new LifecyclePolledFactory(ArgInt("lc-polled", 0)));
            }
            if (ArgInt("test-data", 0) != 0)
            {
                server.AddNodeManager(new TestData.TestDataNodeManagerFactory());
            }
            if (Arg("isolation", "default") == "sharedonly")
            {
                server.ResourceIsolationOptions.Mode = Opc.Ua.Server.ServerResourceIsolationMode.SharedOnly;
            }
            // Every workload session runs in one client process on loopback, so the server sees
            // one owner; a real deployment spreads this load over many clients. Let that owner
            // take the whole request queue and all workers unless asked otherwise.
            server.ResourceIsolationOptions.DefaultOwnerShare = double.Parse(
                Arg("owner-share", "1"), CultureInfo.InvariantCulture);
            // The default connection rate limit (500 per second, burst 1000) caps the connect
            // and channel scenarios: past it every accepted socket is answered with
            // Bad_TcpNotEnoughResources, which the measurement would count as server work.
            // --connection-rate N sets the rate (burst 2N); off (the default) disables it,
            // server restores the server defaults.
            string connectionRate = Arg("connection-rate", "off");
            if (connectionRate == "off")
            {
                server.RateLimitOptions.ConnectionRateLimitEnabled = false;
            }
            else if (connectionRate != "server")
            {
                int rate = int.Parse(connectionRate, CultureInfo.InvariantCulture);
                server.RateLimitOptions.ConnectionsPerSecond = rate;
                server.RateLimitOptions.ConnectionBurst = 2 * rate;
            }
            server.TransportBindings = TestTransportBindings.WithAllSchemes();
            // --meters 1: listen to the server's node manager instruments (verdict cache, lifecycle mutation)
            using ServerMeters? meters = ArgInt("meters", 0) != 0 ? new ServerMeters() : null;
            await application.StartAsync(server).ConfigureAwait(false);
            authenticator?.Register(server.CurrentInstance);
            // lifecycle-reload: runtime NodeSet managers added before ready, churned on command
            var lifecycle = new LifecycleChurn(server, ArgInt("lc-managers", 0), ArgInt("lc-vars", 10));
            await using ConfiguredAsyncDisposable disposeLifecycle = lifecycle.ConfigureAwait(false);
            await lifecycle.InitializeAsync().ConfigureAwait(false);
            // --simulation 0 stops the reference server's simulation, which assigns random values
            // to the Scalar_Simulation_* variables every second (about 5 MB/s of allocation when
            // no client is connected). No scenario reads those variables.
            if (ArgInt("simulation", 1) == 0 && server is ReferenceServer)
            {
                await DisableSimulationAsync(server.CurrentInstance).ConfigureAwait(false);
            }
            Console.WriteLine(FormattableString.Invariant($"READY {endpointUrl} {Environment.ProcessId}"));

            ProcessStats mark = ProcessStats.Capture();
            using var events = new EventGenerator(server.CurrentInstance);
            string? line;
            // Console.In.ReadLineAsync reads synchronously, and after the awaited start this method runs on a
            // thread-pool worker: blocking that worker in stdin for the whole run starves timers on a one-CPU server.
            while ((line = await Task.Factory.StartNew(
                Console.In.ReadLine,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false)) != null)
            {
                line = line.Trim();
                if (line.StartsWith("lifecycle ", StringComparison.Ordinal))
                {
                    // lifecycle start <intervalMs> <migrate|invalidate|alternate> <removeEvery> <abortEvery> <workers>
                    // lifecycle stop
                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts[1] == "stop")
                    {
                        await lifecycle.StopAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        lifecycle.Start(
                            int.Parse(parts[2], CultureInfo.InvariantCulture),
                            parts[3],
                            int.Parse(parts[4], CultureInfo.InvariantCulture),
                            int.Parse(parts[5], CultureInfo.InvariantCulture),
                            int.Parse(parts[6], CultureInfo.InvariantCulture));
                    }
                    continue;
                }
                if (line.StartsWith("events ", StringComparison.Ordinal))
                {
                    // events <rate>: start the event generator; events stop: stop it
                    string rate = line[7..];
                    if (rate == "stop")
                    {
                        events.Stop();
                    }
                    else
                    {
                        events.Start(int.Parse(rate, CultureInfo.InvariantCulture));
                    }
                    continue;
                }
                switch (line)
                {
                    case "mark":
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        mark = ProcessStats.Capture();
                        (server as CounterServer)?.Counters.Mark();
                        events.Mark();
                        lifecycle.Mark();
                        meters?.Mark();
                        authenticator?.Mark();
                        Console.WriteLine("MARKED");
                        break;
                    case "report":
                        string counterReport = (server as CounterServer)?.Counters.Report(sampling) ?? string.Empty;
                        Console.WriteLine("REPORT " + ProcessStats.Capture().Delta(mark) + " " + counterReport + " " + events.Report() +
                            " " + lifecycle.Report() +
                            (meters == null ? string.Empty : " " + meters.Report()) +
                            (authenticator == null ? string.Empty : " " + authenticator.Report()));
                        break;
                    case "quit":
                        events.Stop();
                        await lifecycle.StopAsync().ConfigureAwait(false);
                        await server.StopAsync().ConfigureAwait(false);
                        return 0;
                }
            }
            return 0;
        }

        private static async Task<int> RunDriverAsync(string[] args)
        {
            string scenario = Arg("scenario", "read");
            string clientKind = Arg("client", "managed");
            bool complexScenario = scenario is "complex-load" or "complex-read";
            ComplexTypeMode? selection = Arg("complex-types", complexScenario ? "full" : "manual") switch
            {
                "manual" or "off" => ComplexTypeMode.Manual,
                "full" or "eager" => ComplexTypeMode.Full,
                "ondemand" or "materialized" => ComplexTypeMode.OnDemand,
                "explicit" => ComplexTypeMode.Explicit,
                _ => null
            };
            if (selection is not ComplexTypeMode complexTypes ||
                (complexTypes != ComplexTypeMode.Manual &&
                    (clientKind != "managed" || scenario is "connect" or "channel")))
            {
                Console.WriteLine(
                    "--complex-types requires a managed workload and manual, full, ondemand or explicit.");
                return 1;
            }
            if (complexScenario && (clientKind != "managed" || ArgInt("sessions", 1) != 1 ||
                ArgInt("nodes", 1) != 1 || ArgInt("inflight", 1) != 1))
            {
                Console.WriteLine("complex-load and complex-read use one managed session and one value at a time.");
                return 1;
            }
            if (TryGetArg("resolve", out string? resolve) &&
                (!complexScenario || complexTypes != ComplexTypeMode.Explicit || resolve is not ("0" or "1")))
            {
                Console.WriteLine("--resolve 0|1 requires complex-load or complex-read with --complex-types explicit.");
                return 1;
            }
            if (Arg("node-type", "int") == "structure" && scenario != "read")
            {
                Console.WriteLine("--node-type structure requires --scenario read.");
                return 1;
            }
            bool counters = scenario == "counters";
            int sessionCount = ArgInt("sessions", counters || complexScenario ? 1 : 20);
            // lifecycle-reload: --sessions subscriber sessions of the sub load (none with --load 0),
            // then --readers, one monitor session (--lc-monitor) and --idle sessions
            bool lifecycleScenario = scenario == "lifecycle-reload";
            bool lifecycleLoad = lifecycleScenario && ArgInt("load", 1) != 0;
            int lifecycleReaders = lifecycleScenario ? ArgInt("readers", 4) : 0;
            int lifecycleMonitors = lifecycleScenario && ArgInt("lc-monitor", 1) != 0 ? 1 : 0;
            int idleSessions = lifecycleScenario ? ArgInt("idle", 0) : 0;
            if (lifecycleScenario && !lifecycleLoad)
            {
                sessionCount = 0;
            }
            // counters: --subs subscriptions per session, each with --nodes counters of its own
            int counterSubs = counters ? ArgInt("subs", 1) : 0;
            int counterCount = counters ? sessionCount * counterSubs * ArgInt("nodes", 1) : 0;
            // outstanding Publish requests per session, for the client and the server limit; counters
            // defaults to one per subscription plus one, so no subscription waits for a request
            int publishRequests = counters
                ? ArgInt("publish-requests", Math.Max(4, counterSubs + 1))
                : ArgInt("publish-requests", 0);
            int durationSeconds = ArgInt("duration", 20);
            int warmupSeconds = ArgInt("warmup", 10);
            int port = ArgInt("port", 62555 + (Environment.ProcessId % 1000));
            string security = Arg("security", "none");
            // identity of the connect scenario: anonymous, username (--password-length bytes)
            // or issued (a fake JWT of --token-length bytes); --token-encryption picks the
            // RSA format of the secret: auto (client default), legacy or secret
            string identityKind = Arg("identity", "anonymous");
            int passwordLength = ArgInt("password-length", 16);
            int tokenLength = ArgInt("token-length", 1024);
            string tokenEncryption = Arg("token-encryption", "auto");
            if (tokenEncryption is not ("auto" or "legacy" or "secret"))
            {
                Console.WriteLine("--token-encryption must be auto, legacy or secret");
                return 1;
            }
            if (ArgInt("gc-events", 1) != 0)
            {
                s_gcListener = new GcListener();
            }
            // a constrained client starts the server before it confines itself, so the server
            // does not inherit the client's processors; the server runtime is sized for the
            // processors it keeps (SERVER_DOTNET_PROCESSOR_COUNT still overrides)
            string? clientAffinity = Environment.GetEnvironmentVariable(kClientAffinityVariable);
            string? serverAffinity = Environment.GetEnvironmentVariable(kServerAffinityVariable);
            // explicit masks win over --client-cores: on processors of different speed (for
            // example Zen5 and Zen5c cores) the mask decides the CPU time per operation
            if (TryGetArg("server-affinity", out string? serverMask))
            {
                serverAffinity = Convert.ToUInt64(serverMask, 16).ToString("X", CultureInfo.InvariantCulture);
            }
            if (TryGetArg("client-affinity", out string? clientMask))
            {
                clientAffinity = Convert.ToUInt64(clientMask, 16).ToString("X", CultureInfo.InvariantCulture);
            }
            Dictionary<string, string>? serverEnvironment = serverAffinity == null
                ? null
                : new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["DOTNET_PROCESSOR_COUNT"] = BitOperations.PopCount(Convert.ToUInt64(serverAffinity, 16))
                        .ToString(CultureInfo.InvariantCulture)
                };
            (Process startedServer, BlockingCollection<string> startedLines) = StartServerChild(
                FormattableString.Invariant(
                    $"server --port {port} --diag {Arg("diag", "0")} --audit {Arg("audit", "0")} --threads {Arg("threads", "200")} ") +
                FormattableString.Invariant(
                    $"--lc-managers {(lifecycleScenario ? ArgInt("lc-managers", 8) : 0)} --lc-vars {Arg("lc-vars", "10")} ") +
                FormattableString.Invariant(
                    $"--lc-polled {(lifecycleScenario ? ArgInt("lc-polled", 0) : 0)} --meters {ArgInt("meters", 0)} ") +
                FormattableString.Invariant(
                    $"--counters {counterCount} --sampling {Arg("sampling", "10")} --queue {Arg("queue", "2000")} --isolation {Arg("isolation", "default")} ") +
                FormattableString.Invariant($"--owner-share {Arg("owner-share", "1")} ") +
                FormattableString.Invariant(
                    $"--publish-requests {Math.Max(4, publishRequests)} ") +
                FormattableString.Invariant(
                    $"--counter-lock {Arg("counter-lock", "0")} --connection-rate {Arg("connection-rate", "off")} ") +
                FormattableString.Invariant(
                    $"--password-length {passwordLength} --token-length {tokenLength} ") +
                FormattableString.Invariant(
                    $"--inject-alloc {Arg("inject-alloc", "0")} --inject-spin-us {Arg("inject-spin-us", "0")} ") +
                FormattableString.Invariant($"--simulation {Arg("simulation", "1")}") +
                (complexScenario ? " --test-data 1" : string.Empty),
                serverEnvironment);
            using Process server = startedServer;
            using BlockingCollection<string> serverLines = startedLines;
            if (serverAffinity != null && OperatingSystem.IsWindows())
            {
                // the server keeps the processors the constrained client does not have
                server.ProcessorAffinity = (nint)Convert.ToInt64(serverAffinity, 16);
            }
            if (clientAffinity != null && OperatingSystem.IsWindows())
            {
                // the process mask applies to the threads the runtime has already started, too
                using Process self = Process.GetCurrentProcess();
                self.ProcessorAffinity = (nint)Convert.ToInt64(clientAffinity, 16);
            }
            if (Environment.GetEnvironmentVariable(kConstrainedVariable) != null ||
                serverAffinity != null || clientAffinity != null)
            {
                Console.WriteLine(FormattableString.Invariant(
                    $"constrained client: processors={Environment.ProcessorCount} mask=0x{clientAffinity ?? "all"} ") +
                    FormattableString.Invariant(
                    $"server mask=0x{serverAffinity ?? "all"} heapLimitMB={GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1048576}"));
            }
            string ready = serverLines.Take();
            if (!ready.StartsWith("READY", StringComparison.Ordinal))
            {
                Console.WriteLine(ready);
                return 1;
            }
            string url = ready.Split(' ')[1];
            Console.WriteLine(FormattableString.Invariant($"server pid={server.Id} url={url}"));

            ITelemetryContext telemetry = CreateTelemetry(LogLevel.Error);
            using var client = new ClientFixture(telemetry) { SessionTimeout = 60000, OperationTimeout = 60000 };
            await client
                .LoadClientConfigurationAsync(Path.Combine(Path.GetTempPath(), "uaperf-pki-client"), "PerfClient")
                .ConfigureAwait(false);
            // The test fixture asks the server for diagnostics in every response;
            // an application does not by default.
            client.SessionFactory.ReturnDiagnostics = DiagnosticsMasks.None;
            // --security none|sign|encrypt is the short form of --security-policy Basic256Sha256
            // --security-mode Sign|SignAndEncrypt; --security-policy takes a policy name or URI
            MessageSecurityMode mode = Arg("security-mode", security switch
            {
                "sign" => "Sign",
                "encrypt" => "SignAndEncrypt",
                _ => TryGetArg("security-policy", out _) ? "SignAndEncrypt" : "None"
            }) switch
            {
                "None" => MessageSecurityMode.None,
                "Sign" => MessageSecurityMode.Sign,
                "SignAndEncrypt" => MessageSecurityMode.SignAndEncrypt,
                string other => throw new ArgumentException("--security-mode must be None, Sign or SignAndEncrypt: " + other)
            };
            string policyName = Arg("security-policy", mode == MessageSecurityMode.None ? "None" : "Basic256Sha256");
            string policy = policyName.Contains("://", StringComparison.Ordinal)
                ? policyName
                : SecurityPolicies.Default.GetUri(policyName) ??
                    throw new ArgumentException("Unknown --security-policy: " + policyName);
            security = mode == MessageSecurityMode.None
                ? "none"
                : FormattableString.Invariant($"{policyName}/{mode}");
            IUserIdentity? identity = HarnessIdentity.CreateClientIdentity(
                identityKind, passwordLength, tokenLength, tokenEncryption, ArgInt("wrong-credentials", 0) != 0);
            ArrayOf<EndpointDescription> endpoints = await client.GetEndpointsAsync(new Uri(url)).ConfigureAwait(false);
            var selected = new List<EndpointDescription>();
            foreach (EndpointDescription endpoint in endpoints)
            {
                if (endpoint.SecurityPolicyUri == policy && endpoint.SecurityMode == mode)
                {
                    selected.Add(endpoint);
                }
            }
            if (selected.Count == 0)
            {
                Console.WriteLine("no endpoint for " + security + "; the server offers:");
                foreach (EndpointDescription endpoint in endpoints)
                {
                    Console.WriteLine(FormattableString.Invariant($"  {endpoint.SecurityPolicyUri} {endpoint.SecurityMode}"));
                }
                await server.StandardInput.WriteLineAsync("quit").ConfigureAwait(false);
                return 1;
            }

            // managed (default): ManagedSession with the default V2 subscription engine.
            // classic: Session from the default session factory (classic subscription engine).
            // shared: classic Sessions whose secure channels come from one ClientChannelManager.
            bool connectScenario = scenario is "connect" or "channel";
            ConfiguredEndpoint? endpointForBuilder = clientKind is "managed" or "shared" || connectScenario ||
                (lifecycleScenario && ArgInt("probe", 0) > 0)
                ? await client.GetEndpointAsync(new Uri(url), policy, selected).ConfigureAwait(false)
                : null;
            var channelManager = new ClientChannelManager(client.Config, telemetry);
            await using ConfiguredAsyncDisposable disposeChannelManager = channelManager.ConfigureAwait(false);
            // sub: --writers adds dedicated writer sessions after the subscriber sessions
            int writerCount = scenario == "sub" || lifecycleLoad ? ArgInt("writers", 0) : 0;
            int extraSessions = lifecycleReaders + lifecycleMonitors + idleSessions;
            // connect/channel open their own sessions or channels per operation; idle
            // preconnected sessions would only add keep-alive traffic to the measurement
            var sessions = new ISession[connectScenario || scenario == "complex-load"
                ? 0
                : sessionCount + writerCount + extraSessions];
            var connectTime = Stopwatch.StartNew();
            // Shared sessions connect one at a time by default: concurrent creation
            // on one ClientChannelManager fails with BadSecureChannelClosed.
            int connectParallel = clientKind == "shared" ? ArgInt("connect-parallel", 1) : 32;
            ManagedSessionBuilder CreateManagedClient()
            {
                var builder = new ManagedSessionBuilder(client.Config, telemetry)
                    .UseEndpoint(endpointForBuilder!)
                    .WithSessionTimeout(TimeSpan.FromSeconds(60))
                    .WithPoolNotifications(ArgInt("pool-notifications", 0) != 0);
                return complexTypes == ComplexTypeMode.Manual ? builder : builder.WithComplexTypes(complexTypes);
            }
            await Parallel.ForAsync(
                0,
                sessions.Length,
                new ParallelOptions { MaxDegreeOfParallelism = connectParallel },
                async (i, ct) => sessions[i] = clientKind switch
                {
                    "managed" => await CreateManagedClient().ConnectAsync(ct).ConfigureAwait(false),
                    "shared" => await Session.CreateAsync(
                            channelManager,
                            client.Config,
                            endpointForBuilder!,
                            updateBeforeConnect: false,
                            sessionName: "PerfShared",
                            ct: ct)
                        .ConfigureAwait(false),
                    _ => await client
                        .ConnectAsync(new Uri(url), policy, selected)
                        .ConfigureAwait(false)
                })
                .ConfigureAwait(false);
            Console.WriteLine(FormattableString.Invariant(
                $"connected {sessions.Length} {clientKind} sessions ({security}) in {connectTime.ElapsedMilliseconds} ms"));
            if (publishRequests > 0)
            {
                // outstanding Publish requests per session (the client default adapts to the subscriptions);
                // the classic engine accepts a minimum of at most 100, so a derived default is capped there
                // while the server keeps the full limit
                int minimum = clientKind != "managed" && !TryGetArg("publish-requests", out _)
                    ? Math.Min(publishRequests, 100)
                    : publishRequests;
                foreach (ISession session in sessions)
                {
                    session.MaxPublishRequestCount = Math.Max(session.MaxPublishRequestCount, publishRequests);
                    session.MinPublishRequestCount = minimum;
                }
            }

            Workload workload = connectScenario
                ? new ConnectWorkload(scenario, client, endpointForBuilder!, ArgInt("workers", 8), identity)
                : complexScenario
                ? new ComplexReadWorkload(sessions.FirstOrDefault(), CreateManagedClient, complexTypes, resolve == "1")
                : counters
                ? new CounterWorkload(sessions, counterSubs, ArgInt("nodes", 1), ArgInt("sampling", 10), ArgInt("pub", 1000))
                : scenario == "events"
                ? new EventWorkload(
                    sessions,
                    ArgInt("subs", 15),
                    ArgInt("pub", 100),
                    ArgInt("queue-size", 10000),
                    ArgInt("event-rate", 0),
                    ArgInt("event-where", 0) != 0)
                : scenario == "historyread-paging"
                ? new HistoryPagingWorkload(sessions, ArgInt("hist-nodes", 4), ArgInt("samples", 10000), ArgInt("page", 100))
                : lifecycleScenario
                ? new LifecycleWorkload(
                    lifecycleLoad
                        ? new SubscribeWorkload(
                            sessions[..sessionCount],
                            writerCount == 0 ? [sessions[0]] : sessions[sessionCount..(sessionCount + writerCount)],
                            ArgInt("nodes", 100),
                            ArgInt("subs", 5),
                            ArgInt("pub", 100),
                            // 150 ms, not the 100 ms of sub: two writes in one 100 ms publishing cycle
                            // of a queue-size-1 item leave one notification, so equal periods alias by
                            // phase and delivery splits into 68-72 % and 100 % runs
                            ArgInt("write-interval", 150),
                            false,
                            ArgInt("write-nodes", 0),
                            false,
                            0)
                        : null,
                    sessions[(sessionCount + writerCount)..(sessionCount + writerCount + lifecycleReaders)],
                    lifecycleMonitors == 0 ? null : sessions[sessionCount + writerCount + lifecycleReaders],
                    ArgInt("lc-managers", 8),
                    ArgInt("lc-vars", 10),
                    ArgInt("read-nodes", 16),
                    ArgInt("lc-sampling", 100),
                    ArgInt("probe", 0),
                    ArgInt("probe", 0) > 0
                        ? ct => client.SessionFactory.CreateAsync(
                            client.Config, endpointForBuilder!, false, false, "PerfProbe", 60000, null, default, ct)
                        : null,
                    FormattableString.Invariant(
                        $"lifecycle start {ArgInt("lc-interval", 2000)} {Arg("lc-mode", "alternate")} {ArgInt("lc-remove-every", 5)} ") +
                    FormattableString.Invariant($"{ArgInt("lc-abort-every", 0)} {ArgInt("lc-workers", 1)}"))
                : scenario == "sub"
                ? new SubscribeWorkload(
                    sessions[..sessionCount],
                    writerCount == 0 ? [sessions[0]] : sessions[sessionCount..],
                    ArgInt("nodes", 100),
                    ArgInt("subs", 5),
                    ArgInt("pub", 100),
                    ArgInt("write-interval", 100),
                    Arg("callback", "fast") == "item",
                    ArgInt("write-nodes", 0),
                    Arg("node-type", "int") == "all",
                    ArgInt("write-batch", 0))
                : new RequestWorkload(scenario, sessions, ArgInt("nodes", 100), ArgInt("inflight", 1));
            await workload.SetupAsync().ConfigureAwait(false);

            // --baseline S: measure the allocation rate of both processes for S seconds with the
            // sessions and subscriptions set up but no load, so bytes per operation can be reported
            // without the work that runs on timers (simulation, keep-alives). That work allocates
            // by the second, so it adds more to each operation the slower the machine is.
            int baselineSeconds = ArgInt("baseline", 0);
            (double Server, double Client)? background = null;
            if (baselineSeconds > 0)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                await server.StandardInput.WriteLineAsync("mark").ConfigureAwait(false);
                Take(serverLines, "MARKED");
                ProcessStats baselineMark = ProcessStats.Capture();
                await Task.Delay(TimeSpan.FromSeconds(baselineSeconds)).ConfigureAwait(false);
                string clientBaseline = ProcessStats.Capture().Delta(baselineMark);
                await server.StandardInput.WriteLineAsync("report").ConfigureAwait(false);
                string serverBaseline = Take(serverLines, "REPORT")[7..];
                background = (GetBytesPerSecond(serverBaseline), GetBytesPerSecond(clientBaseline));
            }

            using var stop = new CancellationTokenSource();
            Task run = workload.RunAsync(stop.Token);
            if (workload is LifecycleWorkload lifecycleWorkload && ArgInt("lc-interval", 2000) > 0)
            {
                await server.StandardInput.WriteLineAsync(lifecycleWorkload.ChurnCommand).ConfigureAwait(false);
            }
            if (workload is EventWorkload eventWorkload)
            {
                await server.StandardInput.WriteLineAsync(
                    FormattableString.Invariant($"events {eventWorkload.Rate}")).ConfigureAwait(false);
            }
            await Task.Delay(TimeSpan.FromSeconds(warmupSeconds)).ConfigureAwait(false);

            bool traceClient = Arg("trace-side", "server") == "client";
            using Process? tracer = StartTracer(
                traceClient ? Environment.ProcessId : server.Id,
                durationSeconds,
                out string? trace);
            if (tracer != null)
            {
                await Task.Delay(2000).ConfigureAwait(false);
            }

            await workload.BeforeMeasureAsync().ConfigureAwait(false);
            await server.StandardInput.WriteLineAsync("mark").ConfigureAwait(false);
            Take(serverLines, "MARKED");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            s_gcListener?.Mark();
            ProcessStats clientMark = ProcessStats.Capture();
            workload.ResetStats();
            var window = Stopwatch.StartNew();
            TimeSpan clientCpuStart = Process.GetCurrentProcess().TotalProcessorTime;
            await Task.Delay(TimeSpan.FromSeconds(durationSeconds)).ConfigureAwait(false);
            ProcessStats clientEnd = ProcessStats.Capture();
            if (workload is ComplexReadWorkload complexWorkload)
            {
                complexWorkload.EndMeasurement(clientMark, clientEnd);
            }
            string clientProcess = clientEnd.Delta(clientMark);
            // the window ends here; GC events stamped before this arrive later and still count
            s_gcListener?.End();
            await server.StandardInput.WriteLineAsync("report").ConfigureAwait(false);
            string report = Take(serverLines, "REPORT")[7..];
            // freeze the client counts at the end of the server window
            workload.OnServerReport(report);
            double operations = workload.Operations;
            (double Count, string Name)? secondary = workload.Secondary;
            double clientCores = (Process.GetCurrentProcess().TotalProcessorTime - clientCpuStart).TotalSeconds /
                window.Elapsed.TotalSeconds;
            if (workload is LifecycleWorkload)
            {
                await server.StandardInput.WriteLineAsync("lifecycle stop").ConfigureAwait(false);
            }
            if (workload is EventWorkload)
            {
                await server.StandardInput.WriteLineAsync("events stop").ConfigureAwait(false);
            }
            string clientReport = workload.Report(window.Elapsed.TotalSeconds) +
                FormattableString.Invariant($" clientCpuCores={clientCores:F2}");
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await run.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // the workload stops by cancellation
            }

            if (tracer != null)
            {
                await tracer.WaitForExitAsync().ConfigureAwait(false);
                Console.WriteLine("trace: " + trace);
            }

            string? clientGc = s_gcListener == null ? null : await s_gcListener.ReportAsync().ConfigureAwait(false);
            var result = new StringBuilder();
            string identityLabel = IdentityLabel(identityKind, passwordLength, tokenLength, tokenEncryption);
            result.Append(
                    CultureInfo.InvariantCulture,
                    $"RESULT scenario={scenario} security={security} identity={identityLabel} sessions={sessionCount} ")
                .Append(string.Join(' ', args.Skip(1)))
                .Append('\n')
                .Append("  client: ").Append(clientReport).Append('\n')
                .Append("  server: ").Append(report).Append('\n')
                .Append("  client-process: ").Append(clientProcess).Append('\n');
            if (clientGc != null)
            {
                result.Append("  client-gc: ").Append(clientGc).Append('\n');
            }
            (double serverMb, double serverCpuMs) = ParseProcessReport(report);
            if (operations > 0)
            {
                result.Append(
                    CultureInfo.InvariantCulture,
                    $"  per-op: allocB={serverMb * 1048576 / operations:F0} ")
                    .Append("cpuUs=").Append(ProcessCpuReport.FormatPerOperation(serverCpuMs, operations))
                    .Append("  (").Append(workload.OperationName).Append(")\n");
            }
            if (secondary is (double secondaryCount, string secondaryName) && secondaryCount > 0)
            {
                result.Append(
                    CultureInfo.InvariantCulture,
                    $"  per-op2: allocB={serverMb * 1048576 / secondaryCount:F0} ")
                    .Append("cpuUs=").Append(ProcessCpuReport.FormatPerOperation(serverCpuMs, secondaryCount))
                    .Append("  (").Append(secondaryName).Append(")\n");
            }
            if (operations > 0)
            {
                long allocated = clientEnd.Allocated - clientMark.Allocated;
                double cpuMs = (clientEnd.Cpu - clientMark.Cpu).TotalMilliseconds;
                result.Append(
                    CultureInfo.InvariantCulture,
                    $"  client-per-op: allocB={allocated / operations:F0} ")
                    .Append("cpuUs=").Append(ProcessCpuReport.FormatPerOperation(cpuMs, operations))
                    .Append("  (").Append(workload.OperationName).Append(")\n");
            }
            if (background is (double serverRate, double clientRate) && operations > 0)
            {
                // bytes of the window minus what the idle baseline allocates in as many seconds
                double serverNet = Math.Max(0, GetBytes(report) - (serverRate * GetSeconds(report)));
                double clientNet = Math.Max(0, GetBytes(clientProcess) - (clientRate * GetSeconds(clientProcess)));
                result.Append(
                    CultureInfo.InvariantCulture,
                    $"  background: serverB/s={serverRate:F0} clientB/s={clientRate:F0}\n");
                result.Append(
                    CultureInfo.InvariantCulture,
                    $"  per-op-net: allocB={serverNet / operations:F0}  ({workload.OperationName})\n");
                if (secondary is (double netSecondaryCount, string netSecondaryName) && netSecondaryCount > 0)
                {
                    result.Append(
                        CultureInfo.InvariantCulture,
                        $"  per-op2-net: allocB={serverNet / netSecondaryCount:F0}  ({netSecondaryName})\n");
                }
                result.Append(
                    CultureInfo.InvariantCulture,
                    $"  client-per-op-net: allocB={clientNet / operations:F0}  ({workload.OperationName})\n");
            }
            Console.Write(result.ToString());
            if (s_args.TryGetValue("out", out string? outFile))
            {
                await File.AppendAllTextAsync(outFile, result.ToString()).ConfigureAwait(false);
            }

            await Parallel.ForEachAsync(sessions, async (session, ct) =>
            {
                try
                {
                    await session.CloseAsync(ct).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                    // the server may already be shutting the session down
                }
                session.Dispose();
            }).ConfigureAwait(false);
            await server.StandardInput.WriteLineAsync("quit").ConfigureAwait(false);
            if (!server.WaitForExit(10000))
            {
                server.Kill();
            }
            return workload is CounterWorkload { Failed: true } ? 1 : 0;
        }

        /// <summary>
        /// Starts the selected compatible server harness; <c>SERVER_</c> variables are passed without the prefix.
        /// </summary>
        internal static (Process Server, BlockingCollection<string> Lines) StartServerChild(
            string arguments,
            IReadOnlyDictionary<string, string>? defaultEnvironment = null)
        {
            var startInfo = new ProcessStartInfo(Arg("server-harness", Environment.ProcessPath!), arguments)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            // GC and processor settings of the harness configure the measured client; the server
            // inherits the environment, so they are removed and only SERVER_ variables configure it
            foreach (string name in startInfo.Environment.Keys.ToList())
            {
                if (name.StartsWith("DOTNET_GC", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("COMPlus_GC", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("DOTNET_ThreadPool_", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("DOTNET_PROCESSOR_COUNT", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("PERF_", StringComparison.Ordinal))
                {
                    startInfo.Environment.Remove(name);
                }
            }
            if (defaultEnvironment != null)
            {
                foreach (KeyValuePair<string, string> variable in defaultEnvironment)
                {
                    startInfo.Environment[variable.Key] = variable.Value;
                }
            }
            foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
            {
                string name = (string)variable.Key;
                if (name.StartsWith("SERVER_", StringComparison.Ordinal))
                {
                    startInfo.Environment[name[7..]] = (string?)variable.Value;
                }
            }
            Process server = Process.Start(startInfo)!;
            var lines = new BlockingCollection<string>();
            // LongRunning runs the pump on a dedicated thread: it blocks in ReadLine for the whole
            // run, and on a pool thread it occupies the only minimum worker of a one-processor
            // client, so every other work item waits for the pool's starvation injection
            // (~0.5-1 s stalls). The task keeps a pump exception at shutdown (the collection or
            // process disposed under it) from terminating the harness.
            _ = Task.Factory.StartNew(
                () => PumpServerOutput(server, lines),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            return (server, lines);
        }

        private static void PumpServerOutput(Process server, BlockingCollection<string> lines)
        {
            string? line;
            while ((line = server.StandardOutput.ReadLine()) != null)
            {
                if (line.StartsWith("READY", StringComparison.Ordinal) ||
                    line.StartsWith("REPORT", StringComparison.Ordinal) ||
                    line.StartsWith("MARKED", StringComparison.Ordinal) ||
                    line.StartsWith("ERROR", StringComparison.Ordinal))
                {
                    lines.Add(line);
                }
                else if (s_args.ContainsKey("verbose"))
                {
                    Console.WriteLine("[server] " + line);
                }
            }
            lines.CompleteAdding();
        }

        internal static Process? StartTracer(int processId, int durationSeconds, out string? trace)
        {
            if (!s_args.TryGetValue("trace", out trace))
            {
                return null;
            }
            string providers = Arg("trace-profile", "cpu") switch
            {
                // allocation sampling (GCAllocationTick, about every 100 KB) and GC events
                "alloc" => "--providers Microsoft-Windows-DotNETRuntime:0x1:5",
                "gc" => "--profile gc-verbose",
                // the Contention keyword
                "contention" => "--providers Microsoft-Windows-DotNETRuntime:0x4000:4",
                // ArrayPool misses: BufferAllocated (pool exhausted) and BufferDropped (bucket full)
                "arraypool" => "--providers System.Buffers.ArrayPoolEventSource:0xFFFFFFFF:4",
                // every ArrayPool rent and return as well, plus GC events
                "arraypool-verbose" => "--providers System.Buffers.ArrayPoolEventSource:0xFFFFFFFF:5,Microsoft-Windows-DotNETRuntime:0x1:4",
                _ => "--profile dotnet-sampled-thread-time"
            };
            return Process.Start(new ProcessStartInfo(
                "dotnet-trace",
                FormattableString.Invariant(
                    $"collect --process-id {processId} {providers} -o \"{trace}\" --duration 00:00:{durationSeconds:D2}"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
        }

        internal static string Take(BlockingCollection<string> lines, string prefix)
        {
            while (true)
            {
                string line = lines.Take();
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return line;
                }
            }
        }

        private static double GetReportValue(string report, string key)
        {
            foreach (string part in report.Split(' '))
            {
                if (part.Length > key.Length + 1 &&
                    part.StartsWith(key, StringComparison.Ordinal) &&
                    part[key.Length] == '=')
                {
                    return double.Parse(part.AsSpan(key.Length + 1), CultureInfo.InvariantCulture);
                }
            }
            throw new FormatException("No " + key + " in the process report: " + report);
        }

        private static double GetBytes(string report)
        {
            return GetReportValue(report, "allocBytes");
        }

        private static double GetSeconds(string report)
        {
            return GetReportValue(report, "sec");
        }

        private static double GetBytesPerSecond(string report)
        {
            return GetBytes(report) / GetSeconds(report);
        }

        private static (double AllocatedMb, double CpuMs) ParseProcessReport(string report)
        {
            Dictionary<string, string> values = report
                .Split(' ')
                .Select(p => p.Split('='))
                .Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            return (
                double.Parse(values["allocMB"], CultureInfo.InvariantCulture),
                ProcessCpuReport.GetMilliseconds(values));
        }
    }

    /// <summary>
    /// Process-wide counters, captured at the start and end of the measurement window.
    /// </summary>
    internal sealed record ProcessStats(
        long Allocated,
        int Gen0,
        int Gen1,
        int Gen2,
        TimeSpan Pause,
        TimeSpan Cpu,
        long Contention,
        long Timestamp,
        int Threads,
        long WorkingSet,
        long Heap,
        TimeSpan UserCpu,
        long WorkItems)
    {
        public static ProcessStats Capture()
        {
            using var process = Process.GetCurrentProcess();
            return new ProcessStats(
                GC.GetTotalAllocatedBytes(true),
                GC.CollectionCount(0),
                GC.CollectionCount(1),
                GC.CollectionCount(2),
                GC.GetTotalPauseDuration(),
                process.TotalProcessorTime,
                Monitor.LockContentionCount,
                Stopwatch.GetTimestamp(),
                ThreadPool.ThreadCount,
                process.WorkingSet64,
                GC.GetGCMemoryInfo().HeapSizeBytes,
                process.UserProcessorTime,
                ThreadPool.CompletedWorkItemCount);
        }

        public string Delta(ProcessStats mark)
        {
            double seconds = Stopwatch.GetElapsedTime(mark.Timestamp, Timestamp).TotalSeconds;
            TimeSpan cpu = Cpu - mark.Cpu;
            return FormattableString.Invariant(
                $"sec={seconds:F2} allocMB={(Allocated - mark.Allocated) / 1048576.0:F1} gen0={Gen0 - mark.Gen0} ") +
                FormattableString.Invariant(
                $"gen1={Gen1 - mark.Gen1} gen2={Gen2 - mark.Gen2} pauseMs={(Pause - mark.Pause).TotalMilliseconds:F0} ") +
                FormattableString.Invariant(
                $"{ProcessCpuReport.Format(cpu)} cpuCores={cpu.TotalSeconds / seconds:F2} ") +
                FormattableString.Invariant(
                $"contention={Contention - mark.Contention} threads={Threads} wsMB={WorkingSet / 1048576} heapMB={Heap / 1048576} ") +
                FormattableString.Invariant(
                $"userMs={(UserCpu - mark.UserCpu).TotalMilliseconds:F0} workItems={WorkItems - mark.WorkItems} ") +
                FormattableString.Invariant($"allocBytes={Allocated - mark.Allocated}");
        }
    }

    /// <summary>
    /// Latency histogram (Stopwatch ticks) recorded by many threads without allocating:
    /// log-linear buckets with 64 steps per power of two (at most ~1.6 % error), so the
    /// recorder does not add allocations, promotions or large arrays to the measured client.
    /// </summary>
    internal sealed class LatencyRecorder
    {
        public void Record(long ticks)
        {
            if (ticks < 0)
            {
                ticks = 0;
            }
            Interlocked.Increment(ref m_buckets[Index(ticks)]);
            long max = Volatile.Read(ref m_max);
            while (ticks > max)
            {
                long seen = Interlocked.CompareExchange(ref m_max, ticks, max);
                if (seen == max)
                {
                    break;
                }
                max = seen;
            }
        }

        public void Clear()
        {
            for (int i = 0; i < m_buckets.Length; i++)
            {
                Interlocked.Exchange(ref m_buckets[i], 0);
            }
            Interlocked.Exchange(ref m_max, 0);
        }

        public string Percentiles()
        {
            long[] counts = new long[m_buckets.Length];
            long total = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                counts[i] = Volatile.Read(ref m_buckets[i]);
                total += counts[i];
            }
            if (total == 0)
            {
                return "n=0";
            }
            double Ms(double quantile)
            {
                long rank = Math.Min(total - 1, (long)(quantile * total));
                long seen = 0;
                for (int i = 0; i < counts.Length; i++)
                {
                    seen += counts[i];
                    if (seen > rank)
                    {
                        return Value(i) * 1000.0 / Stopwatch.Frequency;
                    }
                }
                return Volatile.Read(ref m_max) * 1000.0 / Stopwatch.Frequency;
            }
            return FormattableString.Invariant(
                $"n={total} p50={Ms(0.5):F3}ms p90={Ms(0.9):F3}ms p99={Ms(0.99):F3}ms ") +
                FormattableString.Invariant(
                $"p999={Ms(0.999):F3}ms max={Volatile.Read(ref m_max) * 1000.0 / Stopwatch.Frequency:F3}ms");
        }

        /// <summary>
        /// <c>n/p50/p99/max</c> in milliseconds, one token for key=value reports.
        /// </summary>
        public string Compact()
        {
            long[] counts = new long[m_buckets.Length];
            long total = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                counts[i] = Volatile.Read(ref m_buckets[i]);
                total += counts[i];
            }
            double max = Volatile.Read(ref m_max) * 1000.0 / Stopwatch.Frequency;
            double Ms(double quantile)
            {
                long rank = Math.Min(total - 1, (long)(quantile * total));
                long seen = 0;
                for (int i = 0; i < counts.Length; i++)
                {
                    seen += counts[i];
                    if (seen > rank)
                    {
                        return Value(i) * 1000.0 / Stopwatch.Frequency;
                    }
                }
                return max;
            }
            return total == 0
                ? "0/0/0/0"
                : FormattableString.Invariant($"{total}/{Ms(0.5):F2}/{Ms(0.99):F2}/{max:F2}");
        }

        private static int Index(long ticks)
        {
            if (ticks < 2 * kSteps)
            {
                return (int)ticks;
            }
            int shift = 63 - BitOperations.LeadingZeroCount((ulong)ticks) - kBits;
            return (2 * kSteps) + ((shift - 1) * kSteps) + (int)((ticks >> shift) - kSteps);
        }

        private static double Value(int index)
        {
            if (index < 2 * kSteps)
            {
                return index;
            }
            int shift = ((index - (2 * kSteps)) / kSteps) + 1;
            long mantissa = ((index - (2 * kSteps)) % kSteps) + kSteps;
            // bucket midpoint
            return (mantissa << shift) + ((1L << shift) / 2.0);
        }

        private const int kBits = 6;
        private const int kSteps = 1 << kBits;
        private readonly long[] m_buckets = new long[(2 * kSteps) + (64 * kSteps)];
        private long m_max;
    }

    /// <summary>
    /// A load pattern driven against the server.
    /// </summary>
    internal abstract class Workload
    {
        public abstract double Operations { get; }

        public abstract string OperationName { get; }

        /// <summary>
        /// A second operation count to report the server cost against, such as the writes
        /// that caused the notifications.
        /// </summary>
        public virtual (double Count, string Name)? Secondary => null;

        public abstract Task SetupAsync();

        /// <summary>
        /// Receives the server report of the window as soon as it arrives, before
        /// <see cref="Operations"/>, <see cref="Secondary"/> and <see cref="Report"/> are read;
        /// workloads that keep counting after the window freeze their counts here.
        /// </summary>
        public virtual void OnServerReport(string report)
        {
        }

        public abstract Task RunAsync(CancellationToken ct);

        /// <summary>
        /// Runs right before the measurement window starts, while the workload is running.
        /// </summary>
        public virtual Task BeforeMeasureAsync()
        {
            return Task.CompletedTask;
        }

        public abstract void ResetStats();

        public abstract string Report(double seconds);
    }

    /// <summary>
    /// Closed-loop Read, Write or Browse requests from every session.
    /// </summary>
    internal sealed class RequestWorkload : Workload
    {
        public RequestWorkload(string kind, ISession[] sessions, int nodes, int inflight)
        {
            m_kind = kind;
            m_sessions = sessions;
            m_nodes = nodes;
            m_inflight = inflight;
        }

        public override double Operations => Interlocked.Read(ref m_requests);

        public override string OperationName => "request";

        public override Task SetupAsync()
        {
            List<NodeId> nodes = m_kind == "read" && Program.Arg("node-type", "int") == "structure"
                ? [.. Enumerable.Repeat<NodeId>(VariableIds.Server_ServerStatus_BuildInfo, m_nodes)]
                : Program.GetNodes(m_sessions[0], m_nodes, m_kind == "write" ? typeof(int) : null);
            m_read = nodes.Select(n => new ReadValueId { NodeId = n, AttributeId = Attributes.Value }).ToArray();
            m_write = nodes.Select(n => new WriteValue
            {
                NodeId = n,
                AttributeId = Attributes.Value,
                Value = new DataValue(new Variant(42))
            }).ToArray();
            m_browse = new[]
            {
                new BrowseDescription
                {
                    NodeId = ObjectIds.Server,
                    BrowseDirection = BrowseDirection.Forward,
                    ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                    IncludeSubtypes = true,
                    ResultMask = (uint)BrowseResultMask.All
                }
            };

            // translate: --nodes copies of Server/ServerStatus/CurrentTime.
            var translatePath = new BrowsePath
            {
                StartingNode = ObjectIds.Server,
                RelativePath = new RelativePath
                {
                    Elements =
                    [
                        new RelativePathElement
                        {
                            ReferenceTypeId = ReferenceTypeIds.HasComponent,
                            IncludeSubtypes = true,
                            TargetName = new QualifiedName(BrowseNames.ServerStatus)
                        },
                        new RelativePathElement
                        {
                            ReferenceTypeId = ReferenceTypeIds.HasComponent,
                            IncludeSubtypes = true,
                            TargetName = new QualifiedName(BrowseNames.CurrentTime)
                        }
                    ]
                }
            };
            m_translate = Enumerable.Repeat(translatePath, m_nodes).ToArray();

            // call: --nodes calls of the reference server's Methods_Void (no arguments).
            ushort referenceNamespace = (ushort)m_sessions[0].NamespaceUris.GetIndex(
                "http://opcfoundation.org/Quickstarts/ReferenceServer");
            var call = new CallMethodRequest
            {
                ObjectId = new NodeId("Methods", referenceNamespace),
                MethodId = new NodeId("Methods_Void", referenceNamespace)
            };
            m_call = Enumerable.Repeat(call, m_nodes).ToArray();
            Console.WriteLine(FormattableString.Invariant(
                $"{m_kind}: {nodes.Count} nodes/request, inflight {m_inflight}/session"));
            if (m_kind is "churn" or "subchurn")
            {
                CreateChurnItems();
            }
            // subchurn creates its own subscriptions; more of them would only use up the quota.
            return m_kind == "churn" ? CreateChurnSubscriptionsAsync() : Task.CompletedTask;
        }

        /// <summary>
        /// churn: one subscription per session whose monitored items are created and deleted
        /// again by every operation (one operation = CreateMonitoredItems + DeleteMonitoredItems).
        /// </summary>
        private async Task CreateChurnSubscriptionsAsync()
        {
            foreach (ISession session in m_sessions)
            {
                CreateSubscriptionResponse response = await session.CreateSubscriptionAsync(
                    null, 1000, 600, 10, 0, true, 0, CancellationToken.None).ConfigureAwait(false);
                m_churnSubscriptions[session] = response.SubscriptionId;
            }
        }

        private void CreateChurnItems()
        {
            m_churnItems = (m_read.ToArray() ?? []).Select((r, i) => new MonitoredItemCreateRequest
            {
                ItemToMonitor = r,
                MonitoringMode = MonitoringMode.Reporting,
                RequestedParameters = new MonitoringParameters
                {
                    ClientHandle = (uint)i,
                    SamplingInterval = 1000,
                    QueueSize = 1,
                    DiscardOldest = true
                }
            }).ToArray();
        }

        private async Task ChurnAsync(ISession session, CancellationToken ct)
        {
            uint subscriptionId = m_churnSubscriptions[session];
            CreateMonitoredItemsResponse created = await session.CreateMonitoredItemsAsync(
                null, subscriptionId, TimestampsToReturn.Both, m_churnItems, ct).ConfigureAwait(false);
            MonitoredItemCreateResult[] createResults = created.Results.ToArray() ?? [];
            // delete what was created even when part of the batch failed, then count the pair
            // only when every create and every delete succeeded.
            uint[] ids = createResults
                .Where(r => StatusCode.IsGood(r.StatusCode))
                .Select(r => r.MonitoredItemId)
                .ToArray();
            StatusCode failure = createResults.Length != m_churnItems.Count
                ? StatusCodes.BadUnexpectedError
                : createResults.Select(r => r.StatusCode).FirstOrDefault(s => !StatusCode.IsGood(s));
            if (ids.Length > 0)
            {
                DeleteMonitoredItemsResponse deleted = await session.DeleteMonitoredItemsAsync(
                    null, subscriptionId, ids, ct).ConfigureAwait(false);
                StatusCode[] deleteResults = deleted.Results.ToArray() ?? [];
                if (StatusCode.IsGood(failure))
                {
                    failure = deleteResults.Length != ids.Length
                        ? StatusCodes.BadUnexpectedError
                        : deleteResults.FirstOrDefault(s => !StatusCode.IsGood(s));
                }
            }
            if (!StatusCode.IsGood(failure))
            {
                throw new ServiceResultException(failure, "churn: a CreateMonitoredItems or DeleteMonitoredItems operation failed");
            }
        }

        /// <summary>
        /// subchurn: one operation creates a subscription with its monitored items and deletes it.
        /// It only counts when every item was created and the subscription was deleted.
        /// </summary>
        private async Task SubscriptionChurnAsync(ISession session, CancellationToken ct)
        {
            CreateSubscriptionResponse subscription = await session.CreateSubscriptionAsync(
                null, 1000, 600, 10, 0, true, 0, ct).ConfigureAwait(false);
            StatusCode failure;
            try
            {
                CreateMonitoredItemsResponse created = await session.CreateMonitoredItemsAsync(
                    null, subscription.SubscriptionId, TimestampsToReturn.Both, m_churnItems, ct).ConfigureAwait(false);
                MonitoredItemCreateResult[] createResults = created.Results.ToArray() ?? [];
                failure = createResults.Length != m_churnItems.Count
                    ? StatusCodes.BadUnexpectedError
                    : createResults.Select(r => r.StatusCode).FirstOrDefault(s => !StatusCode.IsGood(s));
            }
            catch
            {
                try
                {
                    await DeleteChurnSubscriptionAsync(session, subscription.SubscriptionId).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                    // the error of the create is the one to report
                }
                throw;
            }

            StatusCode deleted = await DeleteChurnSubscriptionAsync(session, subscription.SubscriptionId)
                .ConfigureAwait(false);
            if (StatusCode.IsGood(failure))
            {
                failure = deleted;
            }
            if (!StatusCode.IsGood(failure))
            {
                throw new ServiceResultException(
                    failure, "subchurn: a CreateMonitoredItems or DeleteSubscriptions operation failed");
            }
        }

        /// <summary>
        /// Deletes a subscription within a time limit of its own, so that it does not stay
        /// behind when the workload is cancelled.
        /// </summary>
        private static async Task<StatusCode> DeleteChurnSubscriptionAsync(ISession session, uint subscriptionId)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                DeleteSubscriptionsResponse deleted = await session.DeleteSubscriptionsAsync(
                    null, new uint[] { subscriptionId }, timeout.Token).ConfigureAwait(false);
                return deleted.Results.Count == 1 ? deleted.Results[0] : StatusCodes.BadUnexpectedError;
            }
            catch (OperationCanceledException ex)
            {
                throw new ServiceResultException(StatusCodes.BadTimeout, "subchurn: DeleteSubscriptions timed out", ex);
            }
        }

        public override async Task RunAsync(CancellationToken ct)
        {
            var tasks = new List<Task>();
            foreach (ISession session in m_sessions)
            {
                for (int i = 0; i < m_inflight; i++)
                {
                    tasks.Add(Task.Run(() => LoopAsync(session, ct), CancellationToken.None));
                }
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        public override void ResetStats()
        {
            Interlocked.Increment(ref m_epoch);
            m_latency.Clear();
            Interlocked.Exchange(ref m_requests, 0);
            Interlocked.Exchange(ref m_errors, 0);
        }

        public override string Report(double seconds)
        {
            long requests = Interlocked.Read(ref m_requests);
            int valuesPerRequest = m_kind == "browse" ? 1 : m_nodes;
            return FormattableString.Invariant(
                $"req/s={requests / seconds:F0} values/s={requests * valuesPerRequest / seconds:F0} ") +
                FormattableString.Invariant($"errors={Interlocked.Read(ref m_errors)} latency {m_latency.Percentiles()}");
        }

        private async Task LoopAsync(ISession session, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                long start = Stopwatch.GetTimestamp();
                int epoch = Volatile.Read(ref m_epoch);
                bool succeeded = true;
                try
                {
                    switch (m_kind)
                    {
                        case "write":
                            WriteResponse written = await session.WriteAsync(null, m_write, ct).ConfigureAwait(false);
                            foreach (StatusCode result in written.Results)
                            {
                                if (!CheckOperation(result))
                                {
                                    succeeded = false;
                                    break;
                                }
                            }
                            break;
                        case "churn":
                            await ChurnAsync(session, ct).ConfigureAwait(false);
                            break;
                        case "subchurn":
                            await SubscriptionChurnAsync(session, ct).ConfigureAwait(false);
                            break;
                        case "browse":
                            await session.BrowseAsync(null, null, 0, m_browse, ct).ConfigureAwait(false);
                            break;
                        case "translate":
                            TranslateBrowsePathsToNodeIdsResponse translated =
                                await session.TranslateBrowsePathsToNodeIdsAsync(null, m_translate, ct)
                                    .ConfigureAwait(false);
                            foreach (BrowsePathResult result in translated.Results)
                            {
                                if (!CheckOperation(result.StatusCode))
                                {
                                    succeeded = false;
                                    break;
                                }
                            }
                            break;
                        case "call":
                            CallResponse called = await session.CallAsync(null, m_call, ct)
                                .ConfigureAwait(false);
                            foreach (CallMethodResult result in called.Results)
                            {
                                if (!CheckOperation(result.StatusCode))
                                {
                                    succeeded = false;
                                    break;
                                }
                            }
                            break;
                        default:
                            ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Both, m_read, ct)
                                .ConfigureAwait(false);
                            foreach (DataValue result in read.Results)
                            {
                                if (!CheckOperation(result.StatusCode))
                                {
                                    succeeded = false;
                                    break;
                                }
                            }
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ComplexTypeDeliveryException ex) when (ct.IsCancellationRequested &&
                    ex.InnerException is OperationCanceledException)
                {
                    // The measurement ended between receipt and local delivery. Do not count that request.
                    return;
                }
                catch (ServiceResultException) when (ct.IsCancellationRequested)
                {
                    // the channel ends a cancelled request with BadRequestInterrupted;
                    // these are the requests in flight when the workload stops
                    return;
                }
                catch (ServiceResultException ex)
                {
                    if (Interlocked.Increment(ref m_errors) < 5)
                    {
                        Console.WriteLine("error: " + ex.Message);
                    }
                    continue;
                }
                // a request with a rejected operation is an error, not throughput
                if (succeeded && epoch == Volatile.Read(ref m_epoch))
                {
                    m_latency.Record(Stopwatch.GetTimestamp() - start);
                    Interlocked.Increment(ref m_requests);
                }
            }
        }

        /// <summary>
        /// Counts a request whose operations failed as an error, so a scenario that only
        /// returns bad operation results cannot pass for throughput.
        /// </summary>
        private bool CheckOperation(StatusCode result)
        {
            if (StatusCode.IsBad(result))
            {
                if (Interlocked.Increment(ref m_errors) < 5)
                {
                    Console.WriteLine("error: operation " + result);
                }
                return false;
            }
            return true;
        }

        private readonly string m_kind;
        private readonly ISession[] m_sessions;
        private readonly int m_nodes;
        private readonly int m_inflight;
        private ArrayOf<BrowsePath> m_translate;
        private ArrayOf<CallMethodRequest> m_call;
        private readonly LatencyRecorder m_latency = new();
        private int m_epoch;
        private long m_requests;
        private long m_errors;
        private ArrayOf<ReadValueId> m_read;
        private ArrayOf<WriteValue> m_write;
        private ArrayOf<BrowseDescription> m_browse;
        private readonly Dictionary<ISession, uint> m_churnSubscriptions = [];
        private ArrayOf<MonitoredItemCreateRequest> m_churnItems;
    }

    /// <summary>
    /// Data-change subscriptions on every session and one writer changing the monitored values.
    /// The written value is a counter, so each notification maps back to the time of its write.
    /// </summary>
    internal sealed class SubscribeWorkload : Workload
    {
        public SubscribeWorkload(
            ISession[] sessions,
            ISession[] writers,
            int nodes,
            int subscriptions,
            int publishingInterval,
            int writeInterval,
            bool itemCallback,
            int writeNodes,
            bool allTypes,
            int writeBatch)
        {
            m_sessions = sessions;
            m_writers = writers;
            m_nodes = nodes;
            m_subscriptions = subscriptions;
            m_publishingInterval = publishingInterval;
            m_writeInterval = writeInterval;
            m_itemCallback = itemCallback;
            m_writeNodes = writeNodes;
            m_allTypes = allTypes;
            m_writeBatch = writeBatch;
        }

        public override double Operations => m_final.Notifications;

        public override string OperationName => "notification";

        public override (double Count, string Name)? Secondary => (m_final.Values, "written value");

        /// <summary>
        /// Values per Write request: all written nodes, or slices of <c>--write-batch</c>.
        /// </summary>
        private int BatchSize => m_writeBatch > 0 ? Math.Min(m_writeBatch, WrittenNodes) : WrittenNodes;

        /// <summary>
        /// The number of monitored nodes the writer changes: all of them, or the first
        /// <c>--write-nodes</c> (a large subscription in which few items change).
        /// </summary>
        private int WrittenNodes => m_writeNodes > 0 ? Math.Min(m_writeNodes, m_nodeIds.Count) : m_nodeIds.Count;

        public override async Task SetupAsync()
        {
            if (m_allTypes)
            {
                // the mixed Int16..UInt64 node set of the Sessions LoadTest
                m_nodeTypes = [];
                foreach ((Type type, ExpandedNodeId[] ids) in CommonTestWorkers.NodeIdTestSetStaticMassNumeric)
                {
                    foreach (ExpandedNodeId id in ids)
                    {
                        if (m_nodeTypes.Count < m_nodes)
                        {
                            m_nodeTypes.Add(type);
                        }
                    }
                }
                m_nodeIds = Program.GetNodes(m_sessions[0], m_nodes).ToArray();
            }
            else
            {
                m_nodeIds = Program.GetNodes(m_sessions[0], m_nodes, typeof(int)).ToArray();
            }
            var setupTime = Stopwatch.StartNew();
            await Parallel.ForEachAsync(
                m_sessions,
                new ParallelOptions { MaxDegreeOfParallelism = 16 },
                async (session, ct) =>
                {
                    for (int i = 0; i < m_subscriptions; i++)
                    {
                        await CreateSubscriptionAsync(session, ct).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
            Console.WriteLine(FormattableString.Invariant(
                $"sub: {m_sessions.Length} sessions x {m_subscriptions} subs x {m_nodeIds.Count} items, ") +
                FormattableString.Invariant(
                $"pub {m_publishingInterval} ms, {m_writers.Length} writer(s) x {BatchSize} of {WrittenNodes} items ") +
                FormattableString.Invariant(
                $"{(m_writeInterval > 0 ? $"every {m_writeInterval} ms" : "closed loop")}; setup {setupTime.ElapsedMilliseconds} ms"));
        }

        public override async Task RunAsync(CancellationToken ct)
        {
            var tasks = new List<Task>();
            for (int i = 0; i < m_writers.Length; i++)
            {
                ISession writer = m_writers[i];
                // writers start on different slices when they write batches
                int first = i * BatchSize % WrittenNodes;
                tasks.Add(Task.Run(() => WriteLoopAsync(writer, first, ct), CancellationToken.None));
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        private async Task WriteLoopAsync(ISession writer, int first, CancellationToken ct)
        {
            using PeriodicTimer? timer = m_writeInterval > 0
                ? new PeriodicTimer(TimeSpan.FromMilliseconds(m_writeInterval))
                : null;
            int batch = BatchSize;
            while (timer == null ? !ct.IsCancellationRequested : await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                int counter = Interlocked.Increment(ref m_counter);
                var values = new WriteValue[batch];
                for (int i = 0; i < values.Length; i++)
                {
                    int index = (first + i) % WrittenNodes;
                    values[i] = new WriteValue
                    {
                        NodeId = m_nodeIds[index],
                        AttributeId = Attributes.Value,
                        Value = new DataValue(ToVariant(index, counter))
                    };
                }
                first = (first + batch) % WrittenNodes;
                long start = Stopwatch.GetTimestamp();
                Volatile.Write(ref m_writeTicks[counter & 0xFFFF], start);
                WriteResponse response;
                try
                {
                    response = await writer.WriteAsync(null, values, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ServiceResultException) when (ct.IsCancellationRequested)
                {
                    // a write in flight when the workload stops (BadRequestInterrupted)
                    return;
                }
                catch (ServiceResultException ex)
                {
                    if (Interlocked.Increment(ref m_writeErrors) < 5)
                    {
                        Console.WriteLine("write error: " + ex.Message);
                    }
                    continue;
                }
                m_writeLatency.Record(Stopwatch.GetTimestamp() - start);
                // only values the server accepted change and notify
                int written = 0;
                StatusCode rejected = StatusCodes.BadUnexpectedError;
                for (int i = 0; i < response.Results.Count; i++)
                {
                    if (StatusCode.IsGood(response.Results[i]))
                    {
                        written++;
                    }
                    else
                    {
                        rejected = response.Results[i];
                    }
                }
                if (written < batch && Interlocked.Increment(ref m_writeErrors) < 5)
                {
                    Console.WriteLine(FormattableString.Invariant(
                        $"write error: {batch - written} of {batch} values rejected ({rejected})"));
                }
                Interlocked.Increment(ref m_writes);
                Interlocked.Add(ref m_writtenValues, written);
            }
        }

        /// <summary>
        /// The counter as the node's type; 16-bit types wrap, Int32 nodes carry the full
        /// counter for the latency measurement.
        /// </summary>
        private Variant ToVariant(int index, int counter)
        {
            if (m_nodeTypes == null)
            {
                return new Variant(counter);
            }
            Type type = m_nodeTypes[index];
            return type == typeof(short) ? new Variant((short)(counter & 0x7FFF))
                : type == typeof(ushort) ? new Variant((ushort)(counter & 0x7FFF))
                : type == typeof(int) ? new Variant(counter)
                : type == typeof(uint) ? new Variant((uint)counter)
                : type == typeof(long) ? new Variant((long)counter)
                : new Variant((ulong)counter);
        }

        public override void ResetStats()
        {
            m_latency.Clear();
            m_writeLatency.Clear();
            Interlocked.Exchange(ref m_notifications, 0);
            Interlocked.Exchange(ref m_writes, 0);
            Interlocked.Exchange(ref m_writtenValues, 0);
            Interlocked.Exchange(ref m_writeErrors, 0);
        }

        public override void OnServerReport(string report)
        {
            // closed-loop writers keep going: report the counts at the end of the server window
            m_final = (
                Interlocked.Read(ref m_notifications),
                Interlocked.Read(ref m_writes),
                Interlocked.Read(ref m_writtenValues),
                Interlocked.Read(ref m_writeErrors));
        }

        public override string Report(double seconds)
        {
            (long notifications, long writes, long written, long writeErrors) = m_final;
            string delivery = DeliveryReport.Format(notifications, written, m_sessions.Length, m_subscriptions);
            return FormattableString.Invariant(
                $"notif/s={notifications / seconds:F0} {delivery} ") +
                FormattableString.Invariant(
                $"writes/s={writes / seconds:F0} values/s={written / seconds:F0} ") +
                FormattableString.Invariant(
                $"writeErrors={writeErrors} write latency {m_writeLatency.Percentiles()} ") +
                FormattableString.Invariant($"write->notify latency {m_latency.Percentiles()}");
        }

        private async Task CreateSubscriptionAsync(ISession session, CancellationToken ct)
        {
            if (session is ManagedSession managed)
            {
                await CreateManagedSubscriptionAsync(managed, ct).ConfigureAwait(false);
                return;
            }
#pragma warning disable CA2000 // ownership transfers to the session in AddSubscription; disposed below on failure before that
            var subscription = new Subscription(session.MessageContext.Telemetry)
            {
                PublishingInterval = m_publishingInterval,
                KeepAliveCount = 10,
                LifetimeCount = 100,
                PublishingEnabled = true,
                Priority = 255
            };
#pragma warning restore CA2000
            if (!m_itemCallback)
            {
                subscription.NotificationMessageHandler = new ClassicMessageHandler(OnDataChange, null);
            }
            try
            {
                foreach (NodeId nodeId in m_nodeIds)
                {
                    var item = new MonitoredItem(subscription.DefaultItem)
                    {
                        StartNodeId = nodeId,
                        AttributeId = Attributes.Value,
                        MonitoringMode = MonitoringMode.Reporting,
                        SamplingInterval = 0,
                        QueueSize = (uint)Program.ArgInt("queue-size", 1),
                        Filter = CreateAggregateFilter()
                    };
                    if (m_itemCallback)
                    {
                        item.Notification += OnItemNotification;
                    }
                    subscription.AddItem(item);
                }
                // the session owns and disposes the subscription from here on
                session.AddSubscription(subscription);
            }
            catch
            {
                subscription.Dispose();
                throw;
            }
            await subscription.CreateAsync(ct).ConfigureAwait(false);
        }

        private void OnDataChange(ArrayOf<V2.DataValueChange> changes)
        {
            long now = Stopwatch.GetTimestamp();
            int count = 0;
            foreach (V2.DataValueChange item in changes)
            {
                RecordValue(now, item.Value);
                count++;
            }
            Interlocked.Add(ref m_notifications, count);
        }

        private void OnItemNotification(MonitoredItem monitoredItem, MonitoredItemNotificationEventArgs e)
        {
            if (e.NotificationValue is MonitoredItemNotification item)
            {
                RecordValue(Stopwatch.GetTimestamp(), item.Value);
                Interlocked.Increment(ref m_notifications);
            }
        }

        private void RecordValue(long now, DataValue value)
        {
            if (value.WrappedValue.TryGetValue(out int counter) && counter > 0)
            {
                long written = Volatile.Read(ref m_writeTicks[counter & 0xFFFF]);
                if (written != 0)
                {
                    m_latency.Record(now - written);
                }
            }
        }

        private async Task CreateManagedSubscriptionAsync(ManagedSession session, CancellationToken ct)
        {
            var setup = new SubscriptionSetup();
            V2.ISubscription subscription = session.AddSubscription(
                new NotificationHandler(this, setup),
                new V2.SubscriptionOptions
                {
                    PublishingInterval = TimeSpan.FromMilliseconds(m_publishingInterval),
                    PublishingEnabled = true,
                    KeepAliveCount = 10,
                    LifetimeCount = 100
                });
            for (int i = 0; i < m_nodeIds.Count; i++)
            {
                if (!subscription.TryAddMonitoredItem(
                    i.ToString(CultureInfo.InvariantCulture),
                    new V2.MonitoredItems.MonitoredItemOptions
                    {
                        StartNodeId = m_nodeIds[i],
                        AttributeId = Attributes.Value,
                        MonitoringMode = MonitoringMode.Reporting,
                        SamplingInterval = TimeSpan.Zero,
                        QueueSize = (uint)Program.ArgInt("queue-size", 1),
                        Filter = CreateAggregateFilter()
                    },
                    out _))
                {
                    throw new InvalidOperationException(
                        $"Could not add monitored item '{m_nodeIds[i]}' during subscription setup.");
                }
            }
            await setup.WaitForReadyAsync(subscription, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// The AggregateFilter of the monitored items (--aggregate), or null for plain data changes.
        /// </summary>
        private static AggregateFilter? CreateAggregateFilter()
        {
            string aggregate = Program.Arg("aggregate", string.Empty);
            if (aggregate.Length == 0)
            {
                return null;
            }
            return new AggregateFilter
            {
                AggregateType = aggregate switch
                {
                    "Average" => ObjectIds.AggregateFunction_Average,
                    "Interpolative" => ObjectIds.AggregateFunction_Interpolative,
                    "Minimum" => ObjectIds.AggregateFunction_Minimum,
                    "Maximum" => ObjectIds.AggregateFunction_Maximum,
                    "TimeAverage" => ObjectIds.AggregateFunction_TimeAverage,
                    "Count" => ObjectIds.AggregateFunction_Count,
                    _ => throw new ArgumentException("Unknown aggregate: " + aggregate)
                },
                StartTime = DateTime.UtcNow,
                ProcessingInterval = Program.ArgInt("aggregate-interval", 1000),
                AggregateConfiguration = new AggregateConfiguration { UseServerCapabilitiesDefaults = true }
            };
        }

        /// <summary>
        /// V2 engine handler; data changes are counted like the classic fast callback.
        /// </summary>
        private sealed class NotificationHandler : V2.ISubscriptionNotificationHandler
        {
            public NotificationHandler(SubscribeWorkload owner, SubscriptionSetup setup)
            {
                m_owner = owner;
                m_setup = setup;
            }

            public ValueTask OnDataChangeNotificationAsync(
                V2.ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                ReadOnlyMemory<V2.DataValueChange> notification,
                V2.PublishState publishStateMask,
                IReadOnlyList<string> stringTable)
            {
                long now = Stopwatch.GetTimestamp();
                foreach (V2.DataValueChange change in notification.Span)
                {
                    m_owner.RecordValue(now, change.Value);
                }
                Interlocked.Add(ref m_owner.m_notifications, notification.Length);
                return ValueTask.CompletedTask;
            }

            public ValueTask OnEventDataNotificationAsync(
                V2.ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                ReadOnlyMemory<V2.EventNotification> notification,
                V2.PublishState publishStateMask,
                IReadOnlyList<string> stringTable)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask OnKeepAliveNotificationAsync(
                V2.ISubscription subscription,
                uint sequenceNumber,
                DateTime publishTime,
                V2.PublishState publishStateMask)
            {
                return ValueTask.CompletedTask;
            }

            public ValueTask OnSubscriptionStateChangedAsync(
                V2.ISubscription subscription,
                V2.SubscriptionState state,
                V2.PublishState publishStateMask,
                CancellationToken ct = default)
            {
                m_setup.OnStateChanged(state);
                return ValueTask.CompletedTask;
            }

            private readonly SubscribeWorkload m_owner;
            private readonly SubscriptionSetup m_setup;
        }

        private readonly ISession[] m_sessions;
        private readonly int m_nodes;
        private readonly int m_subscriptions;
        private readonly int m_publishingInterval;
        private readonly int m_writeInterval;
        private readonly bool m_itemCallback;
        private readonly long[] m_writeTicks = new long[1 << 16];
        private readonly LatencyRecorder m_latency = new();
        private long m_notifications;
        private long m_writes;
        private int m_counter;
        private ArrayOf<NodeId> m_nodeIds;
        private List<Type>? m_nodeTypes;
        private readonly int m_writeNodes;
        private readonly ISession[] m_writers;
        private readonly bool m_allTypes;
        private readonly int m_writeBatch;
        private readonly LatencyRecorder m_writeLatency = new();
        private long m_writtenValues;
        private long m_writeErrors;
        private (long Notifications, long Writes, long Values, long WriteErrors) m_final;
    }
}
