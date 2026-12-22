// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NUnit.Framework;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using Opc.Ua.Client;
using Opc.Ua.Server;
using Ua = Opc.Ua;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// Captures the exact owned evaluation placeholder and four independently specified run outcomes.
        /// </summary>
        [Test]
        [Category("Integration")]
        public async Task LocalEvaluationPublishesOwnedNativeEvidenceAsync()
        {
            RequireStagedEvaluationModel();
            (LocalEvaluationExercise evaluation, string fixture, _) = CreateVerifiedLocalEvaluation();
            BackendModel model = evaluation.Model;
            AILocalDatasetPublication dataset = evaluation.Dataset
                ?? throw new AssertionException("The verified evaluation requires the local Dataset.");

            string? evidence = Environment.GetEnvironmentVariable("OPCUA_PHYSICAL_AI_EVALUATION_CAPTURE");
            await using StreamWriter? output = evidence is null ? null : new StreamWriter(evidence, append: false);
            await RecordAsync("report", Convert.ToBase64String(Encoding.UTF8.GetBytes(fixture))).ConfigureAwait(false);
            NodeId primary = NodeId.Null;
            NodeId folder = NodeId.Null;
            NodeId metrics = NodeId.Null;
            NodeId sampleRun = NodeId.Null;
            NodeId datasetId = NodeId.Null;
            NodeId evaluatedBy = NodeId.Null;
            await WithReadOnlyEvaluationSessionsAsync(InspectAsync, evaluation with { InspectOther = DenyAsync },
                ObserveAsync)
                .ConfigureAwait(false);
            await RecordAsync("providerOperations", "0").ConfigureAwait(false);

            async Task InspectAsync(ISession session, CancellationToken ct)
            {
                var clientFactory = session.MessageContext.Factory;
                if (!clientFactory.TryGetEncodeableType(new EvaluationMetricDataType().BinaryEncodingId, out _))
                {
                    clientFactory.Builder.AddOpcUaAI().Commit();
                }
                ushort ai = checked((ushort)session.NamespaceUris.GetIndex(Namespaces.AI));
                evaluatedBy = ExpandedNodeId.ToNodeId(ReferenceTypeIds.EvaluatedBy, session.NamespaceUris);
                NodeId evaluationType = ExpandedNodeId.ToNodeId(ObjectTypeIds.EvaluationRunType, session.NamespaceUris);
                NodeId metricType = ExpandedNodeId.ToNodeId(DataTypeIds.EvaluationMetricDataType,
                    session.NamespaceUris);
                await RecordAsync("session", session.ConfiguredEndpoint.Description.SecurityMode.ToString(),
                    session.Identity.TokenType.ToString(), session.Identity.DisplayName).ConfigureAwait(false);
                string namespaceIndex = ai.ToString(CultureInfo.InvariantCulture);
                await RecordAsync("namespace", namespaceIndex, Namespaces.AI).ConfigureAwait(false);
                (NodeId root, NodeId modelNode, NodeId datasetNode) =
                    await FindLocalEvaluationInputsAsync(session, ct).ConfigureAwait(false);
                primary = modelNode;
                datasetId = datasetNode;
                folder = await EvaluationChildAsync(session, root, "Evaluations", Ua.ReferenceTypeIds.HasComponent, ct)
                    .ConfigureAwait(false);
                await VerifySelectionAsync("model", primary, "ModelId", "test/configured:1", "1", model.Digest)
                    .ConfigureAwait(false);
                await VerifySelectionAsync("dataset", datasetId, "DatasetId", "fixture:synthetic-pump-vibration",
                    "run-01", ComputeFixtureSha256(Encoding.UTF8.GetBytes(k_datasetArtifact))).ConfigureAwait(false);
                if (output is not null)
                {
                    await File.WriteAllBytesAsync(evidence! + ".dataset", Encoding.UTF8.GetBytes(k_datasetArtifact), ct)
                        .ConfigureAwait(false);
                    await File.WriteAllBytesAsync(evidence! + ".model", Encoding.UTF8.GetBytes(k_evaluationModel), ct)
                        .ConfigureAwait(false);
                }

                ArrayOf<ReferenceDescription> components = await BrowseDiscoveryReferencesAsync(session, primary,
                    Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                ReferenceDescription[] runs = components.ToList()
                    .Where(edge => LocalDiscoveryTarget(edge.TypeDefinition, session) == evaluationType).ToArray();
                Assert.That(runs, Has.Length.EqualTo(4));
                Assert.That(runs.Select(edge => edge.NodeId).Distinct().Count(), Is.EqualTo(4));
                ArrayOf<ReferenceDescription> linked = await BrowseDiscoveryReferencesAsync(session, primary,
                    evaluatedBy, ct).ConfigureAwait(false);
                ArrayOf<ReferenceDescription> organized = await BrowseDiscoveryReferencesAsync(session, folder,
                    Ua.ReferenceTypeIds.Organizes, ct).ConfigureAwait(false);
                Assert.That(linked.ToList().Select(edge => edge.NodeId), Is.EquivalentTo(runs.Select(e => e.NodeId)));
                Assert.That(organized.ToList().Select(edge => edge.NodeId),
                    Is.EquivalentTo(runs.Select(edge => edge.NodeId)));

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var fields = new HashSet<NodeId>();
                foreach (ReferenceDescription component in runs)
                {
                    Assert.That(component.BrowseName.NamespaceIndex, Is.EqualTo(ai));
                    Assert.That(component.BrowseName.Name, Does.Match("^EvaluationRun[1-4]$"));
                    Assert.That(component.IsForward, Is.True);
                    Assert.That(component.NodeClass, Is.EqualTo(NodeClass.Object));
                    NodeId run = LocalDiscoveryTarget(component.NodeId, session);
                    string forward = component.ReferenceTypeId.ToString();
                    ReferenceDescription evaluated = linked.ToList().Single(edge => edge.NodeId == component.NodeId);
                    await VerifyEdgeAsync(Ua.ReferenceTypeIds.HasComponent, BrowseDirection.Inverse, primary)
                        .ConfigureAwait(false);
                    await VerifyEdgeAsync(evaluatedBy, BrowseDirection.Inverse, primary).ConfigureAwait(false);
                    await VerifyEdgeAsync(Ua.ReferenceTypeIds.HasTypeDefinition, BrowseDirection.Forward,
                        evaluationType)
                        .ConfigureAwait(false);
                    ArrayOf<ReferenceDescription> properties = await BrowseDiscoveryReferencesAsync(session, run,
                        Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                    Assert.That(properties.Count, Is.EqualTo(6), "No ReportUri is served.");
                    Assert.That(properties.ToList().Select(edge => LocalDiscoveryTarget(edge.TypeDefinition, session)),
                        Is.All.EqualTo(Ua.VariableTypeIds.PropertyType));

                    DataValue id = await ReadPropertyAsync("RunId", Ua.DataTypeIds.String).ConfigureAwait(false);
                    Assert.That(EvaluationValue(id).TryGetValue(out string runId), Is.True);
                    Assert.That(seen.Add(runId), Is.True);
                    DataValue modelValue = await ReadPropertyAsync("EvaluatedModel", Ua.DataTypeIds.NodeId)
                        .ConfigureAwait(false);
                    Assert.That(EvaluationValue(modelValue).TryGetValue(out NodeId actualModel), Is.True);
                    DataValue datasetValue = await ReadPropertyAsync("Dataset", Ua.DataTypeIds.NodeId)
                        .ConfigureAwait(false);
                    Assert.That(EvaluationValue(datasetValue).TryGetValue(out NodeId actualDataset), Is.True);
                    Assert.That(actualModel, Is.EqualTo(primary));
                    Assert.That(actualDataset, Is.EqualTo(datasetId));
                    DataValue completed = await ReadPropertyAsync("CompletedAt", Ua.DataTypeIds.UtcTime)
                        .ConfigureAwait(false);
                    Assert.That(EvaluationValue(completed).TryGetValue(out DateTimeUtc completedAt), Is.True);
                    Assert.That(completedAt, Is.EqualTo(new DateTimeUtc(new DateTime(2026, 12, 17, 8, 0, 0,
                        DateTimeKind.Utc))));
                    DataValue measured = await ReadPropertyAsync("Metrics", metricType, ValueRanks.OneDimension)
                        .ConfigureAwait(false);
                    Assert.That(EvaluationValue(measured).TryGetValue(out ArrayOf<EvaluationMetricDataType> values,
                        session.MessageContext), Is.True);
                    Assert.That(values.IsNull, Is.False, "Metrics must be a real array even when empty.");
                    DataValue passedValue = await ReadPropertyAsync("Passed", Ua.DataTypeIds.Boolean)
                        .ConfigureAwait(false);
                    Assert.That(EvaluationValue(passedValue).TryGetValue(out bool passed), Is.True);
                    await RecordAsync("run", runId, run.ToString(), component.BrowseName.ToString(), forward,
                        evaluated.ReferenceTypeId.ToString(), component.TypeDefinition.ToString(),
                        actualModel.ToString(),
                        actualDataset.ToString(), completedAt.ToString("O", CultureInfo.InvariantCulture),
                        passed.ToString(),
                        values.Count.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);

                    (string Name, double Value, string Unit, double Limit, string Comparison, bool Passed)[] expected =
                        runId switch
                        {
                            "empty" or "informational" => [],
                            "all-pass" =>
                            [
                                ("minimum", 0.14, "mm/s", 0.14, ">=", true),
                                ("maximum", 0.21, "mm/s", 0.21, "<=", true),
                                ("samples", 3, string.Empty, 3, "==", true),
                                ("above-low", 0.19, "mm/s", 0.14, ">", true),
                                ("below-high", 0.19, "mm/s", 0.21, "<", true)
                            ],
                            "mixed" =>
                            [
                                ("minimum", 0.14, "mm/s", 0.14, ">=", true),
                                ("strict-cap", 0.21, "mm/s", 0.21, "<", false)
                            ],
                            _ => throw new InvalidOperationException("Unexpected run identifier.")
                        };
                    Assert.That(passed, Is.EqualTo(runId == "all-pass"), runId);
                    Assert.That(values.Count, Is.EqualTo(expected.Length), runId);
                    for (int i = 0; i < values.Count; i++)
                    {
                        EvaluationMetricDataType actual = values[i];
                        Assert.That((actual.Name, actual.Value, actual.Unit, actual.Threshold, actual.Comparison,
                            actual.Passed), Is.EqualTo(expected[i]), runId);
                        await RecordAsync("metric", runId, actual.Name!,
                            actual.Value.ToString("R", CultureInfo.InvariantCulture), actual.Unit!,
                            actual.Threshold.ToString("R", CultureInfo.InvariantCulture), actual.Comparison!,
                            actual.Passed.ToString()).ConfigureAwait(false);
                    }
                    if (runId == "mixed")
                    {
                        sampleRun = run;
                        metrics = LocalDiscoveryTarget(RequireDiscoveryChild(properties,
                            new QualifiedName("Metrics", ai), NodeClass.Variable).NodeId, session);
                    }

                    async Task<DataValue> ReadPropertyAsync(string name, NodeId type, int rank = ValueRanks.Scalar)
                    {
                        NodeId property = LocalDiscoveryTarget(RequireDiscoveryChild(properties,
                            new QualifiedName(name, ai), NodeClass.Variable).NodeId, session);
                        Assert.That(fields.Add(property), Is.True);
                        ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                            [DeclarationAttribute(property, Attributes.DataType),
                                DeclarationAttribute(property, Attributes.ValueRank),
                                DeclarationAttribute(property, Attributes.AccessLevel),
                                DeclarationAttribute(property, Attributes.Value)], ct).ConfigureAwait(false);
                        Assert.That(read.Results.Count, Is.EqualTo(4));
                        Assert.That(EvaluationValue(read.Results[0]).TryGetValue(out NodeId actualType), Is.True);
                        Assert.That(EvaluationValue(read.Results[1]).TryGetValue(out int actualRank), Is.True);
                        Assert.That(actualType, Is.EqualTo(type), name);
                        Assert.That(actualRank, Is.EqualTo(rank), name);
                        Assert.That(EvaluationValue(read.Results[2]),
                            Is.EqualTo(Variant.From(AccessLevels.CurrentRead)), name);
                        await RecordAsync("property", run.ToString(), name, actualType.ToString(),
                            actualRank.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                        return read.Results[3];
                    }

                    async Task VerifyEdgeAsync(NodeId referenceType, BrowseDirection direction, NodeId target)
                    {
                        BrowseResult result = await BrowseEvaluationAsync(session, run, referenceType, direction, ct)
                            .ConfigureAwait(false);
                        Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
                        Assert.That(result.References.Count, Is.EqualTo(1));
                        ReferenceDescription edge = result.References[0];
                        Assert.That(edge.IsForward, Is.EqualTo(direction == BrowseDirection.Forward));
                        Assert.That(edge.ReferenceTypeId, Is.EqualTo(referenceType));
                        NodeId actualTarget = LocalDiscoveryTarget(edge.NodeId, session);
                        Assert.That(actualTarget, Is.EqualTo(target));
                        await RecordAsync("edge", run.ToString(), edge.ReferenceTypeId.ToString(), direction.ToString(),
                            actualTarget.ToString()).ConfigureAwait(false);
                    }
                }
                Assert.That(seen, Is.EquivalentTo(s_evaluationRunIds));

                async Task VerifySelectionAsync(string kind, NodeId node, string idName, string id, string version,
                    ReadOnlyMemory<byte> digest)
                {
                    NodeId idProperty = await EvaluationChildAsync(session, node, idName,
                        Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                    NodeId versionProperty = await EvaluationChildAsync(session, node, "Version",
                        Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                    NodeId digestProperty = await EvaluationChildAsync(session, node, "Digest",
                        Ua.ReferenceTypeIds.HasProperty, ct).ConfigureAwait(false);
                    ReadResponse read = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                        [DeclarationAttribute(idProperty, Attributes.Value),
                            DeclarationAttribute(versionProperty, Attributes.Value),
                            DeclarationAttribute(digestProperty, Attributes.Value)], ct).ConfigureAwait(false);
                    Assert.That(read.Results.Count, Is.EqualTo(3));
                    Assert.That(EvaluationValue(read.Results[0]).TryGetValue(out string actualId), Is.True);
                    Assert.That(EvaluationValue(read.Results[1]).TryGetValue(out string actualVersion), Is.True);
                    Assert.That(EvaluationValue(read.Results[2]).TryGetValue(out ByteString actualDigest), Is.True);
                    Assert.That(actualId, Is.EqualTo(id));
                    Assert.That(actualVersion, Is.EqualTo(version));
                    Assert.That(actualDigest.Memory.ToArray(), Is.EqualTo(digest.ToArray()));
                    await RecordAsync("selection", kind, node.ToString(), actualId, actualVersion,
                        CoreUtils.ToHexString(actualDigest.Memory.Span)).ConfigureAwait(false);
                }
            }

            async Task DenyAsync(ISession owner, ISession other, CancellationToken ct)
            {
                await VerifyDeniedAsync(other, "foreign").ConfigureAwait(false);
                dataset.Revoke();
                await VerifyDeniedAsync(owner, "revoked").ConfigureAwait(false);

                async Task VerifyDeniedAsync(ISession denied, string phase)
                {
                    Assert.That(sampleRun.IsNull || metrics.IsNull, Is.False);
                    ArrayOf<ReferenceDescription> hierarchy = await BrowseDiscoveryReferencesAsync(denied, primary,
                        Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                    Assert.That(hierarchy.ToList().Any(edge =>
                        edge.BrowseName.Name?.StartsWith("EvaluationRun", StringComparison.Ordinal) == true), Is.False);
                    Assert.That((await BrowseDiscoveryReferencesAsync(denied, primary, evaluatedBy, ct)
                        .ConfigureAwait(false)).Count, Is.Zero);
                    foreach (NodeId node in new[] { folder, sampleRun, datasetId })
                    {
                        BrowseResult browse = await BrowseEvaluationAsync(denied, node,
                            Ua.ReferenceTypeIds.HierarchicalReferences, BrowseDirection.Forward, ct)
                            .ConfigureAwait(false);
                        Assert.That(browse.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                        Assert.That(browse.References.Count, Is.Zero);
                    }
                    ReadResponse read = await denied.ReadAsync(null, 0, TimestampsToReturn.Neither,
                        [DeclarationAttribute(sampleRun, Attributes.BrowseName),
                            DeclarationAttribute(metrics, Attributes.Value)], ct).ConfigureAwait(false);
                    Assert.That(read.Results.Count, Is.EqualTo(2));
                    Assert.That(read.Results.ToList().All(value =>
                        value.StatusCode == StatusCodes.BadUserAccessDenied && value.WrappedValue.IsNull), Is.True);
                    await RecordAsync("denied", phase, denied.Identity.DisplayName,
                        read.Results[0].StatusCode.ToString(),
                        read.Results[1].StatusCode.ToString()).ConfigureAwait(false);
                }
            }

            Task RecordAsync(params string[] fields) =>
                output is null ? Task.CompletedTask : WriteDeclarationEvidenceAsync(output, fields);

            async Task ObserveAsync(Ua.Server.ISession accepted, string phase)
            {
                var counts = accepted.ReadDiagnostics(d => (Calls: d.CallCount.TotalCount,
                    CallErrors: d.CallCount.ErrorCount, Reads: d.ReadCount.TotalCount,
                    Browses: d.BrowseCount.TotalCount, BrowseNext: d.BrowseNextCount.TotalCount,
                    Writes: d.WriteCount.TotalCount));
                Assert.That(counts.Calls, Is.Zero);
                Assert.That(counts.CallErrors, Is.Zero);
                Assert.That(counts.Writes, Is.Zero);
                if (output is not null)
                {
                    await RecordAsync("serviceCounts", phase, accepted.Id.ToString(),
                        counts.Calls.ToString(CultureInfo.InvariantCulture),
                        counts.CallErrors.ToString(CultureInfo.InvariantCulture),
                        counts.Reads.ToString(CultureInfo.InvariantCulture),
                        counts.Browses.ToString(CultureInfo.InvariantCulture),
                        counts.BrowseNext.ToString(CultureInfo.InvariantCulture),
                        counts.Writes.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// A real local Dataset and primary Model alone do not enable publication.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task LocalEvaluationIsAbsentWithoutRegistrationAsync()
        {
            return WithReadOnlyEvaluationSessionsAsync(async (session, ct) =>
            {
                (NodeId root, NodeId primary, _) = await FindLocalEvaluationInputsAsync(session, ct)
                    .ConfigureAwait(false);
                ArrayOf<ReferenceDescription> rootChildren = await BrowseDiscoveryReferencesAsync(session, root,
                    Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
                Assert.That(rootChildren.ToList().Any(edge => edge.BrowseName.Name == "Evaluations"), Is.False);
                NodeId evaluatedBy = ExpandedNodeId.ToNodeId(ReferenceTypeIds.EvaluatedBy, session.NamespaceUris);
                Assert.That((await BrowseDiscoveryReferencesAsync(session, primary, evaluatedBy, ct)
                    .ConfigureAwait(false)).Count, Is.Zero);
            }, evaluation: new LocalEvaluationExercise(EvaluationModel(), EvaluationDataset(), null));
        }

        /// <summary>
        /// The direct factory and node-manager constructors publish the same native type without report injection.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task LocalEvaluationDirectFactoryPublishesAsync()
        {
            RequireStagedEvaluationModel();
            BackendModel model = EvaluationModel();
            AILocalDatasetPublication dataset = EvaluationDataset();
            byte[] bytes = Encoding.UTF8.GetBytes(EvaluationReport(model));
            var publication = new AILocalEvaluationPublication(dataset, k_localEvaluationOwner,
                ByteString.From(bytes.AsSpan()), ByteString.From(ComputeFixtureSha256(bytes)));
            return WithReadOnlyEvaluationSessionsAsync(async (session, ct) =>
            {
                (_, NodeId primary, _) = await FindLocalEvaluationInputsAsync(session, ct).ConfigureAwait(false);
                NodeId related = ExpandedNodeId.ToNodeId(ReferenceTypeIds.EvaluatedBy, session.NamespaceUris);
                ArrayOf<ReferenceDescription> runs = await BrowseDiscoveryReferencesAsync(session, primary, related, ct)
                    .ConfigureAwait(false);
                NodeId runType = ExpandedNodeId.ToNodeId(ObjectTypeIds.EvaluationRunType, session.NamespaceUris);
                Assert.That(runs.Count, Is.EqualTo(s_evaluationRunIds.Length));
                Assert.That(runs.ToList().Select(run => LocalDiscoveryTarget(run.TypeDefinition, session)),
                    Is.All.EqualTo(runType));
            }, evaluation: new LocalEvaluationExercise(model, dataset, publication, UseDirectFactory: true));
        }

        /// <summary>
        /// Startup refuses each nonmatching grant or malformed immutable report before becoming ready.
        /// </summary>
        [TestCase("model-id", "configured primary Model")]
        [TestCase("model-version", "configured primary Model")]
        [TestCase("model-digest", "configured primary Model")]
        [TestCase("model-unverified", "on-server primary Model with a SHA-256 digest")]
        [TestCase("dataset-id", "registered local Dataset")]
        [TestCase("dataset-version", "registered local Dataset")]
        [TestCase("dataset-digest", "registered local Dataset")]
        [TestCase("dataset-handle", "registered local Dataset and its owner")]
        [TestCase("no-dataset", "registered local Dataset and its owner")]
        [TestCase("owner", "registered local Dataset and its owner")]
        [TestCase("report-digest", "expected SHA-256")]
        [TestCase("invalid-utf8", "not valid UTF-8 JSON")]
        [TestCase("missing-comparison", "missing a required field")]
        [TestCase("invalid-comparison", "unsupported comparison")]
        [TestCase("overflow", "finite numbers")]
        [TestCase("duplicate-run", "duplicate run ID")]
        [Category("Integration")]
        public Task LocalEvaluationRefusesInvalidStartupAsync(string invalid, string reason)
        {
            RequireStagedEvaluationModel();
            BackendModel model = EvaluationModel();
            AILocalDatasetPublication dataset = EvaluationDataset();
            string report = EvaluationReport(model);
            if (invalid == "model-unverified")
            {
                model = model with { DigestAlgorithm = string.Empty };
            }
            report = invalid switch
            {
                "model-id" => report.Replace("test/configured:1", "test/different:1", StringComparison.Ordinal),
                "model-version" => report.Replace("\"version\":\"1\"", "\"version\":\"2\"", StringComparison.Ordinal),
                "model-digest" => report.Replace(CoreUtils.ToHexString(model.Digest.Span),
                    new string('0', 64), StringComparison.Ordinal),
                "dataset-id" => report.Replace("synthetic-pump-vibration", "another-dataset", StringComparison.Ordinal),
                "dataset-version" => report.Replace("run-01", "run-02", StringComparison.Ordinal),
                "dataset-digest" => report.Replace(CoreUtils.ToHexString(dataset.CopyDigest().Memory.Span),
                    new string('0', 64), StringComparison.Ordinal),
                "missing-comparison" => report.Replace(",\"comparison\":\">=\"", string.Empty,
                    StringComparison.Ordinal),
                "invalid-comparison" => report.Replace("\">=\"", "\"!=\"", StringComparison.Ordinal),
                "overflow" => report.Replace("\"value\":0.14", "\"value\":1e999", StringComparison.Ordinal),
                "duplicate-run" => report.Replace("\"mixed\"", "\"all-pass\"", StringComparison.Ordinal),
                _ => report
            };
            byte[] bytes = Encoding.UTF8.GetBytes(report);
            if (invalid == "invalid-utf8")
            {
                bytes[Array.IndexOf(bytes, (byte)'t')] = 0xFF;
            }
            AILocalDatasetPublication grantDataset = invalid == "dataset-handle" ? EvaluationDataset() : dataset;
            var publication = new AILocalEvaluationPublication(grantDataset,
                invalid == "owner" ? "other-reader" : k_localEvaluationOwner, ByteString.From(bytes.AsSpan()),
                invalid == "report-digest" ? ByteString.From(new byte[32]) :
                    ByteString.From(ComputeFixtureSha256(bytes)));
            return WithReadOnlyEvaluationSessionsAsync((_, _) => Task.CompletedTask, evaluation:
                new LocalEvaluationExercise(model, invalid == "no-dataset" ? null : dataset, publication, reason));
        }

        /// <summary>
        /// Registration cannot activate on the stock model, which lacks the native placeholder.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task LocalEvaluationRefusesStockModelAsync()
        {
            if (TestContext.Parameters["PhysicalAiC1ExactModel"] == "true")
            {
                Assert.Ignore("Requires the stock NodeSet.");
            }
            BackendModel model = EvaluationModel();
            AILocalDatasetPublication dataset = EvaluationDataset();
            byte[] bytes = Encoding.UTF8.GetBytes(EvaluationReport(model));
            var publication = new AILocalEvaluationPublication(dataset, k_localEvaluationOwner,
                ByteString.From(bytes.AsSpan()), ByteString.From(ComputeFixtureSha256(bytes)));
            return WithReadOnlyEvaluationSessionsAsync((_, _) => Task.CompletedTask,
                new LocalEvaluationExercise(
                    model, dataset, publication, "does not declare the EvaluationRun optional placeholder"));
        }

        private static Task WithReadOnlyEvaluationSessionsAsync(Func<ISession, CancellationToken, Task> inspect,
            LocalEvaluationExercise evaluation, Func<Ua.Server.ISession, string, Task>? observe = null)
        {
            return WithOwnedAiSessionsAsync(async (owner, other, server, _, ct) =>
            {
                var accepted = ((IServerInternal)server).SessionManager.GetSessions();
                Ua.Server.ISession ownerSession = accepted.Single(candidate => candidate.Id == owner.SessionId);
                Ua.Server.ISession otherSession = accepted.Single(candidate => candidate.Id == other.SessionId);
                if (observe is not null)
                {
                    await observe(ownerSession, "before").ConfigureAwait(false);
                }
                await inspect(owner, ct).ConfigureAwait(false);
                if (evaluation.InspectOther is { } inspectOther)
                {
                    if (observe is not null)
                    {
                        await observe(otherSession, "foreign-before").ConfigureAwait(false);
                    }
                    await inspectOther(owner, other, ct).ConfigureAwait(false);
                    if (observe is not null)
                    {
                        await observe(otherSession, "foreign-after").ConfigureAwait(false);
                    }
                }
                if (observe is not null)
                {
                    await observe(ownerSession, "after").ConfigureAwait(false);
                }
            }, services =>
            {
                services.Configure<InferenceBackendOptions>(options =>
                {
                    options.Models.Clear();
                    options.Models.Add(evaluation.Model);
                });
                if (evaluation.UseDirectFactory)
                {
                    services.Replace(ServiceDescriptor.Singleton<AINodeManagerFactory>(sp => new AINodeManagerFactory(
                        sp.GetRequiredService<AIServiceDefinition>(), null, evaluation.Dataset,
                        evaluation.Publication)));
                    return;
                }
                if (evaluation.Dataset is { } dataset)
                {
                    services.AddSingleton(dataset);
                }
                if (evaluation.Publication is { } publication)
                {
                    services.AddSingleton(publication);
                }
            }, configurationFailure: evaluation.StartupFailure);
        }

        private static async Task<(NodeId Root, NodeId Primary, NodeId Dataset)> FindLocalEvaluationInputsAsync(
            ISession session, CancellationToken ct)
        {
            NodeId root = await BrowseAiRootAsync(session, ct).ConfigureAwait(false);
            NodeId models = await EvaluationChildAsync(session, root, "Models", Ua.ReferenceTypeIds.HasComponent, ct)
                .ConfigureAwait(false);
            NodeId primary = await EvaluationChildAsync(session, models, "PrimaryModel",
                Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
            NodeId datasets = await EvaluationChildAsync(session, root, "Datasets",
                Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
            NodeId dataset = await EvaluationChildAsync(session, datasets, "LocalDataset",
                Ua.ReferenceTypeIds.HasComponent, ct).ConfigureAwait(false);
            return (root, primary, dataset);
        }

        private static async Task<NodeId> EvaluationChildAsync(ISession session, NodeId parent, string name,
            NodeId referenceType, CancellationToken ct)
        {
            ArrayOf<ReferenceDescription> children = await BrowseDiscoveryReferencesAsync(session, parent,
                referenceType, ct).ConfigureAwait(false);
            ReferenceDescription child = RequireDiscoveryChild(
                children, new QualifiedName(name, checked((ushort)session.NamespaceUris.GetIndex(Namespaces.AI))),
                referenceType == Ua.ReferenceTypeIds.HasProperty ? NodeClass.Variable : NodeClass.Object);
            return LocalDiscoveryTarget(child.NodeId, session);
        }

        private static async Task<BrowseResult> BrowseEvaluationAsync(ISession session, NodeId node, NodeId reference,
            BrowseDirection direction, CancellationToken ct)
        {
            BrowseResponse response = await session.BrowseAsync(null, null, 0,
                [new BrowseDescription
                {
                    NodeId = node, BrowseDirection = direction, ReferenceTypeId = reference,
                    ResultMask = (uint)BrowseResultMask.All
                }], ct).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(response.Results[0].ContinuationPoint.IsEmpty || response.Results[0].ContinuationPoint.IsNull,
                Is.True);
            return response.Results[0];
        }

        private static Variant EvaluationValue(DataValue value)
        {
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.Good));
            return value.WrappedValue;
        }

        private static async Task<ArrayOf<ReferenceDescription>> BrowseDiscoveryReferencesAsync(
            ISession session, NodeId node, NodeId reference, CancellationToken ct)
        {
            BrowseResult browse = await BrowseEvaluationAsync(session, node, reference, BrowseDirection.Forward, ct)
                .ConfigureAwait(false);
            Assert.That(browse.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(browse.References.ToList().All(edge => edge.IsForward && edge.ReferenceTypeId == reference),
                Is.True);
            return browse.References;
        }

        private static NodeId LocalDiscoveryTarget(ExpandedNodeId target, ISession session)
        {
            Assert.That(target.ServerIndex, Is.Zero);
            NodeId id = ExpandedNodeId.ToNodeId(target, session.NamespaceUris);
            Assert.That(id.IsNull, Is.False);
            return id;
        }

        private static ReferenceDescription RequireDiscoveryChild(
            ArrayOf<ReferenceDescription> references, QualifiedName name, NodeClass nodeClass)
        {
            ReferenceDescription child = references.ToList().Single(edge => edge.BrowseName == name);
            Assert.That(child.NodeClass, Is.EqualTo(nodeClass), name.ToString());
            return child;
        }

        private static ReadValueId DeclarationAttribute(NodeId id, uint attribute) =>
            new() { NodeId = id, AttributeId = attribute };

        private static Task WriteDeclarationEvidenceAsync(StreamWriter output, params string[] fields) =>
            output.WriteLineAsync(JsonSerializer.Serialize(fields));

        private static void RequireStagedEvaluationModel()
        {
            if (TestContext.Parameters["PhysicalAiC1ExactModel"] != "true")
            {
                Assert.Ignore("Requires the exact staged AI NodeSet.");
            }
        }

        private static (LocalEvaluationExercise Exercise, string Report, string Digest) CreateVerifiedLocalEvaluation()
        {
            BackendModel model = EvaluationModel();
            AILocalDatasetPublication dataset = EvaluationDataset();
            string report = EvaluationReport(model);
            byte[] bytes = Encoding.UTF8.GetBytes(report);
            byte[] digest = ComputeFixtureSha256(bytes);
            string digestHex = CoreUtils.ToHexString(digest);
            Assert.That(digestHex,
                Is.EqualTo("55B2EA6C2C9A44B7CA6EDA510B78E730D050BDDA9E04F1464F405B5471B0DBE2"));
            var publication = new AILocalEvaluationPublication(dataset, k_localEvaluationOwner,
                ByteString.From(bytes.AsSpan()), ByteString.From(digest.AsSpan()));
            Array.Clear(bytes);
            Array.Clear(digest);
            return (new LocalEvaluationExercise(model, dataset, publication), report, digestHex);
        }

        private static BackendModel EvaluationModel() => new()
        {
            Publisher = "test", Name = "configured", Version = "1",
            Digest = ComputeFixtureSha256(Encoding.UTF8.GetBytes(k_evaluationModel)), DigestAlgorithm = "SHA-256"
        };

        private static AILocalDatasetPublication EvaluationDataset()
        {
            byte[] artifact = Encoding.UTF8.GetBytes(k_datasetArtifact);
            return DatasetPublication(ByteString.From(artifact.AsSpan()),
                ByteString.From(ComputeFixtureSha256(artifact)));
        }

        private static string EvaluationReport(BackendModel model)
        {
            byte[] dataset = Encoding.UTF8.GetBytes(k_datasetArtifact);
            string datasetDigest = CoreUtils.ToHexString(ComputeFixtureSha256(dataset));
            string modelDigest = CoreUtils.ToHexString(model.Digest.Span);
            return ($$"""
            {"model":{"id":"test/configured:1","version":"1","sha256":"{{modelDigest}}"},
             "dataset":{"id":"fixture:synthetic-pump-vibration","version":"run-01","sha256":"{{datasetDigest}}"},
             "runs":[
               {"id":"empty","completedAt":"2026-12-17T08:00:00Z","measurements":[]},
               {"id":"all-pass","completedAt":"2026-12-17T08:00:00Z","measurements":[
                 {"name":"minimum","value":0.14,"unit":"mm/s","threshold":0.14,"comparison":">="},
                 {"name":"maximum","value":0.21,"unit":"mm/s","threshold":0.21,"comparison":"<="},
                 {"name":"samples","value":3,"unit":"","threshold":3,"comparison":"=="},
                 {"name":"above-low","value":0.19,"unit":"mm/s","threshold":0.14,"comparison":">"},
                 {"name":"below-high","value":0.19,"unit":"mm/s","threshold":0.21,"comparison":"<"}]},
               {"id":"mixed","completedAt":"2026-12-17T08:00:00Z","measurements":[
                 {"name":"minimum","value":0.14,"unit":"mm/s","threshold":0.14,"comparison":">="},
                 {"name":"strict-cap","value":0.21,"unit":"mm/s","threshold":0.21,"comparison":"<"}]},
               {"id":"informational","completedAt":"2026-12-17T08:00:00Z","measurements":[
                 {"name":"median","value":0.19,"unit":"mm/s"}]}]}
            """).ReplaceLineEndings("\n");
        }

        private const string k_localEvaluationOwner = k_readOnlyFixtureOwner;
        private const string k_evaluationModel = "synthetic vibration calibration v1: identity in mm/s\n";
        private static readonly string[] s_evaluationRunIds = ["empty", "all-pass", "mixed", "informational"];

        private sealed record LocalEvaluationExercise(BackendModel Model, AILocalDatasetPublication? Dataset,
            AILocalEvaluationPublication? Publication, string? StartupFailure = null,
            Func<ISession, ISession, CancellationToken, Task>? InspectOther = null, bool UseDirectFactory = false);
    }
}
