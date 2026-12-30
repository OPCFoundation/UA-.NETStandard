// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.Sessions.Tests
{
    /// <summary>
    /// Verifies over the HTTPS-JSON transport that a service stops building its results
    /// once they cannot fit the message size limit of the server.
    /// </summary>
    [TestFixture]
    [Category("HttpsJsonIntegration")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class HttpsJsonResponseBudgetTests
    {
        private const int kMaxMessageSize = 2 * 1024 * 1024;
        private ServerFixture<ReferenceServer> m_serverFixture;
        private ClientFixture m_clientFixture;
        private ISession m_session;
        private string m_pkiRoot;

        [OneTimeSetUp]
        public async Task OneTimeSetUpAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            m_pkiRoot = Path.GetTempPath() + Path.GetRandomFileName();

            m_serverFixture = new ServerFixture<ReferenceServer>(t => new ReferenceServer(t))
            {
                AutoAccept = true,
                SecurityNone = true,
                UriScheme = Utils.UriSchemeOpcHttps,
                HttpsMutualTls = false,
                TraceMasks = Utils.TraceMasks.Error | Utils.TraceMasks.Security
            };
            await m_serverFixture.LoadConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            m_serverFixture.Config.TransportQuotas!.MaxMessageSize = kMaxMessageSize;
            // an HTTPS endpoint without mutual TLS does not offer the anonymous policy.
            m_serverFixture.Config.ServerConfiguration!.UserTokenPolicies =
                [new UserTokenPolicy(UserTokenType.UserName)];
            ReferenceServer server = await m_serverFixture.StartAsync(m_pkiRoot).ConfigureAwait(false);

            m_clientFixture = new ClientFixture(telemetry: telemetry)
            {
                SessionTimeout = 120_000,
                OperationTimeout = 120_000
            };
            await m_clientFixture.LoadClientConfigurationAsync(m_pkiRoot).ConfigureAwait(false);
            // the password is protected by TLS only.
            m_clientFixture.Config.SecurityConfiguration.AllowUnencryptedUserNameTokens = true;

            EndpointDescription endpoint = CoreUtils.Clone(server.GetEndpoints()
                .ToArray()!
                .First(ep => ep.TransportProfileUri == Profiles.HttpsJsonTransport))!;
            endpoint.EndpointUrl = Utils.ReplaceLocalhost(
                $"opc.https://localhost:{m_serverFixture.Port.ToString(CultureInfo.InvariantCulture)}/" +
                nameof(ReferenceServer));
            var configuration = EndpointConfiguration.Create(m_clientFixture.Config);
            configuration.OperationTimeout = 120_000;
            m_session = await m_clientFixture.ConnectAsync(
                new ConfiguredEndpoint(null, endpoint, configuration),
                new UserIdentity("user1", "password"u8.ToArray())).ConfigureAwait(false);
            // the client sends each request as it is: the server has no operation limits.
            m_session.OperationLimits.MaxNodesPerBrowse = 0;
        }

        [OneTimeTearDown]
        public async Task OneTimeTearDownAsync()
        {
            if (m_session != null)
            {
                await m_session.CloseAsync().ConfigureAwait(false);
                m_session.Dispose();
            }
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
            catch (IOException)
            {
                // best-effort cleanup
            }
        }

        /// <summary>
        /// A Browse of many nodes without a limit of references per node fails before the
        /// references of all nodes are built.
        /// </summary>
        [Test]
        public async Task BrowseWhoseReferencesExceedTheMessageSizeLimitStopsEarlyAsync()
        {
            var description = new BrowseDescription
            {
                NodeId = DataTypeIds.Structure,
                BrowseDirection = BrowseDirection.Forward,
                IncludeSubtypes = true,
                ResultMask = (uint)BrowseResultMask.All
            };
            BrowseResponse single = await m_session.BrowseAsync(
                null, null, 0, new[] { description }, CancellationToken.None).ConfigureAwait(false);
            Assert.That(single.Results[0].References.Count, Is.GreaterThan(50));

            BrowseDescription[] nodes = [.. Enumerable.Repeat(description, 25_000)];
            (StatusCode status, long allocated) = await MeasureAsync(
                () => m_session.BrowseAsync(null, null, 0, nodes, CancellationToken.None).AsTask())
                .ConfigureAwait(false);

            Assert.That(status, Is.EqualTo(StatusCodes.BadResponseTooLarge));
            // building the references of every node allocates several GB; the request alone
            // allocates several times its 1.5 MB in the client and the server.
            Assert.That(allocated, Is.LessThan(64L * kMaxMessageSize));
        }

        /// <summary>
        /// Runs a request that fails and returns its status and the bytes the process
        /// allocated meanwhile.
        /// </summary>
        private static async Task<(StatusCode Status, long Allocated)> MeasureAsync<T>(Func<Task<T>> request)
        {
            long before = GetTotalAllocatedBytes();
            StatusCode status = StatusCodes.Good;
            try
            {
                await request().ConfigureAwait(false);
            }
            catch (ServiceResultException e)
            {
                status = e.StatusCode;
            }
            long allocated = GetTotalAllocatedBytes() - before;
            return (status, allocated);
        }

        /// <summary>
        /// The bytes allocated by the process so far; zero on .NET Framework, which has no
        /// process-wide counter: only the status is checked there.
        /// </summary>
        private static long GetTotalAllocatedBytes()
        {
#if NETFRAMEWORK
            return 0;
#else
            return GC.GetTotalAllocatedBytes(precise: true);
#endif
        }
    }
}
