// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Server.StateMachines;
using Opc.Ua.Server.Tests.Fluent;

namespace Opc.Ua.Server.Tests.StateMachines
{
    /// <summary>
    /// Verifies that the Fluent and StateMachines entry points coexist in one
    /// file and drive a state machine through the same transition core.
    /// </summary>
    /// <remarks>
    /// This file deliberately imports both <c>Opc.Ua.Server.Fluent</c> and
    /// <c>Opc.Ua.Server.StateMachines</c>: it compiles only while
    /// <c>AsStateMachine()</c> is unambiguous across the two namespaces.
    /// </remarks>
    [TestFixture]
    [Category("StateMachine")]
    public sealed class StateMachineBuilderEntryPointTests
    {
        private const ushort kNs = 1;
        private const uint kIdle = 1;
        private const uint kRunning = 2;
        private const uint kDone = 3;
        private const uint kStart = 10;
        private const uint kFinish = 20;
        private const uint kStartCause = 100;
        private const uint kFinishCause = 200;

        [Test]
        public void AsStateMachineWithBothNamespacesImportedBindsToStateMachines()
        {
            ServerSystemContext context = StateMachineTestFixtures.CreateContext();
            Rig rig = Rig.Create(context);

            // The declared type pins the overload: this line stops
            // compiling if the call becomes ambiguous or binds to Fluent.
            StateMachineBuilder<FluentFiniteStateMachineState> builder =
                rig.NodeBuilder.AsStateMachine();

            Assert.That(builder.StateMachine, Is.SameAs(rig.Machine));
        }

        [Test]
        public void FluentEntryPointsStillReturnTheFluentFacade()
        {
            ServerSystemContext context = StateMachineTestFixtures.CreateContext();
            Rig rig = Rig.Create(context);

            IStateMachineBuilder<FluentFiniteStateMachineState> withTick =
                Ua.Server.Fluent.StateMachineBuilderExtensions.AsStateMachine(
                    rig.NodeBuilder, TimeSpan.FromMilliseconds(50));
            // The single-parameter overload is the binary-compatibility
            // entry point for assemblies built against 2.0.x.
            IStateMachineBuilder<FluentFiniteStateMachineState> legacy =
                Ua.Server.Fluent.StateMachineBuilderExtensions.AsStateMachine(rig.NodeBuilder);

            Assert.That(withTick.StateMachine, Is.SameAs(rig.Machine));
            Assert.That(legacy.StateMachine, Is.SameAs(rig.Machine));
            Assert.That(withTick.Done(), Is.SameAs(rig.NodeBuilder));
            Assert.That(
                () => Ua.Server.Fluent.StateMachineBuilderExtensions.AsStateMachine(
                    rig.NodeBuilder, TimeSpan.Zero),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public async Task BothEntryPointsProduceIdenticalMachinesAndTransitionEventsAsync()
        {
            Trace fluent = await DriveAsync(useFluent: true).ConfigureAwait(false);
            Trace stateMachines = await DriveAsync(useFluent: false).ConfigureAwait(false);

            Assert.That(fluent.Results, Is.EqualTo(new[] { StatusCodes.Good, StatusCodes.Good }));
            Assert.That(fluent.Results, Is.EqualTo(stateMachines.Results));
            Assert.That(fluent.Callbacks, Is.EqualTo(stateMachines.Callbacks));
            Assert.That(fluent.Variables, Is.EqualTo(stateMachines.Variables));
            Assert.That(fluent.Events, Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(fluent.Events, Is.EqualTo(stateMachines.Events));
            Assert.That(fluent.CauseReferences, Is.EqualTo(stateMachines.CauseReferences));
            Assert.That(fluent.CauseReferences, Is.EqualTo(s_expectedCauseReferences));
        }

        [Test]
        public async Task ExplicitCauseOverloadWiresAMethodOutsideTheMachineAsync()
        {
            ServerSystemContext context = StateMachineTestFixtures.CreateContext();
            Rig rig = Rig.Create(context);
            var method = new MethodState(null)
            {
                NodeId = new NodeId("ExternalStart", kNs),
                BrowseName = new QualifiedName("ExternalStart", kNs),
                DisplayName = new LocalizedText("ExternalStart")
            };

            StateMachineBuilder.For(rig.Machine, context).WithCause(method, kStartCause);

            ServiceResult result = await method.InvokeOnCallAsync(context, rig.Machine.NodeId, default).ConfigureAwait(false);
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(Current(rig.Machine), Is.EqualTo(kRunning));
            Assert.That(
                method.ReferenceExists(ReferenceTypeIds.HasCause, true, rig.Machine.GetTransitionNodeId(kStart)),
                Is.True,
                "Part 16 §4.4.11: the transition the cause triggers gets a HasCause reference to the method.");
            Assert.That(
                () => StateMachineBuilder.For(rig.Machine, context).WithCause(null!, kStartCause),
                Throws.TypeOf<ArgumentNullException>());
            Assert.That(
                () => StateMachineBuilder.For(rig.Machine, context).WithCause(method, 0),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void TimedCauseFiresTheMappedTransitionOnce()
        {
            var clock = new FakeTimeProvider();
            ServerSystemContext context = CreateTimedContext(clock);
            FluentFiniteStateMachineState machine = NewDefinition(context)
                .WithTimedCause(kIdle, TimeSpan.FromSeconds(1), kStartCause)
                .StateMachine;
            var transitions = new List<uint>();
            machine.OnAfterTransition = (_, _, transition, _, _, _) =>
            {
                transitions.Add(transition);
                return ServiceResult.Good;
            };

            clock.Advance(TimeSpan.FromMilliseconds(999));
            Assert.That(Current(machine), Is.EqualTo(kIdle));
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.That(Current(machine), Is.EqualTo(kRunning));
            clock.Advance(TimeSpan.FromSeconds(5));
            Assert.That(transitions, Is.EqualTo(new[] { kStart }));
        }

        [Test]
        public async Task GuardFromAnEarlierFacadeSurvivesALaterFacadeOnTheSameMachineAsync()
        {
            ServerSystemContext context = StateMachineTestFixtures.CreateContext();
            Rig rig = Rig.Create(context);
            var observed = new List<string>();

            // Both facades exist before either registers a hook, so both
            // dispatchers start from the same (empty) callback factory.
            IStateMachineBuilder<FluentFiniteStateMachineState> first =
                Ua.Server.Fluent.StateMachineBuilderExtensions.AsStateMachine(rig.NodeBuilder);
            IStateMachineBuilder<FluentFiniteStateMachineState> second =
                Ua.Server.Fluent.StateMachineBuilderExtensions.AsStateMachine(rig.NodeBuilder);
            first.OnBeforeTransition((_, _, _) => new ServiceResult(StatusCodes.BadInvalidState));
            second
                .OnTransition((_, _, from, to) => observed.Add($"{from}->{to}"))
                .WithCause(rig.StartMethod.NodeId, kStartCause);

            ServiceResult result = await rig.StartMethod.InvokeOnCallAsync(
                context, rig.Machine.NodeId, default).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(Current(rig.Machine), Is.EqualTo(kIdle));
            Assert.That(observed, Is.Empty);
        }

        [Test]
        public async Task ThrowingPreExistingAfterHandlerDoesNotSuppressLifecycleCallbacksAsync()
        {
            ServerSystemContext context = StateMachineTestFixtures.CreateContext();
            Rig rig = Rig.Create(context);
            var callbacks = new List<string>();
            rig.Machine.OnAfterTransition = (_, _, _, _, _, _) =>
                throw new InvalidOperationException("pre-existing handler failed");

            rig.NodeBuilder.AsStateMachine()
                .OnExitState(kIdle, (_, _) => callbacks.Add("exit 1"))
                .OnTransition((_, _, from, to) => callbacks.Add($"transition {from}->{to}"))
                .OnEnterState(kRunning, (_, _) => callbacks.Add("enter 2"))
                .WithCause(rig.StartMethod.NodeId);

            try
            {
                await rig.StartMethod.InvokeOnCallAsync(context, rig.Machine.NodeId, default).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // The pre-existing handler's failure still reaches the
                // caller; only the lifecycle dispatch is under test here.
            }

            Assert.That(Current(rig.Machine), Is.EqualTo(kRunning));
            Assert.That(callbacks, Is.EqualTo(s_expectedLifecycle));
        }

        [Test]
        public void TimedCauseRejectsInvalidArguments()
        {
            ServerSystemContext context = StateMachineTestFixtures.CreateContext();
            StateMachineBuilder<FluentFiniteStateMachineState> builder = NewDefinition(context);

            Assert.That(() => builder.WithTimedCause(kIdle, TimeSpan.Zero, kStartCause),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => builder.WithTimedCause(kIdle, TimeSpan.FromSeconds(1), 0),
                Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => builder.WithTimedCause(99, TimeSpan.FromSeconds(1), kStartCause),
                Throws.TypeOf<InvalidOperationException>());
        }

        /// <summary>
        /// Builds one machine, wires it through one entry point, runs Start then Finish, and records everything a
        /// client or callback could observe.
        /// </summary>
        private static async Task<Trace> DriveAsync(bool useFluent)
        {
            ServerSystemContext context = StateMachineTestFixtures.CreateContext();
            Rig rig = Rig.Create(context);
            var trace = new Trace();
            var events = new List<IFilterTarget>();
            rig.Machine.SetAreEventsMonitored(context, true, false);
            rig.Machine.OnReportEvent = (_, _, value) => events.Add(value);

            if (useFluent)
            {
                Ua.Server.Fluent.StateMachineBuilderExtensions.AsStateMachine(rig.NodeBuilder)
                    .OnExitState(kIdle, (_, _) => trace.Callbacks.Add("exit 1"))
                    .OnEnterState(kRunning, (_, _) => trace.Callbacks.Add("enter 2"))
                    .OnTransition((_, _, from, to) => trace.Callbacks.Add($"transition {from}->{to}"))
                    .OnBeforeTransition((_, _, from) =>
                    {
                        trace.Callbacks.Add($"guard from {from}");
                        return ServiceResult.Good;
                    })
                    .WithCause(rig.StartMethod.NodeId, kStartCause)
                    .WithCause(rig.FinishMethod.NodeId, kFinishCause);
            }
            else
            {
                rig.NodeBuilder.AsStateMachine()
                    .OnExitState(kIdle, (_, _) => trace.Callbacks.Add("exit 1"))
                    .OnEnterState(kRunning, (_, _) => trace.Callbacks.Add("enter 2"))
                    .OnTransition((_, _, from, to) => trace.Callbacks.Add($"transition {from}->{to}"))
                    .OnBeforeTransition((_, machine, _, _) =>
                    {
                        trace.Callbacks.Add($"guard from {Current(machine)}");
                        return ServiceResult.Good;
                    })
                    .WithCause(rig.StartMethod.NodeId)
                    .WithCause(rig.FinishMethod.NodeId);
            }

            foreach (MethodState method in new[] { rig.StartMethod, rig.FinishMethod })
            {
                trace.Results.Add(
                    (await method.InvokeOnCallAsync(context, rig.Machine.NodeId, default).ConfigureAwait(false)).StatusCode);
                trace.Variables.Add(DescribeVariables(context, rig.Machine));
            }
            trace.Events.AddRange(events.Select(e => Describe(context, (NodeState)e)));
            foreach (MethodState method in new[] { rig.StartMethod, rig.FinishMethod })
            {
                foreach (uint transition in new[] { kStart, kFinish })
                {
                    bool linked = method.ReferenceExists(
                        ReferenceTypeIds.HasCause, true, rig.Machine.GetTransitionNodeId(transition));
                    trace.CauseReferences.Add($"{method.BrowseName.Name} <- {transition}: {linked}");
                }
            }
            return trace;
        }

        /// <summary>
        /// Renders CurrentState and LastTransition without the wall-clock TransitionTime.
        /// </summary>
        private static string DescribeVariables(ISystemContext context, FiniteStateMachineState machine)
        {
            return Describe(context, machine.CurrentState!) + " | " + Describe(context, machine.LastTransition!);
        }

        /// <summary>
        /// Renders a node's value and every descendant variable, skipping fields that differ per run (ids and times).
        /// </summary>
        private static string Describe(ISystemContext context, NodeState node)
        {
            var parts = new List<string> { node.GetType().Name };
            Collect(context, node, string.Empty, parts);
            return string.Join("; ", parts);
        }

        private static void Collect(ISystemContext context, NodeState node, string path, List<string> parts)
        {
            if (node is BaseVariableState variable)
            {
                // EventId (ByteString) and the Time/ReceiveTime stamps
                // (DateTime) differ per run; event fields carry no browse
                // name to filter them by.
                BuiltInType type = variable.WrappedValue.TypeInfo.BuiltInType;
                parts.Add(type is BuiltInType.ByteString or BuiltInType.DateTime
                    ? $"{path}=<{type}>"
                    : $"{path}={variable.WrappedValue}");
            }
            var children = new List<BaseInstanceState>();
            node.GetChildren(context, children);
            foreach (BaseInstanceState child in children.OrderBy(c => c.BrowseName.Name, StringComparer.Ordinal))
            {
                string name = child.BrowseName.Name ?? string.Empty;
                if (s_volatileFields.Contains(name))
                {
                    continue;
                }
                Collect(context, child, path + "/" + name, parts);
            }
        }

        private static StateMachineBuilder<FluentFiniteStateMachineState> NewDefinition(ISystemContext context)
        {
            return StateMachineTestFixtures.NewBuilder(context)
                .AddState(kIdle, "Idle", isInitial: true)
                .AddState(kRunning, "Running")
                .AddState(kDone, "Done")
                .AddTransition(kStart, "IdleToRunning", kIdle, kRunning)
                .AddTransition(kFinish, "RunningToDone", kRunning, kDone)
                .OnCause(kStartCause, kIdle, kStart)
                .OnCause(kFinishCause, kRunning, kFinish);
        }

        private static uint Current(FiniteStateMachineState machine)
        {
            return machine.GetStateId(machine.CurrentState!.Id!.Value);
        }

        private static ServerSystemContext CreateTimedContext(TimeProvider clock)
        {
            var server = new Mock<IServerInternal>();
            server.As<ITimeProviderProvider>().SetupGet(value => value.TimeProvider).Returns(clock);
            var namespaces = new NamespaceTable();
            server.SetupGet(value => value.NamespaceUris).Returns(namespaces);
            server.SetupGet(value => value.ServerUris).Returns(new StringTable());
            server.SetupGet(value => value.TypeTree).Returns(new TypeTable(namespaces));
            server.SetupGet(value => value.Factory).Returns(EncodeableFactory.Create());
            server.SetupGet(value => value.Telemetry).Returns(new Mock<ITelemetryContext>().Object);
            var context = new ServerSystemContext(server.Object);
            server.SetupGet(value => value.DefaultSystemContext).Returns(context);
            return context;
        }

        private static readonly string[] s_expectedCauseReferences =
        [
            "Start <- 10: True", "Start <- 20: False", "Finish <- 10: False", "Finish <- 20: True"
        ];

        private static readonly string[] s_expectedLifecycle = ["exit 1", "transition 1->2", "enter 2"];

        private static readonly HashSet<string> s_volatileFields =
            ["EventId", "Time", "ReceiveTime", "LocalTime", "TransitionTime", "ClientAuditEntryId"];

        /// <summary>
        /// Everything one run observed, in a form that compares by value.
        /// </summary>
        private sealed class Trace
        {
            public List<StatusCode> Results { get; } = [];
            public List<string> Callbacks { get; } = [];
            public List<string> Variables { get; } = [];
            public List<string> Events { get; } = [];
            public List<string> CauseReferences { get; } = [];
        }

        /// <summary>
        /// A definition-mode machine with Start/Finish cause methods, hosted by a fluent node-manager builder.
        /// </summary>
        private sealed class Rig
        {
            public required FluentFiniteStateMachineState Machine { get; init; }
            public required MethodState StartMethod { get; init; }
            public required MethodState FinishMethod { get; init; }
            public required INodeBuilder<FluentFiniteStateMachineState> NodeBuilder { get; init; }

            public static Rig Create(ServerSystemContext context)
            {
                FluentFiniteStateMachineState machine = NewDefinition(context).StateMachine;
                MethodState start = AddMethod(machine, kStartCause, "Start");
                MethodState finish = AddMethod(machine, kFinishCause, "Finish");
                var byId = new Dictionary<NodeId, NodeState>
                {
                    [machine.NodeId] = machine,
                    [start.NodeId] = start,
                    [finish.NodeId] = finish
                };
                var root = new NodeManagerBuilder(
                    context,
                    nodeManager: FluentTestNodeManager.Create(kNs),
                    defaultNamespaceIndex: kNs,
                    rootResolver: _ => machine,
                    nodeIdResolver: id => byId.TryGetValue(id, out NodeState? n) ? n : null!,
                    typeIdResolver: _ => []);
                return new Rig
                {
                    Machine = machine,
                    StartMethod = start,
                    FinishMethod = finish,
                    NodeBuilder = root.Node<FluentFiniteStateMachineState>(machine.NodeId)
                };
            }

            private static MethodState AddMethod(FiniteStateMachineState machine, uint causeId, string name)
            {
                // StateMachineBuilder.WithCause(NodeId) reads the cause id
                // from the numeric identifier.
                var method = new MethodState(machine)
                {
                    NodeId = new NodeId(causeId, kNs),
                    BrowseName = new QualifiedName(name, kNs),
                    DisplayName = new LocalizedText(name)
                };
                machine.AddChild(method);
                return method;
            }
        }
    }
}
