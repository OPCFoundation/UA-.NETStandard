// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua;
using Opc.Ua.AI;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Verifies that a result can be traced back to the artefact that produced it.
    /// </summary>
    /// <remarks>
    /// A configured inference backend is not an exact imported catalog Version.
    /// </remarks>
    [TestFixture]
    [Category("AIModelManagement")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class ProvenanceTests
    {
        /// <summary>
        /// The answering binding, not the requested deployment, owns the registered model snapshot.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task AResultResolvesToAModelThatCarriesItsIdentityAsync(bool fallsBack)
        {
            using AINodeManager nm = await AIServerTestHarness.CreateAsync(
                new InferenceBackends(
                    new FakeInferenceBackend("primary") { Healthy = !fallsBack },
                    new FakeInferenceBackend("fallback"))).ConfigureAwait(false);

            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);

            InvokeMethodStateResult result = await InvokeAsync(nm, deployment).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            NodeId answeringDeployment = fallsBack
                ? TargetOf(nm, deployment, ReferenceTypeIds.FallsBackTo)
                : deployment.NodeId;
            NodeId answeringModel = TargetOf(
                nm, nm.FindPredefinedNode<DeploymentState>(answeringDeployment), ReferenceTypeIds.UsesModel);
            Assert.That(result.ModelUsed, Is.EqualTo(answeringModel).And.Not.EqualTo(NodeId.Null));

            var model = nm.FindPredefinedNode<ModelState>(result.ModelUsed);
            Assert.That(result.ModelUsedIdentity, Is.Not.Null);
            Assert.That(nm.TryGetRetainedInferenceModel(result.ModelUsed, out RetainedInferenceModel? retained),
                Is.True);
            InferenceModelIdentity identity = retained!.CopyIdentity();

            Assert.Multiple(() =>
            {
                Assert.That(retained.DeploymentNodeId, Is.EqualTo(answeringDeployment));
                Assert.That(result.ModelUsedIdentity!.ModelId, Is.EqualTo(model.ModelId!.Value).And.Not.Empty);
                Assert.That(result.ModelUsedIdentity.Version, Is.EqualTo(model.Version!.Value));
                Assert.That(result.ModelUsedIdentity.Digest, Is.EqualTo(model.Digest!.Value));
                Assert.That(result.ModelUsedIdentity.DigestAlgorithm, Is.EqualTo(model.DigestAlgorithm!.Value));
                Assert.That(result.ModelUsedIdentity.DigestProvenance, Is.EqualTo(model.DigestProvenance!.Value));
                Assert.That(identity.ModelId, Is.EqualTo(result.ModelUsedIdentity.ModelId));
                Assert.That(identity.Version, Is.EqualTo(result.ModelUsedIdentity.Version));
                Assert.That(result.ResultIsHeld, Is.False);
                Assert.That(result.ResultTimestamp.IsNull, Is.False);
            });
        }

        /// <summary>
        /// A backend substitution without an admitted model declaration cannot be reported as a successful answer.
        /// </summary>
        [Test]
        public async Task UnknownReportedAnswerDoesNotClaimTheConfiguredModelAsync()
        {
            using AINodeManager nm = await AIServerTestHarness.CreateAsync(
                new InferenceBackends(new FakeInferenceBackend("primary") { ReportedModel = "unadmitted" }),
                new AIOptions { EnableFallback = false }).ConfigureAwait(false);
            var deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);

            InvokeMethodStateResult result = await InvokeAsync(nm, deployment).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(nm.TryGetRetainedInferenceModel(
                TargetOf(nm, deployment, ReferenceTypeIds.UsesModel), out _), Is.False);
        }

        /// <summary>
        /// Reported aliases are explicit, case sensitive and frozen when the deployment is admitted.
        /// </summary>
        [TestCase("weld-2026-01", true)]
        [TestCase("WELD-2026-01", false)]
        [TestCase("later", false)]
        public async Task ReportedAliasUsesOnlyTheAdmittedModelIdentityAsync(string reported, bool accepted)
        {
            var options = new InferenceBackendOptions { AcceptedModelAliases = { "weld-2026-01" } };
            AIServerTestHarness.AddTestModel(options, "weld");
            using var definition = new AIServiceDefinition(
                new InferenceBackends(new FakeInferenceBackend("primary") { ReportedModel = reported }),
                new AIOptions { EnableFallback = false }, options);
            options.AcceptedModelAliases.Clear();
            options.AcceptedModelAliases.Add("later");
            using AINodeManager manager = await AIServerTestHarness.CreateAsync(definition).ConfigureAwait(false);
            var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);

            InvokeMethodStateResult result = await InvokeAsync(manager, deployment).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode,
                Is.EqualTo(accepted ? StatusCodes.Good : StatusCodes.BadUnexpectedError));
            NodeId configured = TargetOf(manager, deployment, ReferenceTypeIds.UsesModel);
            Assert.That(manager.TryGetRetainedInferenceModel(configured, out _), Is.EqualTo(accepted));
            if (accepted)
            {
                Assert.That(result.ModelUsed, Is.EqualTo(configured));
                Assert.That(result.ModelUsedIdentity!.ModelId, Is.EqualTo("test/weld:1"));
            }
        }

        [Test]
        public void EmptyReportedModelAliasIsRejectedAtAdmission()
        {
            var options = new InferenceBackendOptions { AcceptedModelAliases = { " " } };
            AIServerTestHarness.AddTestModel(options);
            Assert.That(() =>
            {
                using var definition = new AIServiceDefinition(
                    new InferenceBackends(new FakeInferenceBackend("primary")),
                    new AIOptions { EnableFallback = false }, options);
            }, Throws.InvalidOperationException.With.Message.Contains("empty reported model name"));
        }

        [Test]
        public async Task ConfiguredModelsDoNotClaimAnImportFromTheDiscoveryEndpointAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            foreach (NodeId id in new[] { nm.PrimaryDeploymentId, nm.FallbackDeploymentId })
            {
                var deployment = nm.FindPredefinedNode<DeploymentState>(id);
                NodeId modelId = TargetOf(nm, deployment, ReferenceTypeIds.UsesModel);
                Assert.That(modelId.IsNull, Is.False, "UsesModel must be present");
                var model = nm.FindPredefinedNode<ModelState>(modelId);
                Assert.That(TargetOf(nm, model, ReferenceTypeIds.ImportedFrom).IsNull, Is.True);
            }
        }

        [Test]
        public async Task ADigestIsEmptyRatherThanInventedWhenTheBackendDeclaresNoneAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);
            ModelState model = nm.FindPredefinedNode<ModelState>(
                TargetOf(nm, deployment, Opc.Ua.AI.ReferenceTypeIds.UsesModel));

            // A hosted endpoint that will not say which weights answered cannot be
            // made to say so by hashing its name. A digest that looks like an
            // artefact digest but is not one is worse than none, because it will be
            // compared against a real one and appear to disagree.
            Assert.Multiple(() =>
            {
                Assert.That(model.Digest!.Value.Length, Is.Zero);
                Assert.That(model.DigestAlgorithm!.Value, Is.Empty);
            });
        }

        [Test]
        public async Task ADeclaredDigestIsPublishedVerbatimAsync()
        {
            byte[] digest = [1, 2, 3, 4];

            var backendOptions = new InferenceBackendOptions();
            backendOptions.Models.Add(new BackendModel
            {
                Publisher = "contoso",
                Name = "weld-inspect",
                Version = "2.1.0",
                Digest = digest,
                DigestAlgorithm = "SHA-256"
            });

            using AINodeManager nm = await AIServerTestHarness
                .CreateAsync(
                    new InferenceBackends(new FakeInferenceBackend("primary")),
                    new AIOptions { EnableFallback = false },
                    backendOptions)
                .ConfigureAwait(false);

            DeploymentState deployment = nm.FindPredefinedNode<DeploymentState>(nm.PrimaryDeploymentId);
            ModelState model = nm.FindPredefinedNode<ModelState>(
                TargetOf(nm, deployment, Opc.Ua.AI.ReferenceTypeIds.UsesModel));

            Assert.Multiple(() =>
            {
                Assert.That(model.Digest!.Value.ToArray(), Is.EqualTo(digest));
                Assert.That(model.DigestAlgorithm!.Value, Is.EqualTo("SHA-256"));
                Assert.That(
                    model.ModelId!.Value,
                    Is.EqualTo("contoso/weld-inspect:2.1.0"),
                    "identity is the publisher, name and version triple");
            });
        }

        private static Task<AINodeManager> CreateAsync()
        {
            return AIServerTestHarness.CreateAsync(
                new InferenceBackends(
                    new FakeInferenceBackend("primary"),
                    new FakeInferenceBackend("fallback")));
        }

        private static ValueTask<InvokeMethodStateResult> InvokeAsync(AINodeManager manager, DeploymentState deployment)
        {
            return deployment.Invoke!.OnCall!(
                new NodeCallbackContext(manager.SystemContext, CancellationToken.None),
                deployment.Invoke,
                deployment.NodeId,
                ByteString.From(Encoding.UTF8.GetBytes("{}")),
                string.Empty,
                "application/json",
                ArrayOf<Opc.Ua.KeyValuePair>.Empty,
                5000);
        }

        /// <summary>
        /// Follows one forward reference of the given type.
        /// </summary>
        private static NodeId TargetOf(
            AINodeManager nm,
            NodeState node,
            ExpandedNodeId referenceTypeId)
        {
            var references = new List<IReference>();
            node.GetReferences(nm.SystemContext, references);

            var wanted = ExpandedNodeId.ToNodeId(
                referenceTypeId, nm.SystemContext.NamespaceUris);

            foreach (IReference reference in references)
            {
                if (!reference.IsInverse && reference.ReferenceTypeId == wanted)
                {
                    return ExpandedNodeId.ToNodeId(
                        reference.TargetId, nm.SystemContext.NamespaceUris);
                }
            }

            return NodeId.Null;
        }
    }
}
