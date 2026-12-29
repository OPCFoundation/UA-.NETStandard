// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Opc.Ua.Core.Tests.Stack.Types
{
    /// <summary>
    /// The conversion between the GetEndpoints and the GetEndpoints2
    /// representation of the endpoints of a Server (OPC 10000-4, 5.5.5).
    /// </summary>
    [TestFixture]
    [Category("Discovery")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class ServerEndpointConfigurationsTests
    {
        private static readonly ByteString s_rsaCertificate = new byte[] { 1, 2, 3, 4 }.ToByteString();
        private static readonly ByteString s_eccCertificate = new byte[] { 5, 6, 7 }.ToByteString();

        private static EndpointDescription CreateEndpoint(
            string url,
            string policy,
            MessageSecurityMode mode,
            ByteString certificate,
            byte level,
            string? userNamePolicy = null)
        {
            return new EndpointDescription
            {
                EndpointUrl = url,
                Server = new ApplicationDescription { ApplicationUri = "urn:test:server" },
                ServerCertificate = certificate,
                SecurityMode = mode,
                SecurityPolicyUri = policy,
                TransportProfileUri = Profiles.UaTcpTransport,
                SecurityLevel = level,
                UserIdentityTokens =
                [
                    new UserTokenPolicy { PolicyId = "anonymous", TokenType = UserTokenType.Anonymous },
                    new UserTokenPolicy
                    {
                        PolicyId = "username",
                        TokenType = UserTokenType.UserName,
                        SecurityPolicyUri = userNamePolicy
                    }
                ]
            };
        }

        private static ArrayOf<EndpointDescription> CreateEndpoints()
        {
            var endpoints = new List<EndpointDescription>();
            foreach (string url in new[] { "opc.tcp://host:4840", "opc.tcp://host.domain:4840" })
            {
                endpoints.Add(CreateEndpoint(
                    url, SecurityPolicies.None, MessageSecurityMode.None, default, 0,
                    SecurityPolicies.Basic256Sha256));
                endpoints.Add(CreateEndpoint(
                    url, SecurityPolicies.Basic256Sha256, MessageSecurityMode.Sign, s_rsaCertificate, 8));
                endpoints.Add(CreateEndpoint(
                    url, SecurityPolicies.Basic256Sha256, MessageSecurityMode.SignAndEncrypt, s_rsaCertificate, 8));
                endpoints.Add(CreateEndpoint(
                    url, SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly, MessageSecurityMode.Sign,
                    s_eccCertificate, 16));
                endpoints.Add(CreateEndpoint(
                    url, SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly, MessageSecurityMode.SignAndEncrypt,
                    s_eccCertificate, 116));
            }
            return [.. endpoints];
        }

        private static string Describe(EndpointDescription endpoint)
        {
            return string.Join(
                "|",
                endpoint.EndpointUrl,
                endpoint.TransportProfileUri,
                endpoint.Server?.ApplicationUri,
                endpoint.SecurityPolicyUri,
                endpoint.SecurityMode,
                endpoint.SecurityLevel,
                Convert.ToBase64String(endpoint.ServerCertificate.ToArray() ?? []),
                string.Join(
                    ";",
                    endpoint.UserIdentityTokens.ToArray()!.Select(
                        t => t.PolicyId + "," + t.TokenType + "," + t.SecurityPolicyUri)));
        }

        private static string[] DescribeAll(ArrayOf<EndpointDescription> endpoints)
        {
            return [.. endpoints.ToArray()!.Select(Describe).OrderBy(x => x, StringComparer.Ordinal)];
        }

        [Test]
        public void FactoringStoresSharedInformationOnce()
        {
            ServerEndpointConfiguration configuration = ServerEndpointConfigurations.Create(CreateEndpoints());

            Assert.That(configuration.Server.ApplicationUri, Is.EqualTo("urn:test:server"));
            Assert.That(configuration.ServerCertificates.Count, Is.EqualTo(2));
            Assert.That(configuration.UserTokenPolicies.Count, Is.EqualTo(2));
            Assert.That(configuration.Endpoints.Count, Is.EqualTo(2));
            // None; Basic256Sha256 (both modes); the hybrid policy once per SecurityLevel.
            Assert.That(configuration.SecurityConfigurations.Count, Is.EqualTo(4));
            Assert.That(
                configuration.SecurityConfigurations[1].SecurityModes.ToArray(),
                Is.EqualTo(new[] { MessageSecurityMode.Sign, MessageSecurityMode.SignAndEncrypt }));
            Assert.That(configuration.SecurityConfigurations[0].ServerCertificate, Is.EqualTo(-1));
        }

        [Test]
        public void ExpansionReturnsTheOriginalEndpoints()
        {
            ArrayOf<EndpointDescription> endpoints = CreateEndpoints();

            ArrayOf<EndpointDescription> expanded = ServerEndpointConfigurations
                .Create(endpoints)
                .ToEndpointDescriptions();

            Assert.That(DescribeAll(expanded), Is.EqualTo(DescribeAll(endpoints)));
        }

        [Test]
        public void SecurityPolicyFilterRemovesOtherPolicies()
        {
            ServerEndpointConfiguration configuration = ServerEndpointConfigurations.Create(
                CreateEndpoints(),
                [SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly]);

            ArrayOf<EndpointDescription> expanded = configuration.ToEndpointDescriptions();

            Assert.That(expanded.Count, Is.EqualTo(4));
            Assert.That(configuration.ServerCertificates.Count, Is.EqualTo(1));
            Assert.That(
                expanded.ToArray()!.All(
                    e => e.SecurityPolicyUri == SecurityPolicies.ECC_ML_KEM_nistP384_ChaChaPoly),
                Is.True);
        }

        [Test]
        public void NoMatchReturnsAnEmptyEndpointList()
        {
            ServerEndpointConfiguration configuration = ServerEndpointConfigurations.Create(
                CreateEndpoints(),
                ["urn:not:a:policy"]);

            Assert.That(configuration.Endpoints.Count, Is.Zero);
            Assert.That(configuration.ToEndpointDescriptions().Count, Is.Zero);
        }

        /// <summary>
        /// A mode that is only offered on one address cannot share a
        /// SecurityConfiguration with the other address.
        /// </summary>
        [Test]
        public void ModesThatDifferBetweenAddressesAreNotMerged()
        {
            ArrayOf<EndpointDescription> endpoints =
            [
                CreateEndpoint("opc.tcp://a:4840", SecurityPolicies.Basic256Sha256,
                    MessageSecurityMode.Sign, s_rsaCertificate, 8),
                CreateEndpoint("opc.tcp://a:4840", SecurityPolicies.Basic256Sha256,
                    MessageSecurityMode.SignAndEncrypt, s_rsaCertificate, 8),
                CreateEndpoint("opc.tcp://b:4840", SecurityPolicies.Basic256Sha256,
                    MessageSecurityMode.SignAndEncrypt, s_rsaCertificate, 8)
            ];

            ArrayOf<EndpointDescription> expanded = ServerEndpointConfigurations
                .Create(endpoints)
                .ToEndpointDescriptions();

            Assert.That(DescribeAll(expanded), Is.EqualTo(DescribeAll(endpoints)));
        }

        [Test]
        public void IndexOutOfRangeIsRejected()
        {
            ServerEndpointConfiguration configuration = ServerEndpointConfigurations.Create(CreateEndpoints());
            configuration.Endpoints[0].SecurityConfigurations = [99];

            Assert.That(
                () => configuration.ToEndpointDescriptions(),
                Throws.TypeOf<ServiceResultException>());
        }
    }
}
