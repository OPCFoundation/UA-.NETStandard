// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.Lds.Tests
{
    /// <summary>
    /// Compliance tests of FindServers and GetEndpoints with hostile or oversized
    /// endpointUrl parameters, and with alternative host names, against the
    /// in-process reference server.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("DiscoveryServices")]
    public sealed class DiscoveryPayloadTests : TestFixture
    {
        private const string InjectionUrl =
            "http://127.0.0.1/..%255c..%255c/winnt/system32/cmd.exe?/c+dir+\\";

        [Description("FindServers with an endpointUrl that tries to execute code: the Server answers normally and does not echo the payload.")]
        [Test]
        [Property("Compliance", "Discovery Find Servers Self | 007")]
        public async Task FindServersWithCodeInjectionEndpointUrlAsync()
        {
            using DiscoveryClient client = await CreateClientAsync().ConfigureAwait(false);
            FindServersResponse response = await client
                .FindServersAsync(null, InjectionUrl, default, default, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            Assert.That(response.Servers.Count, Is.GreaterThan(0));
            foreach (ApplicationDescription server in response.Servers)
            {
                Assert.That(server.DiscoveryUrls.ToArray()!.Any(u => u.IndexOf("cmd.exe", StringComparison.OrdinalIgnoreCase) >= 0),
                    Is.False);
            }
            await AssertServerStillAnswersAsync().ConfigureAwait(false);
        }

        [Description("GetEndpoints with an endpointUrl that tries to execute code: the Server returns its default endpoints and does not echo the payload.")]
        [Test]
        [Property("Compliance", "Discovery Get Endpoints | 018")]
        public async Task GetEndpointsWithCodeInjectionEndpointUrlAsync()
        {
            using DiscoveryClient client = await CreateClientAsync().ConfigureAwait(false);
            GetEndpointsResponse response = await client
                .GetEndpointsAsync(null, InjectionUrl, default, default, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            Assert.That(response.Endpoints.Count, Is.GreaterThan(0));
            Assert.That(response.Endpoints.ToArray()!.Any(e =>
                e.EndpointUrl!.IndexOf("cmd.exe", StringComparison.OrdinalIgnoreCase) >= 0), Is.False);
            await AssertServerStillAnswersAsync().ConfigureAwait(false);
        }

        [Description("FindServers with a 4096 KB endpointUrl: the request is rejected with a Bad status and the Server keeps working.")]
        [Test]
        [Property("Compliance", "Discovery Find Servers Self | 006")]
        public async Task FindServersWithHugeEndpointUrlIsRejectedAsync()
        {
            string url = ServerUrl + "/" + new string('a', 4096 * 1024);
            using DiscoveryClient client = await CreateClientAsync(allowHugeMessages: true).ConfigureAwait(false);

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await client.FindServersAsync(null, url, default, default, CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false))!;
            TestContext.Out.WriteLine($"FindServers with a 4 MB endpointUrl: {ex.StatusCode}");
            Assert.That(StatusCode.IsBad(ex.StatusCode), Is.True);
            Assert.That(ex.StatusCode, Is.Not.EqualTo(StatusCodes.BadRequestTooLarge),
                "the request reaches the Server, whose string limit rejects it");

            await AssertServerStillAnswersAsync().ConfigureAwait(false);
        }

        [Description("GetEndpoints with an endpointUrl nearly the size of the channel buffer: the Server answers Good with its endpoints.")]
        [Test]
        [Property("Compliance", "Discovery Get Endpoints | 016")]
        public async Task GetEndpointsWithBufferSizedEndpointUrlAsync()
        {
            using DiscoveryClient client = await CreateClientAsync().ConfigureAwait(false);
            GetEndpointsResponse response = await client
                .GetEndpointsAsync(null, BufferSizedUrl(), default, default, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            Assert.That(response.Endpoints.Count, Is.GreaterThan(0));
        }

        [Description("Repeat GetEndpoints with a buffer-sized endpointUrl 100 times at maximum speed: every call succeeds.")]
        [Test]
        [Property("Compliance", "Discovery Get Endpoints | 015")]
        public async Task GetEndpointsWithBufferSizedEndpointUrlRepeatedAsync()
        {
            string url = BufferSizedUrl();
            using DiscoveryClient client = await CreateClientAsync().ConfigureAwait(false);
            var stopwatch = Stopwatch.StartNew();
            for (int ii = 0; ii < 100; ii++)
            {
                GetEndpointsResponse response = await client
                    .GetEndpointsAsync(null, url, default, default, CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True, $"iteration {ii}");
                Assert.That(response.Endpoints.Count, Is.GreaterThan(0), $"iteration {ii}");
            }
            TestContext.Out.WriteLine($"100 GetEndpoints with a {url.Length} character endpointUrl: {stopwatch.ElapsedMilliseconds} ms");
            Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(60)));
        }

        [Description("GetEndpoints for each host name of the system (localhost, 127.0.0.1, the computer name): every call returns endpoints.")]
        [Test]
        [Property("Compliance", "Discovery Get Endpoints | 009")]
        public async Task GetEndpointsForEachHostNameAsync()
        {
            string[] hosts = ["localhost", "127.0.0.1", Utils.GetHostName()];
            foreach (string host in hosts)
            {
                var url = new UriBuilder(ServerUrl) { Host = host }.Uri;
                var configuration = EndpointConfiguration.Create(ClientFixture.Config);
                using DiscoveryClient client = await DiscoveryClient
                    .CreateAsync(url, configuration, Telemetry, ct: CancellationToken.None)
                    .ConfigureAwait(false);
                GetEndpointsResponse response = await client
                    .GetEndpointsAsync(null, url.ToString(), default, default, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True, host);
                Assert.That(response.Endpoints.Count, Is.GreaterThan(0), host);
                TestContext.Out.WriteLine(
                    $"{host}: {string.Join(", ", response.Endpoints.ToArray()!.Select(e => e.EndpointUrl).Distinct())}");
            }
        }

        /// <summary>
        /// Lets a request with a 4 MB string reach the server decoder: the message
        /// limit is raised above it, the string limit stays at 1 MB.
        /// </summary>
        protected override void ConfigureServer(ApplicationConfiguration configuration)
        {
            configuration.TransportQuotas!.MaxMessageSize = 16 * 1024 * 1024;
        }

        /// <summary>
        /// An endpointUrl of the server that, with the request around it, nearly
        /// fills one 64 KB message chunk.
        /// </summary>
        private string BufferSizedUrl()
        {
            string prefix = ServerUrl + "/";
            return prefix + new string('a', 60 * 1024 - prefix.Length);
        }

        private async Task<DiscoveryClient> CreateClientAsync(bool allowHugeMessages = false)
        {
            var configuration = EndpointConfiguration.Create(ClientFixture.Config);
            if (allowHugeMessages)
            {
                // let the request leave the client, the server limits must reject it.
                configuration.MaxMessageSize = 64 * 1024 * 1024;
                configuration.MaxStringLength = 16 * 1024 * 1024;
            }
            return await DiscoveryClient
                .CreateAsync(ServerUrl, configuration, Telemetry, ct: CancellationToken.None)
                .ConfigureAwait(false);
        }

        private async Task AssertServerStillAnswersAsync()
        {
            using DiscoveryClient client = await CreateClientAsync().ConfigureAwait(false);
            ArrayOf<ApplicationDescription> servers = await client
                .FindServersAsync(default, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(servers.Count, Is.GreaterThan(0), "the Server still answers FindServers");
        }
    }
}
