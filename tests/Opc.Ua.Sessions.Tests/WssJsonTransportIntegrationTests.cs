// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if NET5_0_OR_GREATER

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Sessions.Tests
{
    /// <summary>
    /// End-to-end integration tests for the WSS+uajson transport profile
    /// (Part 6 §7.5.2 — <c>opcua+uajson</c> sub-protocol over TLS-secured
    /// WebSockets). The JSON sub-protocol does not use UA Secure
    /// Conversation, so it operates exclusively at
    /// <see cref="MessageSecurityMode.None"/> with transport security
    /// provided by TLS at the WebSocket layer.
    /// </summary>
    [TestFixture]
    [Category("WssJsonIntegration")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class WssJsonTransportIntegrationTests
    {
        private const int kMaxTimeout = 30_000;
        private ITelemetryContext m_telemetry;
        private ServerFixture<ReferenceServer> m_serverFixture;
        private ClientFixture m_clientFixture;
        private ReferenceServer m_server;
        private string m_pkiRoot;
        private Uri m_endpointUrl;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();

            m_serverFixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = true,
                SecurityNone = true,
                UriScheme = Utils.UriSchemeOpcWss,
                HttpsMutualTls = false,
                MaxChannelCount = 103,
                TraceMasks = Utils.TraceMasks.Error | Utils.TraceMasks.Security
            };
            m_server = await m_serverFixture.StartAsync(m_pkiRoot).ConfigureAwait(false);

            m_clientFixture = new ClientFixture(telemetry: m_telemetry);
            await m_clientFixture.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);

            m_endpointUrl = new Uri(
                Utils.ReplaceLocalhost(
                    $"opc.wss://localhost:{m_serverFixture.Port.ToString(CultureInfo.InvariantCulture)}/" +
                    nameof(ReferenceServer)));
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            m_clientFixture?.Dispose();
            if (m_serverFixture != null)
            {
                await m_serverFixture.StopAsync().ConfigureAwait(false);
            }
            try
            {
                if (m_pkiRoot != null && Directory.Exists(m_pkiRoot))
                {
                    Directory.Delete(m_pkiRoot, recursive: true);
                }
            }
            catch
            {
                // best-effort cleanup
            }
        }

        [Test]
        public void ServerExposesWssEndpointWithSecurityNone()
        {
            ArrayOf<EndpointDescription> endpoints = m_server.GetEndpoints();
            // Diagnostic dump - helps when this test fails.
            foreach (EndpointDescription ep in endpoints.ToArray()!)
            {
                TestContext.Out.WriteLine(
                    $"  endpoint: TransportProfileUri={ep.TransportProfileUri}, " +
                    $"SecurityMode={ep.SecurityMode}, Url={ep.EndpointUrl}");
            }
            EndpointDescription none = endpoints
                .ToArray()!
                .FirstOrDefault(ep =>
                    string.Equals(ep.TransportProfileUri, Profiles.UaWssTransport, StringComparison.Ordinal) &&
                    ep.SecurityMode == MessageSecurityMode.None)!;
            Assert.That(none, Is.Not.Null,
                "Reference server did not advertise an unsecured WSS endpoint - JSON sub-protocol requires SM None.");
        }

        [Test]
        public async Task AnonymousSessionOverWssBinaryOpensWithoutMutualTlsAsync()
        {
            EndpointDescription wss = m_server.GetEndpoints()
                .ToArray()!
                .First(ep =>
                    string.Equals(ep.TransportProfileUri, Profiles.UaWssTransport, StringComparison.Ordinal) &&
                    ep.SecurityMode == MessageSecurityMode.None);
            Assert.That(
                wss.UserIdentityTokens.ToArray(),
                Has.Some.Matches<UserTokenPolicy>(token => token is not null && token.TokenType == UserTokenType.Anonymous));

            // Connect through a ConfiguredEndpoint built from the discovered
            // wss/UA-Binary endpoint description (rather than the raw
            // endpoint URL) so the test actually exercises the intended
            // transport profile and security mode instead of whatever the
            // fixture's default discovery/selection would otherwise pick.
            var endpoint = new ConfiguredEndpoint(null!, wss);
            using ISession session = await m_clientFixture
                .ConnectAsync(endpoint)
                .ConfigureAwait(false);
            Assert.That(session.Connected, Is.True);
            Assert.That(
                session.ConfiguredEndpoint?.Description?.TransportProfileUri,
                Is.EqualTo(Profiles.UaWssTransport));
            Assert.That(
                session.ConfiguredEndpoint?.Description?.SecurityMode,
                Is.EqualTo(MessageSecurityMode.None));
            await session.CloseAsync().ConfigureAwait(false);
        }

        [Test]
        public async Task AnonymousSessionOverWssJsonOpensAndReadsAsync()
        {
            EndpointDescription jsonEndpoint = m_server.GetEndpoints()
                .ToArray()!
                .First(ep =>
                    string.Equals(ep.TransportProfileUri, Profiles.UaWssJsonTransport, StringComparison.Ordinal) &&
                    ep.SecurityMode == MessageSecurityMode.None);
            var configuration = EndpointConfiguration.Create(m_clientFixture.Config);
            configuration.OperationTimeout = kMaxTimeout;
            var endpoint = new ConfiguredEndpoint(null!, jsonEndpoint, configuration);

            using ISession session = await m_clientFixture.ConnectAsync(endpoint).ConfigureAwait(false);
            Assert.That(session.Connected, Is.True);
            Assert.That(
                session.ConfiguredEndpoint.Description.TransportProfileUri,
                Is.EqualTo(Profiles.UaWssJsonTransport));

            Task<DataValue> state = session.ReadValueAsync(VariableIds.Server_ServerStatus_State);
            Task<DataValue> time = session.ReadValueAsync(VariableIds.Server_ServerStatus_CurrentTime);
            DataValue[] values = await Task.WhenAll(state, time).ConfigureAwait(false);
            Assert.That(values[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(values[1].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(values[0].GetValue<int>(-1), Is.EqualTo((int)ServerState.Running));
            Assert.That(values[1].GetValue<DateTime>(default), Is.Not.Default);
            StatusCode closeStatus = await session.CloseAsync().ConfigureAwait(false);
            Assert.That(closeStatus, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task GetEndpointsOverWssJsonReturnsServerEndpointsAsync()
        {
            // Discovery does not yet advertise the JSON sub-protocol explicitly
            // (Part 3 reverted in 469d65b0). Synthesize the JSON-targeted
            // endpoint description from the existing SM-None WSS endpoint so
            // the test still exercises the wire path end-to-end.
            EndpointDescription wssNone = m_server.GetEndpoints()
                .ToArray()!
                .First(ep =>
                    string.Equals(ep.TransportProfileUri, Profiles.UaWssTransport, StringComparison.Ordinal) &&
                    ep.SecurityMode == MessageSecurityMode.None);
            var jsonEndpoint = new EndpointDescription
            {
                EndpointUrl = m_endpointUrl.ToString(),
                Server = wssNone.Server,
                ServerCertificate = wssNone.ServerCertificate,
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicies.None,
                TransportProfileUri = Profiles.UaWssJsonTransport
            };

            var endpointConfiguration = EndpointConfiguration.Create(m_clientFixture.Config);
            endpointConfiguration.OperationTimeout = kMaxTimeout;
            TransportChannelSettings settings = CreateClientSettings(jsonEndpoint, endpointConfiguration);

            using var channel = new WssJsonTransportChannel(m_telemetry);
            await channel.OpenAsync(m_endpointUrl, settings, CancellationToken.None)
                .ConfigureAwait(false);

            var request = new GetEndpointsRequest
            {
                RequestHeader = new RequestHeader
                {
                    Timestamp = DateTime.UtcNow,
                    RequestHandle = 1,
                    TimeoutHint = kMaxTimeout
                },
                EndpointUrl = jsonEndpoint.EndpointUrl
            };

            IServiceResponse response = await channel
                .SendRequestAsync(request)
                .ConfigureAwait(false);

            Assert.That(response, Is.InstanceOf<GetEndpointsResponse>());
            var getResp = (GetEndpointsResponse)response;
            Assert.That(getResp.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            Assert.That(getResp.Endpoints.Count, Is.GreaterThan(0));

            await channel.CloseAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// TLS keeps an Access Token on the JSON sub-protocol confidential, although its
        /// endpoint has the security mode None: the token is accepted in a request and in the
        /// SessionlessInvoke envelope (OPC 10000-4 §6.3).
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task AccessTokenOverWssJsonIsAcceptedAsync(bool envelope)
        {
            const string accessToken = "wss.session-less.access-token";
            var sessionManager = (Server.SessionManager)m_server.CurrentInstance.SessionManager;
            var authenticator = new HttpsWebApiIntegrationTests.SingleAccessTokenAuthenticator(accessToken);
            m_server.CurrentInstance.IdentityRegistry.Register(authenticator);
            sessionManager.SessionlessInvocation = new Server.SessionlessInvocationOptions();
            try
            {
                using JsonDocument accepted = await SendJsonAsync(Request(accessToken)).ConfigureAwait(false);
                JsonElement response = accepted.RootElement;
                Assert.That(
                    response.GetProperty("UaTypeId").GetString(),
                    Does.EndWith(envelope ? "i=20999" : "i=632"),
                    response.GetRawText());
                if (envelope)
                {
                    response = response.GetProperty("Body");
                }
                Assert.That(response.GetProperty("Results").GetArrayLength(), Is.EqualTo(1));
                Assert.That(response.GetProperty("Results")[0].TryGetProperty("Status", out _), Is.False);
                Assert.That(authenticator.Accepted, Is.GreaterThan(0));

                using JsonDocument refused = await SendJsonAsync(Request("unknown")).ConfigureAwait(false);
                Assert.That(
                    refused.RootElement.GetProperty("ResponseHeader").GetProperty("ServiceResult").GetRawText(),
                    Does.Contain(((uint)StatusCodes.BadIdentityTokenRejected)
                        .ToString(CultureInfo.InvariantCulture)));
            }
            finally
            {
                sessionManager.SessionlessInvocation = null;
                m_server.CurrentInstance.IdentityRegistry.Unregister(authenticator);
            }

            string Request(string token)
            {
                string body =
                    $$"""
                    "RequestHeader":{"AuthenticationToken":"s={{token}}","RequestHandle":7},
                    "NodesToRead":[{"NodeId":"i=2259","AttributeId":13}]
                    """;
                return envelope
                    ? """{"UaTypeId":"i=15901","ServiceId":629,"Body":{""" + body + "}}"
                    : """{"UaTypeId":"i=629",""" + body + "}";
            }
        }

        /// <summary>
        /// OPC 10000-6 G.3: a message on the OpenAPI sub-protocol has the service request in
        /// its body and names the Service with a NodeId, and so has the response.
        /// </summary>
        [Test]
        public async Task ServiceWithoutASessionOverWssOpenApiIsAnsweredInTheEnvelopeAsync()
        {
            const string accessToken = "wss.openapi.access-token";
            var sessionManager = (Server.SessionManager)m_server.CurrentInstance.SessionManager;
            var authenticator = new HttpsWebApiIntegrationTests.SingleAccessTokenAuthenticator(accessToken);
            m_server.CurrentInstance.IdentityRegistry.Register(authenticator);
            sessionManager.SessionlessInvocation = new Server.SessionlessInvocationOptions();
            try
            {
                using JsonDocument accepted = await SendJsonAsync(
                    Request(accessToken), Profiles.OpcUaWsSubProtocolOpenApi).ConfigureAwait(false);
                Assert.That(
                    accepted.RootElement.GetProperty("ServiceId").GetString(),
                    Is.EqualTo("i=632"),
                    accepted.RootElement.GetRawText());
                JsonElement response = accepted.RootElement.GetProperty("Body");
                Assert.That(
                    response.GetProperty("ResponseHeader").GetProperty("RequestHandle").GetUInt32(),
                    Is.EqualTo(7));
                Assert.That(response.GetProperty("Results").GetArrayLength(), Is.EqualTo(1));
                Assert.That(response.GetProperty("Results")[0].TryGetProperty("Status", out _), Is.False);
                Assert.That(authenticator.Accepted, Is.GreaterThan(0));

                using JsonDocument refused = await SendJsonAsync(
                    Request("unknown"), Profiles.OpcUaWsSubProtocolOpenApi).ConfigureAwait(false);
                Assert.That(
                    refused.RootElement.GetProperty("ServiceId").GetString(),
                    Is.EqualTo("i=" + DataTypes.ServiceFault.ToString(CultureInfo.InvariantCulture)));
                Assert.That(
                    refused.RootElement.GetProperty("Body").GetProperty("ResponseHeader")
                        .GetProperty("ServiceResult").GetRawText(),
                    Does.Contain(((uint)StatusCodes.BadIdentityTokenRejected)
                        .ToString(CultureInfo.InvariantCulture)));
            }
            finally
            {
                sessionManager.SessionlessInvocation = null;
                m_server.CurrentInstance.IdentityRegistry.Unregister(authenticator);
            }

            static string Request(string token)
            {
                return
                    $$$"""
                    {"ServiceId":"i=629","LocaleIds":["de","en"],"Body":{
                    "RequestHeader":{"AuthenticationToken":"s={{{token}}}","RequestHandle":7},
                    "NodesToRead":[{"NodeId":"i=2259","AttributeId":13}]}}
                    """;
            }
        }

        /// <summary>
        /// Sends one message over a WebSocket of its own and returns the response.
        /// </summary>
        private async Task<JsonDocument> SendJsonAsync(
            string message,
            string subProtocol = Profiles.OpcUaWsSubProtocolUaJson)
        {
            using var timeout = new CancellationTokenSource(kMaxTimeout);
            using var socket = new ClientWebSocket();
            socket.Options.AddSubProtocol(subProtocol);
            EndpointDescription[] endpoints = m_server.GetEndpoints().ToArray()!;
            socket.Options.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate != null &&
                endpoints.Any(endpoint =>
                    endpoint.ServerCertificate.Span.StartsWith(certificate.GetRawCertData()));
            await socket.ConnectAsync(
                new UriBuilder(m_endpointUrl) { Scheme = "wss" }.Uri, timeout.Token).ConfigureAwait(false);
            await socket.SendAsync(
                Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, true, timeout.Token)
                .ConfigureAwait(false);

            using var response = new MemoryStream();
            byte[] buffer = new byte[4096];
            System.Net.WebSockets.ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false);
                response.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            return JsonDocument.Parse(response.ToArray());
        }

        private TransportChannelSettings CreateClientSettings(
            EndpointDescription endpoint,
            EndpointConfiguration endpointConfiguration)
        {
            return new TransportChannelSettings
            {
                Description = endpoint,
                Configuration = endpointConfiguration,
                NamespaceUris = m_clientFixture.Config.CreateMessageContext().NamespaceUris,
                Factory = m_clientFixture.Config.CreateMessageContext().Factory,
                CertificateValidator = m_clientFixture.Config.CertificateManager
            };
        }
    }
}

#endif // NET5_0_OR_GREATER
