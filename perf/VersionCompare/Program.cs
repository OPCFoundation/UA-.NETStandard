// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

// Cross-version workload: the same reference server and client workload, compiled against
// one stack version per build (see VersionCompare.csproj and README.md).
//
//   VersionCompare server --port <p> --pki <dir>
//       Starts the Quickstarts ReferenceServer of the build and reads commands from stdin:
//       mark | report | quit. Prints READY <url> <startupMs> <workingSetBytes>.
//
//   VersionCompare run --scenario <s> [options]
//       Starts the server child, drives the workload from this process (the measured client)
//       and prints one RESULT line (also appended as JSON to --out).
//
// Only the public API that 1.5.378 and every 2.0.x release share is used; the few
// differences are behind UA15.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Configuration;
using Opc.Ua.Server;
using Quickstarts.ReferenceServer;
using ISession = Opc.Ua.Client.ISession;
using Subscription = Opc.Ua.Client.Subscription;
using MonitoredItem = Opc.Ua.Client.MonitoredItem;

namespace Opc.Ua.Perf.VersionCompare
{
    public static class Program
    {
        public const string ReferenceNamespace = "http://opcfoundation.org/Quickstarts/ReferenceServer";
        private static readonly Dictionary<string, string> s_args = new(StringComparer.OrdinalIgnoreCase);

        public static async Task<int> Main(string[] args)
        {
            for (int i = 1; i < args.Length; i++)
            {
                if (args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    string key = args[i].Substring(2);
                    string value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                        ? args[++i]
                        : "1";
                    s_args[key] = value;
                }
            }
            string mode = args.Length > 0 ? args[0] : "run";
            try
            {
                return mode switch
                {
                    "server" => await ServerHost.RunAsync().ConfigureAwait(false),
                    "run" => await ClientRunner.RunAsync().ConfigureAwait(false),
                    "version" => PrintVersion(),
                    _ => throw new ArgumentException("mode must be server, run or version")
                };
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR " + ex);
                for (Exception inner = ex.InnerException; inner != null; inner = inner.InnerException)
                {
                    Console.WriteLine("INNER " + inner);
                }
                return 2;
            }
        }

        public static string StackVersion()
        {
            Assembly assembly = typeof(ReadValueId).Assembly;
            string informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return informational ?? assembly.GetName().Version?.ToString() ?? "?";
        }

        private static int PrintVersion()
        {
            Console.WriteLine(StackVersion());
            return 0;
        }

        public static string Arg(string name, string fallback)
        {
            return s_args.TryGetValue(name, out string value) ? value : fallback;
        }

        public static int ArgInt(string name, int fallback)
        {
            return s_args.TryGetValue(name, out string value)
                ? int.Parse(value, CultureInfo.InvariantCulture)
                : fallback;
        }

        public static ITelemetryContext CreateTelemetry()
        {
            return DefaultTelemetry.Create(builder => builder.SetMinimumLevel(LogLevel.Critical));
        }

        public static NodeId MassNode(ushort ns, int i)
        {
            return new NodeId("Scalar_Static_Mass_Int32_Int32_" + i.ToString("D2", CultureInfo.InvariantCulture), ns);
        }

        /// <summary>
        /// One RSA application certificate in every version: the 2.0 default set adds four ECC
        /// certificates, which would only measure certificate creation at startup.
        /// </summary>
#if UA15
        public static CertificateIdentifierCollection Certificates(string subject, string pki)
        {
            return new CertificateIdentifierCollection { RsaCertificate(subject, pki) };
        }
#else
        public static ArrayOf<CertificateIdentifier> Certificates(string subject, string pki)
        {
            return new CertificateIdentifier[] { RsaCertificate(subject, pki) };
        }
#endif

        private static CertificateIdentifier RsaCertificate(string subject, string pki)
        {
            return new CertificateIdentifier
            {
                StoreType = CertificateStoreType.Directory,
                StorePath = Path.Combine(pki, "own"),
                SubjectName = subject,
                CertificateType = ObjectTypeIds.RsaSha256ApplicationCertificateType
            };
        }
    }

    /// <summary>
    /// Process-wide counters, the same in both processes.
    /// </summary>
    public readonly struct ProcessStats
    {
        public long Timestamp { get; init; }
        public TimeSpan Cpu { get; init; }
        public long Allocated { get; init; }
        public int Gen0 { get; init; }
        public int Gen1 { get; init; }
        public int Gen2 { get; init; }
        public TimeSpan Pause { get; init; }
        public long WorkingSet { get; init; }
        public long PrivateBytes { get; init; }
        public long HeapBytes { get; init; }
        public int Threads { get; init; }

        public static ProcessStats Capture()
        {
            using var process = Process.GetCurrentProcess();
            return new ProcessStats
            {
                Timestamp = Stopwatch.GetTimestamp(),
                Cpu = process.TotalProcessorTime,
                Allocated = GC.GetTotalAllocatedBytes(false),
                Gen0 = GC.CollectionCount(0),
                Gen1 = GC.CollectionCount(1),
                Gen2 = GC.CollectionCount(2),
                Pause = GC.GetTotalPauseDuration(),
                WorkingSet = process.WorkingSet64,
                PrivateBytes = process.PrivateMemorySize64,
                HeapBytes = GC.GetGCMemoryInfo().HeapSizeBytes,
                Threads = process.Threads.Count
            };
        }

        public static string Delta(ProcessStats a, ProcessStats b)
        {
            double seconds = (b.Timestamp - a.Timestamp) / (double)Stopwatch.Frequency;
            return string.Create(CultureInfo.InvariantCulture,
                $"seconds={seconds:F3} cpuMs={(b.Cpu - a.Cpu).TotalMilliseconds:F1} alloc={b.Allocated - a.Allocated} " +
                $"gen0={b.Gen0 - a.Gen0} gen1={b.Gen1 - a.Gen1} gen2={b.Gen2 - a.Gen2} " +
                $"pauseMs={(b.Pause - a.Pause).TotalMilliseconds:F1} ws={b.WorkingSet} private={b.PrivateBytes} " +
                $"heap={b.HeapBytes} threads={b.Threads}");
        }
    }

    /// <summary>
    /// The server child: the Quickstarts ReferenceServer of the build.
    /// </summary>
    public static class ServerHost
    {
        public static async Task<int> RunAsync()
        {
            int port = Program.ArgInt("port", 62600);
            string pki = Program.Arg("pki", Path.Combine(Path.GetTempPath(), "uavc-server"));
            string url = string.Create(CultureInfo.InvariantCulture, $"opc.tcp://localhost:{port}/VersionCompare");
            ITelemetryContext telemetry = Program.CreateTelemetry();
            var application = new ApplicationInstance(telemetry)
            {
                ApplicationName = "VersionCompareServer",
                ApplicationType = ApplicationType.Server
            };
            ApplicationConfiguration config = await application
                .Build("urn:localhost:UA:VersionCompareServer", "uri:opcfoundation.org:VersionCompareServer")
                .SetMaxByteStringLength(4 * 1024 * 1024)
                .SetMaxArrayLength(1024 * 1024)
                .SetMaxMessageSize(16 * 1024 * 1024)
                .AsServer([url])
                .AddUnsecurePolicyNone()
                .AddSignAndEncryptPolicies()
                .SetDiagnosticsEnabled(false)
                .SetShutdownDelay(0)
                .AddSecurityConfiguration(
                    Program.Certificates("CN=VersionCompareServer, O=OPC Foundation, DC=localhost", pki), pki)
                .SetAutoAcceptUntrustedCertificates(true)
                .CreateAsync()
                .ConfigureAwait(false);
            config.ServerConfiguration.MaxSessionCount = 500;
            config.ServerConfiguration.MaxSubscriptionCount = 20000;
            config.ServerConfiguration.MaxRequestThreadCount = 200;
            config.ServerConfiguration.MinRequestThreadCount = 50;
            config.ServerConfiguration.MaxQueuedRequestCount = 2000;
            if (!await application.CheckApplicationInstanceCertificatesAsync(true).ConfigureAwait(false))
            {
                Console.WriteLine("ERROR certificate");
                return 1;
            }

#if UA15
            var server = new ReferenceServer();
#else
            var server = new ReferenceServer(telemetry);
#endif
            // 2.0.x only: the connection rate limiter (500/s) would turn the connect scenario
            // into a rejection count, and every workload session comes from one client
            // process, which resource isolation would treat as one owner with half the queue.
            SetIfPresent(server, "RateLimitOptions", "ConnectionRateLimitEnabled", false);
            SetIfPresent(server, "ResourceIsolationOptions", "DefaultOwnerShare", 1.0);
            await application.StartAsync(server).ConfigureAwait(false);

            double startupMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
            ProcessStats ready = ProcessStats.Capture();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"READY {url} {startupMs:F0} {ready.WorkingSet} {ready.PrivateBytes} {Program.StackVersion()}"));
            Console.Out.Flush();

            ProcessStats mark = ready;
            string line;
            while ((line = await Task.Factory.StartNew(
                Console.In.ReadLine,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).ConfigureAwait(false)) != null)
            {
                line = line.Trim();
                if (line == "mark")
                {
                    mark = ProcessStats.Capture();
                    Console.WriteLine("MARKED");
                }
                else if (line == "report")
                {
                    Console.WriteLine("REPORT " + ProcessStats.Delta(mark, ProcessStats.Capture()));
                }
                else if (line == "quit")
                {
                    break;
                }
                Console.Out.Flush();
            }
            await application.StopAsync().ConfigureAwait(false);
            return 0;
        }

        private static void SetIfPresent(object target, string optionsProperty, string property, object value)
        {
            object options = target.GetType().GetProperty(optionsProperty)?.GetValue(target);
            options?.GetType().GetProperty(property)?.SetValue(options, value);
        }
    }

    /// <summary>
    /// Fixed log-linear latency histogram (about 2 % resolution, 1 µs to 100 s).
    /// </summary>
    public sealed class Histogram
    {
        private const double Scale = 50;
        private readonly long[] m_counts = new long[1000];

        public void Record(long ticks)
        {
            double us = Math.Max(1.0, ticks * 1_000_000.0 / Stopwatch.Frequency);
            int bucket = Math.Min(m_counts.Length - 1, (int)(Math.Log(us) * Scale));
            Interlocked.Increment(ref m_counts[bucket]);
        }

        public double PercentileMs(double p)
        {
            long total = m_counts.Sum();
            if (total == 0)
            {
                return 0;
            }
            long target = (long)Math.Ceiling(total * p);
            long seen = 0;
            for (int i = 0; i < m_counts.Length; i++)
            {
                seen += m_counts[i];
                if (seen >= target)
                {
                    return Math.Exp((i + 0.5) / Scale) / 1000.0;
                }
            }
            return 0;
        }
    }

    public static class ClientRunner
    {
        private static volatile bool s_measuring;
        private static volatile bool s_stop;
        private static long s_ops;
        private static long s_errors;
        private static long s_writes;
        private static readonly Histogram s_latency = new();

        public static async Task<int> RunAsync()
        {
            string scenario = Program.Arg("scenario", "read");
            string security = Program.Arg("security", "none");
            int sessionCount = Program.ArgInt("sessions", 20);
            int nodes = Program.ArgInt("nodes", 100);
            int workers = Program.ArgInt("workers", 8);
            int warmup = Program.ArgInt("warmup", 5);
            int duration = Program.ArgInt("duration", 10);
            int port = Program.ArgInt("port", 62600);
            string label = Program.Arg("label", Program.StackVersion());
            string pkiBase = Program.Arg("pki", Path.Combine(Path.GetTempPath(), "uavc"));
            string clientAffinity = Program.Arg("client-affinity", null);
            if (clientAffinity != null)
            {
                using var self = Process.GetCurrentProcess();
                self.ProcessorAffinity = (IntPtr)long.Parse(clientAffinity, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }

            using Process server = StartServer(port, Path.Combine(pkiBase, "server"));
            string ready = await ReadUntilAsync(server, "READY ").ConfigureAwait(false);
            string[] readyParts = ready.Split(' ');
            string url = readyParts[1];
            string serverStartupMs = readyParts[2];
            string serverReadyWs = readyParts[3];
            string serverReadyPrivate = readyParts[4];

            ITelemetryContext telemetry = Program.CreateTelemetry();
            var application = new ApplicationInstance(telemetry)
            {
                ApplicationName = "VersionCompareClient",
                ApplicationType = ApplicationType.Client
            };
            string clientPki = Path.Combine(pkiBase, "client");
            ApplicationConfiguration config = await application
                .Build("urn:localhost:UA:VersionCompareClient", "uri:opcfoundation.org:VersionCompareClient")
                .SetMaxByteStringLength(4 * 1024 * 1024)
                .SetMaxArrayLength(1024 * 1024)
                .SetMaxMessageSize(16 * 1024 * 1024)
                .AsClient()
                .AddSecurityConfiguration(
                    Program.Certificates("CN=VersionCompareClient, O=OPC Foundation, DC=localhost", clientPki), clientPki)
                .SetAutoAcceptUntrustedCertificates(true)
                .CreateAsync()
                .ConfigureAwait(false);
            if (!await application.CheckApplicationInstanceCertificatesAsync(true).ConfigureAwait(false))
            {
                throw new InvalidOperationException("client certificate");
            }

            string policy = security == "none" ? SecurityPolicies.None : SecurityPolicies.Basic256Sha256;
            MessageSecurityMode mode = security == "none" ? MessageSecurityMode.None : MessageSecurityMode.SignAndEncrypt;
            var firstConnect = Stopwatch.StartNew();
            ConfiguredEndpoint endpoint = await SelectEndpointAsync(config, url, policy, mode).ConfigureAwait(false);
            var factory = new DefaultSessionFactory(telemetry);
            ISession first = await CreateSessionAsync(factory, config, endpoint, CancellationToken.None).ConfigureAwait(false);
            double firstConnectMs = firstConnect.Elapsed.TotalMilliseconds;
            ushort ns = (ushort)first.NamespaceUris.GetIndex(Program.ReferenceNamespace);

            // The reference server assigns random values to its simulation variables every
            // second in every version; no scenario reads them.
            WriteResponse disable = await first.WriteAsync(
                null,
                Collections.Writes(new[]
                {
                    new WriteValue
                    {
                        NodeId = new NodeId("Scalar_Simulation_Enabled", ns),
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(false))
                    }
                }),
                CancellationToken.None).ConfigureAwait(false);
            string simulation = StatusCode.IsGood(disable.Results[0]) ? "off" : "on";

            bool connectScenario = scenario.StartsWith("connect", StringComparison.Ordinal);
            var sessions = new ISession[connectScenario ? 0 : sessionCount];
            if (sessions.Length > 0)
            {
                sessions[0] = first;
            }
            for (int i = 1; i < sessions.Length; i++)
            {
                sessions[i] = await CreateSessionAsync(factory, config, endpoint, CancellationToken.None).ConfigureAwait(false);
            }

            var cts = new CancellationTokenSource();
            var tasks = new List<Task>();
            int offeredPerSecond = 0;
            double revisedSampling = -1;
            switch (scenario)
            {
                case "read":
                {
                    var reads = Collections.Reads(Enumerable.Range(0, nodes).Select(i => new ReadValueId
                    {
                        NodeId = Program.MassNode(ns, i % 100),
                        AttributeId = Attributes.Value
                    }).ToArray());
                    ReadResponse check = await sessions[0].ReadAsync(null, 0, TimestampsToReturn.Both, reads, CancellationToken.None).ConfigureAwait(false);
                    for (int i = 0; i < check.Results.Count; i++)
                    {
                        if (StatusCode.IsBad(check.Results[i].StatusCode))
                        {
                            throw new InvalidOperationException("read " + i + " failed: " + check.Results[i].StatusCode);
                        }
                    }
                    foreach (ISession session in sessions)
                    {
                        tasks.Add(Loop(async () =>
                        {
                            ReadResponse r = await session.ReadAsync(null, 0, TimestampsToReturn.Both, reads, cts.Token).ConfigureAwait(false);
                            return StatusCode.IsBad(r.Results[0].StatusCode) ? -1 : 1;
                        }));
                    }
                    break;
                }
                case "write":
                {
                    int counter = 0;
                    foreach (ISession session in sessions)
                    {
                        tasks.Add(Loop(async () =>
                        {
                            int value = Interlocked.Increment(ref counter);
                            WriteResponse r = await session.WriteAsync(null, BuildWrites(ns, nodes, value), cts.Token).ConfigureAwait(false);
                            return StatusCode.IsBad(r.Results[0]) ? -1 : 1;
                        }));
                    }
                    break;
                }
                case "browse":
                {
                    var browse = Collections.Browses(new[]
                    {
                        new BrowseDescription
                        {
                            NodeId = ObjectIds.Server,
                            BrowseDirection = BrowseDirection.Forward,
                            ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                            IncludeSubtypes = true,
                            NodeClassMask = 0,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    });
                    foreach (ISession session in sessions)
                    {
                        tasks.Add(Loop(async () =>
                        {
                            BrowseResponse r = await session.BrowseAsync(null, null, 0, browse, cts.Token).ConfigureAwait(false);
                            return StatusCode.IsBad(r.Results[0].StatusCode) ? -1 : 1;
                        }));
                    }
                    break;
                }
                case "sub":
                {
                    // every session monitors the same --nodes values; --writers extra writer
                    // sessions change all of them every --write-interval ms (0: back to back).
                    // With --sampling 0 the offered rate is sessions x nodes x writers x 1000 /
                    // interval notifications per second; with --sampling > 0 the server samples
                    // each item at that interval, so it is sessions x nodes x 1000 / sampling.
                    int interval = Program.ArgInt("write-interval", 20);
                    int writerCount = Program.ArgInt("writers", 1);
                    int sampling = Program.ArgInt("sampling", 0);
                    if (sampling > 0)
                    {
                        offeredPerSecond = sessionCount * nodes * 1000 / sampling;
                    }
                    else if (interval > 0)
                    {
                        offeredPerSecond = sessionCount * nodes * writerCount * 1000 / interval;
                    }
                    foreach (ISession session in sessions)
                    {
                        revisedSampling = await Subscriptions.CreateAsync(session, ns, nodes, sampling, telemetry).ConfigureAwait(false);
                    }
                    for (int w = 0; w < writerCount; w++)
                    {
                        ISession writer = await CreateSessionAsync(factory, config, endpoint, CancellationToken.None).ConfigureAwait(false);
                        int seed = w * 1_000_000;
                        tasks.Add(Task.Run(async () =>
                        {
                            int value = seed;
                            long next = Stopwatch.GetTimestamp();
                            while (!s_stop)
                            {
                                next += Stopwatch.Frequency * interval / 1000;
                                WriteResponse r = await writer.WriteAsync(null, BuildWrites(ns, nodes, ++value), cts.Token).ConfigureAwait(false);
                                if (StatusCode.IsBad(r.Results[0]))
                                {
                                    Interlocked.Increment(ref s_errors);
                                }
                                else if (s_measuring)
                                {
                                    Interlocked.Increment(ref s_writes);
                                }
                                long wait = next - Stopwatch.GetTimestamp();
                                if (wait > 0)
                                {
                                    await Task.Delay(TimeSpan.FromTicks(wait * TimeSpan.TicksPerSecond / Stopwatch.Frequency)).ConfigureAwait(false);
                                }
                            }
                            await writer.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                        }));
                    }
                    break;
                }
                case "call":
                {
                    // every session owns a subscription with --nodes items and calls the
                    // standard Server.GetMonitoredItems method on it (served by every version
                    // without custom nodes)
                    foreach (ISession session in sessions)
                    {
                        uint subscriptionId = await RawSubscriptionAsync(session).ConfigureAwait(false);
                        await RawCreateItemsAsync(session, subscriptionId, ns, nodes, cts.Token).ConfigureAwait(false);
                        var calls = Collections.Calls(new[]
                        {
                            new CallMethodRequest
                            {
                                ObjectId = ObjectIds.Server,
                                MethodId = MethodIds.Server_GetMonitoredItems,
                                InputArguments = Collections.Variants(new[] { new Variant(subscriptionId) })
                            }
                        });
                        CallResponse check = await session.CallAsync(null, calls, CancellationToken.None).ConfigureAwait(false);
                        if (StatusCode.IsBad(check.Results[0].StatusCode))
                        {
                            throw new InvalidOperationException("call failed: " + check.Results[0].StatusCode);
                        }
                        tasks.Add(Loop(async () =>
                        {
                            CallResponse r = await session.CallAsync(null, calls, cts.Token).ConfigureAwait(false);
                            return StatusCode.IsBad(r.Results[0].StatusCode) ? -1 : 1;
                        }));
                    }
                    break;
                }
                case "monitor":
                {
                    // every session creates --nodes monitored items in one CreateMonitoredItems
                    // request and deletes them again; an operation is one monitored item
                    // created and deleted
                    foreach (ISession session in sessions)
                    {
                        uint subscriptionId = await RawSubscriptionAsync(session).ConfigureAwait(false);
                        tasks.Add(Loop(async () =>
                        {
                            uint[] ids = await RawCreateItemsAsync(session, subscriptionId, ns, nodes, cts.Token).ConfigureAwait(false);
                            DeleteMonitoredItemsResponse r = await session.DeleteMonitoredItemsAsync(
                                null, subscriptionId, Collections.UInts(ids), cts.Token).ConfigureAwait(false);
                            return StatusCode.IsBad(r.Results[0]) ? -1 : ids.Length;
                        }));
                    }
                    break;
                }
                case "connect":
                {
                    await first.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                    first.Dispose();
                    for (int w = 0; w < workers; w++)
                    {
                        tasks.Add(Loop(async () =>
                        {
                            ISession s = await CreateSessionAsync(factory, config, endpoint, cts.Token).ConfigureAwait(false);
                            await s.CloseAsync(cts.Token).ConfigureAwait(false);
                            s.Dispose();
                            return 1;
                        }));
                    }
                    break;
                }
                default:
                    throw new ArgumentException("unknown --scenario " + scenario);
            }

            await Task.Delay(TimeSpan.FromSeconds(warmup)).ConfigureAwait(false);
            GC.Collect();
            await server.StandardInput.WriteLineAsync("mark").ConfigureAwait(false);
            await ReadUntilAsync(server, "MARKED").ConfigureAwait(false);
            ProcessStats clientStart = ProcessStats.Capture();
            long opsStart = Interlocked.Read(ref s_ops);
            long errorsStart = Interlocked.Read(ref s_errors);
            s_measuring = true;
            await Task.Delay(TimeSpan.FromSeconds(duration)).ConfigureAwait(false);
            s_measuring = false;
            long ops = Interlocked.Read(ref s_ops) - opsStart;
            long errors = Interlocked.Read(ref s_errors) - errorsStart;
            ProcessStats clientEnd = ProcessStats.Capture();
            await server.StandardInput.WriteLineAsync("report").ConfigureAwait(false);
            string report = await ReadUntilAsync(server, "REPORT ").ConfigureAwait(false);

            s_stop = true;
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // cancelled in flight
            }

            Dictionary<string, string> serverDelta = ParseKv(report.Substring("REPORT ".Length));
            Dictionary<string, string> clientDelta = ParseKv(ProcessStats.Delta(clientStart, clientEnd));
            double seconds = double.Parse(clientDelta["seconds"], CultureInfo.InvariantCulture);
            double opsD = Math.Max(1, ops);
            var result = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                ["label"] = label,
                ["stack"] = Program.StackVersion(),
                ["runtime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                ["scenario"] = Program.Arg("name", scenario),
                ["security"] = security,
                ["sessions"] = sessions.Length,
                ["nodes"] = nodes,
                ["opsPerSec"] = Math.Round(ops / seconds, 1),
                ["offeredPerSec"] = offeredPerSecond,
                ["revisedSamplingMs"] = revisedSampling,
                // sub: value changes the writers made in the window, times the sessions that
                // monitor each value: the notifications an exception-based server must send
                ["changesPerSec"] = Math.Round(Interlocked.Read(ref s_writes) * (double)nodes * sessions.Length / seconds, 0),
                ["errors"] = errors,
                ["p50Ms"] = Math.Round(s_latency.PercentileMs(0.50), 3),
                ["p99Ms"] = Math.Round(s_latency.PercentileMs(0.99), 3),
                ["serverCpuUsPerOp"] = Math.Round(double.Parse(serverDelta["cpuMs"], CultureInfo.InvariantCulture) * 1000 / opsD, 2),
                ["serverBytesPerOp"] = Math.Round(double.Parse(serverDelta["alloc"], CultureInfo.InvariantCulture) / opsD, 0),
                ["serverCores"] = Math.Round(double.Parse(serverDelta["cpuMs"], CultureInfo.InvariantCulture) / 1000 / seconds, 2),
                ["serverGcPausePct"] = Math.Round(double.Parse(serverDelta["pauseMs"], CultureInfo.InvariantCulture) / 10 / seconds, 1),
                ["serverGen0"] = int.Parse(serverDelta["gen0"], CultureInfo.InvariantCulture),
                ["serverGen2"] = int.Parse(serverDelta["gen2"], CultureInfo.InvariantCulture),
                ["serverWsMB"] = Math.Round(long.Parse(serverDelta["ws"], CultureInfo.InvariantCulture) / 1048576.0, 1),
                ["serverHeapMB"] = Math.Round(long.Parse(serverDelta["heap"], CultureInfo.InvariantCulture) / 1048576.0, 1),
                ["serverThreads"] = int.Parse(serverDelta["threads"], CultureInfo.InvariantCulture),
                ["clientCpuUsPerOp"] = Math.Round(double.Parse(clientDelta["cpuMs"], CultureInfo.InvariantCulture) * 1000 / opsD, 2),
                ["clientBytesPerOp"] = Math.Round(double.Parse(clientDelta["alloc"], CultureInfo.InvariantCulture) / opsD, 0),
                ["clientCores"] = Math.Round(double.Parse(clientDelta["cpuMs"], CultureInfo.InvariantCulture) / 1000 / seconds, 2),
                ["serverStartupMs"] = double.Parse(serverStartupMs, CultureInfo.InvariantCulture),
                ["serverReadyWsMB"] = Math.Round(long.Parse(serverReadyWs, CultureInfo.InvariantCulture) / 1048576.0, 1),
                ["serverReadyPrivateMB"] = Math.Round(long.Parse(serverReadyPrivate, CultureInfo.InvariantCulture) / 1048576.0, 1),
                ["firstConnectMs"] = Math.Round(firstConnectMs, 1),
                ["simulation"] = simulation,
                ["timestamp"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
            };
            string json = JsonSerializer.Serialize(result);
            Console.WriteLine("RESULT " + json);
            string outFile = Program.Arg("out", null);
            if (outFile != null)
            {
                File.AppendAllText(outFile, json + Environment.NewLine);
            }

            try
            {
                await Task.WhenAll(sessions.Select(s => s.CloseAsync(CancellationToken.None)))
                    .WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // the server is about to stop
            }
            await server.StandardInput.WriteLineAsync("quit").ConfigureAwait(false);
            if (!server.WaitForExit(15000))
            {
                server.Kill(true);
            }
            return errors > 0 && ops == 0 ? 1 : 0;
        }

        private static Task Loop(Func<Task<int>> operation)
        {
            return Task.Run(async () =>
            {
                while (!s_stop)
                {
                    long start = Stopwatch.GetTimestamp();
                    int outcome;
                    try
                    {
                        outcome = await operation().ConfigureAwait(false);
                    }
                    catch (Exception) when (s_stop)
                    {
                        return;
                    }
                    catch (Exception)
                    {
                        outcome = -1;
                    }
                    if (!s_measuring)
                    {
                        continue;
                    }
                    if (outcome < 0)
                    {
                        Interlocked.Increment(ref s_errors);
                    }
                    else
                    {
                        s_latency.Record(Stopwatch.GetTimestamp() - start);
                        Interlocked.Add(ref s_ops, outcome);
                    }
                }
            });
        }

        /// <summary>
        /// Counts a delivered notification (sub scenario).
        /// </summary>
        public static void CountNotifications(int count)
        {
            if (s_measuring)
            {
                Interlocked.Add(ref s_ops, count);
            }
        }

        private static WriteValue[] BuildWritesArray(ushort ns, int nodes, int value)
        {
            var writes = new WriteValue[nodes];
            for (int i = 0; i < nodes; i++)
            {
                writes[i] = new WriteValue
                {
                    NodeId = Program.MassNode(ns, i % 100),
                    AttributeId = Attributes.Value,
                    Value = new DataValue(new Variant(value + i))
                };
            }
            return writes;
        }

#if UA15
        private static WriteValueCollection BuildWrites(ushort ns, int nodes, int value)
#else
        private static ArrayOf<WriteValue> BuildWrites(ushort ns, int nodes, int value)
#endif
        {
            return Collections.Writes(BuildWritesArray(ns, nodes, value));
        }

        private static async Task<uint> RawSubscriptionAsync(ISession session)
        {
            // no Publish requests are sent for it: publishing interval 1 s, lifetime 1000 s
            CreateSubscriptionResponse r = await session.CreateSubscriptionAsync(
                null, 1000, 3000, 1000, 0, true, 0, CancellationToken.None).ConfigureAwait(false);
            return r.SubscriptionId;
        }

        private static async Task<uint[]> RawCreateItemsAsync(
            ISession session, uint subscriptionId, ushort ns, int nodes, CancellationToken ct)
        {
            var requests = new MonitoredItemCreateRequest[nodes];
            for (int i = 0; i < nodes; i++)
            {
                requests[i] = new MonitoredItemCreateRequest
                {
                    ItemToMonitor = new ReadValueId { NodeId = Program.MassNode(ns, i % 100), AttributeId = Attributes.Value },
                    MonitoringMode = MonitoringMode.Reporting,
                    RequestedParameters = new MonitoringParameters
                    {
                        ClientHandle = (uint)i + 1,
                        SamplingInterval = 0,
                        QueueSize = 1,
                        DiscardOldest = true
                    }
                };
            }
            CreateMonitoredItemsResponse r = await session.CreateMonitoredItemsAsync(
                null, subscriptionId, TimestampsToReturn.Both, Collections.CreateRequests(requests), ct).ConfigureAwait(false);
            var ids = new uint[r.Results.Count];
            for (int i = 0; i < ids.Length; i++)
            {
                if (StatusCode.IsBad(r.Results[i].StatusCode))
                {
                    throw new InvalidOperationException("create monitored item failed: " + r.Results[i].StatusCode);
                }
                ids[i] = r.Results[i].MonitoredItemId;
            }
            return ids;
        }

        private static async Task<ConfiguredEndpoint> SelectEndpointAsync(
            ApplicationConfiguration config, string url, string policy, MessageSecurityMode mode)
        {
            using DiscoveryClient client = await DiscoveryClient
                .CreateAsync(config, new Uri(url), DiagnosticsMasks.None, CancellationToken.None)
                .ConfigureAwait(false);
            var endpoints = await client.GetEndpointsAsync(default, CancellationToken.None).ConfigureAwait(false);
            EndpointDescription endpoint = null;
            for (int i = 0; i < endpoints.Count; i++)
            {
                if (endpoints[i].SecurityPolicyUri == policy && endpoints[i].SecurityMode == mode)
                {
                    endpoint = endpoints[i];
                    break;
                }
            }
            if (endpoint == null)
            {
                throw new InvalidOperationException("no endpoint " + policy + " " + mode);
            }
            return new ConfiguredEndpoint(null, endpoint, EndpointConfiguration.Create(config));
        }

        private static Task<ISession> CreateSessionAsync(
            DefaultSessionFactory factory, ApplicationConfiguration config, ConfiguredEndpoint endpoint, CancellationToken ct)
        {
            return factory.CreateAsync(config, endpoint, false, false, "VersionCompare", 60000, new UserIdentity(), default, ct);
        }

        private static Process StartServer(int port, string pki)
        {
            string self = Environment.ProcessPath;
            string exe = Program.Arg("server-exe", self);
            var info = new ProcessStartInfo(exe)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            info.ArgumentList.Add("server");
            info.ArgumentList.Add("--port");
            info.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
            info.ArgumentList.Add("--pki");
            info.ArgumentList.Add(pki);
            // SERVER_X=Y in this process becomes X=Y in the server child
            foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                string key = (string)entry.Key;
                if (key.StartsWith("SERVER_", StringComparison.OrdinalIgnoreCase))
                {
                    info.Environment[key.Substring("SERVER_".Length)] = (string)entry.Value;
                }
            }
            Process process = Process.Start(info) ?? throw new InvalidOperationException("server start");
            string serverAffinity = Program.Arg("server-affinity", null);
            if (serverAffinity != null)
            {
                process.ProcessorAffinity = (IntPtr)long.Parse(serverAffinity, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
            return process;
        }

        private static async Task<string> ReadUntilAsync(Process process, string prefix)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            while (true)
            {
                string line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("the server exited before " + prefix);
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return line;
                }
                if (line.StartsWith("ERROR", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("server: " + line);
                }
            }
        }

        private static Dictionary<string, string> ParseKv(string text)
        {
            return text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// The request collections: typed collections in 1.5, ArrayOf in 2.0.
    /// </summary>
    public static class Collections
    {
#if UA15
        public static ReadValueIdCollection Reads(ReadValueId[] items) => new(items);
        public static WriteValueCollection Writes(WriteValue[] items) => new(items);
        public static BrowseDescriptionCollection Browses(BrowseDescription[] items) => new(items);
        public static CallMethodRequestCollection Calls(CallMethodRequest[] items) => new(items);
        public static VariantCollection Variants(Variant[] items) => new(items);
        public static MonitoredItemCreateRequestCollection CreateRequests(MonitoredItemCreateRequest[] items) => new(items);
        public static UInt32Collection UInts(uint[] items) => new(items);
#else
        public static ArrayOf<ReadValueId> Reads(ReadValueId[] items) => items;
        public static ArrayOf<WriteValue> Writes(WriteValue[] items) => items;
        public static ArrayOf<BrowseDescription> Browses(BrowseDescription[] items) => items;
        public static ArrayOf<CallMethodRequest> Calls(CallMethodRequest[] items) => items;
        public static ArrayOf<Variant> Variants(Variant[] items) => items;
        public static ArrayOf<MonitoredItemCreateRequest> CreateRequests(MonitoredItemCreateRequest[] items) => items;
        public static ArrayOf<uint> UInts(uint[] items) => items;
#endif
    }

    /// <summary>
    /// Classic subscriptions with the fast data change callback, the same in every version.
    /// </summary>
    public static class Subscriptions
    {
        /// <summary>
        /// Creates the subscription and returns the revised sampling interval of its first item.
        /// </summary>
        public static async Task<double> CreateAsync(ISession session, ushort ns, int nodes, int sampling, ITelemetryContext telemetry)
        {
#if UA15
            var subscription = new Subscription(session.DefaultSubscription)
#else
            var subscription = new Subscription(telemetry)
#endif
            {
                PublishingInterval = Program.ArgInt("pub", 100),
                KeepAliveCount = 10,
                LifetimeCount = 100,
                PublishingEnabled = true,
                Priority = 0,
                FastDataChangeCallback = OnDataChange
            };
            for (int i = 0; i < nodes; i++)
            {
                var item = new MonitoredItem(subscription.DefaultItem)
                {
                    StartNodeId = Program.MassNode(ns, i % 100),
                    AttributeId = Attributes.Value,
                    MonitoringMode = MonitoringMode.Reporting,
                    SamplingInterval = sampling,
                    QueueSize = (uint)Program.ArgInt("queue-size", 10)
                };
                subscription.AddItem(item);
            }
            session.AddSubscription(subscription);
            await subscription.CreateAsync(CancellationToken.None).ConfigureAwait(false);
            foreach (MonitoredItem item in subscription.MonitoredItems)
            {
                return item.Status.SamplingInterval;
            }
            return -1;
        }

#if UA15
        private static void OnDataChange(Subscription subscription, DataChangeNotification notification, IList<string> stringTable)
#else
        private static void OnDataChange(Subscription subscription, DataChangeNotification notification, ArrayOf<string> stringTable)
#endif
        {
            ClientRunner.CountNotifications(notification.MonitoredItems.Count);
        }
    }
}
