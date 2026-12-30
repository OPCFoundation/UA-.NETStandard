// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Configuration;
using Pqc.Samples;

const string usage = """
    PqcClient - tests the connection to the endpoints of the PqcServer.

    Usage: PqcClient [server URL] (--policy <name> [--mode <mode>] | --all) [options]

      server URL                 Default: opc.tcp://localhost:62600/PqcServer. Use
                                 opc.tls://localhost:62601/PqcServer to test the same
                                 endpoints through the OPC UA TLS tunnel.
      --policy <name>            Test the endpoints of one security policy, by display name
                                 (e.g. ML_DSA_ML_KEM_AesGcm) or URI.
      --mode <mode>              With --policy: only Sign or only SignAndEncrypt.
      --all                      Test every endpoint the server exposes.
      --pki <variant>            The PKI variant: self-signed (default), ca1 or ca2.
      --pki-root <dir>           The directory with the PKI variants. Default: samples/PQC/pki.
      --token-lifetime <seconds> The lifetime of the SecureChannel SecurityToken the client
                                 requests. Default: 60. The server decides: it issues the
                                 lifetime it is configured with if that is shorter (PqcServer:
                                 10 s), and it raises a request below 60 s to 60 s.
      --parallel                 Run all tests at the same time instead of one after the other.
      --discovery <service>      The service that gets the endpoints: GetEndpoints2 (default)
                                 or GetEndpoints.
      --verbose                  Log the information messages of the OPC UA stack.

    Each endpoint is tested once per user identity token type it supports (Anonymous,
    UserName, Certificate). Exit code: 0 all tests passed, 1 a test failed, 2 usage or setup error.
    """;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};
CancellationToken ct = cancellation.Token;

try
{
    string serverUrl = $"opc.tcp://localhost:{PqcSampleDefaults.ServerPort}/{PqcSampleDefaults.ServerApplicationName}";
    bool hasServerUrl = false;
    string? policy = null;
    MessageSecurityMode? mode = null;
    bool all = false;
    string variant = PqcSampleDefaults.SelfSignedVariant;
    string? pkiRoot = null;
    int tokenLifetime = 60;
    bool parallel = false;
    bool useGetEndpoints2 = true;
    bool verbose = false;

    for (int ii = 0; ii < args.Length; ii++)
    {
        switch (args[ii])
        {
            case "--policy":
                policy = NextValue(args, ref ii);
                break;
            case "--mode":
                string modeName = NextValue(args, ref ii);
                mode = Enum.TryParse(modeName, ignoreCase: true, out MessageSecurityMode parsedMode) &&
                    parsedMode is MessageSecurityMode.Sign or MessageSecurityMode.SignAndEncrypt
                    ? parsedMode
                    : throw new ArgumentException($"Unknown mode '{modeName}'. Use Sign or SignAndEncrypt.");
                break;
            case "--all":
                all = true;
                break;
            case "--pki":
                variant = NextValue(args, ref ii);
                break;
            case "--pki-root":
                pkiRoot = NextValue(args, ref ii);
                break;
            case "--token-lifetime":
                string seconds = NextValue(args, ref ii);
                if (!int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out tokenLifetime) ||
                    tokenLifetime is < 1 or > 3600)
                {
                    throw new ArgumentException($"Invalid token lifetime '{seconds}'. Use 1 to 3600 seconds.");
                }
                break;
            case "--parallel":
                parallel = true;
                break;
            case "--discovery":
                string service = NextValue(args, ref ii);
                useGetEndpoints2 = service.ToUpperInvariant() switch
                {
                    "GETENDPOINTS2" => true,
                    "GETENDPOINTS" => false,
                    _ => throw new ArgumentException(
                        $"Unknown discovery service '{service}'. Use GetEndpoints2 or GetEndpoints.")
                };
                break;
            case "--verbose":
                verbose = true;
                break;
            case "--help":
            case "-h":
            case "-?":
                Console.WriteLine(usage);
                return 0;
            default:
                if (args[ii].StartsWith('-', StringComparison.Ordinal) || hasServerUrl)
                {
                    throw new ArgumentException($"Unknown argument '{args[ii]}'.");
                }
                serverUrl = args[ii];
                hasServerUrl = true;
                break;
        }
    }

    if (all == (policy != null))
    {
        throw new ArgumentException("Specify either --policy <name> or --all.");
    }
    if (mode != null && policy == null)
    {
        throw new ArgumentException("--mode needs --policy.");
    }
    if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out Uri? serverUri))
    {
        throw new ArgumentException($"Invalid server URL '{serverUrl}'.");
    }

    string? policyUri = null;
    if (policy != null)
    {
        policyUri = SecurityPolicies.Default.GetUri(policy) ??
            (SecurityPolicies.Default.GetDisplayName(policy) != null ? policy : null) ??
            throw new ArgumentException(
                $"Unknown security policy '{policy}'. The policies of the PqcServer are: " +
                $"{string.Join(", ", PqcSampleDefaults.Profiles.Select(profile => profile.DisplayName))}.");
    }

    // The certificates come from the certificate scripts. A missing application certificate
    // is an error here; the client never creates one, the server would not trust it.
    string pkiDirectory = PqcSampleDefaults.GetPkiDirectory(pkiRoot, variant, "client");
    if (!Directory.Exists(Path.Combine(pkiDirectory, "own", "certs")))
    {
        Console.Error.WriteLine($"ERROR: No client certificates for PKI variant '{variant}' in {pkiDirectory}.");
        Console.Error.WriteLine("Create them with samples/PQC/New-PqcCertificates.ps1, see samples/PQC/README.md.");
        return 2;
    }

    ITelemetryContext telemetry = DefaultTelemetry.Create(
        logging => logging.AddConsole().SetMinimumLevel(verbose ? LogLevel.Information : LogLevel.Error));
    try
    {
        var application = new ApplicationInstance(telemetry)
        {
            ApplicationName = PqcSampleDefaults.ClientApplicationName,
            ApplicationType = ApplicationType.Client
        };
        await using (application.ConfigureAwait(false))
        {
            // one application certificate per certificate type of the security profiles.
            CertificateIdentifier[] certificates = [.. PqcSampleDefaults.Profiles
                .Select(profile => profile.CertificateType)
                .Distinct()
                .Select(certificateType => new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = Path.Combine(pkiDirectory, "own"),
                    SubjectName = PqcSampleDefaults.ClientSubjectName,
                    CertificateType = certificateType
                })];

            // The client requests this SecurityToken lifetime when it opens or renews a
            // SecureChannel; the server may revise it. The stores are the directories
            // own, trusted, issuer and rejected below the PKI directory of the variant.
            ApplicationConfiguration configuration = await application
                .Build(
                    Utils.ReplaceLocalhost(PqcSampleDefaults.ClientApplicationUri)!,
                    "uri:opcfoundation.org:PqcClient")
                .SetSecurityTokenLifetime(tokenLifetime * 1000)
                .AsClient()
                .AddSecurityConfiguration(certificates, pkiDirectory)
                .SetAutoAcceptUntrustedCertificates(false)
                .SetRejectUnknownRevocationStatus(true)
                .SetSendCertificateChain(true)
                .CreateAsync(ct)
                .ConfigureAwait(false);

            if (!await application.CheckApplicationInstanceCertificatesAsync(silent: true, ct: ct)
                .ConfigureAwait(false))
            {
                Console.Error.WriteLine($"ERROR: The client application certificate in {pkiDirectory} is invalid.");
                return 2;
            }

            var tester = new ConnectionTester(
                configuration,
                Path.Combine(pkiDirectory, PqcSampleDefaults.ClientUserStore),
                telemetry);

            Console.WriteLine($"Server:       {serverUri}");
            Console.WriteLine($"PKI variant:  {variant} ({pkiDirectory})");
            Console.WriteLine(
                $"Requested SecurityToken lifetime: {tokenLifetime} s (the server issues its own if it is shorter)");

            Console.WriteLine($"Discovery:    {(useGetEndpoints2 ? "GetEndpoints2" : "GetEndpoints")}");

            // GetEndpoints2 filters by security policy on the server; the filter below
            // also covers GetEndpoints, the security mode and the transport.
            ArrayOf<EndpointDescription> endpoints;
            try
            {
                endpoints = await tester
                    .GetEndpointsAsync(serverUri, policyUri, useGetEndpoints2, ct)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                Console.Error.WriteLine(
                    $"ERROR: {(useGetEndpoints2 ? "GetEndpoints2" : "GetEndpoints")} failed: {ex.Message}");
                return 2;
            }
            var tests = new List<(EndpointDescription Endpoint, UserTokenType Identity)>();
            foreach (EndpointDescription endpoint in endpoints)
            {
                bool sameTransport = endpoint.EndpointUrl?.StartsWith(
                    serverUri.Scheme + ":",
                    StringComparison.OrdinalIgnoreCase) == true;
                bool samePolicy = policyUri == null ||
                    string.Equals(endpoint.SecurityPolicyUri, policyUri, StringComparison.Ordinal);
                if (!sameTransport || !samePolicy || (mode != null && endpoint.SecurityMode != mode))
                {
                    continue;
                }
                IReadOnlyList<UserTokenType> identityTypes = ConnectionTester.GetIdentityTypes(endpoint);
                Console.WriteLine(
                    $"Endpoint:     {endpoint.EndpointUrl} " +
                    $"{ConnectionTester.GetPolicyDisplayName(endpoint.SecurityPolicyUri)} {endpoint.SecurityMode} " +
                    $"[{string.Join(", ", identityTypes)}]");
                tests.AddRange(identityTypes.Select(identityType => (endpoint, identityType)));
            }

            if (tests.Count == 0)
            {
                string filter = policy == null
                    ? string.Empty
                    : $" for --policy {policy}{(mode != null ? $" --mode {mode}" : string.Empty)}";
                Console.Error.WriteLine($"ERROR: The server has no endpoint to test{filter}.");
                return 2;
            }

            Console.WriteLine();
            Console.WriteLine(
                $"Running {tests.Count} tests{(parallel ? " in parallel" : string.Empty)}. Each test reads the " +
                "server time until the SecurityToken was renewed (after about 75% of the lifetime the " +
                "server issued it with).");
            Console.WriteLine();

            var results = new List<ConnectionTestResult>();
            if (parallel)
            {
                results.AddRange(await Task.WhenAll(tests.Select(async test =>
                {
                    ConnectionTestResult result = await tester
                        .TestAsync(test.Endpoint, test.Identity, ct)
                        .ConfigureAwait(false);
                    PrintResult(result);
                    return result;
                })).ConfigureAwait(false));
            }
            else
            {
                foreach ((EndpointDescription endpoint, UserTokenType identity) in tests)
                {
                    ConnectionTestResult result = await tester.TestAsync(endpoint, identity, ct).ConfigureAwait(false);
                    PrintResult(result);
                    results.Add(result);
                }
            }

            int failed = results.Count(result => !result.Passed);
            Console.WriteLine();
            Console.WriteLine($"Summary for PKI variant '{variant}':");
            foreach (ConnectionTestResult result in results)
            {
                Console.WriteLine(
                    $"  {(result.Passed ? "PASS" : "FAIL")}  {result.Policy,-32} {result.Mode,-14} {result.Identity}");
            }
            Console.WriteLine();
            Console.WriteLine($"{results.Count - failed} of {results.Count} tests passed, {failed} failed.");
            return failed == 0 ? 0 : 1;
        }
    }
    finally
    {
        (telemetry as IDisposable)?.Dispose();
    }
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"ERROR: {ex.Message}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(usage);
    return 2;
}
catch (OperationCanceledException) when (ct.IsCancellationRequested)
{
    Console.Error.WriteLine("Cancelled.");
    return 2;
}
catch (Exception ex)
{
    // e.g. the server is not running or its certificate is not trusted.
    Console.Error.WriteLine($"ERROR: {ex.Message}");
    return 2;
}

static void PrintResult(ConnectionTestResult result)
{
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"{(result.Passed ? "PASS" : "FAIL")}  {result.Policy} {result.Mode} {result.Identity} " +
        $"({result.Duration.TotalSeconds:F1} s): {result.Detail}"));
}

static string NextValue(string[] arguments, ref int index)
{
    if (index + 1 >= arguments.Length)
    {
        throw new ArgumentException($"The option '{arguments[index]}' needs a value.");
    }
    return arguments[++index];
}
