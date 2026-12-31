// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.WotCon.Bindings.Planners;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    public sealed partial class OpcUaWotBindingChannelTests
    {
        /// <summary>
        /// Verifies response-local diagnostic resolution on native Read and the side-effect-free Add Call.
        /// </summary>
        [Test]
        [Category("CTT-WOTB-PROTOCOL-019")]
        public Task NativeReadAndAddCallResolveDiagnosticsAgainstTheirOriginatingResponsesAsync()
        {
            return WithSignedReadPeerAsync(async (session, server) =>
            {
                const string property = "Scalar_Static_Int32";
                const DiagnosticsMasks mask = DiagnosticsMasks.OperationAll;
                string endpoint = session.ConfiguredEndpoint.Description.EndpointUrl ??
                    throw new InvalidOperationException("The secure fixture must identify its endpoint.");
                ushort ns = checked((ushort)session.NamespaceUris.GetIndex(ReferenceServerNamespace));
                var propertyId = new NodeId(property, ns);
                var methodId = new NodeId("Methods_Add", ns);
                var receiverId = new NodeId("Methods", ns);
                ArrayOf<string> original = ["urn:read:first", "Limit", "de", "Zu hoch", "Range", "Grenze"];
                ArrayOf<string> call = ["urn:call:add", "Sum", "en", "Computed", "Input", "Argument"];
                ArrayOf<string> later = ["urn:read:later", "Access", "fr", "Refuse", "Role", "Droit"];
                var receipts = new ConcurrentQueue<(string Operation, bool Authenticated, string ChannelId)>();
                int reads = 0;

                WotCompiledForm readForm = PrepareDiagnosticReadForm(
                    endpoint, "nsu=" + ReferenceServerNamespace + ";s=" + property);
                WotCompiledForm callForm = PrepareReceiverCallForm(
                    endpoint, MethodsObjectNodeId, explicitReceiver: null);
                await using IWotBindingChannel readChannel = await OpenSignedReadChannelAsync(readForm, session)
                    .ConfigureAwait(false);
                await using IWotBindingChannel callChannel = await OpenSignedReadChannelAsync(callForm, session)
                    .ConfigureAwait(false);
                var reader = (IWotPropertyBindingChannel)readChannel;
                var caller = (IWotContextualBindingChannel)callChannel;
                var readRequest = new WotReadRequest(session.MessageContext, diagnosticsMask: mask);
                var callRequest = new WotInvokeRequest(
                    [new Variant(1.5f), new Variant(2u)], session.MessageContext, mask);

                void RecordResponse(string operation, SecureChannelContext channel, RequestHeader header)
                {
                    receipts.Enqueue((operation, IsAuthenticatedSignedRead(channel, header), channel.SecureChannelId));
                }

                // Mutate only the fixture's response after dispatch and before native binary encoding.
                server.InjectReadResponse = (channel, header, items, response) =>
                {
                    if (header.ReturnDiagnostics == (uint)mask &&
                        items.Count == 1 &&
                        items[0].NodeId == propertyId &&
                        items[0].AttributeId == Attributes.Value &&
                        response.ResponseHeader.ServiceResult == StatusCodes.Good &&
                        response.Results.Count == 1 &&
                        response.Results[0].StatusCode == StatusCodes.Good)
                    {
                        bool first = Interlocked.Increment(ref reads) == 1;
                        response.Results = [DataValue.FromStatusCode(
                            first ? StatusCodes.BadOutOfRange : StatusCodes.BadUserAccessDenied)];
                        response.ResponseHeader.StringTable = first ? original : later;
                        response.DiagnosticInfos = [CreateResponseDiagnostic()];
                        RecordResponse("Read", channel, header);
                    }
                    return null;
                };
                server.InjectCallDiagnosticResponse = (channel, header, item, response) =>
                {
                    if (header.ReturnDiagnostics == (uint)mask &&
                        item.ObjectId == receiverId &&
                        item.MethodId == methodId &&
                        response.ResponseHeader.ServiceResult == StatusCodes.Good &&
                        response.Results.Count == 1 &&
                        response.Results[0].StatusCode == StatusCodes.Good)
                    {
                        response.ResponseHeader.StringTable = call;
                        response.DiagnosticInfos = [CreateResponseDiagnostic()];
                        RecordResponse("Call", channel, header);
                    }
                };
                try
                {
                    WotReadResult first = await reader.ReadAsync(readRequest).ConfigureAwait(false);
                    AssertNativeReadDiagnostic(first, StatusCodes.BadOutOfRange, original);

                    WotInvokeResult sum = await caller.InvokeAsync(callRequest).ConfigureAwait(false);
                    Assert.That(sum.Status.Code, Is.EqualTo(StatusCodes.Good.Code), sum.Error);
                    Assert.That(sum.Outputs, Has.Count.EqualTo(1));
                    Assert.That(sum.Outputs[0].WrappedValue.TryGetValue(out float value), Is.True);
                    Assert.That(value, Is.EqualTo(3.5f));
                    AssertResolvedResponseDiagnostic(sum.OperationResult, StatusCodes.Good, call);

                    WotReadResult second = await reader.ReadAsync(readRequest).ConfigureAwait(false);
                    AssertNativeReadDiagnostic(second, StatusCodes.BadUserAccessDenied, later);
                    AssertNativeReadDiagnostic(first, StatusCodes.BadOutOfRange, original);
                    AssertResolvedResponseDiagnostic(sum.OperationResult, StatusCodes.Good, call);

                    (string Operation, bool Authenticated, string ChannelId)[] observed = receipts.ToArray();
                    Assert.That(string.Join(",", observed.Select(receipt => receipt.Operation)),
                        Is.EqualTo("Read,Call,Read"));
                    Assert.That(observed.Select(receipt => receipt.Authenticated), Is.All.EqualTo(true));
                    Assert.That(observed[0].ChannelId, Is.Not.Empty);
                    Assert.That(observed.Select(receipt => receipt.ChannelId), Is.All.EqualTo(observed[0].ChannelId));
                }
                finally
                {
                    server.InjectReadResponse = null;
                    server.InjectCallDiagnosticResponse = null;
                }
            });
        }

        private WotCompiledForm PrepareDiagnosticReadForm(string endpoint, string target)
        {
            string href = new UriBuilder(endpoint) { Query = "id=" + Uri.EscapeDataString(target) }.Uri.AbsoluteUri;
            string json = $$"""
                {
                  "@context": "https://www.w3.org/2022/wot/td/v1.1",
                  "title": "Native Read diagnostics",
                  "securityDefinitions": { "nosec_sc": { "scheme": "nosec" } },
                  "security": [ "nosec_sc" ],
                  "properties": {
                    "value": {
                      "type": "integer",
                      "forms": [{ "href": "{{href}}", "op": "readproperty" }]
                    }
                  }
                }
                """;
            WotBindingPlan plan = m_registry.Prepare(WotBindingPlanRequest.FromDocument(
                "native-read-diagnostics", WoTDocumentKindEnum.ThingDescription, Encoding.UTF8.GetBytes(json)));
            Assert.That(plan.Diagnostics.Where(diagnostic => diagnostic.IsError), Is.Empty);
            return plan.CompiledForms.Single();
        }

        private static DiagnosticInfo CreateResponseDiagnostic()
        {
            return new DiagnosticInfo
            {
                NamespaceUri = 0,
                SymbolicId = 1,
                Locale = 2,
                LocalizedText = 3,
                AdditionalInfo = "1",
                InnerStatusCode = StatusCodes.BadTypeMismatch,
                InnerDiagnosticInfo = new DiagnosticInfo { SymbolicId = 4, Locale = 2, LocalizedText = 5 }
            };
        }

        private static void AssertNativeReadDiagnostic(WotReadResult result, StatusCode status, ArrayOf<string> table)
        {
            Assert.That(result.RequestFailure, Is.Null);
            Assert.That(result.Status.Code, Is.EqualTo(status.Code));
            Assert.That(result.Value.StatusCode.Code, Is.EqualTo(status.Code));
            Assert.That(result.RawValue.StatusCode.Code, Is.EqualTo(status.Code));
            Assert.That(result.Value.WrappedValue.IsNull, Is.True);
            AssertResolvedResponseDiagnostic(result.OperationResult, status, table);
            Assert.That(result.Error, Is.EqualTo(result.OperationResult!.ToString()));
        }

        private static void AssertResolvedResponseDiagnostic(
            ServiceResult? result, StatusCode status, ArrayOf<string> table)
        {
            Assert.That(result, Is.TypeOf<ServiceResult>());
            Assert.That(result!.StatusCode.Code, Is.EqualTo(status.Code));
            Assert.That(result.NamespaceUri, Is.EqualTo(table[0]));
            Assert.That(result.SymbolicId, Is.EqualTo(table[1]));
            Assert.That(result.LocalizedText, Is.EqualTo(new LocalizedText(table[2], table[3])));
            Assert.That(result.AdditionalInfo, Is.EqualTo("1"));
            Assert.That(result.InnerResult, Is.TypeOf<ServiceResult>());
            ServiceResult inner = result.InnerResult!;
            Assert.That(inner.StatusCode.Code, Is.EqualTo(StatusCodes.BadTypeMismatch.Code));
            Assert.That(inner.NamespaceUri, Is.Null);
            Assert.That(inner.SymbolicId, Is.EqualTo(table[4]));
            Assert.That(inner.LocalizedText, Is.EqualTo(new LocalizedText(table[2], table[5])));
            Assert.That(inner.AdditionalInfo, Is.Null);
            Assert.That(inner.InnerResult, Is.Null);
        }

        private sealed partial class SignedReadServer
        {
            /// <summary>
            /// Injects an operation diagnostic into the stock Call response before encoding.
            /// </summary>
            public Action<SecureChannelContext, RequestHeader, CallMethodRequest, CallResponse>?
                InjectCallDiagnosticResponse
            { get; set; }

            /// <inheritdoc/>
            public override async ValueTask<CallResponse> CallAsync(
                SecureChannelContext secureChannelContext,
                RequestHeader? requestHeader,
                ArrayOf<CallMethodRequest> methodsToCall,
                RequestLifetime requestLifetime)
            {
                CallResponse response = await base.CallAsync(
                    secureChannelContext, requestHeader, methodsToCall, requestLifetime).ConfigureAwait(false);
                if (requestHeader is not null && methodsToCall.Count == 1)
                {
                    InjectCallDiagnosticResponse?.Invoke(
                        secureChannelContext, requestHeader, methodsToCall[0], response);
                }
                return response;
            }
        }
    }
}
