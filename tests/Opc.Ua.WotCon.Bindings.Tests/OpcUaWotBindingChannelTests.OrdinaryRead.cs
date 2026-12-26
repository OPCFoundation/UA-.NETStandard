// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Verifies ordinary path Read item quality, diagnostics, and captured source context over the wire.
        /// </summary>
        [TestCase("Good")]
        [TestCase("Uncertain")]
        [TestCase("Bad")]
        [Category("CTT-WOTB-PROTOCOL-019")]
        public async Task SignedOrdinaryPathReadPreservesNativeItemAndCapturedContextAsync(string quality)
        {
            StatusCode status = quality switch
            {
                "Good" => StatusCodes.Good,
                "Uncertain" => StatusCodes.UncertainLastUsableValue,
                _ => StatusCodes.BadOutOfRange
            };
            await WithSignedReadPeerAsync(async (session, server) =>
            {
                ushort ns = checked((ushort)session.NamespaceUris.GetIndex(ReferenceServerNamespace));
                var native = new DataValue(new Variant(new NodeId("Sensor", ns)), status,
                    new DateTimeUtc(2026, 12, 1, 0, 0, 0), new DateTimeUtc(2026, 12, 1, 0, 0, 1), 15, 27);
                WotReadResult result = await ReadSignedOrdinaryPathAsync(session, server, response =>
                {
                    response.Results = [native];
                    response.ResponseHeader.StringTable = ["urn:ordinary:read", quality, "en", "Item quality"];
                    response.DiagnosticInfos =
                    [
                        new DiagnosticInfo { NamespaceUri = 0, SymbolicId = 1, Locale = 2, LocalizedText = 3 }
                    ];
                    return null;
                }).ConfigureAwait(false);

                Assert.That(result.Status, Is.EqualTo(status));
                Assert.That(result.Success, Is.EqualTo(StatusCode.IsGood(status)));
                Assert.That(result.RequestFailure, Is.Null);
                Assert.That(result.OperationResult?.StatusCode, Is.EqualTo(status));
                Assert.That(result.OperationResult?.NamespaceUri, Is.EqualTo("urn:ordinary:read"));
                Assert.That(result.OperationResult?.SymbolicId, Is.EqualTo(quality));
                Assert.That(result.OperationResult?.LocalizedText, Is.EqualTo(new LocalizedText("en", "Item quality")));
                Assert.That(result.RawValue, Is.EqualTo(native));
                Assert.That(result.Value,
                    Is.EqualTo(StatusCode.IsBad(status) ? native.WithWrappedValue(Variant.Null) : native));
                Assert.That(result.Context, Is.Not.Null);
                Assert.That(result.Context!.NamespaceUris, Is.Not.SameAs(session.NamespaceUris));
                Assert.That(result.Context.NamespaceUris.GetString(ns), Is.EqualTo(ReferenceServerNamespace));
                Assert.That(result.Context.Factory, Is.SameAs(session.Factory));
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies a signed ordinary Read service fault has no native item or value context.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-018")]
        public async Task SignedOrdinaryPathReadServiceFaultHasNoOperationResultAsync()
        {
            await WithSignedReadPeerAsync(async (session, server) =>
            {
                ArrayOf<string> table = ["urn:ordinary:fault", "ReadRejected", "en", "Read rejected", "Limit"];
                var diagnostic = new DiagnosticInfo
                {
                    NamespaceUri = 0,
                    SymbolicId = 1,
                    Locale = 2,
                    LocalizedText = 3,
                    InnerStatusCode = StatusCodes.BadTypeMismatch,
                    InnerDiagnosticInfo = new DiagnosticInfo { SymbolicId = 4 }
                };
                WotReadResult result = await ReadSignedOrdinaryPathAsync(session, server,
                    _ => new ServiceResult(StatusCodes.BadTooManyOperations, diagnostic, table)).ConfigureAwait(false);

                Assert.That(result.Status, Is.EqualTo(StatusCodes.BadTooManyOperations));
                Assert.That(result.RequestFailure?.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
                Assert.That(result.RequestFailure?.NamespaceUri, Is.EqualTo(table[0]));
                Assert.That(result.RequestFailure?.SymbolicId, Is.EqualTo(table[1]));
                Assert.That(result.RequestFailure?.LocalizedText, Is.EqualTo(new LocalizedText(table[2], table[3])));
                Assert.That(result.RequestFailure?.InnerResult?.StatusCode, Is.EqualTo(StatusCodes.BadTypeMismatch));
                Assert.That(result.RequestFailure?.InnerResult?.SymbolicId, Is.EqualTo(table[4]));
                Assert.That(result.OperationResult, Is.Null);
                Assert.That(result.Context, Is.Null);
                Assert.That(result.RawValue.IsNull, Is.True);
                Assert.That(result.Value.IsNull, Is.True);
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// Verifies a signed response from the previous path generation is not published as an item result.
        /// </summary>
        [Test]
        public async Task SignedOrdinaryPathReadRejectsResponseAfterGenerationChangeAsync()
        {
            await WithSignedReadPeerAsync(async (session, server) =>
            {
                var proxy = new Mock<ISession>();
                proxy.SetupGet(s => s.ConfiguredEndpoint).Returns(session.ConfiguredEndpoint);
                proxy.SetupGet(s => s.Identity).Returns(session.Identity);
                proxy.SetupGet(s => s.SessionId).Returns(session.SessionId);
                proxy.SetupGet(s => s.NamespaceUris).Returns(session.NamespaceUris);
                proxy.SetupGet(s => s.ServerUris).Returns(session.ServerUris);
                proxy.SetupGet(s => s.Factory).Returns(session.Factory);
                proxy.SetupGet(s => s.TypeTree).Returns(session.TypeTree);
                proxy.SetupGet(s => s.MessageContext).Throws(new InvalidOperationException(
                    "The admitted path must not use the Session's live MessageContext."));
                proxy.Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                        It.IsAny<RequestHeader?>(), It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                    .Returns((RequestHeader? header, ArrayOf<BrowsePath> paths, CancellationToken ct) =>
                        session.TranslateBrowsePathsToNodeIdsAsync(header, paths, ct));
                proxy.Setup(s => s.ReadAsync(It.IsAny<RequestHeader?>(), It.IsAny<double>(),
                        It.IsAny<TimestampsToReturn>(), It.IsAny<ArrayOf<ReadValueId>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (RequestHeader? header, double age, TimestampsToReturn timestamps,
                        ArrayOf<ReadValueId> nodes, CancellationToken ct) =>
                    {
                        ReadResponse response = await session.ReadAsync(header, age, timestamps, nodes, ct)
                            .ConfigureAwait(false);
                        if (header?.ReturnDiagnostics == (uint)kOrdinaryReadMask)
                        {
                            proxy.Raise(s => s.SessionConfigurationChanged += null, EventArgs.Empty);
                        }
                        return response;
                    });

                WotReadResult result = await ReadSignedOrdinaryPathAsync(
                    session, server, _ => null, proxy.Object).ConfigureAwait(false);

                Assert.That(result.Status, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(result.OperationResult, Is.Null);
                Assert.That(result.RequestFailure, Is.Null);
                Assert.That(result.Context, Is.Null);
                Assert.That(result.RawValue.IsNull, Is.True);
                Assert.That(result.Value.IsNull, Is.True);
            }).ConfigureAwait(false);
        }

        private static async Task<WotReadResult> ReadSignedOrdinaryPathAsync(
            ISession session, SignedReadServer server, Func<ReadResponse, ServiceResult?> inject,
            ISession? selectedSession = null)
        {
            NodeId product = Ua.VariableIds.Server_ServerStatus_BuildInfo_ProductName;
            var receipts = new ConcurrentQueue<(int Count, NodeId Node, uint Attribute, bool Authenticated,
                string ChannelId, StatusCode Service, int ItemCount, StatusCode ItemStatus)>();
            var form = new JsonObject
            {
                ["href"] = session.ConfiguredEndpoint.Description.EndpointUrl,
                ["op"] = "readproperty",
                ["uav:browsePath"] = "ServerStatus/BuildInfo/ProductName"
            };
            var document = new JsonObject
            {
                ["uav:browsePathAnchor"] = "i=2253",
                ["properties"] = new JsonObject
                {
                    ["product"] = new JsonObject { ["forms"] = new JsonArray(form) }
                }
            };
            WotBindingPlan plan = PathRegistry(session, TimeProvider.System).Prepare(WotBindingPlanRequest.FromDocument(
                "signed-ordinary-read", WoTDocumentKindEnum.ThingDescription,
                Encoding.UTF8.GetBytes(document.ToJsonString())));
            Assert.That(plan.CompiledForms, Has.Length.EqualTo(1), string.Join("; ", plan.Diagnostics));
            await using IWotBindingChannel channel = await OpenSignedReadChannelAsync(
                plan.CompiledForms[0], selectedSession ?? session).ConfigureAwait(false);

            server.InjectReadResponse = (secure, header, nodes, response) =>
            {
                if ((header.ReturnDiagnostics & (uint)kOrdinaryReadMask) != (uint)kOrdinaryReadMask ||
                    nodes.IsEmpty)
                {
                    return null;
                }
                ReadValueId item = nodes[0];
                receipts.Enqueue((nodes.Count, item.NodeId, item.AttributeId,
                    IsAuthenticatedSignedRead(secure, header), secure.SecureChannelId,
                    response.ResponseHeader.ServiceResult, response.Results.Count,
                    response.Results.Count == 1 ? response.Results[0].StatusCode : default));
                return nodes.Count == 1 && item.NodeId == product && item.AttributeId == Attributes.Value
                    ? inject(response) : null;
            };
            WotReadResult result;
            try
            {
                result = await ((IWotPropertyBindingChannel)channel).ReadAsync(
                    new WotReadRequest(session.MessageContext, diagnosticsMask: kOrdinaryReadMask))
                    .ConfigureAwait(false);
            }
            finally
            {
                server.InjectReadResponse = null;
            }

            Assert.That(receipts, Has.Count.EqualTo(1));
            Assert.That(receipts.TryDequeue(out var receipt), Is.True);
            Assert.That(receipt.Count, Is.EqualTo(1));
            Assert.That(receipt.Node, Is.EqualTo(product));
            Assert.That(receipt.Attribute, Is.EqualTo(Attributes.Value));
            Assert.That(receipt.Authenticated, Is.True);
            Assert.That(receipt.ChannelId, Is.Not.Empty);
            Assert.That(receipt.Service, Is.EqualTo(StatusCodes.Good));
            Assert.That(receipt.ItemCount, Is.EqualTo(1));
            Assert.That(receipt.ItemStatus, Is.EqualTo(StatusCodes.Good));
            return result;
        }

        private const DiagnosticsMasks kOrdinaryReadMask = DiagnosticsMasks.OperationAll | DiagnosticsMasks.ServiceAll;
    }
}
