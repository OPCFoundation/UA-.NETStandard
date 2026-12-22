// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.Wot;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    /// <summary>
    /// Exercises ordinary Consumer URI interpretation on a signed local Session with a conflicting namespace index.
    /// </summary>
    [TestFixture]
    [Category("CTT-WOTB-IDENTITY-005")]
    public sealed class OpcUaWotLegacyIdentityTests
    {
        /// <summary>
        /// Verifies portable identity resolution, grammar selection and revision diagnostics before dispatch.
        /// </summary>
        [TestCase("1.0", false, true)]
        [TestCase("1.0", true, true)]
        [TestCase("1.0", false, false)]
        [TestCase("1.0", true, false)]
        [TestCase(null, false, true)]
        [TestCase("9.4", false, true)]
        public async Task SignedOrdinaryConsumerResolvesLegacyIdentityBeforeDispatchAsync(
            string? revision, bool legacy, bool mapped)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var fixture = new ServerFixture<IdentityReceiptServer>(context => new IdentityReceiptServer(context))
            {
                UriScheme = "opc.tcp",
                AutoAccept = true
            };
            string pki = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                IdentityReceiptServer server = await fixture.StartAsync(pki).ConfigureAwait(false);
                await using var client = new ClientFixture(telemetry);
                await client.LoadClientConfigurationAsync(pki).ConfigureAwait(false);
                var endpoint = new UriBuilder("opc.tcp", "localhost", fixture.Port).Uri;
                ArrayOf<EndpointDescription> endpoints = server.GetEndpoints();
                EndpointDescription approved = endpoints.Find(candidate =>
                    candidate.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                    candidate.SecurityPolicyUri == SecurityPolicies.Basic256Sha256);
                Assert.That(approved.ServerCertificate.IsEmpty, Is.False);
                using ISession session = await client.ConnectAsync(endpoint, SecurityPolicies.Basic256Sha256, endpoints)
                    .ConfigureAwait(false);
                try
                {
                    await VerifyIdentityAsync(server, session, approved, revision, legacy, mapped)
                        .ConfigureAwait(false);
                }
                finally
                {
                    await session.CloseAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await fixture.StopAsync().ConfigureAwait(false);
            }
        }

        private static async Task VerifyIdentityAsync(
            IdentityReceiptServer server, ISession session, EndpointDescription approved,
            string? revision, bool legacy, bool mapped)
        {
            server.RecordReads = true;
            DataValue value = await session.ReadValueAsync(Ua.VariableIds.Server_NamespaceArray).ConfigureAwait(false);
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(value.WrappedValue.TryGetValue(out ArrayOf<string> native), Is.True);
            Assert.That(native.ToArray(), Is.EqualTo(session.NamespaceUris.ToArray()));
            Assert.That(native[10], Is.EqualTo(kUnrelatedNamespace));
            int pumpIndex = session.NamespaceUris.GetIndex(kPumpNamespace);
            Assert.That(pumpIndex, Is.GreaterThan(0).And.Not.EqualTo(10));
            Assert.That(server.Reads.TryDequeue(out var witness), Is.True);
            Assert.That(witness.Node, Is.EqualTo(Ua.VariableIds.Server_NamespaceArray));
            Assert.That(witness.Signed, Is.True);

            var endpoint = new Uri(approved.EndpointUrl!);
            WotProtocolBinderRegistry registry = CreateRegistry(session, approved, endpoint);
            byte[] stored = CreateDocument(endpoint, revision, mapped);
            using var document = WotDocument.Parse(stored);
            WotBindingSelectionContext? selection = legacy
                ? new WotBindingSelectionContext([], [], WotBindingProcessingMode.PublishedOneZero)
                : null;
            WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                "portable-pump", WoTDocumentKindEnum.ThingDescription, document, selection: selection));

            Assert.That(document.Utf8Json.ToArray(), Is.EqualTo(CreateDocument(endpoint, revision, mapped)));
            Assert.That(document.RootElement.TryGetProperty(
                WotBindingConformance.BindingVersionTerm, out var storedRevision), Is.EqualTo(revision is not null));
            if (revision is not null)
            {
                Assert.That(storedRevision.GetString(), Is.EqualTo(revision));
            }
            WotBindingDiagnostic[] revisionDiagnostics = plan.Diagnostics
                .Where(diagnostic => diagnostic.JsonPointer == "/uav:bindingVersion").ToArray();
            if (revision == "9.4")
            {
                Assert.That(revisionDiagnostics, Has.Length.EqualTo(1));
                WotBindingDiagnostic warning = revisionDiagnostics.Single();
                Assert.That(warning.Code, Is.EqualTo(WotBindingDiagnosticCode.UnsupportedBindingRevision));
                Assert.That(warning.Severity, Is.EqualTo(WotDiagnosticSeverity.Warning));
                Assert.That(warning.Message, Does.Contain("9.4"));
            }
            else
            {
                Assert.That(revisionDiagnostics, Is.Empty);
            }

            string[] compiledPointers = mapped
                ? legacy ? [kNumeric, kLegacy, kFormId, kQualified] : [kNumeric, kFormId, kQualified]
                : [kQualified];
            Assert.That(plan.CompiledForms.Select(form => form.JsonPointer), Is.EqualTo(compiledPointers),
                string.Join("; ", plan.Diagnostics));
            if (!legacy)
            {
                Assert.That(plan.Diagnostics.Any(diagnostic => diagnostic.IsError &&
                    diagnostic.JsonPointer == kLegacy + "/href" &&
                    diagnostic.Message.Contains("cannot contain a fragment", StringComparison.Ordinal)), Is.True);
            }
            if (!mapped)
            {
                string?[] unmappedPointers = plan.Diagnostics
                    .Where(diagnostic => diagnostic.IsError &&
                        diagnostic.Message.Contains("namespace index 10", StringComparison.Ordinal))
                    .Select(diagnostic => diagnostic.JsonPointer).ToArray();
                Assert.That(unmappedPointers, Does.Contain(kNumeric + "/href"));
                Assert.That(unmappedPointers, Does.Contain(kFormId + "/uav:id"));
            }
            foreach (WotCompiledForm form in plan.CompiledForms)
            {
                await using IWotBindingChannel channel = await registry.OpenChannelAsync(form).ConfigureAwait(false);
                string? target = channel.Form.Addressing.Target;
                Assert.That(target, Is.EqualTo($"nsu={kPumpNamespace};s=Pump"));
                Assert.That(ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(target!), session.NamespaceUris),
                    Is.EqualTo(new NodeId("Pump", checked((ushort)pumpIndex))));
            }
            Assert.That(server.Reads, Is.Empty, "No target Read may be dispatched while resolving identity.");
        }

        private static WotProtocolBinderRegistry CreateRegistry(
            ISession session, EndpointDescription approved, Uri endpoint)
        {
            return new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                {
                    EndpointDiscovery = (url, _) => new ValueTask<ArrayOf<EndpointDescription>>(
                        new Uri(url) == endpoint ? [approved] : []),
                    SelectedEndpointSessionFactory = (selected, request, _) =>
                    {
                        Assert.That(new Uri(request.EndpointUrl), Is.EqualTo(endpoint));
                        Assert.That(selected.ServerCertificate, Is.EqualTo(approved.ServerCertificate));
                        Assert.That(session.ConfiguredEndpoint.Description.ServerCertificate,
                            Is.EqualTo(approved.ServerCertificate));
                        return new ValueTask<ISession>(session);
                    },
                    DisposeSession = false
                })],
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
        }

        private static byte[] CreateDocument(Uri endpoint, string? revision, bool mapped)
        {
            string mapping = mapped ? $""", "10": "{kPumpNamespace}" """ : string.Empty;
            string declaration = revision is null ? string.Empty : $"\"uav:bindingVersion\": \"{revision}\",";
            string qualified = Uri.EscapeDataString($"nsu={kPumpNamespace};s=Pump");
            string text = $$"""
                {
                  "@context": [{ "uav": "http://opcfoundation.org/UA/WoT-Binding/" {{mapping}} }],
                  "title": "Portable pump identity",
                  "base": "{{endpoint.AbsoluteUri}}",
                  {{declaration}}
                  "securityDefinitions": {
                    "channel": { "scheme": "uav:channelsec", "uav:securityMode": "SignAndEncrypt",
                      "uav:securityPolicy": "Basic256Sha256" }
                  },
                  "security": ["channel"],
                  "properties": {
                    "pump": { "type": "integer", "readOnly": true, "forms": [
                      { "href": "?id=ns%3D10%3Bs%3DPump" },
                      { "href": "?id=ns%3D10%3Bs%3DPump#legacy" },
                      { "href": "{{endpoint.AbsoluteUri}}", "uav:id": "ns=10;s=Pump" },
                      { "href": "?id={{qualified}}" }
                    ] }
                  }
                }
                """;
            return Encoding.UTF8.GetBytes(text);
        }

        private const string kPumpNamespace = "urn:example:pump-model";
        private const string kUnrelatedNamespace = "urn:unrelated:model";
        private const string kNumeric = "/properties/pump/forms/0";
        private const string kLegacy = "/properties/pump/forms/1";
        private const string kFormId = "/properties/pump/forms/2";
        private const string kQualified = "/properties/pump/forms/3";

        private sealed class IdentityReceiptServer(ITelemetryContext telemetry) : ReferenceServer(telemetry)
        {
            public bool RecordReads
            {
                get => m_recordReads;
                set => m_recordReads = value;
            }

            public ConcurrentQueue<(NodeId Node, bool Signed)> Reads { get; } = new();

            protected override ValueTask<Server.IMasterNodeManager> CreateMasterNodeManagerAsync(
                Server.IServerInternal server, ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                server.NamespaceUris.Append(kPumpNamespace);
                while (server.NamespaceUris.Count < 10)
                {
                    server.NamespaceUris.Append("urn:identity-test:padding:" +
                        server.NamespaceUris.Count.ToString(CultureInfo.InvariantCulture));
                }
                server.NamespaceUris.Append(kUnrelatedNamespace);
                return base.CreateMasterNodeManagerAsync(server, configuration, cancellationToken);
            }

            public override ValueTask<ReadResponse> ReadAsync(
                SecureChannelContext channel, RequestHeader? header, double maxAge,
                TimestampsToReturn timestamps, ArrayOf<ReadValueId> items, RequestLifetime lifetime)
            {
                // Session keep-alives read exactly this State Value, independently of the Consumer.
                if (RecordReads && header is not null && !(items.Count == 1 &&
                    items[0].NodeId == Ua.VariableIds.Server_ServerStatus_State &&
                    items[0].AttributeId == Attributes.Value))
                {
                    bool signed = channel.EndpointDescription?.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                        channel.EndpointDescription.SecurityPolicyUri == SecurityPolicies.Basic256Sha256 &&
                        !channel.ClientChannelCertificate.IsEmpty && !header.AuthenticationToken.IsNull;
                    foreach (ReadValueId item in items)
                    {
                        Reads.Enqueue((item.NodeId, signed));
                    }
                }
                return base.ReadAsync(channel, header, maxAge, timestamps, items, lifetime);
            }

            private volatile bool m_recordReads;
        }
    }
}
