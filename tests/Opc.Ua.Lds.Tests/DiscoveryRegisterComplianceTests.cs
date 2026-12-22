// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Lds.Tests
{
    /// <summary>
    /// Compliance tests of the Discovery Register, Discovery Register2 and
    /// Discovery Accept Registrations conformance units (server test suite) that
    /// need more than one registering Server. Every pseudo server gets its own
    /// application instance certificate, so each registration passes the LDS
    /// check that ServerUri matches the ApplicationUri of the SecureChannel
    /// certificate (Part 4 §5.5.5.1).
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("DiscoveryServices")]
    public sealed class DiscoveryRegisterComplianceTests : LdsTestFixture
    {
        private const string ClientApplicationUri = "urn:localhost:opcfoundation.org:TestClient";
        private const int PseudoServerCount = 4;

        [OneTimeSetUp]
        public async Task CreatePseudoServerCertificatesAsync()
        {
            using DiscoveryClient discovery = await CreateDiscoveryClientAsync().ConfigureAwait(false);
            ArrayOf<EndpointDescription> endpoints = await discovery
                .GetEndpointsAsync(default, CancellationToken.None)
                .ConfigureAwait(false);
            m_signEndpoint = endpoints.ToArray()!.First(e =>
                e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256 &&
                e.SecurityMode == MessageSecurityMode.Sign);

            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                string uri = PseudoServerUri(ii);
                m_certificates[uri] = CertificateBuilder
                    .Create($"CN=PseudoServer{ii}")
                    .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                    .SetNotAfter(DateTime.UtcNow.AddDays(30))
                    .AddExtension(new X509SubjectAltNameExtension([uri], ["localhost"]))
                    .SetRSAKeySize(2048)
                    .CreateForRSA();
            }
        }

        [OneTimeTearDown]
        public void DisposePseudoServerCertificates()
        {
            foreach (Certificate certificate in m_certificates.Values)
            {
                certificate.Dispose();
            }
            m_certificates.Clear();
        }

        [Description("In a loop register numerous pseudo servers, each over its own secure channel; FindServers lists all of them.")]
        [Test]
        [Property("Compliance", "Discovery Register | 008")]
        [Property("Compliance", "Discovery Accept Registrations | 002")]
        [Property("Compliance", "Discovery Accept Registrations Security | 002")]
        public async Task RegisterPseudoServersEachOnOwnSecureChannelAsync()
        {
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                await RegisterAsync(NewServer(ii, isOnline: true)).ConfigureAwait(false);
            }

            Assert.That(await FindPseudoServersAsync().ConfigureAwait(false),
                Is.EquivalentTo(AllPseudoServerUris()));
        }

        [Description("Register pseudo servers with a mix of isOnline=true and isOnline=false; only the online ones are listed.")]
        [Test]
        [Property("Compliance", "Discovery Register | 009")]
        public async Task RegisterPseudoServersWithMixedIsOnlineAsync()
        {
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                await RegisterAsync(NewServer(ii, isOnline: ii % 2 == 0)).ConfigureAwait(false);
            }

            Assert.That(await FindPseudoServersAsync().ConfigureAwait(false),
                Is.EquivalentTo(Enumerable.Range(0, PseudoServerCount).Where(i => i % 2 == 0).Select(PseudoServerUri)));
        }

        [Description("Register pseudo servers that all specify a semaphore file, some of which exist; only those with an existing file are listed.")]
        [Test]
        [Property("Compliance", "Discovery Register | 010")]
        public async Task RegisterPseudoServersWithExistingAndMissingSemaphoreFilesAsync()
        {
            using var files = new SemaphoreFiles(PseudoServerCount);
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                if (ii % 2 == 1)
                {
                    File.Delete(files[ii]);
                }
                RegisteredServer server = NewServer(ii, isOnline: true);
                server.SemaphoreFilePath = files[ii];
                await RegisterAsync(server).ConfigureAwait(false);
            }

            Assert.That(await FindPseudoServersAsync().ConfigureAwait(false),
                Is.EquivalentTo(Enumerable.Range(0, PseudoServerCount).Where(i => i % 2 == 0).Select(PseudoServerUri)));
        }

        [Description("Register pseudo servers that all specify isOnline=false; none of them is listed.")]
        [Test]
        [Property("Compliance", "Discovery Register | 011")]
        public async Task RegisterPseudoServersAllOfflineAsync()
        {
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                await RegisterAsync(NewServer(ii, isOnline: true)).ConfigureAwait(false);
            }
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                await RegisterAsync(NewServer(ii, isOnline: false)).ConfigureAwait(false);
            }

            Assert.That(await FindPseudoServersAsync().ConfigureAwait(false), Is.Empty);
        }

        [Description("Register pseudo servers with isOnline=false and an existing semaphore file; isOnline is ignored (Part 4 §7.31), all are listed.")]
        [Test]
        [Property("Compliance", "Discovery Register | 012")]
        public async Task RegisterPseudoServersOfflineWithSemaphoreFilesAsync()
        {
            using var files = new SemaphoreFiles(PseudoServerCount);
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                RegisteredServer server = NewServer(ii, isOnline: false);
                server.SemaphoreFilePath = files[ii];
                await RegisterAsync(server).ConfigureAwait(false);
            }

            Assert.That(await FindPseudoServersAsync().ConfigureAwait(false),
                Is.EquivalentTo(AllPseudoServerUris()));
        }

        [Description("Register pseudo servers with semaphore files; call FindServers in a loop and delete one semaphore file after each call.")]
        [Test]
        [Property("Compliance", "Discovery Register | 013")]
        public async Task DeletingSemaphoreFilesRemovesServersFromFindServersAsync()
        {
            using var files = new SemaphoreFiles(PseudoServerCount);
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                RegisteredServer server = NewServer(ii, isOnline: true);
                server.SemaphoreFilePath = files[ii];
                await RegisterAsync(server).ConfigureAwait(false);
            }

            for (int ii = 0; ii <= PseudoServerCount; ii++)
            {
                IReadOnlyList<string> found = await FindPseudoServersAsync().ConfigureAwait(false);
                Assert.That(found,
                    Is.EquivalentTo(Enumerable.Range(ii, PseudoServerCount - ii).Select(PseudoServerUri)),
                    $"after deleting {ii} semaphore file(s)");
                if (ii < PseudoServerCount)
                {
                    File.Delete(files[ii]);
                }
            }
        }

        [Description("Register pseudo servers that all use the same semaphore file; all are listed while it exists and none after it is deleted.")]
        [Test]
        [Property("Compliance", "Discovery Register | 014")]
        public async Task PseudoServersSharingOneSemaphoreFileAsync()
        {
            using var files = new SemaphoreFiles(1);
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                RegisteredServer server = NewServer(ii, isOnline: true);
                server.SemaphoreFilePath = files[0];
                await RegisterAsync(server).ConfigureAwait(false);
            }

            Assert.That(await FindPseudoServersAsync().ConfigureAwait(false),
                Is.EquivalentTo(AllPseudoServerUris()));

            File.Delete(files[0]);
            Assert.That(await FindPseudoServersAsync().ConfigureAwait(false), Is.Empty);
        }

        [Description("Use several serverUris to restrict the list of servers returned by a discovery server.")]
        [Test]
        [Property("Compliance", "Discovery Find Servers Filter | 002")]
        public async Task FindServersFilteredBySeveralServerUrisAsync()
        {
            for (int ii = 0; ii < PseudoServerCount; ii++)
            {
                await RegisterAsync(NewServer(ii, isOnline: true)).ConfigureAwait(false);
            }

            using DiscoveryClient discovery = await CreateDiscoveryClientAsync().ConfigureAwait(false);
            ArrayOf<ApplicationDescription> all = await discovery
                .FindServersAsync(default, CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(all.Count, Is.EqualTo(PseudoServerCount + 1), "LDS itself and every pseudo server");

            string[] filter = [PseudoServerUri(1), PseudoServerUri(3)];
            ArrayOf<ApplicationDescription> filtered = await discovery
                .FindServersAsync(new ArrayOf<string>(filter), CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(filtered.ToArray()!.Select(s => s.ApplicationUri), Is.EquivalentTo(filter));
        }

        [Description("RegisterServer2 with a DiscoveryConfiguration of a structure type the LDS does not know (SignedSoftwareCertificate).")]
        [Test]
        [Property("Compliance", "Discovery Register2 | 006")]
        public async Task RegisterServer2WithUnknownDiscoveryConfigurationReturnsBadNotSupportedAsync()
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            ArrayOf<ExtensionObject> configuration =
            [
                new ExtensionObject(new SignedSoftwareCertificate
                {
                    CertificateData = ByteString.From([1, 2, 3]),
                    Signature = ByteString.From([4, 5, 6])
                }),
                new ExtensionObject(new MdnsDiscoveryConfiguration
                {
                    MdnsServerName = "TestClient",
                    ServerCapabilities = ["DA"]
                })
            ];

            RegisterServer2Response response = await registration
                .RegisterServer2Async(null, NewClientServer(), configuration, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(StatusCode.IsGood(response.ResponseHeader.ServiceResult), Is.True);
            Assert.That(response.ConfigurationResults.Count, Is.EqualTo(2));
            Assert.That(response.ConfigurationResults[0], Is.EqualTo(StatusCodes.BadNotSupported));
            Assert.That(response.ConfigurationResults[1], Is.EqualTo(StatusCodes.Good));

            using DiscoveryClient discovery = await CreateDiscoveryClientAsync().ConfigureAwait(false);
            ArrayOf<ApplicationDescription> servers = await discovery
                .FindServersAsync(new ArrayOf<string>(new[] { ClientApplicationUri }), CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(servers.Count, Is.EqualTo(1), "the registration itself succeeds");
        }

        [Description("RegisterServer2 with the capability NA in combination with others: the configuration is rejected and not applied (Part 12 Annex D).")]
        [TestCase(new[] { "NA" }, true)]
        [TestCase(new[] { "DA", "HD" }, true)]
        [TestCase(new[] { "NA", "DA" }, false)]
        [TestCase(new[] { "DA", "NA" }, false)]
        [Property("Compliance", "Discovery Accept Registrations | 020")]
        public async Task RegisterServer2ChecksCapabilityCombinationAsync(string[] capabilities, bool valid)
        {
            await AssertMdnsConfigurationAsync("TestClient", capabilities, valid).ConfigureAwait(false);
        }

        [Description("RegisterServer2 with an mdnsServerName around the limit of less than 64 UTF-8 bytes (Part 4 §7.13.2).")]
        [TestCase("a", 63, true)]
        [TestCase("a", 64, false)]
        [TestCase("\u00e4", 31, true)]
        [TestCase("\u00e4", 32, false)]
        [Property("Compliance", "Discovery Accept Registrations | 022")]
        public async Task RegisterServer2ChecksMdnsServerNameLengthAsync(string character, int count, bool valid)
        {
            string name = string.Concat(Enumerable.Repeat(character, count));
            await AssertMdnsConfigurationAsync(name, ["DA"], valid).ConfigureAwait(false);
        }

        private async Task AssertMdnsConfigurationAsync(string name, string[] capabilities, bool valid)
        {
            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            ArrayOf<ExtensionObject> configuration =
            [
                new ExtensionObject(new MdnsDiscoveryConfiguration
                {
                    MdnsServerName = name,
                    ServerCapabilities = new ArrayOf<string>(capabilities)
                })
            ];

            RegisterServer2Response response = await registration
                .RegisterServer2Async(null, NewClientServer(), configuration, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(response.ConfigurationResults.Count, Is.EqualTo(1));
            Assert.That(response.ConfigurationResults[0],
                Is.EqualTo(valid ? StatusCodes.Good : StatusCodes.BadInvalidArgument));
            Assert.That(Lds.RegistrationStore.Snapshot(), Has.Count.EqualTo(1), "the registration itself succeeds");
            Assert.That(Lds.RegistrationStore.SnapshotNetworkRecords(), Has.Count.EqualTo(valid ? 1 : 0),
                "an invalid configuration is not applied");
        }

        [Description("RegisterServer2 with default parameters but an invalid RegisteredServer field.")]
        [TestCase("EmptyServerUri")]
        [TestCase("EmptyServerNames")]
        [TestCase("EmptyDiscoveryUrls")]
        [TestCase("MismatchedServerUri")]
        [TestCase("ClientServerType")]
        [TestCase("InvalidServerType")]
        [Property("Compliance", "Discovery Register2 | Err-001")]
        [Property("Compliance", "Discovery Register2 | Err-002")]
        [Property("Compliance", "Discovery Register2 | Err-003")]
        [Property("Compliance", "Discovery Register2 | Err-004")]
        [Property("Compliance", "Discovery Register2 | Err-005")]
        [Property("Compliance", "Discovery Register2 | Err-006")]
        public async Task RegisterServer2WithInvalidRegisteredServerFailsAsync(string variant)
        {
            RegisteredServer server = NewClientServer();
            StatusCode expected = StatusCodes.BadInvalidArgument;
            switch (variant)
            {
                case "EmptyServerUri":
                    server.ServerUri = string.Empty;
                    expected = StatusCodes.BadServerUriInvalid;
                    break;
                case "EmptyServerNames":
                    server.ServerNames = Array.Empty<LocalizedText>();
                    expected = StatusCodes.BadServerNameMissing;
                    break;
                case "EmptyDiscoveryUrls":
                    server.DiscoveryUrls = Array.Empty<string>();
                    expected = StatusCodes.BadDiscoveryUrlMissing;
                    break;
                case "MismatchedServerUri":
                    server.ServerUri = "urn:localhost:opcfoundation.org:NotTheCertificateUri";
                    expected = StatusCodes.BadServerUriInvalid;
                    break;
                case "ClientServerType":
                    server.ServerType = ApplicationType.Client;
                    break;
                case "InvalidServerType":
                    server.ServerType = (ApplicationType)999;
                    break;
            }

            using RegistrationClient registration = await CreateRegistrationClientAsync().ConfigureAwait(false);
            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await registration
                    .RegisterServer2Async(null, server, default, CancellationToken.None)
                    .ConfigureAwait(false)).ConfigureAwait(false))!;

            Assert.That(ex.StatusCode, Is.EqualTo(expected));
            Assert.That(Lds.RegistrationStore.Snapshot(), Is.Empty);
        }

        [Description("RegisterServer and RegisterServer2 are rejected over HTTPS, which offers no SecureChannel client authentication (Part 4 §5.5.5.1).")]
        [TestCase(false)]
        [TestCase(true)]
        [Property("Compliance", "Discovery Register | 019")]
        public async Task RegistrationOverHttpsIsRejectedAsync(bool registerServer2)
        {
            const string uri = "urn:localhost:opcfoundation.org:HttpsRegistration";
            using Certificate certificate = CertificateBuilder
                .Create("CN=HttpsRegistration")
                .SetNotBefore(DateTime.UtcNow.AddDays(-1))
                .SetNotAfter(DateTime.UtcNow.AddDays(30))
                .AddExtension(new X509SubjectAltNameExtension([uri], ["localhost"]))
                .SetRSAKeySize(2048)
                .CreateForRSA();
            var channel = new SecureChannelContext(
                "https-registration",
                new EndpointDescription
                {
                    EndpointUrl = "https://localhost:4843",
                    SecurityMode = MessageSecurityMode.Sign,
                    SecurityPolicyUri = SecurityPolicies.Basic256Sha256,
                    TransportProfileUri = Profiles.HttpsBinaryTransport
                },
                RequestEncoding.Binary,
                certificate.RawData,
                peerAddress: IPAddress.Loopback);
            var server = new RegisteredServer
            {
                ServerUri = uri,
                ServerNames = [new LocalizedText("en-US", "Https Registration")],
                ServerType = ApplicationType.Server,
                DiscoveryUrls = ["https://localhost:4843"],
                IsOnline = true
            };

            ServiceResultException ex = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                if (registerServer2)
                {
                    await Lds.RegisterServer2Async(channel, new RequestHeader(), server, default, RequestLifetime.None)
                        .ConfigureAwait(false);
                }
                else
                {
                    await Lds.RegisterServerAsync(channel, new RequestHeader(), server, RequestLifetime.None)
                        .ConfigureAwait(false);
                }
            }).ConfigureAwait(false))!;

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadSecurityChecksFailed));
            Assert.That(Lds.RegistrationStore.Snapshot(), Is.Empty);
        }

        private static string PseudoServerUri(int index)
        {
            return $"urn:localhost:opcfoundation.org:PseudoServer{index}";
        }

        private static IEnumerable<string> AllPseudoServerUris()
        {
            return Enumerable.Range(0, PseudoServerCount).Select(PseudoServerUri);
        }

        private static RegisteredServer NewServer(int index, bool isOnline)
        {
            return new RegisteredServer
            {
                ServerUri = PseudoServerUri(index),
                ProductUri = "urn:opcfoundation.org:PseudoServer",
                ServerNames = [new LocalizedText("en-US", $"Pseudo Server {index}")],
                ServerType = ApplicationType.Server,
                DiscoveryUrls = [$"opc.tcp://pseudo-host-{index}:4840"],
                IsOnline = isOnline
            };
        }

        private static RegisteredServer NewClientServer()
        {
            return new RegisteredServer
            {
                ServerUri = ClientApplicationUri,
                ProductUri = "http://opcfoundation.org/UA/TestClient",
                ServerNames = [new LocalizedText("en-US", "Test Client (Mock Server)")],
                ServerType = ApplicationType.Server,
                DiscoveryUrls = ["opc.tcp://test-server-host:48010"],
                IsOnline = true
            };
        }

        /// <summary>
        /// Registers one pseudo server over a new secure channel that uses the
        /// certificate of that pseudo server.
        /// </summary>
        private async Task RegisterAsync(RegisteredServer server)
        {
            Certificate certificate = m_certificates[server.ServerUri!];
            using RegistrationClient registration = await RegistrationClient
                .CreateAsync(
                    ClientFixture.Config,
                    m_signEndpoint,
                    EndpointConfiguration.Create(ClientFixture.Config),
                    certificate.AddRef(),
                    ct: CancellationToken.None)
                .ConfigureAwait(false);
            await registration
                .RegisterServerAsync(null, server, CancellationToken.None)
                .ConfigureAwait(false);
            await registration.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        private async Task<IReadOnlyList<string>> FindPseudoServersAsync()
        {
            using DiscoveryClient discovery = await CreateDiscoveryClientAsync().ConfigureAwait(false);
            ArrayOf<ApplicationDescription> servers = await discovery
                .FindServersAsync(default, CancellationToken.None)
                .ConfigureAwait(false);
            return [.. servers.ToArray()!
                .Select(s => s.ApplicationUri!)
                .Where(u => u.StartsWith("urn:localhost:opcfoundation.org:PseudoServer", StringComparison.Ordinal))];
        }

        /// <summary>
        /// Temporary semaphore files, deleted on dispose.
        /// </summary>
        private sealed class SemaphoreFiles : IDisposable
        {
            public SemaphoreFiles(int count)
            {
                for (int ii = 0; ii < count; ii++)
                {
                    m_paths.Add(Path.GetTempFileName());
                }
            }

            public string this[int index] => m_paths[index];

            public void Dispose()
            {
                foreach (string path in m_paths)
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (IOException)
                    {
                        // best effort
                    }
                }
            }

            private readonly List<string> m_paths = [];
        }

        private readonly Dictionary<string, Certificate> m_certificates = new(StringComparer.Ordinal);
        private EndpointDescription m_signEndpoint = null!;
    }
}
