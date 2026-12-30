// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Two servers in one process each apply their own
    /// <see cref="SecurityConfiguration.NonceLength"/> (RT-7). The length used
    /// to be pushed into the process wide <c>Nonce.SetMinNonceValue</c>, so the
    /// server started last set the Session nonce length of every server.
    /// </summary>
    [TestFixture]
    [Category("Session")]
    [NonParallelizable]
    public sealed class PerServerNonceLengthTests
    {
        private const int kStrictNonceLength = 64;
        private const int kLenientNonceLength = 32;

        /// <summary>
        /// The stricter server is started first, the lenient one second. A
        /// 48 byte client nonce is rejected by the stricter server and accepted
        /// by the other, and each server issues Session nonces of its own length.
        /// </summary>
        [Test]
        public async Task EachServerEnforcesItsOwnNonceLengthAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            string pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();
            ServerFixture<StandardServer> strict = CreateServerFixture();
            ServerFixture<StandardServer> lenient = CreateServerFixture();
            using var client = new ClientFixture(telemetry);
            try
            {
                await strict.LoadConfigurationAsync(pkiRoot).ConfigureAwait(false);
                strict.Config.SecurityConfiguration.NonceLength = kStrictNonceLength;
                StandardServer strictServer = await strict.StartAsync(pkiRoot).ConfigureAwait(false);

                await lenient.LoadConfigurationAsync(pkiRoot).ConfigureAwait(false);
                lenient.Config.SecurityConfiguration.NonceLength = kLenientNonceLength;
                StandardServer lenientServer = await lenient.StartAsync(pkiRoot).ConfigureAwait(false);

                await client.LoadClientConfigurationAsync(pkiRoot).ConfigureAwait(false);

                // 48 bytes: too short for the strict server, enough for the lenient one.
                client.Config.SecurityConfiguration.NonceLength = 48;
                ServiceResultException rejected = await Assert.ThrowsAsync<ServiceResultException>(
                    async () => await ConnectAsync(client, strict).ConfigureAwait(false));
                Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadNonceInvalid));

                Client.ISession accepted = await ConnectAsync(client, lenient).ConfigureAwait(false);
                try
                {
                    Assert.That(
                        GetServerNonceLength(lenientServer),
                        Is.EqualTo(kLenientNonceLength),
                        "the lenient server issues Session nonces of its own length");
                }
                finally
                {
                    await accepted.CloseAsync().ConfigureAwait(false);
                    accepted.Dispose();
                }

                // A nonce of the strict length is accepted by the strict server, and the
                // Session nonce it issues keeps its own length after the lenient start.
                client.Config.SecurityConfiguration.NonceLength = kStrictNonceLength;
                Client.ISession strictSession = await ConnectAsync(client, strict).ConfigureAwait(false);
                try
                {
                    Assert.That(
                        GetServerNonceLength(strictServer),
                        Is.EqualTo(kStrictNonceLength),
                        "starting the lenient server must not change the strict server's nonce length");
                }
                finally
                {
                    await strictSession.CloseAsync().ConfigureAwait(false);
                    strictSession.Dispose();
                }
            }
            finally
            {
                await lenient.StopAsync().ConfigureAwait(false);
                await strict.StopAsync().ConfigureAwait(false);
                try
                {
                    Directory.Delete(pkiRoot, recursive: true);
                }
                catch (IOException)
                {
                    // best-effort cleanup
                }
                catch (UnauthorizedAccessException)
                {
                    // best-effort cleanup
                }
            }
        }

        private static ServerFixture<StandardServer> CreateServerFixture()
        {
            return new ServerFixture<StandardServer>(t => new StandardServer(t))
            {
                AutoAccept = true,
                SecurityNone = true
            };
        }

        private static async Task<Client.ISession> ConnectAsync(
            ClientFixture client,
            ServerFixture<StandardServer> server)
        {
            var url = new Uri(
                Utils.UriSchemeOpcTcp +
                "://localhost:" +
                server.Port.ToString(CultureInfo.InvariantCulture));
            ConfiguredEndpoint endpoint = await client
                .GetEndpointAsync(url, SecurityPolicies.Basic256Sha256)
                .ConfigureAwait(false);
            // Connect once, without the fixture's retry loop: a rejected nonce is final.
            return await client.ConnectAsync(endpoint).ConfigureAwait(false);
        }

        private static int GetServerNonceLength(StandardServer server)
        {
            ISession session = server.CurrentInstance.SessionManager.GetSessions()[0];
            return ((Opc.Ua.Server.Session)session).GetServerNonceData().Length;
        }
    }
}
