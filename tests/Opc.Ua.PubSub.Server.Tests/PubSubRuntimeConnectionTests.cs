// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.PubSub.Application;
using Opc.Ua.PubSub.Tests;
using Opc.Ua.PubSub.Transports;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.PubSub.Server.Tests
{
    /// <summary>
    /// A client changes the PubSub connections of a running server with the Methods of the
    /// PublishSubscribe Object (OPC 10000-14 9.1.3).
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [NonParallelizable]
    public class PubSubRuntimeConnectionTests
    {
        private readonly RecordingTransportFactory m_transports = new();
        private ServerFixture<ReferenceServer> m_serverFixture = null!;
        private ClientFixture m_clientFixture = null!;
        private IPubSubApplication m_application = null!;
        private string m_pkiRoot = null!;
        private ISession m_session = null!;

        [OneTimeSetUp]
        public async Task StartServerAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            m_application = new PubSubApplicationBuilder(telemetry)
                .WithApplicationId("runtime-connections")
                .UseConfiguration(new PubSubConfigurationDataType { Connections = [], PublishedDataSets = [] })
                .UseAllStandardEncoders()
                .AddTransportFactory(m_transports)
                .Build();
            await m_application.StartAsync().ConfigureAwait(false);

            m_serverFixture = new ServerFixture<ReferenceServer>(t =>
            {
                var server = new ReferenceServer(t);
                server.AddNodeManager(new PubSubNodeManagerFactory(
                    m_application, null, new PubSubServerOptions(), t));
                return server;
            })
            {
                UriScheme = Utils.UriSchemeOpcTcp,
                SecurityNone = true,
                AutoAccept = true
            };
            await m_serverFixture.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_serverFixture.Config.ServerConfiguration!.UserTokenPolicies +=
                new UserTokenPolicy(UserTokenType.UserName) { SecurityPolicyUri = SecurityPolicies.Basic256Sha256 };
            await m_serverFixture.StartAsync().ConfigureAwait(false);

            m_clientFixture = new ClientFixture(false, false, telemetry);
            await m_clientFixture.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_session = await m_clientFixture.ConnectAsync(
                new Uri($"{Utils.UriSchemeOpcTcp}://localhost:{m_serverFixture.Port}"),
                SecurityPolicies.Basic256Sha256,
                userIdentity: new UserIdentity("SystemAdmin", "demo"u8)).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task StopServerAsync()
        {
            if (m_session != null)
            {
                await m_session.CloseAsync().ConfigureAwait(false);
                m_session.Dispose();
            }
            if (m_serverFixture != null)
            {
                await m_serverFixture.StopAsync().ConfigureAwait(false);
            }
            m_clientFixture?.Dispose();
            if (m_application != null)
            {
                await m_application.DisposeAsync().ConfigureAwait(false);
            }
            if (Directory.Exists(m_pkiRoot))
            {
                Directory.Delete(m_pkiRoot, recursive: true);
            }
        }

        /// <summary>
        /// AddConnection opens the transport of a new connection and shows the connection below
        /// PublishSubscribe, RemoveConnection closes and removes it. The Session that makes the
        /// changes and the server keep running.
        /// </summary>
        [Test]
        [Property("Compliance", "Runtime Changes | 007")]
        public async Task ConnectionsAreCreatedAndRemovedWhileTheServerRunsAsync()
        {
            const string name = "runtime-connection";
            DateTimeUtc startTime = await ReadStartTimeAsync().ConfigureAwait(false);
            Assert.That(m_transports.OpenConnections, Is.Empty);
            Assert.That(await BrowseConnectionsAsync().ConfigureAwait(false), Is.Empty);

            CallMethodResult added = await CallAsync(
                MethodIds.PublishSubscribe_AddConnection,
                new Variant(new ExtensionObject(new PubSubConnectionDataType
                {
                    Name = name,
                    Enabled = true,
                    PublisherId = new Variant((ushort)1),
                    TransportProfileUri = Profiles.PubSubUdpUadpTransport,
                    Address = new ExtensionObject(new NetworkAddressUrlDataType { Url = "opc.udp://224.0.0.22:4840" })
                }))).ConfigureAwait(false);
            Assert.That(added.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "AddConnection");
            Assert.That(added.OutputArguments[0].TryGetValue(out NodeId connectionId), Is.True, "ConnectionId");
            Assert.That(m_transports.OpenConnections, Is.EqualTo(new[] { name }));
            Assert.That(
                await BrowseConnectionsAsync().ConfigureAwait(false), Is.EqualTo(new[] { connectionId }));

            CallMethodResult removed = await CallAsync(
                MethodIds.PublishSubscribe_RemoveConnection, new Variant(connectionId)).ConfigureAwait(false);
            Assert.That(removed.StatusCode, Is.EqualTo((StatusCode)StatusCodes.Good), "RemoveConnection");
            Assert.That(m_transports.OpenConnections, Is.Empty);
            Assert.That(await BrowseConnectionsAsync().ConfigureAwait(false), Is.Empty);

            Assert.That(await ReadStartTimeAsync().ConfigureAwait(false), Is.EqualTo(startTime), "No restart");
        }

        private async Task<CallMethodResult> CallAsync(NodeId method, Variant argument)
        {
            CallResponse response = await m_session.CallAsync(
                null,
                [
                    new CallMethodRequest
                    {
                        ObjectId = ObjectIds.PublishSubscribe,
                        MethodId = method,
                        InputArguments = [argument]
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private async Task<NodeId[]> BrowseConnectionsAsync()
        {
            BrowseResponse response = await m_session.BrowseAsync(
                null,
                null,
                0,
                [
                    new BrowseDescription
                    {
                        NodeId = ObjectIds.PublishSubscribe,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(response.Results[0].StatusCode), Is.True, "Browse PublishSubscribe");
            return
            [
                .. response.Results[0].References.ToArray()!
                    .Where(r => r.TypeDefinition == ObjectTypeIds.PubSubConnectionType)
                    .Select(r => ExpandedNodeId.ToNodeId(r.NodeId, m_session.NamespaceUris))
            ];
        }

        private async Task<DateTimeUtc> ReadStartTimeAsync()
        {
            DataValue value = await m_session.ReadValueAsync(VariableIds.Server_ServerStatus_StartTime)
                .ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out DateTimeUtc startTime), Is.True, "StartTime");
            return startTime;
        }

        /// <summary>
        /// Creates transports that record which connections are open instead of using the network.
        /// </summary>
        private sealed class RecordingTransportFactory : IPubSubTransportFactory
        {
            public string TransportProfileUri => Profiles.PubSubUdpUadpTransport;

            public IEnumerable<string> OpenConnections => m_open.Values;

            public IPubSubTransport Create(
                PubSubConnectionDataType connection,
                ITelemetryContext telemetry,
                TimeProvider timeProvider)
            {
                return new RecordingTransport(connection.Name!, m_open);
            }

            private readonly ConcurrentDictionary<IPubSubTransport, string> m_open = new();
        }

        private sealed class RecordingTransport : IPubSubTransport
        {
            public RecordingTransport(string name, ConcurrentDictionary<IPubSubTransport, string> open)
            {
                m_name = name;
                m_open = open;
            }

            public string TransportProfileUri => Profiles.PubSubUdpUadpTransport;

            public PubSubTransportDirection Direction => PubSubTransportDirection.SendReceive;

            public bool IsConnected => m_open.ContainsKey(this);

            public event EventHandler<PubSubTransportStateChangedEventArgs>? StateChanged
            {
                add { }
                remove { }
            }

            public ValueTask OpenAsync(CancellationToken cancellationToken = default)
            {
                m_open[this] = m_name;
                return default;
            }

            public ValueTask CloseAsync(CancellationToken cancellationToken = default)
            {
                m_open.TryRemove(this, out _);
                return default;
            }

            public ValueTask SendAsync(
                ReadOnlyMemory<byte> payload,
                string? topic = null,
                CancellationToken cancellationToken = default)
            {
                return default;
            }

            public IAsyncEnumerable<PubSubTransportFrame> ReceiveAsync(CancellationToken cancellationToken = default)
            {
                return TestAsyncEnumerable.Empty<PubSubTransportFrame>();
            }

            public ValueTask DisposeAsync()
            {
                return CloseAsync();
            }

            private readonly string m_name;
            private readonly ConcurrentDictionary<IPubSubTransport, string> m_open;
        }
    }
}
