// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Reflection;
using NUnit.Framework;

namespace Opc.Ua.Client.Tests
{
    /// <summary>
    /// The endpoints returned by CreateSession are compared with the endpoints
    /// returned by GetEndpoints by their security options, as sets
    /// (OPC 10000-4 §5.7.2.2, issue #5295).
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("Session")]
    [Parallelizable]
    public sealed class ServerEndpointComparisonTests
    {
        private const string kServerUri = "urn:plc:server";

        [Test]
        public void SameOptionsListedPerHostNameAreEquivalent()
        {
            EndpointDescription[] session = Options("opc.tcp://plc:4840");
            EndpointDescription[] discovery =
            [
                .. Options("opc.tcp://plc:4840"),
                .. Options("opc.tcp://192.168.1.10:4840"),
                .. Options("opc.tcp://10.0.0.10:4840")
            ];

            Assert.That(Session.HaveEquivalentServerEndpoints(session, discovery), Is.True);
            Assert.That(Session.HaveEquivalentServerEndpoints(discovery, session), Is.True);
        }

        [Test]
        public void OrderDoesNotMatter()
        {
            EndpointDescription[] session = Options("opc.tcp://plc:4840");
            EndpointDescription[] discovery = [.. Options("opc.tcp://plc:4840").Reverse()];

            Assert.That(Session.HaveEquivalentServerEndpoints(session, discovery), Is.True);
        }

        [Test]
        public void StrippedSecureOptionIsDetectedAlsoWithDuplicates()
        {
            EndpointDescription[] session = Options("opc.tcp://plc:4840");
            EndpointDescription[] discovery =
            [
                .. Options("opc.tcp://plc:4840")
                    .Concat(Options("opc.tcp://192.168.1.10:4840"))
                    .Where(e => e.SecurityMode != MessageSecurityMode.SignAndEncrypt)
            ];

            Assert.That(Session.HaveEquivalentServerEndpoints(session, discovery), Is.False);
        }

        [Test]
        public void InjectedOptionIsDetected()
        {
            EndpointDescription[] session = Options("opc.tcp://plc:4840");
            EndpointDescription[] discovery =
            [
                .. Options("opc.tcp://plc:4840"),
                Endpoint("opc.tcp://plc:4840", MessageSecurityMode.None, SecurityPolicies.None, 255)
            ];

            Assert.That(Session.HaveEquivalentServerEndpoints(session, discovery), Is.False);
        }

        [Test]
        public void AlteredSecurityLevelIsDetected()
        {
            EndpointDescription[] session = Options("opc.tcp://plc:4840");
            EndpointDescription[] discovery = Options("opc.tcp://plc:4840");
            discovery[0].SecurityLevel = 250;

            Assert.That(Session.HaveEquivalentServerEndpoints(session, discovery), Is.False);
        }

        [Test]
        public void AlteredUserTokenPolicyIsDetected()
        {
            EndpointDescription[] session = Options("opc.tcp://plc:4840");
            EndpointDescription[] discovery = Options("opc.tcp://plc:4840");
            discovery[1].UserIdentityTokens =
            [
                new UserTokenPolicy(UserTokenType.UserName)
                {
                    PolicyId = "username",
                    SecurityPolicyUri = SecurityPolicies.None
                }
            ];

            Assert.That(Session.HaveEquivalentServerEndpoints(session, discovery), Is.False);
        }

        [Test]
        public void EndpointsOfOtherServerApplicationsAreFilteredFromDiscovery()
        {
            EndpointDescription[] own = Options("opc.tcp://plc:4840");
            EndpointDescription other = Endpoint(
                "opc.tcp://plc:4841", MessageSecurityMode.None, SecurityPolicies.None, 0);
            other.Server.ApplicationUri = "urn:plc:other";
            EndpointDescription[] discovery = [.. own, other];

            ArrayOf<EndpointDescription> filtered =
                FilterByServerApplication(discovery, kServerUri);

            Assert.That(filtered.Count, Is.EqualTo(own.Length));
            Assert.That(Session.HaveEquivalentServerEndpoints(own, filtered), Is.True);
            Assert.That(
                FilterByServerApplication(discovery, null).Count,
                Is.EqualTo(discovery.Length));
        }

        [Test]
        public void SecureOptionRelabelledToAnotherApplicationIsDetected()
        {
            // discovery moves the SignAndEncrypt option to another application, so
            // that the filter drops it: the signed CreateSession list still has it.
            EndpointDescription[] session = Options("opc.tcp://plc:4840");
            EndpointDescription[] discovery = Options("opc.tcp://plc:4840");
            foreach (EndpointDescription endpoint in discovery
                .Where(e => e.SecurityMode == MessageSecurityMode.SignAndEncrypt))
            {
                endpoint.Server.ApplicationUri = "urn:attacker";
            }

            ArrayOf<EndpointDescription> filtered =
                FilterByServerApplication(discovery, kServerUri);

            Assert.That(Session.HaveEquivalentServerEndpoints(session, filtered), Is.False);
        }

        [Test]
        public void NullEntriesAreIgnored()
        {
            EndpointDescription[] session = [.. Options("opc.tcp://plc:4840"), null!];
            EndpointDescription[] discovery = [null!, .. Options("opc.tcp://plc:4840")];

            Assert.That(Session.HaveEquivalentServerEndpoints(session, discovery), Is.True);
        }

        [Test]
        public void SecurityOptionsAreFormattedWithoutUrls()
        {
            EndpointDescription[] endpoints =
            [
                Endpoint("opc.tcp://192.168.1.10:4840", MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 5),
                null!,
                Endpoint("opc.tcp://plc:4840", MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, 10)
            ];
            endpoints[2].UserIdentityTokens = [.. endpoints[2].UserIdentityTokens.ToArray()!, null!];

            string text = Session.FormatSecurityOptions(endpoints);

            Assert.That(text, Does.Not.Contain("opc.tcp://"));
            Assert.That(
                text,
                Is.EqualTo(
                    "Sign " +
                    SecurityPolicies.Basic256Sha256 +
                    " level 5 " +
                    Profiles.UaTcpTransport +
                    " tokens [Anonymous:anonymous:, UserName:username:" +
                    SecurityPolicies.Basic256Sha256 +
                    "]; " +
                    "SignAndEncrypt " +
                    SecurityPolicies.Basic256Sha256 +
                    " level 10 " +
                    Profiles.UaTcpTransport +
                    " tokens [Anonymous:anonymous:, UserName:username:" +
                    SecurityPolicies.Basic256Sha256 +
                    "]"));
            Assert.That(Session.FormatSecurityOptions(default), Is.Empty);
        }

        private static ArrayOf<EndpointDescription> FilterByServerApplication(
            ArrayOf<EndpointDescription> endpoints,
            string? applicationUri)
        {
            MethodInfo filter = typeof(ConfiguredEndpoint).GetMethod(
                "FilterByServerApplication",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            Assert.That(filter, Is.Not.Null);
            return (ArrayOf<EndpointDescription>)filter.Invoke(null, [endpoints, applicationUri])!;
        }

        private static EndpointDescription[] Options(string url)
        {
            return
            [
                Endpoint(url, MessageSecurityMode.Sign, SecurityPolicies.Basic256Sha256, 5),
                Endpoint(url, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Basic256Sha256, 10),
                Endpoint(url, MessageSecurityMode.SignAndEncrypt, SecurityPolicies.Aes256_Sha256_RsaPss, 20)
            ];
        }

        private static EndpointDescription Endpoint(
            string url,
            MessageSecurityMode mode,
            string policy,
            byte level)
        {
            return new EndpointDescription
            {
                EndpointUrl = url,
                SecurityMode = mode,
                SecurityPolicyUri = policy,
                SecurityLevel = level,
                TransportProfileUri = Profiles.UaTcpTransport,
                Server = new ApplicationDescription { ApplicationUri = kServerUri },
                UserIdentityTokens =
                [
                    new UserTokenPolicy(UserTokenType.Anonymous) { PolicyId = "anonymous" },
                    new UserTokenPolicy(UserTokenType.UserName)
                    {
                        PolicyId = "username",
                        SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                    }
                ]
            };
        }
    }
}
