// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Server;
using Opc.Ua.Server.UserDatabase;
using Opc.Ua.Server.UserManagement;
using Pqc.Samples;

// PqcServer [--port <port>] [--tls-port <port>] [--pki <variant>] [--pki-root <directory>]
//           [--token-lifetime <seconds>]
//
// A server whose only purpose is to expose endpoints for connection tests with the
// post-quantum security policies. The endpoints, security policies, user token policies
// and certificate stores are listed in PqcServer.Config.xml.
HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.EnableOpcUaRedaction();
builder.Logging.AddConsole();

int port = int.TryParse(
    builder.Configuration["port"],
    NumberStyles.None,
    CultureInfo.InvariantCulture,
    out int configuredPort) ? configuredPort : PqcSampleDefaults.ServerPort;

// The port of the OPC UA TLS tunnel (opc.tls): the same endpoints, with the UA-CP messages
// exchanged over TLS 1.3. 0 turns it off.
int tlsPort = PqcSampleDefaults.ServerTlsPort;
string? configuredTlsPort = builder.Configuration["tls-port"];
if (configuredTlsPort != null &&
    (!int.TryParse(configuredTlsPort, NumberStyles.None, CultureInfo.InvariantCulture, out tlsPort) ||
        tlsPort > ushort.MaxValue))
{
    Console.Error.WriteLine($"ERROR: Invalid TLS port '{configuredTlsPort}'. Use 1 to 65535, or 0 for no TLS tunnel.");
    return 2;
}
string variant = builder.Configuration["pki"] ?? PqcSampleDefaults.SelfSignedVariant;

// The lifetime of the SecurityTokens the server issues. It is deliberately short, so that a
// connection test sees the SecureChannel renewal after a few seconds. Do not use such a
// lifetime in a real server: every renewal is a new key negotiation.
int tokenLifetime = PqcSampleDefaults.ServerTokenLifetime;
string? configuredTokenLifetime = builder.Configuration["token-lifetime"];
if (configuredTokenLifetime != null &&
    (!int.TryParse(configuredTokenLifetime, NumberStyles.None, CultureInfo.InvariantCulture, out tokenLifetime) ||
        tokenLifetime is < 1 or > 3600))
{
    Console.Error.WriteLine(
        $"ERROR: Invalid token lifetime '{configuredTokenLifetime}'. Use 1 to 3600 seconds.");
    return 2;
}
string pkiDirectory = PqcSampleDefaults.GetPkiDirectory(builder.Configuration["pki-root"], variant, "server");

// The certificates come from the certificate scripts. A missing application certificate
// is an error here; without this check the server would create a new self-signed one,
// which no client trusts.
if (!Directory.Exists(Path.Combine(pkiDirectory, "own", "certs")))
{
    Console.Error.WriteLine($"ERROR: No server certificates for PKI variant '{variant}' in {pkiDirectory}.");
    Console.Error.WriteLine("Create them with samples/PQC/New-PqcCertificates.ps1, see samples/PQC/README.md.");
    return 2;
}

// The store paths in PqcServer.Config.xml start with %PQC_PKI_ROOT%.
Environment.SetEnvironmentVariable("PQC_PKI_ROOT", pkiDirectory);

// Sample only: one known user with a well known password.
var userDatabase = new LinqUserDatabase();
userDatabase.CreateUser(
    PqcSampleDefaults.UserName,
    Encoding.UTF8.GetBytes(PqcSampleDefaults.UserPassword),
    [Role.AuthenticatedUser]);
builder.Services.AddSingleton<IUserDatabase>(userDatabase);
builder.Services.AddSingleton<IUserManagement>(
    services => new UserManagement(services.GetRequiredService<IUserDatabase>()));

string endpointUrl = $"opc.tcp://localhost:{port}/{PqcSampleDefaults.ServerApplicationName}";
string? tlsEndpointUrl = tlsPort == 0
    ? null
    : $"opc.tls://localhost:{tlsPort}/{PqcSampleDefaults.ServerApplicationName}";
builder.Services
    .AddOpcUa()
    // The TLS tunnel closes every connection whose TLS handshake did not negotiate a
    // post-quantum key exchange (TlsTunnelProfile.Default).
    .AddOpcTlsTransport()
    .AddServer(
        Path.Combine(AppContext.BaseDirectory, "PqcServer.Config.xml"),
        configuration =>
        {
            configuration.ServerConfiguration!.BaseAddresses = tlsEndpointUrl == null
                ? [Utils.ReplaceLocalhost(endpointUrl)!]
                : [Utils.ReplaceLocalhost(endpointUrl)!, Utils.ReplaceLocalhost(tlsEndpointUrl)!];
            // A SecurityToken starts with this lifetime. A client can only shorten it with
            // the lifetime it requests, and not below the minimum of the stack (60 s).
            configuration.TransportQuotas!.SecurityTokenLifetime = tokenLifetime * 1000;
        })
    .AddDefaultIdentityAuthenticators(options =>
    {
        // Anonymous, UserName (the user database above) and X509 user certificates
        // (the trustedUser and issuerUser stores).
        options.EnableAnonymous = true;
        options.EnableUserNamePassword = true;
        options.EnableX509 = true;
        options.EnableJwt = false;
    });

Console.WriteLine($"PqcServer: {endpointUrl}");
if (tlsEndpointUrl != null)
{
    Console.WriteLine($"TLS tunnel: {tlsEndpointUrl} (TLS 1.3 with a post-quantum key exchange only)");
}
Console.WriteLine($"PKI variant '{variant}': {pkiDirectory}");
Console.WriteLine($"SecurityToken lifetime: {tokenLifetime} s (short, for connection tests only)");
Console.WriteLine($"User: {PqcSampleDefaults.UserName} / {PqcSampleDefaults.UserPassword} (sample only)");
Console.WriteLine("Press Ctrl-C to stop.");

await builder.Build().RunAsync().ConfigureAwait(false);
return 0;
