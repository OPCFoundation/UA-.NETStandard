// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Ua = Opc.Ua;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// Reads and independently decodes original Metrics bodies from the verified static producer.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Explicit("Requires the staged exact AI model and the frozen normative NodeSet.")]
        public async Task SignedSessionDecodesOriginalEvaluationMetricBodiesAsync()
        {
            Assert.That(TestContext.Parameters["PhysicalAiC1ExactModel"], Is.EqualTo("true"));
            string frozen = Environment.GetEnvironmentVariable("OPCUA_AI_FROZEN_NODESET")
                ?? throw new AssertionException("Set OPCUA_AI_FROZEN_NODESET to the frozen AI NodeSet path.");
            (LocalEvaluationExercise evaluation, string report, string digest) = CreateVerifiedLocalEvaluation();
            TestContext.Out.WriteLine($"Evaluation report SHA-256: {digest}");
            using var document = JsonDocument.Parse(report);
            Dictionary<string, JsonElement[]> expected = document.RootElement.GetProperty("runs").EnumerateArray()
                .ToDictionary(run => run.GetProperty("id").GetString()!,
                    run => run.GetProperty("measurements").EnumerateArray()
                        .Where(row => row.TryGetProperty("comparison", out _)).ToArray(), StringComparer.Ordinal);
            Assert.That(expected.Keys, Is.EquivalentTo(s_evaluationRunIds));
            Assert.That(expected["empty"], Is.Empty);
            Assert.That(expected["informational"], Is.Empty);
            Assert.That(expected["all-pass"], Has.Length.EqualTo(5));
            Assert.That(expected["mixed"], Has.Length.EqualTo(2));

            await WithReadOnlyEvaluationSessionsAsync(async (session, ct) =>
            {
                (NodeId metricType, NodeId binary) = await AiStructureConformanceTests
                    .AssertStagedBinaryEncodingsAsync(session, frozen, ct).ConfigureAwait(false);
                StructureDefinition definition = await AiStructureConformanceTests
                    .ReadVerifiedMetricDefinitionAsync(session, frozen, metricType, binary, ct).ConfigureAwait(false);
                ExpandedNodeId wireId = NodeId.ToExpandedNodeId(binary, session.NamespaceUris);
                Assert.That(session.MessageContext.Factory.TryGetEncodeableType(wireId, out _), Is.False,
                    "The client must retain the original body rather than activate the generated metric class.");
                await VerifyPublishedMetricBodiesAsync(session, definition, metricType, wireId, expected, ct)
                    .ConfigureAwait(false);
            }, evaluation, static (session, phase) =>
            {
                var totals = session.ReadDiagnostics(d => (d.CallCount.TotalCount, d.CallCount.ErrorCount,
                    Writes: d.WriteCount.TotalCount));
                Assert.That(totals, Is.EqualTo((0u, 0u, 0u)));
                TestContext.Out.WriteLine($"{phase}: Call, Call errors, Write = {totals}");
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            TestContext.Out.WriteLine("DataTypes-03 partial: seven other structures' instance bodies unassessed.");
        }

        private static async Task VerifyPublishedMetricBodiesAsync(
            ISession session,
            StructureDefinition definition,
            NodeId metricType,
            ExpandedNodeId wireId,
            Dictionary<string, JsonElement[]> expected,
            CancellationToken ct)
        {
            (_, NodeId primary, _) = await FindLocalEvaluationInputsAsync(session, ct).ConfigureAwait(false);
            NodeId runType = ExpandedNodeId.ToNodeId(ObjectTypeIds.EvaluationRunType, session.NamespaceUris);
            ArrayOf<ReferenceDescription> components = await BrowseDiscoveryReferencesAsync(session, primary,
                Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ReferenceDescription edge in components.ToList().Where(
                item => item.NodeClass == NodeClass.Object && LocalDiscoveryTarget(item.TypeDefinition, session) ==
                    runType))
            {
                NodeId run = LocalDiscoveryTarget(edge.NodeId, session);
                NodeId runId = await EvaluationChildAsync(session, run, "RunId", Ua.ReferenceTypeIds.HasProperty, ct)
                    .ConfigureAwait(false);
                NodeId metrics = await EvaluationChildAsync(session, run, "Metrics", Ua.ReferenceTypeIds.HasProperty,
                    ct).ConfigureAwait(false);
                ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                    [DeclarationAttribute(runId, Attributes.Value), DeclarationAttribute(metrics, Attributes.DataType),
                        DeclarationAttribute(metrics, Attributes.ValueRank),
                        DeclarationAttribute(metrics, Attributes.AccessLevel),
                        DeclarationAttribute(metrics, Attributes.Value)], ct).ConfigureAwait(false);
                Assert.That(read.Results.Count, Is.EqualTo(5));
                Assert.That(EvaluationValue(read.Results[0]).TryGetValue(out string label), Is.True);
                Assert.That(seen.Add(label), Is.True);
                if (!expected.TryGetValue(label, out JsonElement[]? measurements))
                {
                    throw new AssertionException($"Unexpected EvaluationRun '{label}'.");
                }
                Assert.That(EvaluationValue(read.Results[1]).TryGetValue(out NodeId type) && type == metricType,
                    Is.True);
                Assert.That(EvaluationValue(read.Results[2]).TryGetValue(out int rank) &&
                    rank == ValueRanks.OneDimension, Is.True);
                Assert.That(EvaluationValue(read.Results[3]).TryGetValue(out byte access) &&
                    access == AccessLevels.CurrentRead, Is.True);
                Assert.That(EvaluationValue(read.Results[4]).TryGetValue(out ArrayOf<ExtensionObject> items), Is.True);
                Assert.That(items.IsNull, Is.False);
                Assert.That(items.Count, Is.EqualTo(measurements.Length), label);
                TestContext.Out.WriteLine($"Metrics {label}: {items.Count} elements; Good; {metrics}");
                for (int i = 0; i < items.Count; i++)
                {
                    ExtensionObject item = items[i];
                    Assert.That(item.TypeId, Is.EqualTo(wireId), label);
                    Assert.That(item.Encoding, Is.EqualTo(ExtensionObjectEncoding.Binary), label);
                    // No message context is passed: TryGetAsBinary cannot re-encode an object.
                    Assert.That(item.TryGetAsBinary(out ByteString body), Is.True, label);
                    AssertOriginalMetricBody(body, definition.Fields, measurements[i]);
                    TestContext.Out.WriteLine($"Metric {label}[{i}]: {item.TypeId}; {body.Length} bytes consumed; " +
                        Convert.ToHexString(body.Memory.Span));
                }
            }
            Assert.That(seen, Is.EquivalentTo(expected.Keys));
        }

        private static void AssertOriginalMetricBody(
            ByteString body,
            ArrayOf<StructureField> fields,
            JsonElement expected)
        {
            using var stream = new MemoryStream(body.Memory.ToArray(), writable: false);
            using var reader = new BinaryReader(stream, s_metricUtf8);
            double value = expected.GetProperty("value").GetDouble();
            double threshold = expected.GetProperty("threshold").GetDouble();
            bool passed = expected.GetProperty("comparison").GetString() switch
            {
                ">=" => value >= threshold,
                "<=" => value <= threshold,
                "==" => value == threshold,
                ">" => value > threshold,
                "<" => value < threshold,
                _ => throw new AssertionException("Unexpected comparison in the verified report.")
            };

            foreach (StructureField field in fields)
            {
                if (field.Name is not { Length: > 0 } name)
                {
                    throw new AssertionException("The verified metric definition contained an unnamed field.");
                }
                Assert.That(field.ValueRank, Is.EqualTo(ValueRanks.Scalar), name);
                if (field.DataType == Ua.DataTypeIds.String)
                {
                    int count = reader.ReadInt32();
                    Assert.That(count,
                        Is.GreaterThanOrEqualTo(0).And.LessThanOrEqualTo(stream.Length - stream.Position));
                    string actual = s_metricUtf8.GetString(reader.ReadBytes(count));
                    Assert.That(actual, Is.EqualTo(expected.GetProperty(name.ToLowerInvariant()).GetString()), name);
                }
                else if (field.DataType == Ua.DataTypeIds.Double)
                {
                    double reference = name switch
                    {
                        "Value" => value,
                        "Threshold" => threshold,
                        _ => throw new AssertionException($"Unexpected metric Double {name}.")
                    };
                    Assert.That(reader.ReadInt64(), Is.EqualTo(BitConverter.DoubleToInt64Bits(reference)), name);
                }
                else if (field.DataType == Ua.DataTypeIds.Boolean && name == "Passed")
                {
                    Assert.That(reader.ReadByte(), Is.EqualTo(passed ? (byte)1 : (byte)0), name);
                }
                else
                {
                    throw new AssertionException($"Unexpected metric field {name}: {field.DataType}.");
                }
            }
            Assert.That(stream.Position, Is.EqualTo(stream.Length), "The original body must be consumed completely.");
        }

        private static readonly UTF8Encoding s_metricUtf8 = new(false, true);
    }
}
