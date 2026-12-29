// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using SiteComposition;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.EnableOpcUaRedaction();
builder.Logging.AddConsole();

int port = int.TryParse(builder.Configuration["port"], out int p) ? p : 62544;
string host = builder.Configuration["host"] is { Length: > 0 } h ? h : "0.0.0.0";

string? pumpServer = builder.Configuration["pump-server"];
string? generatorServer = builder.Configuration["generator-server"];

builder.Services.Configure<SiteCompositionOptions>(options =>
{
    options.PumpServerEndpointUrl = pumpServer;
    options.PumpServerUri = builder.Configuration["pump-server-uri"];
    options.PumpComponentId = builder.Configuration["pump-component"] is string pump
        ? ExpandedNodeId.Parse(pump)
        : ExpandedNodeId.Null;
    options.GeneratorServerEndpointUrl = generatorServer;
    options.GeneratorServerUri = builder.Configuration["generator-server-uri"];
    options.GeneratorComponentId = builder.Configuration["generator-component"] is string generator
        ? ExpandedNodeId.Parse(generator)
        : ExpandedNodeId.Null;
});

builder.Services
    .AddOpcUa()
    .AddServer(o =>
    {
        o.ApplicationName = "SiteCompositionServer";
        o.ApplicationUri = "urn:localhost:OPCFoundation:SiteCompositionServer";
        o.ProductUri = "uri:opcfoundation.org:SiteCompositionServer";
        // Sample convenience only; never auto-accept untrusted certificates in production.
        o.AutoAcceptUntrustedCertificates = true;
        // Sample convenience only: anonymous sessions may write and call. Remove in production.
        o.AnonymousAccess = Opc.Ua.Server.Hosting.AnonymousAccess.Unrestricted;
        o.PkiRoot = Path.Combine(AppContext.BaseDirectory, "pki");
        o.RejectSHA1Certificates = true;
        o.MinCertificateKeySize = 2048;
        o.EndpointUrls.Add($"opc.tcp://{host}:{port}/SiteCompositionServer");
    })
    .AddSiteOpenUsd()
    .AddNodeManager<SiteNodeManagerFactory>();

Console.WriteLine($"Site composition server on opc.tcp://{host}:{port}/SiteCompositionServer");
Console.WriteLine($"  pump hall   <- {pumpServer}");
Console.WriteLine($"  powerhouse  <- {generatorServer}");
Console.WriteLine("Render it with: Opc.Ua.OpenUsd.Connector --server <this> --federate --view");

await builder.Build().RunAsync().ConfigureAwait(false);
return 0;
