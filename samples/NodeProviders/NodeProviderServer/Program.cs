// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NodeProviderServer;
using Opc.Ua;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;

HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
const string applicationName = "NodeProviderServer";

builder.Logging.ClearProviders();
builder.Logging.EnableOpcUaRedaction();
builder.Logging.AddConsole();

int port = int.TryParse(builder.Configuration["port"], out int p) ? p : 62546;

// The backend of the raw provider. It outlives the provider, which only translates it to nodes.
var warehouse = new WarehouseStore();

builder.Services
    .AddOpcUa()
    .AddServer(o =>
    {
        o.ApplicationName = applicationName;
        o.ApplicationUri = "urn:localhost:OPCFoundation:NodeProviderServer";
        o.ProductUri = "uri:opcfoundation.org:NodeProviderServer";
        o.SubjectName = "CN=NodeProviderServer, O=OPC Foundation, DC=localhost";
        // Sample convenience only; never auto-accept untrusted certificates in production.
        o.AutoAcceptUntrustedCertificates = true;
        // Sample convenience only: anonymous sessions may write and call. Remove in production.
        o.AnonymousAccess = AnonymousAccess.Unrestricted;
        o.PkiRoot = Path.Combine(
            Path.GetTempPath(),
            "OPC Foundation",
            applicationName,
            "pki");
        o.RejectSHA1Certificates = true;
        o.MinCertificateKeySize = 2048;
        o.IncludeSignAndEncryptPolicies = true;
        o.IncludeUnsecurePolicyNone = false;
        o.IncludeEccPolicies = false;
        o.UserTokenPolicies.Add(new OpcUaUserTokenPolicy
        {
            TokenType = UserTokenType.Anonymous
        });
        o.EndpointUrls.Add($"opc.tcp://localhost:{port}/NodeProviderServer");
    })
    .AddDefaultIdentityAuthenticators(o =>
    {
        o.EnableAnonymous = true;
        o.EnableUserNamePassword = false;
        o.EnableX509 = false;
        o.EnableJwt = false;
    })
    // The raw tier: a provider that answers from a store without NodeState objects.
    .AddNodeManager(NodeProviders.CreateFactory(
        (context, configuration) => new WarehouseNodeProvider(warehouse),
        WarehouseNodeProvider.NamespaceUri));

await builder.Build().RunAsync().ConfigureAwait(false);
