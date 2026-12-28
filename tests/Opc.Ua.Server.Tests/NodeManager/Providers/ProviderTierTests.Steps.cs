// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.Historian;
using Opc.Ua.Server.Historian.InMemory;

namespace Opc.Ua.Server.Tests.NodeManager.Providers
{
    /// <summary>
    /// The steps of a definition for the ready server and for the end of a manager, for managers
    /// built from a delegate.
    /// </summary>
    public sealed partial class ProviderTierTests
    {
        private const string StepsNamespaceUri = "urn:opcfoundation.org:tests:providers:steps";

        private static readonly string[] s_startSteps = ["configure", "attach", "activated", "ready"];

        private static readonly string[] s_allSteps =
            ["configure", "attach", "activated", "ready", "deactivating", "detach", "dispose"];

        private static readonly string[] s_retriedSteps = ["first", "second", "second", "third"];
        private static readonly string[] s_deferredSteps = ["deferred", "ready"];
        private static readonly string[] s_notifiedSteps = ["callback", "ready", "ready"];
        private static readonly string[] s_failedSteps = ["attach", "activated", "deactivating", "detach"];

        /// <summary>
        /// The startup of the server runs the ready steps of its managers, once.
        /// </summary>
        [Test]
        public void StartupRunsTheServerReadySteps()
        {
            Assert.That(m_server.ReadyCalls, Is.EqualTo(1));
        }

        [Test]
        public async Task StepsRunInTheOrderOfTheLifeOfTheManagerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var steps = new ConcurrentQueue<string>();
            var disposed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            AsyncCustomNodeManager? manager = null;
            var folderId = NodeId.Null;
            NodeState? atReady = null;
            NodeState? atDeactivating = null;
            NodeState? atDispose = null;

            NodeManagerSlot slot = await AddStepsAsync(
                definition => definition
                    .ConfigureFluent(nodes =>
                    {
                        steps.Enqueue("configure");
                        folderId = nodes.AddFolder("Steps").Node.NodeId;
                        nodes.Attach((_, _) =>
                        {
                            steps.Enqueue("attach");
                            return new ValueTask<IAsyncDisposable?>(new Detach(steps));
                        });
                    })
                    .OnActivated((activation, _) =>
                    {
                        steps.Enqueue("activated");
                        manager = activation.NodeManager;
                        return default;
                    })
                    .OnServerReady((activation, _) =>
                    {
                        steps.Enqueue("ready");
                        atReady = activation.NodeManager.Find(folderId);
                        return default;
                    })
                    .OnDeactivating(() =>
                    {
                        steps.Enqueue("deactivating");
                        atDeactivating = manager!.Find(folderId);
                        return default;
                    })
                    .OnDispose(() =>
                    {
                        steps.Enqueue("dispose");
                        atDispose = FindReleased(manager!, folderId);
                        disposed.SetResult(true);
                        return default;
                    }),
                timeout.Token).ConfigureAwait(false);

            Assert.That(steps, Is.EqualTo(s_startSteps));
            Assert.That(atReady, Is.Not.Null);

            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
            await disposed.Task.WaitAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(steps, Is.EqualTo(s_allSteps));
            Assert.That(atDeactivating, Is.SameAs(atReady));
            Assert.That(atDispose, Is.Null);

            static NodeState? FindReleased(AsyncCustomNodeManager manager, NodeId nodeId)
            {
                try
                {
                    return manager.Find(nodeId);
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// A historian that needs the running server is set up without a node manager class.
        /// </summary>
        [Test]
        public async Task ServerReadyStepSetsUpTheHistorianOfADelegateAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            using var historian = new InMemoryHistorianProvider();
            BaseVariableState variable = null!;
            NodeManagerSlot slot = await AddStepsAsync(
                definition => definition
                    .ConfigureFluent(nodes => variable = nodes
                        .AddVariable<double>("Level", nodes.AddFolder("Tank").Node.NodeId).Node)
                    .OnServerReady(async (activation, ct) => await new HistorianBuilder(activation.NodeManager.Context)
                        .UseProvider(historian)
                        .HistorizeAsync(variable, activation.SystemContext, cancellationToken: ct)
                        .ConfigureAwait(false)),
                timeout.Token).ConfigureAwait(false);
            try
            {
                DataValue accessLevel = await ReadAttributeAsync(variable.NodeId, Attributes.AccessLevel)
                    .ConfigureAwait(false);
                DataValue historizing = await ReadAttributeAsync(variable.NodeId, Attributes.Historizing)
                    .ConfigureAwait(false);

                Assert.That(accessLevel.WrappedValue.TryGetValue(out byte access), Is.True);
                Assert.That(access & AccessLevels.HistoryRead, Is.Not.Zero);
                Assert.That(historizing.WrappedValue, Is.EqualTo(Variant.From(true)));
            }
            finally
            {
                await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The registration of a manager whose ready step fails can be completed later; the steps
        /// that succeeded do not run again.
        /// </summary>
        [Test]
        public async Task FailedServerReadyStepIsRetriedAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var steps = new ConcurrentQueue<string>();
            LifecycleResult added = await m_server.NodeManagerLifecycle.ApplyAsync(
                [
                    LifecycleChange.Add(new FluentNodeManagerFactory(
                        definition => definition
                            .OnServerReady((_, _) => Record("first"))
                            .OnServerReady((_, _) => Record("second", fails: steps.Count == 1))
                            .OnServerReady((_, _) => Record("third")),
                        StepsNamespaceUri))
                ],
                timeout.Token).ConfigureAwait(false);
            Assert.That(
                added.Issues.ToList().Select(issue => issue.Stage),
                Is.EqualTo(new[] { NodeManagerReconciliationStage.Readiness }));

            await added.RetryReconciliationAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(added.Issues.ToList(), Is.Empty);
            Assert.That(steps, Is.EqualTo(s_retriedSteps));
            await RemoveStepsAsync(added.Registrations[0].Slot, timeout.Token).ConfigureAwait(false);

            ValueTask Record(string step, bool fails = false)
            {
                steps.Enqueue(step);
                return fails ? throw new InvalidOperationException("The device does not answer yet.") : default;
            }
        }

        /// <summary>
        /// The readiness callback of a manager that succeeded does not run again for the retry of
        /// a step.
        /// </summary>
        [Test]
        public async Task CompletedReadinessCallbackIsNotRepeatedAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var steps = new ConcurrentQueue<string>();
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(new NotifiedManagerFactory(steps))], timeout.Token)
                .ConfigureAwait(false);
            Assert.That(added.Issues.ToList(), Has.Count.EqualTo(1));

            await added.RetryReconciliationAsync(timeout.Token).ConfigureAwait(false);

            Assert.That(added.Issues.ToList(), Is.Empty);
            Assert.That(steps, Is.EqualTo(s_notifiedSteps));
            await RemoveStepsAsync(added.Registrations[0].Slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// A ready step can add a node manager while the lifecycle still waits for the step.
        /// </summary>
        [Test]
        public async Task ServerReadyStepAddsADependentManagerAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            NodeManagerReadinessContext? atActivated = null;
            LifecycleResult? dependent = null;
            bool served = false;
            NodeManagerSlot slot = await AddStepsAsync(
                definition => definition
                    .OnActivated((activation, _) =>
                    {
                        atActivated = activation.Readiness;
                        return default;
                    })
                    .OnServerReady(async (activation, ct) =>
                    {
                        dependent = await activation.Readiness!.PublishAsync(
                            m_server,
                            [LifecycleChange.Add(new FluentNodeManagerFactory(_ => { }, ReloadNamespaceUri))],
                            ct).ConfigureAwait(false);
                        served = HostOf(ReloadNamespaceUri) != null;
                    }),
                timeout.Token).ConfigureAwait(false);

            Assert.That(atActivated, Is.Null);
            Assert.That(served, Is.True);
            await RemoveStepsAsync(dependent!.Registrations[0].Slot, timeout.Token).ConfigureAwait(false);
            await RemoveStepsAsync(slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// A failed activated step stops what the seal started before the nodes are removed.
        /// </summary>
        [Test]
        public async Task FailedActivatedStepStopsTheBehaviorsAsync()
        {
            var steps = new ConcurrentQueue<string>();
            AsyncCustomNodeManager manager = null!;
            var folderId = NodeId.Null;
            NodeState? atDeactivating = null;
            var factory = new FluentNodeManagerFactory(
                definition => definition
                    .ConfigureFluent(nodes =>
                    {
                        folderId = nodes.AddFolder("Steps").Node.NodeId;
                        nodes.Attach((_, _) =>
                        {
                            steps.Enqueue("attach");
                            return new ValueTask<IAsyncDisposable?>(new Detach(steps));
                        });
                    })
                    .OnActivated((activation, _) =>
                    {
                        steps.Enqueue("activated");
                        manager = activation.NodeManager;
                        throw new InvalidOperationException("The device is gone.");
                    })
                    .OnDeactivating(() =>
                    {
                        steps.Enqueue("deactivating");
                        atDeactivating = manager.Find(folderId);
                        return default;
                    }),
                StepsNamespaceUri);
            IAsyncNodeManager created = await factory.CreateAsync(
                m_server.CurrentInstance.AsNodeProviderContext(), m_fixture.Config).ConfigureAwait(false);

            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await created.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                    .ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(steps, Is.EqualTo(s_failedSteps));
            Assert.That(atDeactivating, Is.Not.Null);
            Assert.That(manager.Find(folderId), Is.Null);
            await manager.DisposeAsync().ConfigureAwait(false);
            Assert.That(steps, Is.EqualTo(s_failedSteps));
        }

        /// <summary>
        /// A ready step is all a manager needs to defer its configuration to the ready server, and
        /// it runs once that configuration is complete.
        /// </summary>
        [Test]
        public async Task ServerReadyStepFollowsTheDeferredConfigurationAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var steps = new ConcurrentQueue<string>();

            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Add(new DeferringManagerFactory(steps))], timeout.Token)
                .ConfigureAwait(false);

            Assert.That(added.Issues.ToList(), Is.Empty);
            Assert.That(steps, Is.EqualTo(s_deferredSteps));
            await RemoveStepsAsync(added.Registrations[0].Slot, timeout.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// A host that runs the steps itself gets the same order as the lifecycle.
        /// </summary>
        [Test]
        public async Task HostThatRunsTheServerReadyStepsCompletesTheDeferredConfigurationAsync()
        {
            var steps = new ConcurrentQueue<string>();
            await using var manager = new DeferringManager(
                m_server.CurrentInstance.AsNodeProviderContext(), m_fixture.Config, steps);
            await manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>()).ConfigureAwait(false);
            Assert.That(steps, Is.Empty);

            await manager.RunServerReadyStepsAsync().ConfigureAwait(false);
            await manager.RunServerReadyStepsAsync().ConfigureAwait(false);

            Assert.That(steps, Is.EqualTo(s_deferredSteps));
        }

        private async Task<NodeManagerSlot> AddStepsAsync(
            Action<AddressSpaceDefinitionBuilder> define,
            CancellationToken cancellationToken)
        {
            LifecycleResult added = await m_server.NodeManagerLifecycle
                .ApplyAsync(
                    [LifecycleChange.Add(new FluentNodeManagerFactory(define, StepsNamespaceUri))],
                    cancellationToken)
                .ConfigureAwait(false);
            Assert.That(added.Issues.ToList(), Is.Empty);
            return added.Registrations[0].Slot;
        }

        private async Task RemoveStepsAsync(NodeManagerSlot slot, CancellationToken cancellationToken)
        {
            await m_server.NodeManagerLifecycle
                .ApplyAsync([LifecycleChange.Remove(slot)], cancellationToken).ConfigureAwait(false);
        }

        private sealed class Detach(ConcurrentQueue<string> steps) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                steps.Enqueue("detach");
                return default;
            }
        }

        private sealed class DeferringManagerFactory(ConcurrentQueue<string> steps) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [StepsNamespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext context,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(new DeferringManager(context, configuration, steps));
            }
        }

        private sealed class NotifiedManagerFactory(ConcurrentQueue<string> steps) : IAsyncNodeManagerFactory
        {
            public ArrayOf<string> NamespacesUris => [StepsNamespaceUri];

            public ValueTask<IAsyncNodeManager> CreateAsync(
                INodeProviderContext context,
                ApplicationConfiguration configuration,
                CancellationToken cancellationToken = default)
            {
                return new ValueTask<IAsyncNodeManager>(new NotifiedManager(context, configuration, steps));
            }
        }

        /// <summary>
        /// A manager with a readiness callback and a ready step that fails once.
        /// </summary>
        private sealed class NotifiedManager(
            INodeProviderContext context,
            ApplicationConfiguration configuration,
            ConcurrentQueue<string> steps)
            : AsyncCustomNodeManager(context, configuration, StepsNamespaceUri), INodeManagerReadinessNotification
        {
            public ValueTask OnServerReadyAsync(CancellationToken cancellationToken = default)
            {
                steps.Enqueue("callback");
                return default;
            }

            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                definition.OnServerReady((_, _) =>
                {
                    steps.Enqueue("ready");
                    return steps.Count == 2
                        ? throw new InvalidOperationException("The device does not answer yet.")
                        : default;
                });
            }
        }

        /// <summary>
        /// A manager that defers configuration without implementing a readiness interface.
        /// </summary>
        private sealed class DeferringManager : FluentNodeManagerBase
        {
            public DeferringManager(
                INodeProviderContext context,
                ApplicationConfiguration configuration,
                ConcurrentQueue<string> steps)
                : base(context, configuration, StepsNamespaceUri)
            {
                m_steps = steps;
            }

            protected override void DefineAddressSpace(AddressSpaceDefinitionBuilder definition)
            {
                base.DefineAddressSpace(definition);
                definition.OnServerReady((_, _) =>
                {
                    m_steps.Enqueue("ready");
                    return default;
                });
            }

            protected override ValueTask ConfigureAsync(
                INodeManagerBuilder builder,
                CancellationToken cancellationToken)
            {
                DeferConfigurationUntilReady(builder, _ =>
                {
                    m_steps.Enqueue("deferred");
                    return default;
                });
                return default;
            }

            private readonly ConcurrentQueue<string> m_steps;
        }
    }
}
