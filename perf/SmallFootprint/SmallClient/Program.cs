// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Client;
using Opc.Ua.Client.Subscriptions;

// Minimal hosted client, shaped like samples/MinimalApi/MinimalClient.
// Prints phase times in ms since process creation.
// Arguments: --url URL --pki DIR [--secure] [--items N] [--stay SECONDS]
DateTime processStart = Process.GetCurrentProcess().StartTime.ToUniversalTime();
void Phase(string name) => Console.WriteLine(FormattableString.Invariant(
    $"phase {name} {(DateTime.UtcNow - processStart).TotalMilliseconds:F1} jit {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0}"));
Phase("main");

string url = "opc.tcp://localhost:4841";
string pki = Path.Combine(Path.GetTempPath(), "smallfp", "cpki");
bool secure = false;
int items = 10;
int stay = 0;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--url": url = args[++i]; break;
        case "--pki": pki = args[++i]; break;
        case "--secure": secure = true; break;
        case "--items": items = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
        case "--stay": stay = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
    }
}

HostApplicationBuilder builder = Host.CreateApplicationBuilder(Array.Empty<string>());
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services
    .AddOpcUa()
    .AddClient(o =>
    {
        o.ApplicationName = "SmallClient";
        o.ApplicationUri = "urn:localhost:SmallClient";
        o.ProductUri = "uri:smallfp:SmallClient";
        o.PkiRoot = pki;
        o.AutoAcceptUntrustedCertificates = true;
        o.Session = new ManagedSessionOptions { SessionName = "SmallClient", SessionTimeout = TimeSpan.FromSeconds(60) };
    })
    .AddDiscoveryAndConnect(o =>
    {
        o.DiscoveryUrl = url;
        o.SecurityMode = secure ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.None;
        o.SecurityPolicyUri = secure ? SecurityPolicies.Basic256Sha256 : SecurityPolicies.None;
    })
    .AddSubscriptions();

using IHost host = builder.Build();
await host.StartAsync().ConfigureAwait(false);
Phase("built");

Func<CancellationToken, Task<ManagedSession>> connect =
    host.Services.GetRequiredService<Func<CancellationToken, Task<ManagedSession>>>();
ManagedSession session = await connect(CancellationToken.None).ConfigureAwait(false);
Phase("connected");

ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Both,
    new ReadValueId[] { new ReadValueId { NodeId = VariableIds.Server_ServerStatus_CurrentTime, AttributeId = Attributes.Value } },
    CancellationToken.None).ConfigureAwait(false);
if (StatusCode.IsBad(read.Results[0].StatusCode)) { throw new InvalidOperationException("read failed"); }
Phase("read");

read = await session.ReadAsync(null, 0, TimestampsToReturn.Both,
    new ReadValueId[] { new ReadValueId { NodeId = VariableIds.Server_ServerStatus_CurrentTime, AttributeId = Attributes.Value } },
    CancellationToken.None).ConfigureAwait(false);
Phase("read2");

if (items > 0)
{
    NodeId[] nodes =
    [
        VariableIds.Server_ServerStatus_CurrentTime, VariableIds.Server_ServerStatus_StartTime,
        VariableIds.Server_ServerStatus_State, VariableIds.Server_ServerStatus_SecondsTillShutdown,
        VariableIds.Server_ServerStatus_BuildInfo_ProductName, VariableIds.Server_ServerStatus_BuildInfo_ProductUri,
        VariableIds.Server_ServerStatus_BuildInfo_ManufacturerName, VariableIds.Server_ServerStatus_BuildInfo_SoftwareVersion,
        VariableIds.Server_ServerStatus_BuildInfo_BuildNumber, VariableIds.Server_ServiceLevel,
    ];
    var handler = new FirstChange();
    ISubscription subscription = session.AddSubscription(handler, o => o with
    {
        PublishingInterval = TimeSpan.FromMilliseconds(stay > 0 ? 1000 : 100),
        KeepAliveCount = 10,
        LifetimeCount = 100,
        PublishingEnabled = true,
    });
    for (int i = 0; i < items; i++)
    {
        subscription.TryAddMonitoredItem("i" + i, nodes[i % nodes.Length],
            o => o with { SamplingInterval = TimeSpan.FromMilliseconds(stay > 0 ? 1000 : 100), QueueSize = 1 }, out _);
    }
    await handler.First.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    Phase("datachange");
    if (stay > 0)
    {
        Console.WriteLine("ready");
        await Task.Delay(TimeSpan.FromSeconds(stay)).ConfigureAwait(false);
    }
    await subscription.DisposeAsync().ConfigureAwait(false);
}
await session.DisposeAsync().ConfigureAwait(false);
Phase("closed");
await host.StopAsync().ConfigureAwait(false);
using Process me = Process.GetCurrentProcess();
Console.WriteLine(FormattableString.Invariant(
    $"stats peakWsKB {me.PeakWorkingSet64 / 1024} privKB {me.PrivateMemorySize64 / 1024} gcHeapKB {GC.GetTotalMemory(false) / 1024} allocKB {GC.GetTotalAllocatedBytes() / 1024} threads {me.Threads.Count} cpuMs {me.TotalProcessorTime.TotalMilliseconds:F0} jitMs {System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds:F0} jitMethods {System.Runtime.JitInfo.GetCompiledMethodCount()} assemblies {AppDomain.CurrentDomain.GetAssemblies().Length}"));

internal sealed class FirstChange : ISubscriptionNotificationHandler
{
    private readonly TaskCompletionSource m_first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task First => m_first.Task;
    public ValueTask OnDataChangeNotificationAsync(ISubscription subscription, uint sequenceNumber, DateTime publishTime,
        ReadOnlyMemory<DataValueChange> notification, PublishState publishStateMask, IReadOnlyList<string> stringTable)
    {
        if (!notification.IsEmpty) { m_first.TrySetResult(); }
        return default;
    }
    public ValueTask OnEventDataNotificationAsync(ISubscription subscription, uint sequenceNumber, DateTime publishTime,
        ReadOnlyMemory<EventNotification> notification, PublishState publishStateMask, IReadOnlyList<string> stringTable) => default;
    public ValueTask OnKeepAliveNotificationAsync(ISubscription subscription, uint sequenceNumber, DateTime publishTime,
        PublishState publishStateMask) => default;
    public ValueTask OnSubscriptionStateChangedAsync(ISubscription subscription,
        Opc.Ua.Client.Subscriptions.SubscriptionState state, PublishState publishStateMask, CancellationToken ct = default) => default;
}
