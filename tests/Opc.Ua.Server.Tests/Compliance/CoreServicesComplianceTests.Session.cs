// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Server.Tests.Compliance
{
    /// <summary>
    /// Session Service Set test cases.
    /// </summary>
    public partial class CoreServicesComplianceTests
    {
        private SecureChannelContext NoneChannel(string channelId)
        {
            EndpointDescription endpoint = m_server.GetEndpoints().Find(e =>
                e.TransportProfileUri == Profiles.UaTcpTransport)
                ?? throw new AssertionException("The fixture requires a TCP endpoint.");
            endpoint = CoreUtils.Clone(endpoint)!;
            endpoint.SecurityMode = MessageSecurityMode.None;
            endpoint.SecurityPolicyUri = SecurityPolicies.None;
            return new SecureChannelContext(channelId, endpoint, RequestEncoding.Binary);
        }

        private static ApplicationDescription ClientDescription()
        {
            return new ApplicationDescription
            {
                ApplicationUri = "urn:localhost:opcfoundation.org:CoreServicesCompliance",
                ApplicationName = new LocalizedText("CoreServicesCompliance"),
                ApplicationType = ApplicationType.Client
            };
        }

        /// <summary>
        /// CreateSession over an unsecured channel, without activating it.
        /// </summary>
        private async Task<(RequestHeader Header, SecureChannelContext Channel, CreateSessionResponse Response)>
            CreateOnlyAsync(
                string name,
                ApplicationDescription? description = null,
                string? endpointUrl = null)
        {
            SecureChannelContext channel = NoneChannel(name + "-" + Guid.NewGuid().ToString("N"));
            CreateSessionResponse response = await m_server.CreateSessionAsync(
                channel,
                new RequestHeader { Timestamp = DateTimeUtc.Now },
                description ?? ClientDescription(),
                null,
                endpointUrl,
                name,
                default,
                default,
                ServerFixtureUtils.DefaultSessionTimeout,
                ServerFixtureUtils.DefaultMaxResponseMessageSize,
                RequestLifetime.None).ConfigureAwait(false);
            return (new RequestHeader { AuthenticationToken = response.AuthenticationToken }, channel, response);
        }

        private async Task<ActivateSessionResponse> ActivateAsync(
            RequestHeader header,
            SecureChannelContext channel,
            ExtensionObject identity = default,
            ArrayOf<SignedSoftwareCertificate> softwareCertificates = default,
            ArrayOf<string> localeIds = default)
        {
            header.Timestamp = DateTimeUtc.Now;
            return await m_server.ActivateSessionAsync(
                channel,
                header,
                null,
                softwareCertificates.IsNull ? [] : softwareCertificates,
                localeIds.IsNull ? [] : localeIds,
                identity.IsNull ? new ExtensionObject(new AnonymousIdentityToken { PolicyId = AnonymousPolicyId() }) : identity,
                null,
                RequestLifetime.None).ConfigureAwait(false);
        }

        private string AnonymousPolicyId()
        {
            EndpointDescription endpoint = m_server.GetEndpoints().Find(e =>
                e.TransportProfileUri == Profiles.UaTcpTransport)!;
            return endpoint.UserIdentityTokens.Find(p => p.TokenType == UserTokenType.Anonymous)?.PolicyId ?? string.Empty;
        }

        /// <summary>
        /// Software certificates are no longer part of the Session services (OPC 10000-4
        /// §5.7.3, deprecated): none, valid-looking, invalid and meaningless ones are ignored.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Base | 006")]
        [Property("Compliance", "Session Base | Err-006")]
        [Property("Compliance", "Session Base | Err-008")]
        [Property("Compliance", "Session Base | Err-021")]
        public async Task SoftwareCertificatesAreIgnoredAsync()
        {
            ArrayOf<SignedSoftwareCertificate>[] variants =
            [
                [],
                [
                    new SignedSoftwareCertificate
                    {
                        CertificateData = new byte[] { 1, 2, 3, 4 }.ToByteString(),
                        Signature = new byte[] { 5, 6, 7, 8 }.ToByteString()
                    },
                    new SignedSoftwareCertificate
                    {
                        CertificateData = new byte[512].ToByteString(),
                        Signature = default
                    }
                ]
            ];
            foreach (ArrayOf<SignedSoftwareCertificate> certificates in variants)
            {
                (RequestHeader header, SecureChannelContext channel, _) =
                    await CreateOnlyAsync("SoftwareCertificates").ConfigureAwait(false);
                ActivateSessionResponse activated = await ActivateAsync(header, channel, softwareCertificates: certificates)
                    .ConfigureAwait(false);
                Assert.That(activated.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                await m_server.CloseSessionAsync(channel, header, true, RequestLifetime.None).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A session activated with the locales en, de, fr, es returns them in that order of
        /// preference: LocalizedText values come back in a requested locale.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Base | 014")]
        public async Task ActivateWithSeveralLocalesAsync()
        {
            ComplianceSession session = await OpenAsync("Locales", localeIds: ["en", "de", "fr", "es"])
                .ConfigureAwait(false);
            try
            {
                DataValue value = await session.ReadValueAsync(ObjectIds.Server, Attributes.DisplayName).ConfigureAwait(false);
                Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(value.WrappedValue.TryGetValue(out LocalizedText text), Is.True);
                Assert.That(text.Locale ?? string.Empty, Is.Empty.Or.StartsWith("en"));
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }

        /// <summary>
        /// An identity token of an unknown type, and a user name token that names an
        /// encryption algorithm the server does not support, are rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Base | Err-009")]
        public async Task UnknownTokenTypeIsRejectedAsync()
        {
            (RequestHeader header, SecureChannelContext channel, _) = await CreateOnlyAsync("UnknownToken").ConfigureAwait(false);
            try
            {
                StatusCode unknown;
                try
                {
                    ActivateSessionResponse response = await ActivateAsync(
                        header, channel, new ExtensionObject(new Range { Low = 1, High = 2 })).ConfigureAwait(false);
                    unknown = response.ResponseHeader.ServiceResult;
                }
                catch (ServiceResultException e)
                {
                    unknown = e.StatusCode;
                }
                Assert.That(unknown, Is.AnyOf(StatusCodes.BadIdentityTokenInvalid, StatusCodes.BadIdentityTokenRejected));
            }
            finally
            {
                try
                {
                    await m_server.CloseSessionAsync(channel, header, true, RequestLifetime.None).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                    // a session that failed activation may already be gone.
                }
            }
        }

        /// <summary>
        /// A user name token encrypted for an RSA user token policy that names an encryption
        /// algorithm the server does not support is not decrypted. (A token of a policy without
        /// security carries the password in clear text, so its EncryptionAlgorithm is unused.)
        /// </summary>
        [Test]
        [Property("Compliance", "Session Base | Err-011")]
        public async Task UserNameTokenWithUnsupportedEncryptionAlgorithmIsRejectedAsync()
        {
            const string policyUri = SecurityPolicies.Basic256Sha256;
            SecurityPolicyInfo securityPolicy = SecurityPolicies.Default.GetInfo(policyUri)!;
            byte[] receiverNonce = Nonce.CreateNonce(securityPolicy.SecureChannelNonceLength).Data!;
            using Certificate certificate = CertificateBuilder
                .Create("CN=Compliance Session Base Err-011")
                .SetRSAKeySize(2048)
                .CreateForRSA();
            EncryptedData encrypted = SecurityPolicies.Default.Encrypt(
                certificate,
                policyUri,
                Utils.Append(System.Text.Encoding.UTF8.GetBytes(User1Password), receiverNonce));
            var token = new UserNameIdentityToken
            {
                UserName = User1,
                Password = encrypted.Data.ToByteString(),
                EncryptionAlgorithm = "http://opcfoundation.org/UA/compliance#unsupported-rsa"
            };

            var handler = new UserNameIdentityTokenHandler(token);
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await handler.DecryptAsync(
                    certificate,
                    Nonce.CreateNonce(securityPolicy, receiverNonce),
                    policyUri,
                    m_server.MessageContext).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.AnyOf(
                StatusCodes.BadIdentityTokenInvalid, StatusCodes.BadSecurityPolicyRejected,
                StatusCodes.BadIdentityTokenRejected));
            Assert.That(handler.DecryptedPassword, Is.Null.Or.Empty);
        }

        /// <summary>
        /// A session moved to another secure channel must keep its user: activating it there
        /// with a different user identity is rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Base | Err-012")]
        public async Task TransferToAnotherChannelWithAnotherUserIsRejectedAsync()
        {
            (RequestHeader header, SecureChannelContext channel, _) = await CreateOnlyAsync("TransferIdentity").ConfigureAwait(false);
            ActivateSessionResponse first = await ActivateAsync(header, channel, new ExtensionObject(UserToken(User1, User1Password)))
                .ConfigureAwait(false);
            Assert.That(first.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
            SecureChannelContext other = NoneChannel("TransferIdentity-other");
            try
            {
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await ActivateAsync(header, other, new ExtensionObject(UserToken(AdminUser, AdminPassword)))
                        .ConfigureAwait(false));
                Assert.That(StatusCode.IsBad(error!.StatusCode), Is.True);
            }
            finally
            {
                try
                {
                    await m_server.CloseSessionAsync(channel, header, true, RequestLifetime.None).ConfigureAwait(false);
                }
                catch (ServiceResultException)
                {
                    await m_server.CloseSessionAsync(other, header, true, RequestLifetime.None).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// CreateSession with an empty ClientDescription or an EndpointUrl that is not a URL.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Base | Err-015")]
        [Property("Compliance", "Session Base | Err-017")]
        public async Task CreateSessionWithEmptyDescriptionOrBogusEndpointUrlAsync()
        {
            foreach ((ApplicationDescription? description, string? url) in new (ApplicationDescription?, string?)[]
            {
                (new ApplicationDescription(), null),
                (null, "hello world!")
            })
            {
                CreateSessionResponse? response = null;
                SecureChannelContext? channel = null;
                RequestHeader? header = null;
                try
                {
                    (header, channel, response) = await CreateOnlyAsync("CreateEdge", description, url).ConfigureAwait(false);
                    Assert.That(response.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                    Assert.That(response.ServerEndpoints.Count, Is.GreaterThan(0));
                }
                catch (ServiceResultException e)
                {
                    Assert.That(e.StatusCode, Is.AnyOf(StatusCodes.BadApplicationSignatureInvalid,
                        StatusCodes.BadCertificateUriInvalid, StatusCodes.BadInvalidArgument, StatusCodes.BadTcpEndpointUrlInvalid),
                        url ?? "empty description");
                }
                finally
                {
                    if (response != null)
                    {
                        await m_server.CloseSessionAsync(channel!, header!, true, RequestLifetime.None).ConfigureAwait(false);
                    }
                }
            }
        }

        /// <summary>
        /// CreateSession on a signed channel without a client certificate is rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Base | Err-018")]
        public async Task CreateSessionOnSecureChannelWithoutClientCertificateIsRejectedAsync()
        {
            EndpointDescription endpoint = CoreUtils.Clone(m_server.GetEndpoints().Find(e =>
                e.TransportProfileUri == Profiles.UaTcpTransport &&
                e.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256))!;
            var channel = new SecureChannelContext("NoClientCertificate", endpoint, RequestEncoding.Binary);
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.CreateSessionAsync(
                    channel,
                    new RequestHeader { Timestamp = DateTimeUtc.Now },
                    ClientDescription(),
                    null,
                    null,
                    "NoClientCertificate",
                    Nonce.CreateRandomNonceData(32).ToByteString(),
                    default,
                    ServerFixtureUtils.DefaultSessionTimeout,
                    ServerFixtureUtils.DefaultMaxResponseMessageSize,
                    RequestLifetime.None).ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.AnyOf(StatusCodes.BadCertificateInvalid, StatusCodes.BadSecurityChecksFailed));
        }

        /// <summary>
        /// A session that is created but not activated cannot be used.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Base | Err-020")]
        public async Task ReadOnANotActivatedSessionIsRejectedAsync()
        {
            (RequestHeader header, SecureChannelContext channel, _) = await CreateOnlyAsync("NotActivated").ConfigureAwait(false);

            // the first request is refused and the server closes the session for the client's
            // error, so the second finds no session any more.
            StatusCode[] expected = [StatusCodes.BadSessionNotActivated, StatusCodes.BadSessionIdInvalid];
            foreach (StatusCode status in expected)
            {
                header.Timestamp = DateTimeUtc.Now;
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await m_server.ReadAsync(
                        channel, header, 0, TimestampsToReturn.Both,
                        [new ReadValueId { NodeId = VariableIds.Server_ServerStatus_State, AttributeId = Attributes.Value }],
                        RequestLifetime.None).ConfigureAwait(false));
                Assert.That(error!.StatusCode, Is.EqualTo(status));
            }
        }

        /// <summary>
        /// A session that is not activated is closed from another channel: the server refuses
        /// because the session belongs to its own channel.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Minimum 2 Parallel | 002")]
        public async Task CloseNotActivatedSessionFromAnotherChannelAsync()
        {
            (RequestHeader header, SecureChannelContext channel, _) = await CreateOnlyAsync("CloseElsewhere").ConfigureAwait(false);
            header.Timestamp = DateTimeUtc.Now;
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await m_server.CloseSessionAsync(NoneChannel("CloseElsewhere-other"), header, true, RequestLifetime.None)
                    .ConfigureAwait(false));
            Assert.That(error!.StatusCode, Is.AnyOf(StatusCodes.BadSecureChannelIdInvalid, StatusCodes.BadSessionIdInvalid));
            await m_server.CloseSessionAsync(channel, header, true, RequestLifetime.None).ConfigureAwait(false);
        }

        /// <summary>
        /// The user of a session is changed to one with fewer rights, and to Anonymous: the
        /// new user no longer reads what only the former could; a user that does not exist is
        /// rejected.
        /// </summary>
        [Test]
        [Property("Compliance", "Session Change User | 003")]
        [Property("Compliance", "Session Change User | 005")]
        [Property("Compliance", "Session Change User | 007")]
        public async Task ChangeTheUserOfASessionAsync()
        {
            NodeId restricted = N("AccessRights_RolePermissions_AuthenticatedUser");
            (RequestHeader header, SecureChannelContext channel, _) = await CreateOnlyAsync("ChangeUser").ConfigureAwait(false);
            var session = new ComplianceSession(m_server, channel, header);
            try
            {
                await ActivateAsync(header, channel, new ExtensionObject(UserToken(User1, User1Password))).ConfigureAwait(false);
                DataValue asUser = await session.ReadValueAsync(restricted).ConfigureAwait(false);
                Assert.That(asUser.StatusCode, Is.EqualTo(StatusCodes.Good));

                // 003/007: fewer rights, Anonymous.
                ActivateSessionResponse anonymous = await ActivateAsync(header, channel).ConfigureAwait(false);
                Assert.That(anonymous.ResponseHeader.ServiceResult, Is.EqualTo(StatusCodes.Good));
                DataValue asAnonymous = await session.ReadValueAsync(restricted).ConfigureAwait(false);
                Assert.That(asAnonymous.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));

                // 005: a user the server does not know.
                ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                    await ActivateAsync(header, channel, new ExtensionObject(UserToken("username", "password")))
                        .ConfigureAwait(false));
                Assert.That(error!.StatusCode, Is.AnyOf(StatusCodes.BadUserAccessDenied, StatusCodes.BadIdentityTokenRejected));
            }
            finally
            {
                await session.CloseAsync().ConfigureAwait(false);
            }
        }
    }
}
