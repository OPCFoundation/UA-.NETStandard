// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
#if NET8_0_OR_GREATER
using Opc.Ua.Client.WebApi;
#endif
using Opc.Ua.Identity;
using Opc.Ua.Server;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Sessions.Tests
{
    /// <summary>
    /// Tests <see cref="SessionlessClient"/> (OPC 10000-4 §6.3) with a server and real
    /// connections.
    /// </summary>
    [TestFixture(Profiles.UaTcpTransport)]
    [TestFixture(Profiles.HttpsBinaryTransport)]
    [TestFixture(Profiles.HttpsJsonTransport)]
#if NET8_0_OR_GREATER
    [TestFixture(Profiles.UaWssTransport)]
    [TestFixture(Profiles.UaWssJsonTransport)]
#endif
    [Category("Session")]
    [Category("SessionlessInvocation")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public sealed class SessionlessClientTests
    {
        private const int kTimeout = 30_000;
        private const string kAccessToken = "session-less.client.access-token";
        private const string kNamespaceUri = Quickstarts.ReferenceServer.Namespaces.ReferenceServer;
        private readonly string m_profile;
        private ITelemetryContext m_telemetry;
        private ServerFixture<ReferenceServer> m_serverFixture;
        private ReferenceServer m_server;
        private SessionManager m_sessionManager;
        private AccessTokenAuthenticator m_authenticator;
        private ClientFixture m_clientFixture;
        private ClientChannelManager m_channelManager;
        private SessionlessClientFactory m_clientFactory;
        private string m_pkiRoot;

        public SessionlessClientTests(string profile)
        {
            m_profile = profile;
        }

        private bool IsTcp => m_profile == Profiles.UaTcpTransport;

        private bool IsJson => m_profile is Profiles.HttpsJsonTransport or Profiles.UaWssJsonTransport;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            m_serverFixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = true,
                SecurityNone = true,
                UriScheme = m_profile switch
                {
                    Profiles.UaTcpTransport => Utils.UriSchemeOpcTcp,
                    Profiles.HttpsBinaryTransport or Profiles.HttpsJsonTransport => Utils.UriSchemeOpcHttps,
                    _ => Utils.UriSchemeOpcWss
                },
                HttpsMutualTls = false,
                ReuseCachedCertificates = true,
                TraceMasks = Utils.TraceMasks.Error | Utils.TraceMasks.Security
            };
            await m_serverFixture.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_serverFixture.Config.ServerConfiguration!.UserTokenPolicies =
            [
                new UserTokenPolicy(UserTokenType.Anonymous),
                new UserTokenPolicy(UserTokenType.IssuedToken) { IssuedTokenType = Profiles.JwtUserToken }
            ];
            m_server = await m_serverFixture.StartAsync(m_pkiRoot).ConfigureAwait(false);
            m_sessionManager = (SessionManager)m_server.CurrentInstance.SessionManager;
            m_authenticator = new AccessTokenAuthenticator();
            m_server.CurrentInstance.IdentityRegistry.Register(m_authenticator);

            m_clientFixture = new ClientFixture(telemetry: m_telemetry) { ReuseCachedCertificates = true };
            await m_clientFixture.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_channelManager = new ClientChannelManager(m_clientFixture.Config);
            m_clientFactory = new SessionlessClientFactory(
                m_clientFixture.Config, m_channelManager, m_telemetry);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_channelManager != null)
            {
                await m_channelManager.DisposeAsync().ConfigureAwait(false);
            }
            m_clientFixture?.Dispose();
            if (m_serverFixture != null)
            {
                await m_serverFixture.StopAsync().ConfigureAwait(false);
            }
            try
            {
                if (Directory.Exists(m_pkiRoot))
                {
                    Directory.Delete(m_pkiRoot, recursive: true);
                }
            }
            catch (IOException)
            {
                // best-effort cleanup
            }
        }

        [SetUp]
        public void SetUp()
        {
            m_sessionManager.SessionlessInvocation = new SessionlessInvocationOptions();
        }

        /// <summary>
        /// A client that knows the URI of a namespace, not the index the server uses for it,
        /// reads a value and gets its own index back.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ReadUsesTheIndexesOfTheClientAsync(bool useVersion)
        {
            using SessionlessClient client = await ConnectAsync(useVersion).ConfigureAwait(false);
            NodeId nodeId = Node(client, "Scalar_Static_Int32");
            Assert.That(
                nodeId.NamespaceIndex,
                Is.Not.EqualTo(m_server.CurrentInstance.NamespaceUris.GetIndex(kNamespaceUri)),
                "the test needs different indexes");

            ReadResponse response = await ReadAsync(
                client,
                (nodeId, Attributes.Value),
                (nodeId, Attributes.NodeId),
                (nodeId, Attributes.BrowseName),
                (new NodeId("Scalar_Static_Int32", 77), Attributes.Value)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(response.Results[0].WrappedValue.TryGetValue(out int _), Is.True);
                Assert.That(
                    response.Results[1].WrappedValue.TryGetValue(out NodeId id) ? id : default,
                    Is.EqualTo(nodeId));
                Assert.That(
                    response.Results[2].WrappedValue.TryGetValue(out QualifiedName name) ? name : default,
                    Is.EqualTo(new QualifiedName("Scalar_Static_Int32", nodeId.NamespaceIndex)));
                Assert.That(response.Results[3].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
                Assert.That(client.NamespaceUris.GetIndex(kNamespaceUri), Is.EqualTo(nodeId.NamespaceIndex));
            });
        }

        /// <summary>
        /// The other Services work the same way. The NodeIds one returns can be used in the next.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task BrowseWriteAndCallUseTheIndexesOfTheClientAsync(bool useVersion)
        {
            using SessionlessClient client = await ConnectAsync(useVersion).ConfigureAwait(false);

            BrowseResponse browse = await client.BrowseAsync(
                null,
                null,
                0,
                [
                    new BrowseDescription
                    {
                        NodeId = Node(client, "Methods"),
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.HasComponent,
                        IncludeSubtypes = true,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(browse.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            ReferenceDescription add = browse.Results[0].References.ToArray()!
                .Single(reference => reference.BrowseName.Name == "Methods_Add");
            Assert.That(add.NodeId, Is.EqualTo(new ExpandedNodeId(Node(client, "Methods_Add"))));

            CallResponse call = await client.CallAsync(
                null,
                [
                    new CallMethodRequest
                    {
                        ObjectId = Node(client, "Methods"),
                        MethodId = ExpandedNodeId.ToNodeId(add.NodeId, client.NamespaceUris),
                        InputArguments = [new Variant(1.5f), new Variant(2u)]
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(call.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(call.Results[0].OutputArguments[0], Is.EqualTo(new Variant(3.5f)));

            // a value with indexes of its own
            NodeId variable = Node(client, "Scalar_Static_NodeId");
            WriteResponse write = await client.WriteAsync(
                null,
                [
                    new WriteValue
                    {
                        NodeId = variable,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(variable))
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(write.Results[0], Is.EqualTo(StatusCodes.Good));
            ReadResponse read = await ReadAsync(client, (variable, Attributes.Value)).ConfigureAwait(false);
            Assert.That(read.Results[0].WrappedValue, Is.EqualTo(new Variant(variable)));
        }

        /// <summary>
        /// The server cannot refer to a namespace that it does not know. The operations on a node
        /// in it fail. A value keeps no more than the encoding defines: JSON has the URI, which the
        /// server keeps as text (OPC 10000-6 §5.4.2.10), and binary has only the index.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ANamespaceTheServerDoesNotKnowIsNotAnotherOneAsync(bool useVersion)
        {
            const string uri = "urn:sessionless:client-only";
            using SessionlessClient client = await ConnectAsync(useVersion).ConfigureAwait(false);
            var unknown = new NodeId("node", client.NamespaceUris.GetIndexOrAppend(uri));
            NodeId variable = Node(client, "Scalar_Static_NodeId");

            WriteResponse write = await client.WriteAsync(
                null,
                [
                    new WriteValue
                    {
                        NodeId = variable,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(unknown))
                    },
                    new WriteValue
                    {
                        NodeId = unknown,
                        AttributeId = Attributes.Value,
                        Value = new DataValue(new Variant(1))
                    }
                ],
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(write.Results[0], Is.EqualTo(StatusCodes.Good));
            Assert.That(write.Results[1], Is.EqualTo(StatusCodes.BadNodeIdUnknown));

            ReadResponse read = await ReadAsync(client, (variable, Attributes.Value)).ConfigureAwait(false);
            Assert.That(read.Results[0].WrappedValue.TryGetValue(out NodeId stored), Is.True);
            Assert.That(
                stored,
                Is.EqualTo(IsJson
                    ? new NodeId("nsu=" + uri + ";s=node", 0)
                    : new NodeId("node", ushort.MaxValue)));
        }

        /// <summary>
        /// The server cannot translate the indexes in a structure of a type that it does not know.
        /// It refuses them. The client translates them if it uses the version, and JSON has URIs.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AStructureTheServerDoesNotKnowHasTheRightIndexesAsync(bool useVersion)
        {
            using SessionlessClient client = await ConnectAsync(useVersion).ConfigureAwait(false);
            client.MessageContext.Factory.AddEncodeableType(typeof(ClientStructure));
            NodeId variable = Node(client, "Scalar_Static_Variant");
            var structure = new ClientStructure { Node = Node(client, "node") };

            async Task<StatusCode> WriteAsync()
            {
                WriteResponse write = await client.WriteAsync(
                    null,
                    [
                        new WriteValue
                        {
                            NodeId = variable,
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(new ExtensionObject(structure)))
                        }
                    ],
                    CancellationToken.None).ConfigureAwait(false);
                return write.Results[0];
            }

            if (!useVersion && !IsJson)
            {
                ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                    WriteAsync).ConfigureAwait(false))!;
                Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadDataTypeIdUnknown));
                return;
            }
            Assert.That(await WriteAsync().ConfigureAwait(false), Is.EqualTo(StatusCodes.Good));

            // another client has other indexes
            using SessionlessClient other = await ConnectAsync(useVersion).ConfigureAwait(false);
            other.MessageContext.Factory.AddEncodeableType(typeof(ClientStructure));
            other.NamespaceUris.Append("urn:sessionless:other");
            ReadResponse read = await ReadAsync(
                other, (Node(other, "Scalar_Static_Variant"), Attributes.Value)).ConfigureAwait(false);
            Assert.That(read.Results[0].WrappedValue.TryGetValue(out ExtensionObject value), Is.True);
            Assert.That(value.TryGetValue(out ClientStructure? received, other.MessageContext), Is.True);
            Assert.That(received!.Node, Is.EqualTo(Node(other, "node")));
            Assert.That(received.Node, Is.Not.EqualTo(structure.Node), "the test needs different indexes");
        }

        /// <summary>
        /// The client notices that the tables of the server have changed.
        /// </summary>
        [Test]
        public async Task AChangedNamespaceArrayIsReadAgainAsync()
        {
            using SessionlessClient client = await ConnectAsync(useVersion: true).ConfigureAwait(false);
            uint before = await ReadVersionAsync(client).ConfigureAwait(false);

            string added = "urn:sessionless:" + Guid.NewGuid();
            m_server.CurrentInstance.NamespaceUris.GetIndexOrAppend(added);

            Assert.That(client.NamespaceUris.GetIndex(added), Is.LessThan(0));
            uint after = await ReadVersionAsync(client).ConfigureAwait(false);
            Assert.That(after, Is.Not.EqualTo(before), "the test needs a new version");
            Assert.That(client.NamespaceUris.GetIndex(added), Is.GreaterThan(0));
        }

        /// <summary>
        /// The response with the tables of the server can be too long for the client. The channel
        /// can close its connection then. The next request gets another one, also if it has side
        /// effects.
        /// </summary>
        [Test]
        public async Task TablesThatAreTooLongAreNotReadAsync()
        {
            const int length = 10_000;
            // the requests list them as well, and the server limits those over WebSockets to 64 KB
            const int count = 4;
            for (int ii = 0; ii < count; ii++)
            {
                m_server.CurrentInstance.NamespaceUris.GetIndexOrAppend(
                    "urn:sessionless:long:" + ii + new string('x', length));
            }
            using SessionlessClient client = await ConnectAsync(
                new SessionlessInvokeOptions { UseUrisVersion = true },
                maxMessageSize: length * count * 3 / 2).ConfigureAwait(false);
            NodeId variable = Node(client, "Scalar_Static_Int32");

            async Task WriteAndReadAsync(int value)
            {
                WriteResponse write = await client.WriteAsync(
                    null,
                    [
                        new WriteValue
                        {
                            NodeId = variable,
                            AttributeId = Attributes.Value,
                            Value = new DataValue(new Variant(value))
                        }
                    ],
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(write.Results[0], Is.EqualTo(StatusCodes.Good));
                ReadResponse read = await ReadAsync(client, (variable, Attributes.Value)).ConfigureAwait(false);
                Assert.That(read.Results[0].WrappedValue, Is.EqualTo(new Variant(value)));
            }

            await WriteAndReadAsync(4711).ConfigureAwait(false);

            // the URIs are in the value and in the list of the response
            await Assert.ThatAsync(
                () => ReadAsync(client, (VariableIds.Server_NamespaceArray, Attributes.Value)),
                Throws.InstanceOf<ServiceResultException>(),
                "the test needs a table that is too long").ConfigureAwait(false);
            await WriteAndReadAsync(4712).ConfigureAwait(false);
        }

        /// <summary>
        /// The server answers in the first locale it supports.
        /// </summary>
        [TestCase("de-DE", "Unbekannter Knoten")]
        [TestCase("en-US", "Unknown node")]
        public async Task TheResponseUsesTheLocaleAsync(string locale, string text)
        {
            m_server.CurrentInstance.ResourceManager.Add(StatusCodes.BadNodeIdUnknown, "en-US", "Unknown node");
            m_server.CurrentInstance.ResourceManager.Add(
                StatusCodes.BadNodeIdUnknown, "de-DE", "Unbekannter Knoten");
            using SessionlessClient client = await ConnectAsync(
                new SessionlessInvokeOptions { LocaleIds = ["tlh", locale] }).ConfigureAwait(false);

            ReadResponse response = await client.ReadAsync(
                new RequestHeader
                {
                    AuthenticationToken = new NodeId(kAccessToken, 0),
                    ReturnDiagnostics = (uint)DiagnosticsMasks.OperationLocalizedText
                },
                0,
                TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = Node(client, "missing"), AttributeId = Attributes.Value }],
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
            DiagnosticInfo diagnostics = response.DiagnosticInfos[0]!;
            Assert.That(response.ResponseHeader.StringTable[diagnostics.Locale], Is.EqualTo(locale));
            Assert.That(response.ResponseHeader.StringTable[diagnostics.LocalizedText], Is.EqualTo(text));
        }

#if NET8_0_OR_GREATER
        /// <summary>
        /// On an OpenAPI WebSocket the envelope of OPC 10000-6 G.3 names the locales of a
        /// request without a Session. The other form of the message has no field for them.
        /// </summary>
        [TestCase(WebApiWssMessageFormat.OpenApiEnvelope, "Unbekannter Knoten")]
        [TestCase(WebApiWssMessageFormat.JsonMessage, "Unknown node")]
        public async Task TheOpenApiEnvelopeNamesTheLocalesAsync(WebApiWssMessageFormat format, string text)
        {
            if (m_profile != Profiles.UaWssTransport)
            {
                Assert.Ignore("Needs a WebSocket.");
            }
            m_server.CurrentInstance.ResourceManager.Add(StatusCodes.BadNodeIdUnknown, "en-US", "Unknown node");
            m_server.CurrentInstance.ResourceManager.Add(
                StatusCodes.BadNodeIdUnknown, "de-DE", "Unbekannter Knoten");
            ConfiguredEndpoint endpoint = Endpoint(MessageSecurityMode.None);
            endpoint.Description.TransportProfileUri = Profiles.WssOpenApiTransport;
            using var channel = new WebApiWssTransportChannel(
                m_telemetry,
                new WebApiClientOptions { WssMessageFormat = format, WssLocaleIds = ["tlh", "de-DE"] });
            await channel.OpenAsync(
                new Uri(endpoint.Description.EndpointUrl!),
                new TransportChannelSettings
                {
                    Description = endpoint.Description,
                    Configuration = endpoint.Configuration,
                    Factory = EncodeableFactory.Create(),
                    NamespaceUris = new NamespaceTable(),
                    CertificateValidator = m_clientFixture.Config.CertificateManager
                },
                CancellationToken.None).ConfigureAwait(false);

            var response = (ReadResponse)await channel.SendRequestAsync(
                new ReadRequest
                {
                    RequestHeader = new RequestHeader
                    {
                        AuthenticationToken = new NodeId(kAccessToken, 0),
                        Timestamp = DateTime.UtcNow,
                        RequestHandle = 7,
                        ReturnDiagnostics = (uint)DiagnosticsMasks.OperationLocalizedText
                    },
                    TimestampsToReturn = TimestampsToReturn.Neither,
                    NodesToRead =
                    [
                        new ReadValueId { NodeId = new NodeId("missing", 1), AttributeId = Attributes.Value }
                    ]
                },
                CancellationToken.None).ConfigureAwait(false);

            Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(response.ResponseHeader.RequestHandle, Is.EqualTo(7u));
            Assert.That(
                response.ResponseHeader.StringTable[response.DiagnosticInfos[0]!.LocalizedText],
                Is.EqualTo(text));
            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

#endif
        /// <summary>
        /// The access token identifies the user. It can be changed at any time.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task TheAccessTokenIdentifiesTheUserAsync(bool useVersion)
        {
            using SessionlessClient client = await ConnectAsync(useVersion).ConfigureAwait(false);
            int accepted = m_authenticator.Accepted;

            await ReadAsync(client, (VariableIds.Server_ServerStatus_State, Attributes.Value)).ConfigureAwait(false);
            Assert.That(m_authenticator.Accepted, Is.EqualTo(accepted + (useVersion ? 2 : 1)));

            client.AccessToken = "unknown";
            await AssertReadFailsAsync(client, StatusCodes.BadIdentityTokenRejected).ConfigureAwait(false);

            client.AccessToken = null;
            await AssertReadFailsAsync(client, StatusCodes.BadIdentityTokenInvalid).ConfigureAwait(false);

            client.AccessToken = kAccessToken;
            await ReadAsync(client, (VariableIds.Server_ServerStatus_State, Attributes.Value)).ConfigureAwait(false);
        }

        /// <summary>
        /// Without an access token the certificate of the client application is sufficient if the
        /// server allows it.
        /// </summary>
        [Test]
        public async Task TheApplicationCertificateIsSufficientForAnAnonymousUserAsync()
        {
            if (!IsTcp)
            {
                Assert.Ignore("The TLS connection of this fixture has no client certificate.");
            }
            m_sessionManager.SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true };
            using SessionlessClient client = await ConnectAsync(useVersion: true).ConfigureAwait(false);
            client.AccessToken = null;

            ReadResponse response = await ReadAsync(
                client, (VariableIds.Server_ServerStatus_State, Attributes.Value)).ConfigureAwait(false);

            Assert.That(response.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// The envelope needs an encrypted channel. The client does not send a token over another.
        /// </summary>
        [Test]
        public async Task AChannelWithoutEncryptionIsRefusedAsync()
        {
            if (!IsTcp)
            {
                Assert.Ignore("TLS encrypts the connection of this fixture.");
            }
            m_sessionManager.SessionlessInvocation = new SessionlessInvocationOptions { AllowAnonymous = true };
            using SessionlessClient client = await m_clientFactory
                .CreateAsync(Endpoint(MessageSecurityMode.None)).ConfigureAwait(false);
            int accepted = m_authenticator.Accepted;

            client.AccessToken = kAccessToken;
            await AssertReadFailsAsync(client, StatusCodes.BadSecurityModeInsufficient).ConfigureAwait(false);
            Assert.That(m_authenticator.Accepted, Is.EqualTo(accepted));

            client.AccessToken = null;
            await AssertReadFailsAsync(client, StatusCodes.BadSecurityModeInsufficient).ConfigureAwait(false);
        }

        /// <summary>
        /// A Service that fails is answered with a ServiceFault, which has no envelope. The
        /// client works afterwards.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AServiceFaultIsReportedAsync(bool useVersion)
        {
            using SessionlessClient client = await ConnectAsync(useVersion).ConfigureAwait(false);

            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                () => ReadAsync(client)).ConfigureAwait(false))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadNothingToDo));

            await ReadAsync(client, (VariableIds.Server_ServerStatus_State, Attributes.Value)).ConfigureAwait(false);
        }

        /// <summary>
        /// A server that does not support session-less invocation says so.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AServerWithoutSessionlessInvocationIsReportedAsync(bool useVersion)
        {
            m_sessionManager.SessionlessInvocation = null;
            using SessionlessClient client = await ConnectAsync(useVersion).ConfigureAwait(false);

            await AssertReadFailsAsync(client, StatusCodes.BadServiceUnsupported).ConfigureAwait(false);
        }

        private Task<SessionlessClient> ConnectAsync(bool useVersion)
        {
            return ConnectAsync(new SessionlessInvokeOptions { UseUrisVersion = useVersion });
        }

        private async Task<SessionlessClient> ConnectAsync(
            SessionlessInvokeOptions options,
            int? maxMessageSize = null)
        {
            ConfiguredEndpoint endpoint = Endpoint(
                IsTcp ? MessageSecurityMode.SignAndEncrypt : MessageSecurityMode.None);
            if (maxMessageSize != null)
            {
                endpoint.Configuration!.MaxMessageSize = maxMessageSize.Value;
            }
            SessionlessClient client = await m_clientFactory.CreateAsync(endpoint, options).ConfigureAwait(false);
            client.AccessToken = kAccessToken;
            return client;
        }

        private ConfiguredEndpoint Endpoint(MessageSecurityMode securityMode)
        {
            EndpointDescription[] endpoints = [.. m_server.GetEndpoints().ToArray()!
                .Where(endpoint => endpoint.SecurityMode == securityMode)];
            EndpointDescription? description = endpoints
                .FirstOrDefault(endpoint => endpoint.TransportProfileUri == m_profile);
            if (description == null)
            {
                // the JSON encoding uses the URL of the binary endpoint
                description = (EndpointDescription)endpoints[0].Clone();
                description.TransportProfileUri = m_profile;
            }
            var configuration = EndpointConfiguration.Create(m_clientFixture.Config);
            configuration.OperationTimeout = kTimeout;
            return new ConfiguredEndpoint(null, description, configuration) { UpdateBeforeConnect = false };
        }

        private static NodeId Node(SessionlessClient client, string identifier)
        {
            return new NodeId(identifier, client.NamespaceUris.GetIndexOrAppend(kNamespaceUri));
        }

        private static async Task<ReadResponse> ReadAsync(
            SessionlessClient client,
            params (NodeId NodeId, uint AttributeId)[] nodes)
        {
            return await client.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                [.. nodes.Select(node => new ReadValueId { NodeId = node.NodeId, AttributeId = node.AttributeId })],
                CancellationToken.None).ConfigureAwait(false);
        }

        private static async Task<uint> ReadVersionAsync(SessionlessClient client)
        {
            ReadResponse response = await ReadAsync(
                client, (VariableIds.Server_UrisVersion, Attributes.Value)).ConfigureAwait(false);
            Assert.That(response.Results[0].WrappedValue.TryGetValue(out uint version), Is.True);
            return version;
        }

        private static async Task AssertReadFailsAsync(SessionlessClient client, StatusCode expected)
        {
            ServiceResultException exception = (await Assert.ThrowsAsync<ServiceResultException>(
                () => ReadAsync(client, (VariableIds.Server_ServerStatus_State, Attributes.Value)))
                .ConfigureAwait(false))!;
            Assert.That(exception.StatusCode, Is.EqualTo(expected));
        }

        /// <summary>
        /// A structure of a type that only the clients know it is added to.
        /// </summary>
        public sealed class ClientStructure : IEncodeable
        {
            public NodeId Node { get; set; }

            public ExpandedNodeId TypeId => new(990001u, kNamespaceUri);

            public ExpandedNodeId BinaryEncodingId => new(990002u, kNamespaceUri);

            public ExpandedNodeId XmlEncodingId => new(990003u, kNamespaceUri);

            public void Encode(IEncoder encoder)
            {
                encoder.PushNamespace(kNamespaceUri);
                encoder.WriteNodeId("Node", Node);
                encoder.PopNamespace();
            }

            public void Decode(IDecoder decoder)
            {
                decoder.PushNamespace(kNamespaceUri);
                Node = decoder.ReadNodeId("Node");
                decoder.PopNamespace();
            }

            public bool IsEqual(IEncodeable? encodeable)
            {
                return encodeable is ClientStructure other && other.Node == Node;
            }

            public object Clone()
            {
                return new ClientStructure { Node = Node };
            }
        }

        /// <summary>
        /// Accepts one access token, as an identity provider would issue it.
        /// </summary>
        private sealed class AccessTokenAuthenticator : IUserTokenAuthenticator
        {
            public UserTokenType TokenType => UserTokenType.IssuedToken;

            public string IssuedTokenProfileUri => Profiles.JwtUserToken;

            public int Accepted => m_accepted;

            public ValueTask<AuthenticationResult> AuthenticateAsync(
                AuthenticationContext context,
                CancellationToken ct = default)
            {
                if (context.TokenHandler is IssuedIdentityTokenHandler { DecryptedTokenData: { } data } issued &&
                    Encoding.UTF8.GetString(data) == kAccessToken)
                {
                    Interlocked.Increment(ref m_accepted);
                    return new ValueTask<AuthenticationResult>(
                        AuthenticationResult.Accept(new UserIdentity(issued)));
                }
                return new ValueTask<AuthenticationResult>(
                    AuthenticationResult.Reject(new ServiceResult(StatusCodes.BadIdentityTokenRejected)));
            }

            private int m_accepted;
        }
    }
}
