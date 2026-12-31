// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Server.TestFramework;
using Opc.Ua.Tests;
using Opc.Ua.WotCon.Bindings.OpcUa;
using Opc.Ua.WotCon.Bindings.Planners;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Qualifies both explicit media types on one signed Binary channel to one native variable.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-014")]
        public async Task SignedBinaryReadsAcceptBothMediaTypesInRevisionOneZeroAsync()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var fixture = new ServerFixture<BinaryReadServer>(t => new BinaryReadServer(t))
            {
                UriScheme = "opc.tcp",
                AutoAccept = true,
                AllNodeManagers = true
            };
            string pkiRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), System.IO.Path.GetRandomFileName());
            try
            {
                await fixture.StartAsync(pkiRoot).ConfigureAwait(false);
                var client = new ClientFixture(telemetry);
                await client.LoadClientConfigurationAsync(pkiRoot).ConfigureAwait(false);
                Uri endpoint = new UriBuilder("opc.tcp", "localhost", fixture.Port).Uri;
                ArrayOf<EndpointDescription> endpoints = fixture.Server.GetEndpoints();
                EndpointDescription peer = endpoints.Find(candidate =>
                    candidate.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                    candidate.SecurityPolicyUri == SecurityPolicies.Basic256Sha256);
                Assert.That(peer.ServerCertificate.IsEmpty, Is.False);
                using ISession session = await client.ConnectAsync(endpoint, SecurityPolicies.Basic256Sha256, endpoints)
                    .ConfigureAwait(false);
                try
                {
                    Assert.That(session.ConfiguredEndpoint.Description.ServerCertificate,
                        Is.EqualTo(peer.ServerCertificate));
                    await VerifyBinaryReadsAsync(session, endpoint, fixture.Server).ConfigureAwait(false);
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

        private static async Task VerifyBinaryReadsAsync(ISession session, Uri endpoint, BinaryReadServer server)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            CancellationToken ct = timeout.Token;
            const string portable = "nsu=" + ReferenceServerNamespace + ";s=Scalar_Static_Int32";
            NodeId node = ExpandedNodeId.Parse(portable, session.NamespaceUris);
            ReadResponse metadata = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [
                    new ReadValueId { NodeId = node, AttributeId = Attributes.DataType },
                    new ReadValueId { NodeId = node, AttributeId = Attributes.ValueRank }
                ], ct).ConfigureAwait(false);
            Assert.That(metadata.Results.Count, Is.EqualTo(2));
            Assert.That(metadata.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(metadata.Results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(metadata.Results[0].WrappedValue.TryGetValue(out NodeId type), Is.True);
            Assert.That(type, Is.EqualTo(Ua.DataTypeIds.Int32));
            Assert.That(metadata.Results[1].WrappedValue.TryGetValue(out int rank), Is.True);
            Assert.That(rank, Is.EqualTo(ValueRanks.Scalar));

            const int expected = 731;
            WriteResponse write = await session.WriteAsync(null,
                [new WriteValue { NodeId = node, AttributeId = Attributes.Value, Value = new DataValue(expected) }],
                ct).ConfigureAwait(false);
            Assert.That(write.Results.Count, Is.EqualTo(1));
            Assert.That(write.Results[0], Is.EqualTo(StatusCodes.Good));
            server.WitnessTarget = node;
            var registry = new WotProtocolBinderRegistry(
                [new OpcUaBindingPlanner()],
                [new OpcUaWotBindingExecutor(new OpcUaWotBindingOptions
                {
                    SessionFactory = (_, _) => new ValueTask<ISession>(session),
                    DisposeSession = false
                })],
                endpointPolicy: new WotEndpointPolicy { AllowLoopback = true });
            foreach (string contentType in s_binaryReadMediaTypes)
            {
                string json = $$"""
                    {
                      "@context": [
                        "https://www.w3.org/2022/wot/td/v1.1",
                        { "uav": "http://opcfoundation.org/UA/WoT-Binding/" }
                      ],
                      "title": "Explicit Binary Read",
                      "uav:bindingVersion": "1.0",
                      "properties": {
                        "value": {
                          "type": "integer",
                          "forms": [{
                            "href": "{{endpoint}}?id={{Uri.EscapeDataString(portable)}}",
                            "op": "readproperty",
                            "contentType": "{{contentType}}"
                          }]
                        }
                      }
                    }
                    """;
                WotBindingPlan plan = registry.Prepare(WotBindingPlanRequest.FromDocument(
                    "binary-read", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(json),
                    selection: new WotBindingSelectionContext([], [], WotBindingProcessingMode.PublishedOneZero)));
                Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty, contentType);
                WotCompiledForm form = plan.CompiledForms.Single();
                Assert.That(form.Payload.ContentType, Is.EqualTo(contentType));
                await using IWotBindingChannel channel = await registry.OpenChannelAsync(form, ct)
                    .ConfigureAwait(false);
                WotReadResult value = await channel.ReadAsync(ct).ConfigureAwait(false);
                Assert.That(value.Status, Is.EqualTo(StatusCodes.Good), contentType);
                Assert.That(value.Value.WrappedValue.TryGetValue(out int number), Is.True, contentType);
                Assert.That(number, Is.EqualTo(expected), contentType);
            }

            BinaryReadReceipt[] reads = server.Reads.ToArray();
            Assert.That(reads, Has.Length.EqualTo(2));
            Assert.That(reads[0].Channel, Is.Not.Empty);
            Assert.That(reads[0].Token.IsNull, Is.False);
            foreach (BinaryReadReceipt read in reads)
            {
                Assert.That(read.Encoding, Is.EqualTo(RequestEncoding.Binary));
                Assert.That(read.Authenticated, Is.True);
                Assert.That(read.Channel, Is.EqualTo(reads[0].Channel));
                Assert.That(read.Token, Is.EqualTo(reads[0].Token));
            }
        }

        private readonly record struct BinaryReadReceipt(
            string Channel, NodeId Token, RequestEncoding Encoding, bool Authenticated);

        private sealed class BinaryReadServer(ITelemetryContext telemetry) : ReferenceServer(telemetry)
        {
            public NodeId WitnessTarget { get; set; }

            public ConcurrentQueue<BinaryReadReceipt> Reads { get; } = new();

            public override ValueTask<ReadResponse> ReadAsync(
                SecureChannelContext secureChannelContext, RequestHeader? requestHeader, double maxAge,
                TimestampsToReturn timestampsToReturn, ArrayOf<ReadValueId> nodesToRead,
                RequestLifetime requestLifetime)
            {
                if (!WitnessTarget.IsNull &&
                    requestHeader is not null &&
                    nodesToRead.Count == 1 &&
                    nodesToRead[0].NodeId == WitnessTarget &&
                    nodesToRead[0].AttributeId == Attributes.Value)
                {
                    EndpointDescription? peer = secureChannelContext.EndpointDescription;
                    Reads.Enqueue(new BinaryReadReceipt(secureChannelContext.SecureChannelId,
                        requestHeader.AuthenticationToken, secureChannelContext.MessageEncoding,
                        peer?.SecurityMode == MessageSecurityMode.SignAndEncrypt &&
                        peer.SecurityPolicyUri == SecurityPolicies.Basic256Sha256 &&
                        !secureChannelContext.ClientChannelCertificate.IsEmpty));
                }
                return base.ReadAsync(secureChannelContext, requestHeader, maxAge, timestampsToReturn, nodesToRead,
                    requestLifetime);
            }
        }

        /// <summary>
        /// The legacy and explicit media types, in baseline execution order.
        /// </summary>
        private static readonly string[] s_binaryReadMediaTypes =
            ["application/octet-stream", Profiles.OpcUaBinaryContentType];
    }
}
