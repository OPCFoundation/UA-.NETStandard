// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua;
using Opc.Ua.AI;
using Opc.Ua.AI.Inference;
using Opc.Ua.AI.Server;
using AIObjects = Opc.Ua.AI.Objects;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Verifies the learning job that accounts for submitted ground-truth samples.
    /// </summary>
    [TestFixture]
    [Category("AIModelManagement")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class AILearningJobTests
    {
        [Test]
        public async Task LearningJobIsIndexedByItsOwnNodeIdAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            NodeState? node = nm.IndexedNode(nm.LearningJobId);

            Assert.Multiple(() =>
            {
                Assert.That(nm.LearningJobId, Is.Not.EqualTo(NodeId.Null));
                Assert.That(node, Is.InstanceOf<LearningJobState>());
            });
        }

        [Test]
        public async Task SampleJobPublishesGeneratedRunningAndCollectingStatesAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);
            var job = nm.FindPredefinedNode<LearningJobState>(nm.LearningJobId);
            ushort aiNamespace = job.TypeDefinitionId.NamespaceIndex;
            FiniteStateVariableState phase = job.LearningState!.CurrentState!;

            Assert.Multiple(() =>
            {
                Assert.That(job.CurrentState!.Value.Text, Is.EqualTo("Running"));
                Assert.That(job.CurrentState.Id!.Value, Is.EqualTo(
                    new NodeId(AiJobTypeIds.StateIds.Running, aiNamespace)));
                Assert.That(job.LearningState.TypeDefinitionId, Is.EqualTo(
                    new NodeId(Opc.Ua.AI.ObjectTypes.LearningStateMachineType, aiNamespace)));
                Assert.That(phase.Value.Text, Is.EqualTo("Collecting"));
                Assert.That(phase.Id!.Value, Is.EqualTo(
                    new NodeId(LearningStateMachineTypeIds.StateIds.Collecting, aiNamespace)));
                Assert.That(job.TriggerTraining, Is.Null);
                Assert.That(job.PromoteModel, Is.Null);
            });
        }

        [Test]
        [Category("CTT-AI-Learning-Capture-01")]
        public async Task LearningTypeExposesCollectionMethodsAndRunningSubstateMachineAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);
            ushort aiNamespace = nm.LearningJobId.NamespaceIndex;
            var running = nm.FindPredefinedNode<StateMachineStateState>(
                new NodeId(LearningJobTypeIds.StateIds.Running, aiNamespace));
            var phase = nm.FindPredefinedNode<LearningStateMachineState>(
                new NodeId(AIObjects.LearningJobType_LearningState, aiNamespace));

            Assert.Multiple(() =>
            {
                Assert.That(nm.IndexedNode(new NodeId(Methods.LearningJobType_StartCollection, aiNamespace)),
                    Is.InstanceOf<MethodState>());
                Assert.That(nm.IndexedNode(new NodeId(Methods.LearningJobType_StopCollection, aiNamespace)),
                    Is.InstanceOf<MethodState>());
                Assert.That(phase.TypeDefinitionId, Is.EqualTo(
                    new NodeId(Opc.Ua.AI.ObjectTypes.LearningStateMachineType, aiNamespace)));
                Assert.That(running.ReferenceExists(
                    global::Opc.Ua.ReferenceTypeIds.HasSubStateMachine, false, phase.NodeId), Is.True);
            });
        }

        [Test]
        public async Task DisabledLearningLoopOmitsTheLearningJobAsync()
        {
            using AINodeManager nm = await AIServerTestHarness
                .CreateAsync(
                    new InferenceBackends(new FakeInferenceBackend("primary")),
                    new AIOptions
                    {
                        EnableFallback = false,
                        EnableLearningLoop = false
                    })
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(nm.LearningJobId, Is.EqualTo(NodeId.Null));
                Assert.That(nm.CountIndexed<LearningJobState>(), Is.Zero);
            });
        }

        [Test]
        public async Task SamplesCollectedStartsAtZeroAndIncrementsAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            LearningJobState job = nm.FindPredefinedNode<LearningJobState>(nm.LearningJobId);

            Assert.That(job.SamplesCollected!.Value, Is.Zero);

            bool added = await nm.RecordLearningSampleAsync("sample-1").ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(added, Is.True);
                Assert.That(job.SamplesCollected.Value, Is.EqualTo(1));
            });
        }

        [Test]
        public async Task DuplicateSampleIdIncrementsOnlyOnceAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            bool first = await nm.RecordLearningSampleAsync("sample-1").ConfigureAwait(false);
            bool second = await nm.RecordLearningSampleAsync("sample-1").ConfigureAwait(false);
            LearningJobState job = nm.FindPredefinedNode<LearningJobState>(nm.LearningJobId);

            Assert.Multiple(() =>
            {
                Assert.That(first, Is.True);
                Assert.That(second, Is.False);
                Assert.That(job.SamplesCollected!.Value, Is.EqualTo(1));
            });
        }

        [Test]
        public async Task NegativeExampleCountsExactlyLikePositiveExampleAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            bool positive = await nm
                .RecordLearningSampleAsync("positive-1", AILearningSampleKind.Positive)
                .ConfigureAwait(false);
            bool negative = await nm
                .RecordLearningSampleAsync("negative-1", AILearningSampleKind.Negative)
                .ConfigureAwait(false);
            LearningJobState job = nm.FindPredefinedNode<LearningJobState>(nm.LearningJobId);

            Assert.Multiple(() =>
            {
                Assert.That(positive, Is.True);
                Assert.That(negative, Is.True);
                Assert.That(job.SamplesCollected!.Value, Is.EqualTo(2));
            });
        }

        [Test]
        public async Task ConcurrentSampleIncrementsDoNotLoseCountsAsync()
        {
            using AINodeManager nm = await CreateAsync().ConfigureAwait(false);

            Task<bool>[] tasks = Enumerable
                .Range(0, 250)
                .Select(index => nm.RecordLearningSampleAsync($"sample-{index}").AsTask())
                .ToArray();

            bool[] added = await Task.WhenAll(tasks).ConfigureAwait(false);
            LearningJobState job = nm.FindPredefinedNode<LearningJobState>(nm.LearningJobId);

            Assert.Multiple(() =>
            {
                Assert.That(added, Is.All.True);
                Assert.That(job.SamplesCollected!.Value, Is.EqualTo(250));
            });
        }

        private static Task<AINodeManager> CreateAsync()
        {
            return AIServerTestHarness.CreateAsync(
                new InferenceBackends(new FakeInferenceBackend("primary")),
                new AIOptions { EnableFallback = false });
        }
    }
}
