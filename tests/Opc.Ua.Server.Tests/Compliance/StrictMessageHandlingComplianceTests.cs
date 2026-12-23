// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Bindings;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Strict message processing of the reference server (Server test suite,
    /// Best Practice - Strict Message Handling; OPC 10000-2 6.3): invalid or
    /// out-of-order transport messages are dropped and the connection is
    /// closed, requests above the operation, array and string limits are
    /// rejected, and the server keeps serving other clients afterwards.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("Compliance")]
    [NonParallelizable]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public class StrictMessageHandlingComplianceTests
    {
        private const string kReferenceServerNamespace = "http://opcfoundation.org/Quickstarts/ReferenceServer";
        private const int kMaxArrayLength = 1000;
        private const int kMaxStringLength = 1000;
        private const int kTransportErrorDelay = 500;

        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(15);

        private ITelemetryContext m_telemetry = null!;
        private string m_pkiRoot = null!;
        private ServerFixture<ReferenceServer> m_server = null!;
        private ClientFixture m_client = null!;
        private Uri m_url = null!;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            m_telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();
            m_server = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = true,
                SecurityNone = true,
                OperationLimits = true
            };
            await m_server.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_server.Config.TransportQuotas!.MaxArrayLength = kMaxArrayLength;
            m_server.Config.TransportQuotas.MaxStringLength = kMaxStringLength;
            // A fixed delay, so that its lower bound can be observed.
            m_server.Config.ServerConfiguration!.MinTransportErrorDelay = kTransportErrorDelay;
            m_server.Config.ServerConfiguration.MaxTransportErrorDelay = kTransportErrorDelay;
            await m_server.StartAsync(m_pkiRoot).ConfigureAwait(false);
            m_url = new Uri($"opc.tcp://localhost:{m_server.Port}/{nameof(ReferenceServer)}");
            m_client = new ClientFixture(m_telemetry);
            await m_client.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_server != null)
            {
                await m_server.StopAsync().ConfigureAwait(false);
            }
            if (m_client != null)
            {
                await m_client.DisposeAsync().ConfigureAwait(false);
            }
            try
            {
                Directory.Delete(m_pkiRoot, true);
            }
            catch (IOException)
            {
                // best effort
            }
            catch (UnauthorizedAccessException)
            {
                // best effort
            }
        }

        /// <summary>
        /// 001: the CTT passes for all supported services. The weekly CTT CI
        /// covers that; here a session runs the basic services once.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Strict Message Handling | 001")]
        public async Task SupportedServicesRespondGoodAsync()
        {
            await AssertServerServesClientsAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// 002: bytes that are not a UA-TCP message are dropped: the server
        /// answers with an Error message or closes the socket, and keeps
        /// serving other clients.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Strict Message Handling | 002")]
        public async Task InvalidMessageIsDroppedAndConnectionClosedAsync()
        {
            using var cts = new CancellationTokenSource(s_timeout);
            using (var peer = new RawUaTcpPeer(m_url))
            {
                await peer.ConnectAsync().ConfigureAwait(false);
                byte[] garbage = new byte[64];
                new Random(4711).NextBytes(garbage);
                garbage[0] = (byte)'X';
                await peer.SendAsync(garbage, cts.Token).ConfigureAwait(false);
                await AssertRejectedAndClosedAsync(peer, "garbage", cts.Token).ConfigureAwait(false);
            }
            using (var peer = new RawUaTcpPeer(m_url))
            {
                await peer.ConnectAsync().ConfigureAwait(false);
                Assert.That(await peer.HelloAsync(cts.Token).ConfigureAwait(false), Is.EqualTo(TcpMessageType.Acknowledge));
                // A message chunk whose size field is far beyond the negotiated buffer.
                byte[] oversized = new byte[16];
                BitConverter.GetBytes(TcpMessageType.Message | TcpMessageType.Final).CopyTo(oversized, 0);
                BitConverter.GetBytes(int.MaxValue).CopyTo(oversized, 4);
                await peer.SendAsync(oversized, cts.Token).ConfigureAwait(false);
                await AssertRejectedAndClosedAsync(peer, "an oversized chunk", cts.Token).ConfigureAwait(false);
            }
            await AssertServerServesClientsAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// 003: a Read of more nodes than MaxNodesPerRead is rejected with
        /// Bad_TooManyOperations and nothing is read.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Strict Message Handling | 003")]
        public async Task RequestAboveOperationLimitIsRejectedAsync()
        {
            // The client splits large reads by the server's limits, so the
            // request goes to the server's service interface directly.
            (RequestHeader header, SecureChannelContext context) = await m_server.Server
                .CreateAndActivateSessionAsync(TestContext.CurrentContext.Test.Name).ConfigureAwait(false);
            try
            {
                uint limit = m_server.Config.ServerConfiguration!.OperationLimits!.MaxNodesPerRead;
                ReadValueId[] nodes = [.. Enumerable.Range(0, (int)limit + 1).Select(_ => new ReadValueId
                {
                    NodeId = VariableIds.Server_ServerStatus_CurrentTime,
                    AttributeId = Attributes.Value
                })];
                ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.Server.ReadAsync(context, header, 0, TimestampsToReturn.Neither, nodes.ToArrayOf(),
                        RequestLifetime.None).ConfigureAwait(false));
                Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
            }
            finally
            {
                await m_server.Server.CloseSessionAsync(context, header, CancellationToken.None).ConfigureAwait(false);
            }
            await AssertServerServesClientsAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// 004: a Write of an array longer than the server's MaxArrayLength is
        /// not processed: the request fails and the stored value is unchanged.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Strict Message Handling | 004")]
        public async Task ArrayAboveMaxArrayLengthIsNotProcessedAsync()
        {
            await AssertOversizedWriteIsNotProcessedAsync(
                "Scalar_Static_Arrays_Int32",
                new Variant(Enumerable.Range(0, kMaxArrayLength * 2).ToArray().ToArrayOf())).ConfigureAwait(false);
        }

        /// <summary>
        /// 005: a Write of a string longer than the server's MaxStringLength
        /// is not processed.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Strict Message Handling | 005")]
        public async Task StringAboveMaxStringLengthIsNotProcessedAsync()
        {
            await AssertOversizedWriteIsNotProcessedAsync(
                "Scalar_Static_String",
                new Variant(new string('x', kMaxStringLength * 2))).ConfigureAwait(false);
        }

        /// <summary>
        /// 006: the server waits before it answers an invalid message with an
        /// Error message or closes the socket (OPC 10000-2 6.3), whichever
        /// check failed.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Strict Message Handling | 006")]
        public async Task ConnectionIsClosedAfterDelayAsync()
        {
            using var cts = new CancellationTokenSource(s_timeout);
            byte[] garbage = new byte[64];
            garbage[0] = (byte)'X';
            await AssertAnswerIsDelayedAsync(
                "bytes that are not a UA-TCP message",
                hello: false,
                peer => peer.SendAsync(garbage, cts.Token),
                cts.Token).ConfigureAwait(false);
            await AssertAnswerIsDelayedAsync(
                "a service message before Hello",
                hello: false,
                peer => peer.SendMessageAsync(1, 1, cts.Token),
                cts.Token).ConfigureAwait(false);
            await AssertAnswerIsDelayedAsync(
                "a service message before OpenSecureChannel",
                hello: true,
                peer => peer.SendMessageAsync(1, 1, cts.Token),
                cts.Token).ConfigureAwait(false);
            await AssertServerServesClientsAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// 007: messages in the wrong order are rejected: OpenSecureChannel
        /// before Hello, and a service message before OpenSecureChannel, both
        /// end with an Error message or a closed socket.
        /// </summary>
        [Test]
        [Property("Compliance", "Best Practice – Strict Message Handling | 007")]
        public async Task MessagesInWrongOrderAreRejectedAsync()
        {
            using var cts = new CancellationTokenSource(s_timeout);
            using (var peer = new RawUaTcpPeer(m_url))
            {
                await peer.ConnectAsync().ConfigureAwait(false);
                try
                {
                    uint answer = await peer.OpenAsync(3_600_000, cts.Token).ConfigureAwait(false);
                    Assert.That(answer, Is.EqualTo(TcpMessageType.Error), "OpenSecureChannel before Hello");
                }
                catch (IOException)
                {
                    // closed without an answer
                }
                catch (SocketException) when (!cts.IsCancellationRequested)
                {
                    // reset without an answer
                }
                Assert.That(await peer.IsClosedByServerAsync(cts.Token).ConfigureAwait(false), Is.True,
                    "the server closes the connection after OpenSecureChannel before Hello");
            }
            using (var peer = new RawUaTcpPeer(m_url))
            {
                await peer.ConnectAsync().ConfigureAwait(false);
                Assert.That(await peer.HelloAsync(cts.Token).ConfigureAwait(false), Is.EqualTo(TcpMessageType.Acknowledge));
                await peer.SendMessageAsync(1, 1, cts.Token).ConfigureAwait(false);
                await AssertRejectedAndClosedAsync(peer, "a service message before OpenSecureChannel", cts.Token)
                    .ConfigureAwait(false);
            }
            using (var peer = new RawUaTcpPeer(m_url))
            {
                await peer.ConnectAsync().ConfigureAwait(false);
                Assert.That(await peer.HelloAsync(cts.Token).ConfigureAwait(false), Is.EqualTo(TcpMessageType.Acknowledge));
                Assert.That(await peer.HelloAsync(cts.Token).ConfigureAwait(false), Is.EqualTo(TcpMessageType.Error),
                    "a second Hello on the same connection is rejected");
            }
            await AssertServerServesClientsAsync().ConfigureAwait(false);
        }

        private async Task AssertAnswerIsDelayedAsync(
            string message,
            bool hello,
            Func<RawUaTcpPeer, Task> sendAsync,
            CancellationToken ct)
        {
            using var peer = new RawUaTcpPeer(m_url);
            await peer.ConnectAsync().ConfigureAwait(false);
            if (hello)
            {
                Assert.That(await peer.HelloAsync(ct).ConfigureAwait(false), Is.EqualTo(TcpMessageType.Acknowledge));
            }
            var stopwatch = Stopwatch.StartNew();
            await sendAsync(peer).ConfigureAwait(false);
            await peer.ReadUntilErrorOrCloseAsync(ct).ConfigureAwait(false);
            TimeSpan answered = stopwatch.Elapsed;
            Assert.That(await peer.IsClosedByServerAsync(ct).ConfigureAwait(false), Is.True,
                "the server closes the connection after " + message);
            // Only the lower bound is asserted, with slack for the timer resolution.
            Assert.That(answered.TotalMilliseconds, Is.GreaterThan(kTransportErrorDelay - 100),
                "the server waits before it answers " + message);
        }

        /// <summary>
        /// The server's only answer is an Error message with a Bad code or
        /// none at all, and it closes the connection.
        /// </summary>
        private static async Task AssertRejectedAndClosedAsync(RawUaTcpPeer peer, string message, CancellationToken ct)
        {
            uint? error = await peer.ReadUntilErrorOrCloseAsync(ct).ConfigureAwait(false);
            Assert.That(error is null || StatusCode.IsBad(error.Value), Is.True,
                $"{message} is answered with error 0x{error:X8}");
            Assert.That(await peer.IsClosedByServerAsync(ct).ConfigureAwait(false), Is.True,
                $"the server closes the connection after {message}");
        }

        private async Task AssertOversizedWriteIsNotProcessedAsync(string name, Variant value)
        {
            Client.ISession session = await ConnectAsync().ConfigureAwait(false);
            ushort ns = session.NamespaceUris.GetIndexOrAppend(kReferenceServerNamespace);
            var nodeId = new NodeId(name, ns);
            DataValue before = await session.ReadValueAsync(nodeId).ConfigureAwait(false);
            try
            {
                WriteValue[] writes = [new WriteValue { NodeId = nodeId, AttributeId = Attributes.Value, Value = new DataValue(value) }];
                StatusCode result;
                try
                {
                    WriteResponse response = await session
                        .WriteAsync(null, writes.ToArrayOf(), CancellationToken.None)
                        .ConfigureAwait(false);
                    result = response.Results[0];
                }
                catch (ServiceResultException sre)
                {
                    result = sre.StatusCode;
                }
                Assert.That(result, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded), "the oversized value is rejected");
            }
            finally
            {
                await CloseAsync(session).ConfigureAwait(false);
            }

            Client.ISession check = await ConnectAsync().ConfigureAwait(false);
            try
            {
                DataValue after = await check.ReadValueAsync(nodeId).ConfigureAwait(false);
                Assert.That(after.WrappedValue, Is.EqualTo(before.WrappedValue), "the stored value is unchanged");
            }
            finally
            {
                await CloseAsync(check).ConfigureAwait(false);
            }
        }

        private async Task AssertServerServesClientsAsync()
        {
            Client.ISession session = await ConnectAsync().ConfigureAwait(false);
            try
            {
                DataValue state = await session.ReadValueAsync(VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(state.StatusCode), Is.True, state.StatusCode.ToString());
                var description = new BrowseDescription
                {
                    NodeId = ObjectIds.ObjectsFolder,
                    BrowseDirection = BrowseDirection.Forward,
                    ResultMask = (uint)BrowseResultMask.All
                };
                BrowseResponse browse = await session.BrowseAsync(null, null, 0,
                    new[] { description }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(browse.Results[0].StatusCode), Is.True);
            }
            finally
            {
                await CloseAsync(session).ConfigureAwait(false);
            }
        }

        private Task<Client.ISession> ConnectAsync()
        {
            return m_client.ConnectAsync(m_url, SecurityPolicies.None);
        }

        private static async Task CloseAsync(Client.ISession session)
        {
            try
            {
                if (session.Connected)
                {
                    await session.CloseAsync().ConfigureAwait(false);
                }
            }
            catch (ServiceResultException)
            {
                // the channel may have been closed by the server
            }
            session.Dispose();
        }
    }
}
