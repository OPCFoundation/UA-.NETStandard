// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Machinery.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Vision.Client;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;
using Opc.Ua.Vision.Server.Hosting;

namespace Opc.Ua.Vision.Tests
{
    /// <summary>
    /// Runs a configured Vision server and a signed client on loopback.
    /// </summary>
    internal static class VisionSignedWireFixture
    {
        /// <summary>
        /// Invokes an observation on the signed session, with the independently configured fixture context.
        /// </summary>
        /// <typeparam name="T">The fixture state shared by the setup and observation callbacks.</typeparam>
        internal static async Task WithSessionAsync<T>(
            Func<IVisionBuildContext, T> configure,
            Func<ManagedSession, T, CancellationToken, Task> observe,
            Action<VisionServerOptions>? configureOptions = null,
            AnonymousAccess anonymousAccess = AnonymousAccess.ReadOnly,
            bool machineryOwner = false)
            where T : class
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            CancellationToken ct = timeout.Token;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            string url = FormattableString.Invariant($"opc.tcp://localhost:{port}/VisionWire");
            string pki = Path.Combine(Path.GetTempPath(), "VisionWire", Guid.NewGuid().ToString("N"));
            HostApplicationBuilder hostBuilder = Host.CreateApplicationBuilder();
            hostBuilder.Logging.ClearProviders();
            T? fixture = null;
            IOpcUaServerBuilder builder = hostBuilder.Services.AddOpcUa().AddServer(options =>
            {
                options.ApplicationName = "VisionWireServer";
                options.ApplicationUri = "urn:localhost:OPCFoundation:VisionWireServer";
                options.PkiRoot = Path.Combine(pki, "server");
                options.AutoAcceptUntrustedCertificates = true;
                options.AnonymousAccess = anonymousAccess;
                options.IncludeUnsecurePolicyNone = false;
                options.EndpointUrls.Add(url);
            });
            if (machineryOwner)
            {
                builder.AddMachinery(options => options.Parts = MachineryParts.BuildingBlocks)
                    .AddVisionToMachinery(configureOptions)
                    .ConfigureVisionFor<MachineryNodeManager>((context, _) =>
                    {
                        fixture = configure(context);
                        return default;
                    });
            }
            else
            {
                builder.AddVision(configureOptions).ConfigureVision(context => fixture = configure(context));
            }

            using IHost host = hostBuilder.Build();
            try
            {
                await host.StartAsync(ct).ConfigureAwait(false);
                var services = new ServiceCollection();
                services.AddOpcUa().AddClient(options =>
                {
                    options.ApplicationName = "VisionWireClient";
                    options.ApplicationUri = "urn:localhost:OPCFoundation:VisionWireClient";
                    options.PkiRoot = Path.Combine(pki, "client");
                    options.AutoAcceptUntrustedCertificates = true;
                    options.Session = new ManagedSessionOptions { SessionName = "VisionWire" };
                }).AddDiscoveryAndConnect(options =>
                {
                    options.DiscoveryUrl = url;
                    options.SecurityMode = MessageSecurityMode.SignAndEncrypt;
                    options.SecurityPolicyUri = SecurityPolicies.Basic256Sha256;
                }).AddVisionClient();
                await using ServiceProvider clientServices = services.BuildServiceProvider();
                var createClient = clientServices.GetRequiredService<Func<CancellationToken, Task<VisionClient>>>();
                VisionClient client = await ConnectWhenListeningAsync(createClient, ct).ConfigureAwait(false);
                await using var session = (ManagedSession)client.Session;
                Assert.That(session.ConfiguredEndpoint.Description.SecurityMode,
                    Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                Assert.That(fixture, Is.Not.Null);
                await observe(session, fixture!, ct).ConfigureAwait(false);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
                if (Directory.Exists(pki))
                {
                    Directory.Delete(pki, recursive: true);
                }
            }
        }

        /// <summary>
        /// Gets the ID of an explicitly configured child as an independent test expectation.
        /// </summary>
        internal static NodeId ChildId(NodeState parent, string name, ISystemContext context)
        {
            var children = new List<BaseInstanceState>();
            parent.GetChildren(context, children);
            return children.Single(child => child.BrowseName.Name == name).NodeId;
        }

        /// <summary>
        /// Resolves the frozen Vision namespace in the connected session.
        /// </summary>
        internal static ushort VisionNamespaceIndex(ManagedSession session)
        {
            int index = session.NamespaceUris.GetIndex("http://opcfoundation.org/UA/Vision/");
            Assert.That(index, Is.GreaterThan(0));
            return checked((ushort)index);
        }

        /// <summary>
        /// Seeds a retained result in the pipeline's startup address space.
        /// </summary>
        internal static InspectionResultState AddRetainedInspectionResult(
            IVisionBuildContext context, InferencePipelineState pipeline, string id)
        {
            FolderState folder = pipeline.Results ?? pipeline.CreateOrReplaceResults(context.Context, null);
            folder.ReferenceTypeId = ReferenceTypeIds.HasComponent;
            folder.TypeDefinitionId = ObjectTypeIds.FolderType;
            var name = new QualifiedName(id, context.InstanceNamespaceIndex);
            InspectionResultState result = context.Context.CreateInstanceOfInspectionResultType(folder, name);
            result.ReferenceTypeId = ReferenceTypeIds.Organizes;
            result.ResultId!.Value = id;
            result.CreateOrReplaceEvaluation(context.Context, null).Value = VisionResultEvaluationEnum.Ok;
            result.NodeId = context.Context.RequireNodeIdFactory().New(context.Context, result);
            context.Context.AssignInstanceChildNodeIds(result, result.NodeId);
            folder.AddChild(result);
            return result;
        }

        private static async Task<VisionClient> ConnectWhenListeningAsync(
            Func<CancellationToken, Task<VisionClient>> createClient,
            CancellationToken ct)
        {
            // Generic Host starts the OPC UA background service before its listener is ready.
            const int attempts = 30;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await createClient(ct).ConfigureAwait(false);
                }
                catch (ServiceResultException ex) when (attempt < attempts &&
                    ex.StatusCode == StatusCodes.BadNotConnected)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
            }
        }
    }
}
