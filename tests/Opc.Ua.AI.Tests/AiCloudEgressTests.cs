// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Verifies Cloud admission and payload dispatch using in-memory actors only.
    /// </summary>
    public sealed class AICloudEgressTests
    {
        /// <summary>
        /// A Cloud binding without opt-in never reaches its provider factory.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void CloudWithoutEgressIsRejectedBeforeItsProviderFactory(bool fallback)
        {
            InferenceBackendOptions local = CreateOptions(InferenceSite.OnServer, false);
            InferenceBackendOptions cloud = CreateOptions(InferenceSite.Cloud, false);
            int calls = 0;
            Assert.That(() =>
            {
                using var definition = new AIServiceDefinition(
                    new AIOptions(),
                    fallback ? local : cloud,
                    fallback ? cloud : null,
                    (_, settings) =>
                    {
                        calls++;
                        Assert.That(settings.Site, Is.EqualTo(InferenceSite.OnServer));
                        return new FakeInferenceBackend("local");
                    });
            }, Throws.TypeOf<ServiceResultException>()
                .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(StatusCodes.BadConfigurationError));
            Assert.That(calls, Is.EqualTo(fallback ? 1 : 0));
        }

        /// <summary>
        /// Cloud opt-in does not rewrite the operator's separate retention declaration.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task OptedInCloudPreservesRetentionAndDispatchesToTheSameProviderAsync(bool retainsInput)
        {
            var actor = new FakeInferenceBackend("cloud") { Site = InferenceSite.Cloud };
            InferenceBackendOptions options = CreateOptions(InferenceSite.Cloud, true);
            options.RetainsInput = retainsInput;
            using var definition = new AIServiceDefinition(new InferenceBackends(actor), new AIOptions(), options);
            using AINodeManager manager = await AIServerTestHarness.CreateAsync(definition).ConfigureAwait(false);
            var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);

            InvokeMethodStateResult result = await InvokeAsync(manager, deployment).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(deployment.InferenceLocation!.Value, Is.EqualTo(InferenceLocationEnum.Cloud));
            Assert.That(deployment.EgressPermitted!.Value, Is.True);
            Assert.That(deployment.RetainsInput!.Value, Is.EqualTo(retainsInput));
            Assert.That(actor.Requests, Has.Count.EqualTo(1));
        }

        /// <summary>
        /// A change to the actual provider or live policy refuses payload dispatch even after admission.
        /// </summary>
        [TestCase("withdrawn")]
        [TestCase("missing")]
        [TestCase("provider-location")]
        public async Task ChangedCloudDispatchPolicyRefusesWithoutSendingInputAsync(string scenario)
        {
            bool providerChanged = scenario == "provider-location";
            InferenceSite admittedSite = providerChanged ? InferenceSite.OnServer : InferenceSite.Cloud;
            var actor = new FakeInferenceBackend("primary") { Site = admittedSite };
            using var definition = new AIServiceDefinition(new InferenceBackends(actor), new AIOptions(),
                CreateOptions(admittedSite, !providerChanged));
            using AINodeManager manager = await AIServerTestHarness.CreateAsync(definition).ConfigureAwait(false);
            var deployment = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
            switch (scenario)
            {
                case "withdrawn":
                    deployment.EgressPermitted!.Value = false;
                    break;
                case "missing":
                    deployment.EgressPermitted = null;
                    break;
                case "provider-location":
                    actor.Site = InferenceSite.Cloud;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario));
            }

            InvokeMethodStateResult result = await InvokeAsync(manager, deployment).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadRequestNotAllowed));
            Assert.That(result.ModelUsed.IsNull, Is.True);
            Assert.That(result.ResponsePayload.IsEmpty, Is.True);
            Assert.That(actor.Requests, Is.Empty);
        }

        /// <summary>
        /// Rechecks the selected alternate's current egress policy before sending the request.
        /// </summary>
        [Test]
        public async Task CloudFallbackWithWithdrawnEgressDoesNotReceiveInputAsync()
        {
            var primary = new FakeInferenceBackend("primary") { Healthy = false };
            var fallback = new FakeInferenceBackend("fallback") { Site = InferenceSite.Cloud };
            using var definition = new AIServiceDefinition(new InferenceBackends(primary, fallback), new AIOptions(),
                CreateOptions(InferenceSite.OnServer, true), CreateOptions(InferenceSite.Cloud, true));
            using AINodeManager manager = await AIServerTestHarness.CreateAsync(definition).ConfigureAwait(false);
            var deployedPrimary = manager.FindPredefinedNode<DeploymentState>(manager.PrimaryDeploymentId);
            var deployedFallback = manager.FindPredefinedNode<DeploymentState>(manager.FallbackDeploymentId);
            Assert.That(deployedPrimary.FallbackPolicy!.Value, Is.EqualTo(FallbackPolicyEnum.FallBackTo));
            deployedFallback.EgressPermitted!.Value = false;

            InvokeMethodStateResult result = await InvokeAsync(manager, deployedPrimary).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadRequestNotAllowed));
            Assert.That(result.ModelUsed.IsNull, Is.True);
            Assert.That(result.ResponsePayload.IsEmpty, Is.True);
            Assert.That(primary.Requests, Has.Count.EqualTo(1));
            Assert.That(fallback.Requests, Is.Empty);
        }

        private static InferenceBackendOptions CreateOptions(InferenceSite site, bool egress)
        {
            var options = new InferenceBackendOptions { Site = site, EgressPermitted = egress };
            AIServerTestHarness.AddTestModel(options);
            return options;
        }

        private static ValueTask<InvokeMethodStateResult> InvokeAsync(AINodeManager manager, DeploymentState deployment)
        {
            return deployment.Invoke!.OnCall!(
                new NodeCallbackContext(manager.SystemContext, CancellationToken.None),
                deployment.Invoke,
                deployment.NodeId,
                ByteString.From("{}"u8),
                string.Empty,
                "application/json",
                [],
                1000);
        }
    }
}
