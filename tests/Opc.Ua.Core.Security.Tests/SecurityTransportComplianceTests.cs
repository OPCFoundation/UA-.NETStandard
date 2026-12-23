// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Core.Security.Tests
{
    /// <summary>
    /// Security and transport test cases of the OPC UA Server test suite
    /// (Security and Transport Categories) that the CTT only has as manual
    /// scripts: every advertised SecurityPolicy and MessageSecurityMode can be
    /// used, the deprecated policies work when enabled, the push methods
    /// enforce the SecureChannel security, and role permissions restrict
    /// access to individual Nodes.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("Security")]
    public class SecurityTransportComplianceTests : TestFixture
    {
        /// <summary>
        /// Opens a secure channel with the policy and mode, creates and
        /// activates an anonymous Session, reads the server state and closes
        /// the channel. The client verifies the CreateSession ServerSignature
        /// (OPC 10000-4 §5.7.2) before it activates, so a successful secure
        /// session also proves a valid ServerSignature. Closing the closed
        /// Session again is harmless.
        /// </summary>
        [TestCase(SecurityPolicies.Basic256, MessageSecurityMode.Sign)]
        [TestCase(SecurityPolicies.Basic256, MessageSecurityMode.SignAndEncrypt)]
        [TestCase(SecurityPolicies.Basic128Rsa15, MessageSecurityMode.Sign)]
        [TestCase(SecurityPolicies.Basic128Rsa15, MessageSecurityMode.SignAndEncrypt)]
        [TestCase(SecurityPolicies.Aes128_Sha256_RsaOaep, MessageSecurityMode.Sign)]
        [TestCase(SecurityPolicies.Aes128_Sha256_RsaOaep, MessageSecurityMode.SignAndEncrypt)]
        [TestCase(SecurityPolicies.Aes256_Sha256_RsaPss, MessageSecurityMode.Sign)]
        [TestCase(SecurityPolicies.Aes256_Sha256_RsaPss, MessageSecurityMode.SignAndEncrypt)]
        [Property("Compliance", "Security Basic 256 | 001")]
        [Property("Compliance", "Security Basic 256 | 002")]
        [Property("Compliance", "Security Basic 128Rsa15 | 001")]
        [Property("Compliance", "Security Basic 128Rsa15 | 002")]
        [Property("Compliance", "Security Basic 128Rsa15 | 006")]
        [Property("Compliance", "Security Basic 128Rsa15 | 007")]
        [Property("Compliance", "Security Aes128 Sha256 | 001")]
        [Property("Compliance", "Security Aes128 Sha256 | 002")]
        [Property("Compliance", "Security Aes256 Sha256 | 001")]
        [Property("Compliance", "Security Aes256 Sha256 | 002")]
        [Property("Compliance", "Security Certificate Validation | 039")]
        public async Task AnonymousSessionOverPolicyAndModeAsync(string policyUri, MessageSecurityMode mode)
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            EndpointDescription? endpoint = FindEndpoint(endpoints, policyUri, mode);
            Assert.That(endpoint, Is.Not.Null, $"{policyUri} {mode} is not advertised");

            ISession session = await ConnectAsync(endpoint!, new UserIdentity()).ConfigureAwait(false);
            try
            {
                Assert.That(session.Endpoint.SecurityPolicyUri, Is.EqualTo(policyUri));
                Assert.That(session.Endpoint.SecurityMode, Is.EqualTo(mode));
                DataValue state = await session.ReadValueAsync(
                    VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(state.StatusCode), Is.True);
            }
            finally
            {
                StatusCode closed = await session.CloseAsync(5000, true).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(closed), Is.True);
                Assert.That(session.Connected, Is.False);
                // closing the already closed session and channel again
                await session.CloseAsync(5000, true).ConfigureAwait(false);
                Assert.That(session.Connected, Is.False);
                session.Dispose();
            }
        }

        /// <summary>
        /// GetEndpoints lists the supported SecurityPolicies; every advertised
        /// endpoint (Sign and SignAndEncrypt included) accepts an anonymous
        /// Session, and Sign and SignAndEncrypt are both offered for
        /// Basic256Sha256 and the Aes policies.
        /// </summary>
        [Test]
        [Property("Compliance", "SecurityPolicy Support | 001")]
        [Property("Compliance", "Security Encryption Required | 001")]
        [Property("Compliance", "Security Signing Required | 001")]
        [Property("Compliance", "Security Policy Required | 001")]
        [Property("Compliance", "Security Policy Required | 002")]
        [Property("Compliance", "Protocol TCP Binary UA Security | 001")]
        [Property("Compliance", "Security Administration | 004")]
        public async Task EveryAdvertisedEndpointAcceptsASessionAsync()
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            EndpointDescription[] tcp = endpoints.ToArray()!
                .Where(e => e.EndpointUrl!.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal))
                .ToArray();
            Assert.That(tcp, Is.Not.Empty);

            foreach (string policy in new[]
            {
                SecurityPolicies.Basic256Sha256,
                SecurityPolicies.Aes128_Sha256_RsaOaep,
                SecurityPolicies.Aes256_Sha256_RsaPss
            })
            {
                foreach (MessageSecurityMode mode in new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt })
                {
                    Assert.That(FindEndpoint(endpoints, policy, mode), Is.Not.Null, $"{policy} {mode}");
                }
            }

            var failures = new List<string>();
            int connected = 0;
            foreach (EndpointDescription endpoint in tcp)
            {
                Assert.That(endpoint.TransportProfileUri, Is.EqualTo(Profiles.UaTcpTransport));
                Assert.That(endpoint.SecurityPolicyUri, Does.StartWith(SecurityPolicies.BaseUri));
                if (!ClientFixture.Config.SecurityConfiguration.SupportedSecurityPolicies.Contains(
                    endpoint.SecurityPolicyUri!))
                {
                    continue;
                }
                if (endpoint.SecurityMode != MessageSecurityMode.None)
                {
                    Assert.That(endpoint.ServerCertificate.IsEmpty, Is.False, endpoint.SecurityPolicyUri);
                }
                try
                {
                    ISession session = await ConnectAsync(endpoint, new UserIdentity()).ConfigureAwait(false);
                    await session.CloseAsync(5000, true).ConfigureAwait(false);
                    session.Dispose();
                    connected++;
                }
                catch (ServiceResultException ex)
                {
                    failures.Add($"{endpoint.SecurityPolicyUri} {endpoint.SecurityMode}: {ex.StatusCode}");
                }
            }
            Assert.That(failures, Is.Empty);
            Assert.That(connected, Is.GreaterThanOrEqualTo(7));
        }

        /// <summary>
        /// OPC 10000-12 §7.10: the push management methods fail with
        /// Bad_SecurityModeInsufficient for an administrator on an unsecured
        /// channel; UpdateCertificate, which may carry a private key, also
        /// fails on a signed but unencrypted channel.
        /// </summary>
        [Test]
        [Property("Compliance", "Push Model for Global Certificate and TrustList Management | 004")]
        public async Task PushMethodsRequireASecureChannelAsync()
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            var admin = new UserIdentity("sysadmin", "demo"u8);

            ISession none = await ConnectAsync(
                FindEndpoint(endpoints, SecurityPolicies.None, MessageSecurityMode.None)!, admin).ConfigureAwait(false);
            try
            {
                foreach ((string name, Func<Task> call) in PushCalls(none))
                {
                    await AssertStatusAsync(call, StatusCodes.BadSecurityModeInsufficient, "None " + name)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                await none.CloseAsync(5000, true).ConfigureAwait(false);
                none.Dispose();
            }

            ISession sign = await ConnectAsync(
                FindEndpoint(endpoints, SecurityPolicies.Basic256Sha256, MessageSecurityMode.Sign)!, admin)
                .ConfigureAwait(false);
            try
            {
                await AssertStatusAsync(
                    () => CallAsync(sign, MethodIds.ServerConfiguration_UpdateCertificate,
                        new Variant(ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup),
                        new Variant(ObjectTypeIds.RsaSha256ApplicationCertificateType),
                        new Variant(new byte[] { 1, 2, 3 }.ToByteString()),
                        new Variant(default(ArrayOf<ByteString>)),
                        new Variant("PFX"),
                        new Variant(new byte[] { 1 }.ToByteString())),
                    StatusCodes.BadSecurityModeInsufficient,
                    "Sign UpdateCertificate").ConfigureAwait(false);
            }
            finally
            {
                await sign.CloseAsync(5000, true).ConfigureAwait(false);
                sign.Dispose();
            }
        }

        /// <summary>
        /// The RolePermissions of a Node restrict it to the configured Role:
        /// the AccessRights SecurityAdmin variable is denied to an anonymous
        /// Session and readable by a SecurityAdmin over an encrypted channel,
        /// and the AuthenticatedUser variable is denied to anonymous.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Role Server Authorization | 001")]
        public async Task RolePermissionsRestrictAccessToTheConfiguredRoleAsync()
        {
            ushort ns = (ushort)Session.NamespaceUris.GetIndex("http://opcfoundation.org/Quickstarts/ReferenceServer");
            Assert.That(ns, Is.GreaterThan(0));
            var adminNode = new NodeId("AccessRights_RolePermissions_SecurityAdmin", ns);
            var authenticatedNode = new NodeId("AccessRights_RolePermissions_AuthenticatedUser", ns);
            var anonymousNode = new NodeId("AccessRights_RolePermissions_AnonymousAccess", ns);

            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            EndpointDescription encrypted = FindEndpoint(
                endpoints, SecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt)!;

            ISession anonymous = await ConnectAsync(encrypted, new UserIdentity()).ConfigureAwait(false);
            ISession admin = await ConnectAsync(encrypted, new UserIdentity("sysadmin", "demo"u8)).ConfigureAwait(false);
            try
            {
                DataValue anonymousOwn = await ReadAsync(anonymous, anonymousNode).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(anonymousOwn.StatusCode), Is.True, anonymousOwn.StatusCode.ToString());
                DataValue anonymousAdmin = await ReadAsync(anonymous, adminNode).ConfigureAwait(false);
                Assert.That(anonymousAdmin.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                DataValue anonymousAuthenticated = await ReadAsync(anonymous, authenticatedNode).ConfigureAwait(false);
                Assert.That(anonymousAuthenticated.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

                DataValue adminRead = await ReadAsync(admin, adminNode).ConfigureAwait(false);
                Assert.That(StatusCode.IsGood(adminRead.StatusCode), Is.True, adminRead.StatusCode.ToString());
            }
            finally
            {
                foreach (ISession session in new[] { anonymous, admin })
                {
                    await session.CloseAsync(5000, true).ConfigureAwait(false);
                    session.Dispose();
                }
            }
        }

        /// <summary>
        /// Every user identification policy the server is configured with
        /// (Anonymous, UserName and X509) is advertised and establishes a
        /// Session.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Administration | 001")]
        public async Task EveryConfiguredUserIdentityTokenEstablishesASessionAsync()
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            EndpointDescription encrypted = FindEndpoint(
                endpoints, SecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt)!;
            Assert.That(
                encrypted.UserIdentityTokens.ToArray()!.Select(t => t.TokenType).Distinct(),
                Is.SupersetOf(new[] { UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.Certificate }));

            using Certificate userCertificate = CreateUserCertificate();
            CertificateTrustList trustedUsers = ServerFixture.Config.SecurityConfiguration.TrustedUserCertificates!;
            using (ICertificateStore store = trustedUsers.OpenStore(Telemetry))
            using (Certificate publicOnly = Certificate.FromRawData(userCertificate.RawData))
            {
                await store.AddAsync(publicOnly).ConfigureAwait(false);
            }

            var identities = new IUserIdentity[]
            {
                new UserIdentity(),
                new UserIdentity("sysadmin", "demo"u8),
                await X509UserIdentityHelper.CreateAsync(userCertificate, Telemetry).ConfigureAwait(false)
            };
            foreach (IUserIdentity identity in identities)
            {
                ISession session = await ConnectAsync(encrypted, identity).ConfigureAwait(false);
                try
                {
                    Assert.That(session.Identity.TokenType, Is.EqualTo(identity.TokenType));
                    DataValue state = await session.ReadValueAsync(
                        VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(state.StatusCode), Is.True, identity.TokenType.ToString());
                }
                finally
                {
                    await session.CloseAsync(5000, true).ConfigureAwait(false);
                    session.Dispose();
                }
            }
        }

        /// <summary>
        /// The application instance certificate the server created for itself
        /// (self-signed, for its ApplicationUri, valid now, RSA 2048 or more)
        /// is the one it presents on its secure endpoints, and a client can
        /// communicate with it.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Default ApplicationInstance Certificate | 001")]
        [Property("Compliance", "Security Default ApplicationInstance Certificate | 002")]
        [Property("Compliance", "Security Default ApplicationInstance Certificate | 003")]
        public async Task DefaultApplicationInstanceCertificateIsValidAndUsedAsync()
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            EndpointDescription encrypted = FindEndpoint(
                endpoints, SecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt)!;
            using Certificate certificate = Certificate.FromRawData(encrypted.ServerCertificate);

            Assert.That(X509Utils.CompareDistinguishedName(certificate.Subject, certificate.Issuer), Is.True,
                "the default certificate is self-signed");
            Assert.That(certificate.NotBefore, Is.LessThanOrEqualTo(DateTime.Now));
            Assert.That(certificate.NotAfter, Is.GreaterThan(DateTime.Now));
            Assert.That(X509Utils.GetApplicationUrisFromCertificate(certificate),
                Does.Contain(ServerFixture.Config.ApplicationUri));
            Assert.That(X509Utils.GetRSAPublicKeySize(certificate), Is.GreaterThanOrEqualTo(2048));

            ISession session = await ConnectAsync(encrypted, new UserIdentity()).ConfigureAwait(false);
            try
            {
                using Certificate presented = Certificate.FromRawData(session.ConfiguredEndpoint.Description.ServerCertificate);
                Assert.That(presented.Thumbprint, Is.EqualTo(certificate.Thumbprint));
            }
            finally
            {
                await session.CloseAsync(5000, true).ConfigureAwait(false);
                session.Dispose();
            }
        }

        /// <summary>
        /// The server takes its time from the host OS clock, which is the time
        /// base of its certificate validity and token lifetime checks:
        /// ServerStatus.CurrentTime matches the local clock.
        /// </summary>
        [Test]
        [Property("Compliance", "Time Sync - Support | 001")]
        [Property("Compliance", "Time Sync - OS based support | 001")]
        public async Task ServerUsesTheHostClockAsync()
        {
            DateTime before = DateTime.UtcNow;
            DataValue value = await Session.ReadValueAsync(
                VariableIds.Server_ServerStatus_CurrentTime).ConfigureAwait(false);
            DateTime after = DateTime.UtcNow;
            Assert.That(StatusCode.IsGood(value.StatusCode), Is.True);
            var serverTime = (DateTime)value.WrappedValue.GetDateTime();
            Assert.That(serverTime, Is.InRange(before.AddSeconds(-2), after.AddSeconds(2)));
        }

        private static Certificate CreateUserCertificate()
        {
            using var rsa = System.Security.Cryptography.RSA.Create(2048);
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
                "CN=Compliance User, O=OPC Foundation",
                rsa,
                System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(
                new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(false, false, 0, false));
            request.CertificateExtensions.Add(
                new System.Security.Cryptography.X509Certificates.X509KeyUsageExtension(
                    System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DigitalSignature |
                    System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.NonRepudiation |
                    System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.DataEncipherment |
                    System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyEncipherment,
                    false));
            using System.Security.Cryptography.X509Certificates.X509Certificate2 created = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(1));
            byte[] pfx = created.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "test");
            System.Security.Cryptography.X509Certificates.X509Certificate2 loaded =
                System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
                    pfx, "test", System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable);
            return Certificate.From(loaded);
        }

        private static IEnumerable<(string, Func<Task>)> PushCalls(ISession session)
        {
            yield return ("CreateSigningRequest", () => CallAsync(session, MethodIds.ServerConfiguration_CreateSigningRequest,
                new Variant(ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup),
                new Variant(ObjectTypeIds.RsaSha256ApplicationCertificateType),
                new Variant(string.Empty),
                new Variant(false),
                new Variant(default(ByteString))));
            yield return ("UpdateCertificate", () => CallAsync(session, MethodIds.ServerConfiguration_UpdateCertificate,
                new Variant(ObjectIds.ServerConfiguration_CertificateGroups_DefaultApplicationGroup),
                new Variant(ObjectTypeIds.RsaSha256ApplicationCertificateType),
                new Variant(new byte[] { 1, 2, 3 }.ToByteString()),
                new Variant(default(ArrayOf<ByteString>)),
                new Variant(string.Empty),
                new Variant(default(ByteString))));
            yield return ("GetRejectedList", () => CallAsync(session, MethodIds.ServerConfiguration_GetRejectedList));
            yield return ("ApplyChanges", () => CallAsync(session, MethodIds.ServerConfiguration_ApplyChanges));
        }

        private static async Task CallAsync(ISession session, NodeId methodId, params Variant[] arguments)
        {
            CallResponse response = await session.CallAsync(
                null,
                new[]
                {
                    new CallMethodRequest
                    {
                        ObjectId = ObjectIds.ServerConfiguration,
                        MethodId = methodId,
                        InputArguments = arguments.ToArrayOf()
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            StatusCode status = response.Results[0].StatusCode;
            if (StatusCode.IsBad(status))
            {
                throw new ServiceResultException(status);
            }
        }

        private static async Task AssertStatusAsync(Func<Task> call, StatusCode expected, string what)
        {
            ServiceResultException? error = null;
            try
            {
                await call().ConfigureAwait(false);
            }
            catch (ServiceResultException ex)
            {
                error = ex;
            }
            Assert.That(error, Is.Not.Null, what + " must fail");
            Assert.That(error!.StatusCode, Is.EqualTo(expected), what);
        }

        private static async Task<DataValue> ReadAsync(ISession session, NodeId nodeId)
        {
            ReadResponse response = await session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Neither,
                new[] { new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value } }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            return response.Results[0];
        }

        private Task<ISession> ConnectAsync(EndpointDescription endpoint, IUserIdentity identity)
        {
            var configuration = EndpointConfiguration.Create(ClientFixture.Config);
            configuration.OperationTimeout = ClientFixture.OperationTimeout;
            return ClientFixture.ConnectAsync(new ConfiguredEndpoint(null, endpoint, configuration), identity);
        }

        internal static EndpointDescription? FindEndpoint(
            ArrayOf<EndpointDescription> endpoints,
            string policyUri,
            MessageSecurityMode mode)
        {
            return endpoints.ToArray()!.FirstOrDefault(e =>
                e.SecurityPolicyUri == policyUri &&
                e.SecurityMode == mode &&
                e.EndpointUrl!.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// A server that offers only some SecurityPolicies rejects a SecureChannel
    /// that requests another policy (OPC 10000-4 Table 12 allows
    /// Bad_SecurityPolicyRejected or Bad_SecurityChecksFailed; the stack
    /// answers Bad_SecurityChecksFailed), for
    /// example a Basic256 channel to a server whose endpoints are
    /// Basic256Sha256 and the Aes policies.
    /// </summary>
    [TestFixture("aes")]
    [TestFixture("basic256")]
    [TestFixture("basic128rsa15")]
    [Category("Conformance")]
    [Category("Security")]
    public class SecurityPolicyMismatchComplianceTests : TestFixture
    {
        public SecurityPolicyMismatchComplianceTests(string variant)
        {
            m_variant = variant;
            (m_offered, m_requested) = variant switch
            {
                "aes" => (new[]
                {
                    SecurityPolicies.Basic256Sha256,
                    SecurityPolicies.Aes128_Sha256_RsaOaep,
                    SecurityPolicies.Aes256_Sha256_RsaPss
                }, SecurityPolicies.Basic256),
                "basic256" => (new[] { SecurityPolicies.Basic256 }, SecurityPolicies.Basic128Rsa15),
                _ => (new[] { SecurityPolicies.Basic128Rsa15 }, SecurityPolicies.Basic256)
            };
        }

        protected override void ConfigureServer(ApplicationConfiguration configuration)
        {
            var policies = new List<ServerSecurityPolicy>
            {
                new() { SecurityMode = MessageSecurityMode.None, SecurityPolicyUri = SecurityPolicies.None }
            };
            foreach (string policy in m_offered)
            {
                policies.Add(new ServerSecurityPolicy
                {
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = policy
                });
            }
            configuration.ServerConfiguration!.SecurityPolicies = policies.ToArrayOf();
            // the "aes" server has the X509 user token disabled
            configuration.ServerConfiguration.UserTokenPolicies = (m_variant == "aes"
                ? new UserTokenPolicy[] { new(UserTokenType.Anonymous), new(UserTokenType.UserName) }
                : new UserTokenPolicy[]
                {
                    new(UserTokenType.Anonymous), new(UserTokenType.UserName), new(UserTokenType.Certificate)
                }).ToArrayOf();
        }

        /// <summary>
        /// GetEndpoints advertises exactly the administered configuration: the
        /// configured opc.tcp port and EndpointUrl, the ApplicationDescription,
        /// the application certificate, the configured SecurityModes and
        /// SecurityPolicies, the configured user identity tokens (X509 only
        /// when enabled), the UA TCP transport profile and the SecurityLevel
        /// the stack derives from mode and policy (it is not administered
        /// separately). Endpoints that are not configured do not accept
        /// connections: a Sign-only channel to a SignAndEncrypt-only server is
        /// rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Protocol Configuration | 001")]
        [Property("Compliance", "Protocol Configuration | 002")]
        [Property("Compliance", "Protocol Configuration | 003")]
        [Property("Compliance", "Protocol Configuration | 004")]
        [Property("Compliance", "Protocol Configuration | 005")]
        [Property("Compliance", "Protocol Configuration | 006")]
        [Property("Compliance", "Protocol Configuration | 007")]
        [Property("Compliance", "Protocol Configuration | 008")]
        [Property("Compliance", "Protocol Configuration | 009")]
        [Property("Compliance", "Protocol Configuration | 010")]
        [Property("Compliance", "Protocol Configuration | Err-001")]
        [Property("Compliance", "Security User X509 | 012")]
        public async Task EndpointsAreAdvertisedAsConfiguredAsync()
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            Assert.That(endpoints.Count, Is.EqualTo(m_offered.Length + 1), m_variant);
            UserTokenType[] expectedTokens = m_variant == "aes"
                ? [UserTokenType.Anonymous, UserTokenType.UserName]
                : [UserTokenType.Anonymous, UserTokenType.UserName, UserTokenType.Certificate];
            foreach (EndpointDescription endpoint in endpoints)
            {
                var url = new Uri(endpoint.EndpointUrl!);
                Assert.That(url.Scheme, Is.EqualTo(Utils.UriSchemeOpcTcp));
                Assert.That(url.Port, Is.EqualTo(ServerFixture.Port));
                Assert.That(endpoint.TransportProfileUri, Is.EqualTo(Profiles.UaTcpTransport));
                Assert.That(endpoint.Server.ApplicationUri, Is.EqualTo(ServerFixture.Config.ApplicationUri));
                Assert.That(endpoint.Server.ApplicationType, Is.EqualTo(ApplicationType.Server));
                Assert.That(
                    endpoint.SecurityLevel,
                    Is.EqualTo(ServerSecurityPolicy.CalculateSecurityLevel(
                        endpoint.SecurityMode, endpoint.SecurityPolicyUri!, Telemetry.CreateLogger<SecurityPolicyMismatchComplianceTests>())));
                Assert.That(
                    endpoint.UserIdentityTokens.ToArray()!.Select(t => t.TokenType).Distinct(),
                    Is.EquivalentTo(expectedTokens),
                    endpoint.SecurityPolicyUri);
                if (endpoint.SecurityMode == MessageSecurityMode.None)
                {
                    Assert.That(endpoint.SecurityPolicyUri, Is.EqualTo(SecurityPolicies.None));
                    continue;
                }
                Assert.That(endpoint.SecurityMode, Is.EqualTo(MessageSecurityMode.SignAndEncrypt));
                Assert.That(m_offered, Does.Contain(endpoint.SecurityPolicyUri));
                using Certificate certificate = Certificate.FromRawData(endpoint.ServerCertificate);
                Assert.That(X509Utils.GetApplicationUrisFromCertificate(certificate),
                    Does.Contain(ServerFixture.Config.ApplicationUri));
            }

            EndpointDescription advertised = SecurityTransportComplianceTests.FindEndpoint(
                endpoints, m_offered[0], MessageSecurityMode.SignAndEncrypt)!;
            var signOnly = new EndpointDescription
            {
                EndpointUrl = advertised.EndpointUrl,
                Server = advertised.Server,
                ServerCertificate = advertised.ServerCertificate,
                SecurityMode = MessageSecurityMode.Sign,
                SecurityPolicyUri = advertised.SecurityPolicyUri,
                UserIdentityTokens = advertised.UserIdentityTokens,
                TransportProfileUri = advertised.TransportProfileUri
            };
            await OpenAndCloseChannelAsync(advertised).ConfigureAwait(false);
            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                () => OpenAndCloseChannelAsync(signOnly)).ConfigureAwait(false))!;
            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadSecurityModeRejected), error.Message);
        }

        /// <summary>
        /// Opens a channel for an advertised endpoint but with a security
        /// policy the server does not offer.
        /// </summary>
        [Test]
        [Property("Compliance", "Security Aes128 Sha256 | 003")]
        [Property("Compliance", "Security Aes256 Sha256 | 003")]
        [Property("Compliance", "Security Basic256Sha256 | 003")]
        [Property("Compliance", "Security Basic 256 | 003")]
        [Property("Compliance", "Security Basic 128Rsa15 | 003")]
        public async Task ChannelWithAPolicyTheEndpointDoesNotOfferIsRejectedAsync()
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            Assert.That(
                endpoints.ToArray()!.Select(e => e.SecurityPolicyUri).Distinct(),
                Is.EquivalentTo(m_offered.Append(SecurityPolicies.None)),
                m_variant);
            Assert.That(endpoints.ToArray()!.Any(e => e.SecurityPolicyUri == m_requested), Is.False);

            foreach (string offered in m_offered)
            {
                EndpointDescription advertised = SecurityTransportComplianceTests.FindEndpoint(
                    endpoints, offered, MessageSecurityMode.SignAndEncrypt)!;
                Assert.That(advertised, Is.Not.Null, offered);
                var mismatched = new EndpointDescription
                {
                    EndpointUrl = advertised.EndpointUrl,
                    Server = advertised.Server,
                    ServerCertificate = advertised.ServerCertificate,
                    SecurityMode = advertised.SecurityMode,
                    SecurityPolicyUri = m_requested,
                    UserIdentityTokens = advertised.UserIdentityTokens,
                    TransportProfileUri = advertised.TransportProfileUri,
                    SecurityLevel = advertised.SecurityLevel
                };

                await OpenAndCloseChannelAsync(advertised).ConfigureAwait(false);
                ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(
                    () => OpenAndCloseChannelAsync(mismatched)).ConfigureAwait(false))!;
                Assert.That(
                    error.StatusCode,
                    Is.AnyOf(StatusCodes.BadSecurityPolicyRejected, StatusCodes.BadSecurityChecksFailed),
                    $"{m_requested} on a {offered} endpoint: {error.Message}");
            }
        }

        /// <summary>
        /// Opens only the SecureChannel. No Session is created, so the client's
        /// own check of the CreateSession endpoints cannot hide that the server
        /// accepted the channel.
        /// </summary>
        private async Task OpenAndCloseChannelAsync(EndpointDescription endpoint)
        {
            var configuration = EndpointConfiguration.Create(ClientFixture.Config);
            configuration.OperationTimeout = ClientFixture.OperationTimeout;
            using ITransportChannel channel = await ClientFixture.CreateChannelAsync(
                new ConfiguredEndpoint(null, endpoint, configuration),
                updateBeforeConnect: false).ConfigureAwait(false);
            await channel.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }

        private readonly string m_variant;
        private readonly string[] m_offered;
        private readonly string m_requested;
    }

    /// <summary>
    /// A server whose SecureChannels are used up makes room for new channels by
    /// closing channels without a Session. Channels with a Session stay open.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("Security")]
    public class SecureChannelLimitComplianceTests : TestFixture
    {
        private const int kMaxSessionCount = 5;

        /// <summary>
        /// One channel more than Sessions, and the two connections the server
        /// reserves for bootstrap and reconnect.
        /// </summary>
        private const int kMaxChannelCount = kMaxSessionCount + 1 + 2;

        protected override void ConfigureServer(ApplicationConfiguration configuration)
        {
            configuration.ServerConfiguration!.MaxChannelCount = kMaxChannelCount;
            configuration.ServerConfiguration.MaxSessionCount = kMaxSessionCount;
        }

        /// <summary>
        /// All channels but one have an activated Session. Opening five more
        /// channels without a Session succeeds, and every Session keeps working
        /// on the channel it was created on.
        /// </summary>
        [TestCase(SecurityPolicies.Basic128Rsa15)]
        [TestCase(SecurityPolicies.Basic256)]
        [TestCase(SecurityPolicies.Aes128_Sha256_RsaOaep)]
        [TestCase(SecurityPolicies.Aes256_Sha256_RsaPss)]
        [Property("Compliance", "Security Basic 128Rsa15 | 005")]
        [Property("Compliance", "Security Basic 256 | 005")]
        [Property("Compliance", "Security Aes128 Sha256 | 005")]
        [Property("Compliance", "Security Aes256 Sha256 | 005")]
        public async Task ChannelsWithASessionSurviveNewChannelsAsync(string policyUri)
        {
            ArrayOf<EndpointDescription> endpoints = await ClientFixture.GetEndpointsAsync(ServerUrl).ConfigureAwait(false);
            EndpointDescription endpoint = SecurityTransportComplianceTests.FindEndpoint(
                endpoints, policyUri, MessageSecurityMode.SignAndEncrypt)!;
            Assert.That(endpoint, Is.Not.Null, policyUri);
            var configuration = EndpointConfiguration.Create(ClientFixture.Config);
            configuration.OperationTimeout = ClientFixture.OperationTimeout;

            var sessions = new List<ISession>();
            var channels = new List<ITransportChannel>();
            try
            {
                // the fixture has the first Session
                while (sessions.Count < kMaxSessionCount - 1)
                {
                    sessions.Add(await ClientFixture.ConnectAsync(
                        new ConfiguredEndpoint(null, endpoint, configuration),
                        new UserIdentity()).ConfigureAwait(false));
                }
                Dictionary<NodeId, string> before = GetChannelsOfSessions();
                Assert.That(before, Has.Count.EqualTo(kMaxSessionCount));

                for (int ii = 0; ii < 1 + 5; ii++)
                {
                    channels.Add(await ClientFixture.CreateChannelAsync(
                        new ConfiguredEndpoint(null, endpoint, configuration),
                        updateBeforeConnect: false).ConfigureAwait(false));
                }

                foreach (ISession session in sessions.Append(Session))
                {
                    DataValue state = await session.ReadValueAsync(
                        VariableIds.Server_ServerStatus_State).ConfigureAwait(false);
                    Assert.That(StatusCode.IsGood(state.StatusCode), Is.True, state.StatusCode.ToString());
                }
                // a client that lost its channel would have reconnected on another one
                Assert.That(GetChannelsOfSessions(), Is.EquivalentTo(before));
            }
            finally
            {
                foreach (ISession session in sessions)
                {
                    await session.CloseAsync(5000, true).ConfigureAwait(false);
                    session.Dispose();
                }
                foreach (ITransportChannel channel in channels)
                {
                    channel.Dispose();
                }
            }
        }

        private Dictionary<NodeId, string> GetChannelsOfSessions()
        {
            return ReferenceServer.CurrentInstance!.SessionManager.GetSessions()
                .ToDictionary(session => session.Id, session => session.SecureChannelId);
        }
    }
}
