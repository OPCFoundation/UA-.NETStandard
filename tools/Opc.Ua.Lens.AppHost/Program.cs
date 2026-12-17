// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;

IDistributedApplicationBuilder builder = DistributedApplication.CreateBuilder(args);

string port = builder.Configuration["PumpServer:Port"] ?? "62542";
string endpointUrl = builder.Configuration["UaLens:EndpointUrl"] ??
    $"opc.tcp://localhost:{port}/PumpDeviceIntegrationServer";
string applicationUri = builder.Configuration["UaLens:ApplicationUri"] ??
    "urn:localhost:OPCFoundation:PumpDeviceIntegrationServer";
string securityMode = builder.Configuration["UaLens:SecurityMode"] ?? "None";
string securityPolicy = builder.Configuration["UaLens:SecurityPolicy"] ?? "None";

IResourceBuilder<DotnetProjectResource> pumpServer = builder
    .AddDotnetProject("pump-server", "../../samples/Di/PumpDeviceIntegrationServer/PumpDeviceIntegrationServer.csproj")
    .WithNet10Build()
    .WithEnvironment("host", "localhost")
    .WithEnvironment("port", port)
    .WithEnvironment("include-unsecure", "true");

IResourceBuilder<DotnetProjectResource> lens = builder
    .AddDotnetProject("ua-lens", "../Opc.Ua.Lens/Opc.Ua.Lens.csproj")
    .WithNet10Build()
    .WithBuildEnvironment("PublishAotEnabled", "false")
    .WithEnvironment("UALENS_ENDPOINT_URL", endpointUrl)
    .WithEnvironment("UALENS_APPLICATION_URI", applicationUri)
    .WithEnvironment("UALENS_SECURITY_MODE", securityMode)
    .WithEnvironment("UALENS_SECURITY_POLICY", securityPolicy)
    .WaitFor(pumpServer);

string? username = builder.Configuration["UaLens:Username"];
string? password = builder.Configuration["UaLens:Password"];
if (username is not null)
{
    lens.WithEnvironment("UALENS_USERNAME", username);
}
if (password is not null)
{
    lens.WithEnvironment("UALENS_PASSWORD", password);
}

builder.Build().Run();

internal static class DotnetProjectBuildExtensions
{
    /// <summary>
    /// Builds and runs a multi-targeted project resource for net10.0 only.
    /// CustomTestTarget narrows the repository's framework lists.
    /// UaLensAppHostTargetFramework makes the resource project itself an
    /// inner build (see targets.props), because Aspire asks the project for
    /// its run command and an outer build has no ComputeRunArguments target.
    /// A TargetFramework environment variable cannot do this: it would reach
    /// every referenced project, including the netstandard2.0 source
    /// generators.
    /// </summary>
    public static IResourceBuilder<DotnetProjectResource> WithNet10Build(
        this IResourceBuilder<DotnetProjectResource> builder)
    {
        return builder
            .WithBuildEnvironment("CustomTestTarget", "net10.0")
            .WithBuildEnvironment("UaLensAppHostTargetFramework", "net10.0");
    }
}
