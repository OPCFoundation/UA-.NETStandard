// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Server.Hosting;

// Minimal hosted server (namespace 0 only), shaped like samples/MinimalApi.
// Prints phase times in ms since process creation: "phase main|built|started <ms>".
// Arguments: --port N --pki DIR [--secure-only] [--no-diag]
DateTime processStart = Process.GetCurrentProcess().StartTime.ToUniversalTime();
void Phase(string name) => Console.WriteLine(FormattableString.Invariant(
    $"phase {name} {(DateTime.UtcNow - processStart).TotalMilliseconds:F1} jit {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0}"));
Phase("main");

int port = 4841;
string pki = Path.Combine(Path.GetTempPath(), "smallfp", "pki");
bool secureOnly = false;
bool diag = true;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port": port = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--pki": pki = args[++i]; break;
        case "--secure-only": secureOnly = true; break;
        case "--no-diag": diag = false; break;
    }
}

HostApplicationBuilder builder = Host.CreateApplicationBuilder(Array.Empty<string>());
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services
    .AddOpcUa()
    .AddServer(o =>
    {
        o.ApplicationName = "SmallServer";
        o.ApplicationUri = "urn:localhost:SmallServer";
        o.ProductUri = "uri:smallfp:SmallServer";
        o.SubjectName = "CN=SmallServer, DC=localhost";
        o.AutoAcceptUntrustedCertificates = true;
        o.AnonymousAccess = AnonymousAccess.ReadOnly;
        o.PkiRoot = pki;
        o.DiagnosticsEnabled = diag;
        o.IncludeSignAndEncryptPolicies = true;
        o.IncludeUnsecurePolicyNone = !secureOnly;
        o.IncludeEccPolicies = false;
        o.UserTokenPolicies.Add(new OpcUaUserTokenPolicy { TokenType = UserTokenType.Anonymous });
        o.EndpointUrls.Add($"opc.tcp://localhost:{port}");
    })
    .AddDefaultIdentityAuthenticators(o =>
    {
        o.EnableAnonymous = true;
        o.EnableUserNamePassword = false;
        o.EnableX509 = false;
        o.EnableJwt = false;
    });

using IHost host = builder.Build();
Phase("built");
await host.StartAsync().ConfigureAwait(false);
Phase("started");

// "stats" on stdin prints runtime counters (the runner sends it after its probe sessions).
_ = Task.Run(() =>
{
    while (Console.ReadLine() is string line)
    {
        if (line == "stats")
        {
            Stats.Print();
        }
        else if (line == "gc")
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Stats.Print();
        }
    }
});
await host.WaitForShutdownAsync().ConfigureAwait(false);

internal static class Stats
{
    public static void Print()
    {
        using Process me = Process.GetCurrentProcess();
        GCMemoryInfo gc = GC.GetGCMemoryInfo();
        Console.WriteLine(FormattableString.Invariant(
            $"stats wsKB {me.WorkingSet64 / 1024} privKB {me.PrivateMemorySize64 / 1024} gcHeapKB {GC.GetTotalMemory(false) / 1024} gcCommittedKB {gc.TotalCommittedBytes / 1024} allocKB {GC.GetTotalAllocatedBytes() / 1024} gen0 {GC.CollectionCount(0)} gen2 {GC.CollectionCount(2)} jitMs {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} jitMethods {System.Runtime.JitInfo.GetCompiledMethodCount()} assemblies {AppDomain.CurrentDomain.GetAssemblies().Length} threads {me.Threads.Count} cpuMs {me.TotalProcessorTime.TotalMilliseconds:F0}"));
    }
}
