// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Lds.Tests
{
    /// <summary>
    /// Test cases of the website CUs "Discovery Accept Registrations",
    /// "Discovery Accept Registrations Security" and "Discovery Find Servers
    /// Filter" (test suite 3335) against the in-process LDS. The CTT has only
    /// manual scripts for most of them. The registering client is the test
    /// client, so the registered ServerUri is its ApplicationUri (OPC 10000-4
    /// §5.5.5: the LDS checks it against the client certificate).
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("DiscoveryServices")]
    [NonParallelizable]
    public sealed class GdsAreaAcceptRegistrationsComplianceTests : LdsTestFixture
    {
        private const string Accept = "Discovery Accept Registrations | ";
        private const string Security = "Discovery Accept Registrations Security | ";
        private const string Filter = "Discovery Find Servers Filter | ";
        private const string MdnsName = "GdsAreaTestServer";
        private static readonly string[] s_da = ["DA"];
        private static readonly string[] s_daAcHd = ["DA", "AC", "HD"];
        private static readonly string[] s_daServers = ["ServerDa", "ServerDaHd"];
        private static readonly string[] s_daHdServers = ["ServerDaHd"];
        private static readonly string[] s_acServers = ["ServerAc"];

        private string ClientUri => ClientFixture.Config.ApplicationUri!;

        private string LdsUri => ServerFixture.Config.ApplicationUri!;

        [Test]
        [Property("Compliance", Accept + "001")]
        [Property("Compliance", Accept + "023")]
        public async Task NoRegistrationsListsOnlyTheDiscoveryServerAsync()
        {
            ArrayOf<ApplicationDescription> servers = await FindServersAsync().ConfigureAwait(false);
            Assert.That(servers.ToArray()!.Select(s => s.ApplicationUri), Is.EqualTo(new[] { LdsUri }), "only the LDS itself");
            Assert.That(servers.ToArray()!.Any(s => s.ApplicationUri == ClientUri), Is.False);

            (ServerOnNetwork[] records, _) = await FindServersOnNetworkAsync(0, 0).ConfigureAwait(false);
            Assert.That(records.Any(r => r.ServerName == MdnsName), Is.False);
        }

        [Test]
        [Property("Compliance", Accept + "002")]
        [Property("Compliance", Accept + "006")]
        [Property("Compliance", Accept + "009")]
        [Property("Compliance", Accept + "010")]
        [Property("Compliance", Accept + "012")]
        public async Task RegisterServer2OnlineAndOfflineAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            RegisterServer2Response response = await registration.RegisterServer2Async(
                null, NewServer(isOnline: true), Mdns(MdnsName, "DA"), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.ConfigurationResults.ToArray()!.All(StatusCode.IsGood), Is.True);

            ApplicationDescription server = await SingleRegisteredAsync().ConfigureAwait(false);
            Assert.That(server.ApplicationType, Is.EqualTo(ApplicationType.Server));
            ServerOnNetwork record = (await FindServersOnNetworkAsync(0, 0).ConfigureAwait(false)).Records
                .Single(r => r.ServerName == MdnsName);
            Assert.That(record.ServerCapabilities.ToArray(), Is.EqualTo(s_da));

            await registration.RegisterServer2Async(
                null, NewServer(isOnline: false), Mdns(MdnsName, "DA"), CancellationToken.None).ConfigureAwait(false);
            Assert.That((await FindServersAsync().ConfigureAwait(false)).ToArray()!.Any(s => s.ApplicationUri == ClientUri),
                Is.False);
            Assert.That((await FindServersOnNetworkAsync(0, 0).ConfigureAwait(false)).Records.Any(r => r.ServerName == MdnsName),
                Is.False);
        }

        [Test]
        [Property("Compliance", Accept + "003")]
        [Property("Compliance", Accept + "004")]
        [Property("Compliance", Accept + "005")]
        public async Task FindServersOnNetworkPagesByRecordIdAsync()
        {
            SeedRecord("urn:test:a", "ServerA", "opc.tcp://host-a:4840", "DA");
            SeedRecord("urn:test:b", "ServerB", "opc.tcp://host-b:4840", "HD");
            SeedRecord("urn:test:c", "ServerC", "opc.tcp://host-c:4840", "AC");

            (ServerOnNetwork[] all, _) = await FindServersOnNetworkAsync(0, 0).ConfigureAwait(false);
            Assert.That(all, Has.Length.GreaterThanOrEqualTo(3));

            (ServerOnNetwork[] first, _) = await FindServersOnNetworkAsync(0, 1).ConfigureAwait(false);
            Assert.That(first, Has.Length.EqualTo(1));
            Assert.That(first[0].RecordId, Is.EqualTo(all.Min(r => r.RecordId)));

            // OPC 10000-4 §5.4.3: only records with a RecordId greater than
            // startingRecordId are returned.
            uint[] ids = all.Select(r => r.RecordId).OrderBy(id => id).ToArray();
            uint highest = ids[^1];
            Assert.That((await FindServersOnNetworkAsync(highest, 1).ConfigureAwait(false)).Records, Is.Empty);
            (ServerOnNetwork[] last, _) = await FindServersOnNetworkAsync(ids[^2], 1).ConfigureAwait(false);
            Assert.That(last, Has.Length.EqualTo(1));
            Assert.That(last[0].RecordId, Is.EqualTo(highest));
        }

        [Test]
        [Property("Compliance", Accept + "011")]
        [Property("Compliance", Accept + "021")]
        public async Task RegisterServer2WithSeveralCapabilitiesAndAnyMdnsNameAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            string mdnsName = "Lorem" + Guid.NewGuid().ToString("N")[..10];
            RegisterServer2Response response = await registration.RegisterServer2Async(
                null, NewServer(isOnline: true), Mdns(mdnsName, "DA", "AC", "HD"), CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.ConfigurationResults.ToArray()!.All(StatusCode.IsGood), Is.True);
            ServerOnNetwork record = (await FindServersOnNetworkAsync(0, 0).ConfigureAwait(false)).Records
                .Single(r => r.ServerName == mdnsName);
            Assert.That(record.ServerCapabilities.ToArray(), Is.EquivalentTo(s_daAcHd));
        }

        [Test]
        [Property("Compliance", Accept + "013")]
        [Property("Compliance", Accept + "019")]
        [Property("Compliance", Accept + "029")]
        [Property("Compliance", Accept + "035")]
        [Property("Compliance", Accept + "036")]
        public async Task SemaphoreFileControlsTheRegistrationAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            string missing = Path.Combine(Path.GetTempPath(), "gds-area-missing-" + Guid.NewGuid().ToString("N") + ".sem");

            // 019/035: a semaphore file that does not exist means the server
            // is not online (OPC 10000-12 §4.3.6): it is not listed.
            RegisteredServer withMissing = NewServer(isOnline: true);
            withMissing.SemaphoreFilePath = missing;
            ServiceResultException? missing2 = await CatchAsync(
                () => registration.RegisterServer2Async(null, withMissing, Mdns(MdnsName, "DA"), CancellationToken.None))
                .ConfigureAwait(false);
            ServiceResultException? missing1 = await CatchAsync(
                () => registration.RegisterServerAsync(null, withMissing, CancellationToken.None)).ConfigureAwait(false);
            TestContext.Out.WriteLine($"missing semaphore: RegisterServer2 {missing2?.StatusCode}, RegisterServer {missing1?.StatusCode}");
            Assert.That(missing2 == null || missing2.StatusCode == StatusCodes.BadSemaphoreFileMissing, Is.True);
            Assert.That(missing1 == null || missing1.StatusCode == StatusCodes.BadSemaphoreFileMissing, Is.True);
            Assert.That((await FindServersAsync().ConfigureAwait(false)).ToArray()!.Any(s => s.ApplicationUri == ClientUri),
                Is.False);

            string semaphore = Path.Combine(Path.GetTempPath(), "gds-area-" + Guid.NewGuid().ToString("N") + ".sem");
            File.WriteAllText(semaphore, "semaphore");
            try
            {
                // 036: an existing semaphore file registers the server.
                RegisteredServer online = NewServer(isOnline: true);
                online.SemaphoreFilePath = semaphore;
                await registration.RegisterServer2Async(null, online, Mdns(MdnsName, "DA"), CancellationToken.None)
                    .ConfigureAwait(false);
                await SingleRegisteredAsync().ConfigureAwait(false);

                // 013/029: IsOnline FALSE removes the registration even though
                // the semaphore file still exists.
                RegisteredServer offline = NewServer(isOnline: false);
                offline.SemaphoreFilePath = semaphore;
                await registration.RegisterServer2Async(null, offline, Mdns(MdnsName, "DA"), CancellationToken.None)
                    .ConfigureAwait(false);
                Assert.That((await FindServersAsync().ConfigureAwait(false)).ToArray()!.Any(s => s.ApplicationUri == ClientUri),
                    Is.False);
                await registration.RegisterServerAsync(null, online, CancellationToken.None).ConfigureAwait(false);
                await SingleRegisteredAsync().ConfigureAwait(false);
                await registration.RegisterServerAsync(null, offline, CancellationToken.None).ConfigureAwait(false);
                Assert.That((await FindServersAsync().ConfigureAwait(false)).ToArray()!.Any(s => s.ApplicationUri == ClientUri),
                    Is.False);
            }
            finally
            {
                File.Delete(semaphore);
            }
        }

        [Test]
        [Property("Compliance", Accept + "014")]
        [Property("Compliance", Accept + "030")]
        public async Task MismatchedServerUriIsRejectedAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            RegisteredServer server = NewServer(isOnline: true);
            server.ServerUri = "urn:localhost:opcfoundation.org:SomeOtherServer";
            await AssertStatusAsync(
                () => registration.RegisterServer2Async(null, server, Mdns(MdnsName, "DA"), CancellationToken.None),
                StatusCodes.BadServerUriInvalid).ConfigureAwait(false);
            await AssertStatusAsync(
                () => registration.RegisterServerAsync(null, server, CancellationToken.None),
                StatusCodes.BadServerUriInvalid).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Accept + "015")]
        [Property("Compliance", Accept + "031")]
        public async Task InvalidServerUriIsRejectedAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            RegisteredServer server = NewServer(isOnline: true);
            server.ServerUri = "not a valid uri";
            await AssertStatusAsync(
                () => registration.RegisterServer2Async(null, server, Mdns(MdnsName, "DA"), CancellationToken.None),
                StatusCodes.BadServerUriInvalid).ConfigureAwait(false);
            await AssertStatusAsync(
                () => registration.RegisterServerAsync(null, server, CancellationToken.None),
                StatusCodes.BadServerUriInvalid).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Accept + "016")]
        [Property("Compliance", Accept + "032")]
        public async Task EmptyServerNameIsRejectedAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            RegisteredServer server = NewServer(isOnline: true);
            server.ServerNames = default;
            await AssertStatusAsync(
                () => registration.RegisterServer2Async(null, server, Mdns(MdnsName, "DA"), CancellationToken.None),
                StatusCodes.BadServerNameMissing).ConfigureAwait(false);
            await AssertStatusAsync(
                () => registration.RegisterServerAsync(null, server, CancellationToken.None),
                StatusCodes.BadServerNameMissing).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Accept + "017")]
        [Property("Compliance", Accept + "033")]
        public async Task ClientApplicationTypeIsRejectedAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            RegisteredServer server = NewServer(isOnline: true);
            server.ServerType = ApplicationType.Client;
            await AssertStatusAsync(
                () => registration.RegisterServer2Async(null, server, Mdns(MdnsName, "DA"), CancellationToken.None),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
            await AssertStatusAsync(
                () => registration.RegisterServerAsync(null, server, CancellationToken.None),
                StatusCodes.BadInvalidArgument).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Accept + "018")]
        [Property("Compliance", Accept + "034")]
        public async Task EmptyDiscoveryUrlsAreRejectedAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            RegisteredServer server = NewServer(isOnline: true);
            server.DiscoveryUrls = default;
            await AssertStatusAsync(
                () => registration.RegisterServer2Async(null, server, Mdns(MdnsName, "DA"), CancellationToken.None),
                StatusCodes.BadDiscoveryUrlMissing).ConfigureAwait(false);
            await AssertStatusAsync(
                () => registration.RegisterServerAsync(null, server, CancellationToken.None),
                StatusCodes.BadDiscoveryUrlMissing).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", Accept + "024")]
        [Property("Compliance", Accept + "026")]
        [Property("Compliance", Accept + "027")]
        [Property("Compliance", Accept + "028")]
        public async Task RegisterServerThenFindByServerUriAndUnregisterAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            await registration.RegisterServerAsync(null, NewServer(isOnline: true), CancellationToken.None).ConfigureAwait(false);
            SeedRecord("urn:test:other", "OtherServer", "opc.tcp://host-o:4840", "DA");

            ArrayOf<ApplicationDescription> filtered = await FindServersAsync(serverUris: [ClientUri]).ConfigureAwait(false);
            Assert.That(filtered.ToArray()!.Select(s => s.ApplicationUri), Is.EqualTo(new[] { ClientUri }));

            await registration.RegisterServerAsync(null, NewServer(isOnline: false), CancellationToken.None).ConfigureAwait(false);
            Assert.That((await FindServersAsync(serverUris: [ClientUri]).ConfigureAwait(false)).Count, Is.Zero);
        }

        [Test]
        [Property("Compliance", Security + "002")]
        [Property("Compliance", Security + "004")]
        public async Task RegistrationOverAnInsecureChannelIsRejectedAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync(
                SecurityPolicies.None, MessageSecurityMode.None).ConfigureAwait(false);
            ServiceResultException? error2 = await CatchAsync(
                () => registration.RegisterServer2Async(null, NewServer(true), Mdns(MdnsName, "DA"), CancellationToken.None))
                .ConfigureAwait(false);
            ServiceResultException? error1 = await CatchAsync(
                () => registration.RegisterServerAsync(null, NewServer(true), CancellationToken.None)).ConfigureAwait(false);
            TestContext.Out.WriteLine($"insecure RegisterServer2: {error2?.StatusCode}, RegisterServer: {error1?.StatusCode}");
            Assert.That(error2, Is.Not.Null);
            Assert.That(error1, Is.Not.Null);
            Assert.That((await FindServersAsync().ConfigureAwait(false)).ToArray()!.Any(s => s.ApplicationUri == ClientUri),
                Is.False);
        }

        [Test]
        [Property("Compliance", Filter + "002")]
        public async Task FindServersOnNetworkWithCapabilityFiltersAsync()
        {
            SeedRecord("urn:test:da", "ServerDa", "opc.tcp://host-da:4840", "DA");
            SeedRecord("urn:test:dahd", "ServerDaHd", "opc.tcp://host-dahd:4840", "DA", "HD");
            SeedRecord("urn:test:ac", "ServerAc", "opc.tcp://host-ac:4840", "AC");

            Assert.That(await NamesAsync("DA").ConfigureAwait(false), Is.EquivalentTo(s_daServers));
            Assert.That(await NamesAsync("DA", "HD").ConfigureAwait(false), Is.EquivalentTo(s_daHdServers));
            Assert.That(await NamesAsync("AC").ConfigureAwait(false), Is.EquivalentTo(s_acServers));
            Assert.That(await NamesAsync("XX").ConfigureAwait(false), Is.Empty);
        }

        [TestCase("opc.tcp://unknown-host.example:4840")]
        [TestCase("opc.tcp://127.0.0.1:4840")]
        [TestCase(null)]
        [Property("Compliance", Filter + "009")]
        [Property("Compliance", Filter + "010")]
        [Property("Compliance", Filter + "013")]
        public async Task FindServersWithAnyEndpointUrlAsync(string? endpointUrl)
        {
            SeedRecord("urn:test:filter", "FilterServer", "opc.tcp://host-f:4840", "DA");
            using DiscoveryClient discovery = await CreateDiscoveryClientAsync().ConfigureAwait(false);
            FindServersResponse response = await discovery.FindServersAsync(
                null, endpointUrl!, default, default, CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Servers.ToArray()!.Select(s => s.ApplicationUri), Does.Contain("urn:test:filter"));
            Assert.That(response.Servers.ToArray()!.Select(s => s.ApplicationUri), Does.Contain(LdsUri));
        }

        [Test]
        [Property("Compliance", Filter + "011")]
        [Property("Compliance", Filter + "012")]
        public async Task FindServersWithLocalesAsync()
        {
            Lds.Store.SeedRegistration(new Server.RegistrationEntry
            {
                ServerUri = "urn:test:locales",
                ProductUri = "uri:test",
                ServerNames = { new LocalizedText("en-US", "Locale Server"), new LocalizedText("de-DE", "Gebietsschema Server") },
                ServerType = ApplicationType.Server,
                DiscoveryUrls = { "opc.tcp://host-l:4840" },
                IsOnline = true,
                LastSeenUtc = DateTime.UtcNow
            });
            ApplicationDescription german = (await FindServersAsync(localeIds: ["de-DE"]).ConfigureAwait(false))
                .ToArray()!.Single(s => s.ApplicationUri == "urn:test:locales");
            Assert.That(german.ApplicationName.Text, Is.EqualTo("Gebietsschema Server"));

            ApplicationDescription fallback = (await FindServersAsync(localeIds: ["ja-JP"]).ConfigureAwait(false))
                .ToArray()!.Single(s => s.ApplicationUri == "urn:test:locales");
            Assert.That(fallback.ApplicationName.Text, Is.Not.Empty, "an unsupported locale falls back to a default name");
        }

        [Test]
        [Property("Compliance", Filter + "014")]
        [Property("Compliance", Filter + "015")]
        public async Task FindServersWithOversizedStringsIsRejectedAsync()
        {
            int maxStringLength = ServerFixture.Config.TransportQuotas!.MaxStringLength;
            string oversized = "opc.tcp://" + new string('x', maxStringLength + 16);

            // the client gets a larger string limit than the LDS, so the
            // request is encoded and the LDS itself has to reject it.
            var endpointConfiguration = EndpointConfiguration.Create(ClientFixture.Config);
            endpointConfiguration.MaxStringLength = maxStringLength * 4;
            using DiscoveryClient discovery = await DiscoveryClient.CreateAsync(
                ServerUrl, endpointConfiguration, Telemetry).ConfigureAwait(false);
            ServiceResultException? endpoint = await CatchAsync(
                () => discovery.FindServersAsync(null, oversized, ["xx-INVALID"], default, CancellationToken.None))
                .ConfigureAwait(false);
            ServiceResultException? serverUris = await CatchAsync(
                () => discovery.FindServersAsync(null, ServerUrl.ToString(), ["xx-INVALID"], [oversized], CancellationToken.None))
                .ConfigureAwait(false);
            TestContext.Out.WriteLine($"oversized endpointUrl: {endpoint?.StatusCode}, serverUris: {serverUris?.StatusCode}");
            Assert.That(endpoint, Is.Not.Null);
            Assert.That(serverUris, Is.Not.Null);

            // The LDS still answers afterwards.
            using DiscoveryClient again = await CreateDiscoveryClientAsync().ConfigureAwait(false);
            Assert.That((await again.FindServersAsync(null, ServerUrl.ToString(), default, default, CancellationToken.None)
                .ConfigureAwait(false)).Servers.Count, Is.GreaterThan(0));
        }

        private RegisteredServer NewServer(bool isOnline)
        {
            return new RegisteredServer
            {
                ServerUri = ClientUri,
                ProductUri = "http://opcfoundation.org/UA/GdsAreaTest",
                ServerNames = [new LocalizedText("en-US", "Gds Area Test Server")],
                ServerType = ApplicationType.Server,
                DiscoveryUrls = ["opc.tcp://localhost:48011/GdsAreaTest"],
                IsOnline = isOnline
            };
        }

        private static ArrayOf<ExtensionObject> Mdns(string name, params string[] capabilities)
        {
            return new[]
            {
                new ExtensionObject(new MdnsDiscoveryConfiguration
                {
                    MdnsServerName = name,
                    ServerCapabilities = capabilities.ToArrayOf()
                })
            };
        }

        private void SeedRecord(string serverUri, string name, string discoveryUrl, params string[] capabilities)
        {
            Lds.Store.SeedRegistration(new Server.RegistrationEntry
            {
                ServerUri = serverUri,
                ProductUri = "uri:test",
                ServerNames = { new LocalizedText("en-US", name) },
                ServerType = ApplicationType.Server,
                DiscoveryUrls = { discoveryUrl },
                IsOnline = true,
                LastSeenUtc = DateTime.UtcNow,
                MdnsServerName = name,
                ServerCapabilities = [.. capabilities]
            });
        }

        private async Task<ApplicationDescription> SingleRegisteredAsync()
        {
            ApplicationDescription[] matches = (await FindServersAsync().ConfigureAwait(false)).ToArray()!
                .Where(s => s.ApplicationUri == ClientUri).ToArray();
            Assert.That(matches, Has.Length.EqualTo(1));
            return matches[0];
        }

        private async Task<string[]> NamesAsync(params string[] capabilities)
        {
            (ServerOnNetwork[] records, _) = await FindServersOnNetworkAsync(0, 0, capabilities).ConfigureAwait(false);
            return records.Select(r => r.ServerName!).Where(n => n.StartsWith("Server", StringComparison.Ordinal)).ToArray();
        }

        private async Task<ArrayOf<ApplicationDescription>> FindServersAsync(
            string[]? localeIds = null, string[]? serverUris = null)
        {
            using DiscoveryClient discovery = await CreateDiscoveryClientAsync().ConfigureAwait(false);
            FindServersResponse response = await discovery.FindServersAsync(
                null,
                ServerUrl.ToString(),
                localeIds == null ? default : localeIds.ToArrayOf(),
                serverUris == null ? default : serverUris.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Servers;
        }

        private async Task<(ServerOnNetwork[] Records, DateTime ResetTime)> FindServersOnNetworkAsync(
            uint startingRecordId, uint maxRecords, string[]? capabilities = null)
        {
            using DiscoveryClient discovery = await CreateDiscoveryClientAsync().ConfigureAwait(false);
            (ArrayOf<ServerOnNetwork> servers, DateTimeUtc reset) = await discovery
                .FindServersOnNetworkAsync(
                    startingRecordId,
                    maxRecords,
                    capabilities == null ? default : capabilities.ToArrayOf(),
                    CancellationToken.None)
                .ConfigureAwait(false);
            return (servers.ToArray()!, reset.ToDateTime());
        }

        private static Task<ServiceResultException?> CatchAsync<T>(Func<ValueTask<T>> call)
        {
            return CatchAsync(() => call().AsTask());
        }

        private static Task AssertStatusAsync<T>(Func<ValueTask<T>> call, StatusCode expected)
        {
            return AssertStatusAsync(() => call().AsTask(), expected);
        }

        private static async Task<ServiceResultException?> CatchAsync<T>(Func<Task<T>> call)
        {
            try
            {
                await call().ConfigureAwait(false);
                return null;
            }
            catch (ServiceResultException ex)
            {
                return ex;
            }
        }

        private static async Task AssertStatusAsync<T>(Func<Task<T>> call, StatusCode expected)
        {
            ServiceResultException? error = await CatchAsync(call).ConfigureAwait(false);
            Assert.That(error, Is.Not.Null, "expected " + expected);
            Assert.That(error!.StatusCode, Is.EqualTo(expected), error.Message);
        }
    }
}
