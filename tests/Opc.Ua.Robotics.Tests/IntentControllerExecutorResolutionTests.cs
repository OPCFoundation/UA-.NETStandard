// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Opc.Ua.Robotics.Server;
using Opc.Ua.Robotics.Server.Builders;
using Opc.Ua.RobotIntent;
using Opc.Ua.RobotIntent.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;
using Opc.Ua.Server.TestFramework;

namespace Opc.Ua.Robotics.Tests
{
    /// <summary>
    /// Verifies executor resolution and controller-scoped capability publication.
    /// </summary>
    [TestFixture]
    public class IntentControllerExecutorResolutionTests
    {
        [Test]
        public async Task SharedDiExecutorReceivesControllerIdentityForTwoControllers()
        {
            var executor = new AttestingExecutor(static _ => WaitCapabilities());
            ServiceCollection services = CreateServices();
            services.AddSingleton<IIntentExecutor>(executor);
            using ServiceProvider provider = services.BuildServiceProvider();
            await using var fixture = new RobotIntentFixture(provider);
            await fixture.StartAsync().ConfigureAwait(false);
            IRobotIntentBuildContext context = fixture.Manager.CreateRobotIntentBuildContext();

            (IIntentControllerBuilder left, IIntentControllerBuilder right) =
                await AddTwoControllersAsync(context).ConfigureAwait(false);
            fixture.Manager.StartIntentControllerHosts();
            SubmitAccepted(context, left, "left-intent");
            SubmitAccepted(context, right, "right-intent");

            await WaitAsync(() => executor.Records.Count >= 2).ConfigureAwait(false);
            ExecutionRecord[] records = [.. executor.Records];

            Assert.Multiple(() =>
            {
                Assert.That(records.Select(static record => record.ControllerName), Does.Contain("LeftArm"));
                Assert.That(records.Select(static record => record.ControllerName), Does.Contain("RightArm"));
                Assert.That(records.Single(record => record.IntentId == "left-intent").ControllerId,
                    Is.EqualTo(left.State.NodeId));
                Assert.That(records.Single(record => record.IntentId == "right-intent").ControllerId,
                    Is.EqualTo(right.State.NodeId));
                Assert.That(records.All(static record => !record.ControllerId.IsNull), Is.True);
                Assert.That(executor.CapabilityRequests, Is.EqualTo(s_bothControllers));
            });
        }

        [Test]
        public async Task PerControllerDiExecutorsDriveTwoControllersIndependently()
        {
            var leftExecutor = new AttestingExecutor(static _ => WaitCapabilities());
            var rightExecutor = new AttestingExecutor(static _ => WaitCapabilities());
            var services = new ServiceCollection();
            services.AddOpcUa().AddServer(static _ => { }).AddRobotIntent()
                .AddRobotIntentExecutor("LeftArm", leftExecutor)
                .AddRobotIntentExecutor("RightArm", rightExecutor);
            using ServiceProvider provider = services.BuildServiceProvider();
            await using var fixture = new RobotIntentFixture(provider);
            await fixture.StartAsync().ConfigureAwait(false);
            IRobotIntentBuildContext context = fixture.Manager.CreateRobotIntentBuildContext();

            (IIntentControllerBuilder left, IIntentControllerBuilder right) =
                await AddTwoControllersAsync(context).ConfigureAwait(false);
            fixture.Manager.StartIntentControllerHosts();
            SubmitAccepted(context, left, "left-only");
            SubmitAccepted(context, right, "right-only");

            await WaitAsync(() => leftExecutor.Records.Count == 1 &&
                rightExecutor.Records.Count == 1).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(leftExecutor.Records, Is.EqualTo(new[]
                {
                    new ExecutionRecord("left-only", left.State.NodeId, "LeftArm")
                }));
                Assert.That(rightExecutor.Records, Is.EqualTo(new[]
                {
                    new ExecutionRecord("right-only", right.State.NodeId, "RightArm")
                }));
                Assert.That(leftExecutor.CapabilityRequests, Is.EqualTo(s_leftController));
                Assert.That(rightExecutor.CapabilityRequests, Is.EqualTo(s_rightController));
            });
        }

        [TestCase("direct", true, TestName = "DirectContextPublishesEnabledAttestedOptions")]
        [TestCase("shared", true, TestName = "SharedDiPublishesEnabledAttestedOptions")]
        [TestCase("named", true, TestName = "NamedDiPublishesEnabledAttestedOptions")]
        [TestCase("fluent", true, TestName = "FluentExecutorPublishesEnabledAttestedOptions")]
        [TestCase("direct", false, TestName = "DirectContextDoesNotEnableUnrequestedProviderOptions")]
        [Property("CTT", "CTT-RI-Base-03")]
        [Property("CTT", "CTT-RI-Base-04")]
        [Property("CTT", "CTT-RI-Base-06")]
        public async Task SelectedExecutorPublishesRequestedOptions(string entryPoint, bool enabled)
        {
            const string controllerName = "Arm";
            var executor = new AttestingExecutor(static _ => WaitCapabilities(optional: true));
            var decoy = new AttestingExecutor(static _ => WaitCapabilities());
            var services = new ServiceCollection();
            IOpcUaServerBuilder hosting = services.AddOpcUa().AddServer(static _ => { }).AddRobotIntent();
            services.AddSingleton<IIntentExecutor>(entryPoint == "shared" ? executor : decoy);
            if (entryPoint != "shared")
            {
                hosting.AddRobotIntentExecutor(controllerName, entryPoint == "named" ? executor : decoy);
            }

            using ServiceProvider provider = services.BuildServiceProvider();
            await using var fixture = new RobotIntentFixture(provider);
            await fixture.StartAsync().ConfigureAwait(false);
            IRobotIntentBuildContext context = entryPoint == "direct"
                ? fixture.Manager.CreateRobotIntentBuildContext(executor)
                : fixture.Manager.CreateRobotIntentBuildContext();
            IIntentControllerBuilder controller = await context.AddIntentControllerAsync(
                controllerName,
                builder =>
                {
                    if (entryPoint == "fluent")
                    {
                        builder.WithExecutor(executor);
                    }
                    builder.Accepts<WaitIntentDataType>(
                        pauseSupported: enabled,
                        retrySupported: enabled,
                        supportedBufferModes: [BufferModeEnum.Aborting],
                        supportedBlockingModes: [BlockingModeEnum.None]);
                    if (enabled)
                    {
                        builder.State.Capabilities!.MissionsSupported!.Value = true;
                        builder.State.Capabilities.MissionHorizonSupported!.Value = true;
                        builder.State.Capabilities.MissionBranchingSupported!.Value = true;
                    }
                }).ConfigureAwait(false);

            IntentControllerState state = controller.State;
            IntentCapabilitiesState capabilities = state.Capabilities!;
            IntentCapabilityDataType entry = capabilities.SupportedIntents!.Value.ToList().Single();
            string[] expectedFacets = enabled
                ? ["RI-Base", "RI-Wait", "RI-Pause", "RI-Retry", "RI-Mission",
                    "RI-Mission-Horizon", "RI-Mission-Branching"]
                : s_minimalFacets;
            string[] optionalMethods =
                ["Pause", "Resume", "Retry", "SubmitMission", "CancelMission", "UpdateMission"];
            var children = new List<BaseInstanceState>();
            state.GetChildren(context.Context, children);
            MethodState[] methods = [.. children.OfType<MethodState>().Where(
                method => optionalMethods.Contains(method.BrowseName.Name!))];

            Assert.Multiple(() =>
            {
                Assert.That(executor.CapabilityRequests, Is.EqualTo(s_armController));
                Assert.That(decoy.CapabilityRequests, Is.Empty);
                Assert.That(fixture.Manager.FindPredefinedNode<IntentControllerState>(state.NodeId),
                    Is.SameAs(state));
                Assert.That(fixture.Manager.GetIntentControllerHost(state.NodeId), Is.SameAs(controller.Host));
                Assert.That(entry.IntentType, Is.EqualTo(ExpandedNodeId.ToNodeId(
                    new WaitIntentDataType().TypeId, context.Context.NamespaceUris)));
                Assert.That(entry.SupportedBufferModes.ToList(), Is.EqualTo(s_abortingBuffer));
                Assert.That(entry.SupportedBlockingModes.ToList(), Is.EqualTo(s_nonBlocking));
                Assert.That(entry.CancelSupported, Is.True);
                Assert.That(entry.PauseSupported, Is.EqualTo(enabled));
                Assert.That(entry.RetrySupported, Is.EqualTo(enabled));
                Assert.That(capabilities.SupportedFacets!.Value.ToList(), Is.EqualTo(expectedFacets));
                Assert.That(capabilities.MissionsSupported!.Value, Is.EqualTo(enabled));
                Assert.That(capabilities.MissionHorizonSupported!.Value, Is.EqualTo(enabled));
                Assert.That(capabilities.MissionBranchingSupported!.Value, Is.EqualTo(enabled));
                Assert.That(methods.Select(static method => method.BrowseName.Name),
                    Is.EquivalentTo(enabled ? optionalMethods : []));
                Assert.That(methods.All(method => ReferenceEquals(
                    fixture.Manager.FindPredefinedNode<MethodState>(method.NodeId), method)), Is.True);
            });
        }

        [TestCase(true, TestName = "NamedDiExecutorCannotBorrowSharedOrSiblingAttestation")]
        [TestCase(false, TestName = "SharedDiExecutorCannotBorrowAnotherControllersAttestation")]
        [Property("CTT", "CTT-RI-Base-04")]
        public async Task DiAttestationIsControllerScoped(bool named)
        {
            RobotIntentProviderCapabilities leftReport = WaitCapabilities(optional: true) with
            {
                Facets = ["RI-Base", "RI-Wait"]
            };
            var leftExecutor = new AttestingExecutor(_ => leftReport);
            var rightExecutor = new AttestingExecutor(static _ => WaitCapabilities());
            var sharedExecutor = new AttestingExecutor(name => named || name == "LeftArm"
                ? leftReport
                : WaitCapabilities());
            var services = new ServiceCollection();
            IOpcUaServerBuilder hosting = services.AddOpcUa().AddServer(static _ => { }).AddRobotIntent();
            if (named)
            {
                hosting.AddRobotIntentExecutor("LeftArm", leftExecutor)
                    .AddRobotIntentExecutor("RightArm", rightExecutor);
            }
            services.AddSingleton<IIntentExecutor>(sharedExecutor);
            using ServiceProvider provider = services.BuildServiceProvider();
            await using var fixture = new RobotIntentFixture(provider);
            await fixture.StartAsync().ConfigureAwait(false);
            IRobotIntentBuildContext context = fixture.Manager.CreateRobotIntentBuildContext();

            IIntentControllerBuilder left = await context.AddIntentControllerAsync(
                "LeftArm",
                static builder => builder.Accepts<WaitIntentDataType>(pauseSupported: true)).ConfigureAwait(false);
            await AssertUnpublishedAsync(
                fixture.Manager,
                context,
                "RightArm",
                static builder => builder.Accepts<WaitIntentDataType>(pauseSupported: true)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(leftExecutor.CapabilityRequests, Is.EqualTo(named ? s_leftController : []));
                Assert.That(rightExecutor.CapabilityRequests, Is.EqualTo(named ? s_rightController : []));
                Assert.That(sharedExecutor.CapabilityRequests, Is.EqualTo(named ? [] : s_bothControllers));
                Assert.That(left.State.Capabilities!.SupportedIntents!.Value.ToList().Single().PauseSupported,
                    Is.True);
                Assert.That(left.State.Capabilities.SupportedFacets!.Value.ToList(), Is.EqualTo(s_minimalFacets));
                Assert.That(fixture.Manager.GetIntentControllerHost(left.State.NodeId), Is.SameAs(left.Host));
            });
        }

        [Test]
        [Property("CTT", "CTT-RI-Base-04")]
        public async Task FluentExecutorWithoutAttestationCannotBorrowDirectOrStandaloneProvider()
        {
            var attester = new AttestingExecutor(static _ => WaitCapabilities());
            IIntentExecutor opaque = Mock.Of<IIntentExecutor>();
            ServiceCollection services = CreateServices();
            services.AddSingleton<IRobotIntentCapabilityProvider>(attester);
            using ServiceProvider provider = services.BuildServiceProvider();
            await using var fixture = new RobotIntentFixture(provider);
            await fixture.StartAsync().ConfigureAwait(false);
            IRobotIntentBuildContext context = fixture.Manager.CreateRobotIntentBuildContext(attester);

            await AssertUnpublishedAsync(
                fixture.Manager,
                context,
                "FluentArm",
                builder => builder.WithExecutor(opaque).Accepts<WaitIntentDataType>()).ConfigureAwait(false);

            Assert.That(attester.CapabilityRequests, Is.Empty);
        }

        [TestCase("intent", TestName = "DirectContextRejectsUnattestedIntentType")]
        [TestCase("buffer", TestName = "DirectContextRejectsUnattestedBufferMode")]
        [TestCase("blocking", TestName = "DirectContextRejectsUnattestedBlockingMode")]
        [TestCase("cancel", TestName = "DirectContextRejectsUnattestedCancel")]
        [TestCase("pause", TestName = "DirectContextRejectsUnattestedPause")]
        [TestCase("retry", TestName = "DirectContextRejectsUnattestedRetry")]
        [Property("CTT", "CTT-RI-Base-03")]
        [Property("CTT", "CTT-RI-Base-04")]
        public async Task DirectContextRejectsUnattestedIntentDeclaration(string missing)
        {
            RobotIntentProviderCapabilities report = WaitCapabilities(optional: true);
            DeclaredCapability wait = report.Intents.ToList().Single();
            report = report with
            {
                Intents = missing switch
                {
                    "intent" => [wait with { IntentType = new JointMoveIntentDataType().TypeId }],
                    "buffer" => [wait with { SupportedBufferModes = [BufferModeEnum.Aborting] }],
                    "blocking" => [wait with { SupportedBlockingModes = [BlockingModeEnum.None] }],
                    "cancel" => [wait with { CancelSupported = false }],
                    "pause" => [wait with { PauseSupported = false }],
                    "retry" => [wait with { RetrySupported = false }],
                    _ => throw new ArgumentOutOfRangeException(nameof(missing))
                }
            };
            var executor = new AttestingExecutor(_ => report);
            using ServiceProvider provider = CreateServices().BuildServiceProvider();
            await using var fixture = new RobotIntentFixture(provider);
            await fixture.StartAsync().ConfigureAwait(false);
            IRobotIntentBuildContext context = fixture.Manager.CreateRobotIntentBuildContext(executor);

            await AssertUnpublishedAsync(
                fixture.Manager,
                context,
                "RefusedArm",
                static builder => builder.Accepts<WaitIntentDataType>(
                    pauseSupported: true, retrySupported: true)).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(executor.CapabilityRequests, Is.EqualTo(s_refusedController));
                Assert.That(executor.Records, Is.Empty);
            });
        }

        [Test]
        public async Task MissingExecutorStillFailsAtBuildTime()
        {
            ServiceCollection services = CreateServices();
            using ServiceProvider provider = services.BuildServiceProvider();
            await using var fixture = new RobotIntentFixture(provider);
            await fixture.StartAsync().ConfigureAwait(false);
            IRobotIntentBuildContext context = fixture.Manager.CreateRobotIntentBuildContext();

            Exception? error = null;
            try
            {
                await context.AddIntentControllerAsync(
                    "NoExecutor",
                    static controller => controller.Accepts<WaitIntentDataType>()).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                error = ex;
            }

            Assert.That(error, Is.TypeOf<InvalidOperationException>()
                .With.Message.Contains("No Robot Intent executor is registered"));
            Assert.That(GetControllerChildren(context), Is.Empty);
            Assert.That(fixture.Manager.IntentControllerHosts.ToList(), Is.Empty);
        }

        private static ServiceCollection CreateServices()
        {
            var services = new ServiceCollection();
            services.AddOpcUa().AddServer(static _ => { }).AddRobotIntent();
            return services;
        }

        private static RobotIntentProviderCapabilities WaitCapabilities(bool optional = false)
        {
            return new RobotIntentProviderCapabilities
            {
                Intents =
                [
                    new DeclaredCapability
                    {
                        IntentType = new WaitIntentDataType().TypeId,
                        PauseSupported = optional,
                        RetrySupported = optional
                    }
                ],
                Facets = optional
                    ? ["RI-Base", "RI-Wait", "RI-Pause", "RI-Retry", "RI-Mission",
                        "RI-Mission-Horizon", "RI-Mission-Branching"]
                    : ["RI-Base", "RI-Wait"]
            };
        }

        private static async Task AssertUnpublishedAsync(
            RobotIntentNodeManager manager,
            IRobotIntentBuildContext context,
            string name,
            Action<IIntentControllerBuilder> configure)
        {
            string[] before = GetControllerChildren(context);
            IntentControllerHost[] hosts = [.. manager.IntentControllerHosts];
            IntentControllerState? rejected = null;
            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
            {
                await context.AddIntentControllerAsync(name, builder =>
                {
                    rejected = builder.State;
                    configure(builder);
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadConfigurationError));
                Assert.That(error.Message, Does.Contain(name));
                Assert.That(GetControllerChildren(context), Is.EqualTo(before));
                Assert.That(rejected!.NodeId.IsNull, Is.False);
                Assert.That(manager.FindPredefinedNode<NodeState>(rejected.NodeId), Is.Null);
                Assert.That(manager.IntentControllerHosts.ToList(), Is.EqualTo(hosts));
            });
        }

        private static string[] GetControllerChildren(IRobotIntentBuildContext context)
        {
            var children = new List<BaseInstanceState>();
            context.Root.Controllers!.GetChildren(context.Context, children);
            return [.. children.Select(static child => child.BrowseName.Name!)];
        }

        private static async ValueTask<(IIntentControllerBuilder Left, IIntentControllerBuilder Right)>
            AddTwoControllersAsync(IRobotIntentBuildContext context)
        {
            IIntentControllerBuilder left = await context.AddIntentControllerAsync(
                "LeftArm",
                static controller => controller.Accepts<WaitIntentDataType>()).ConfigureAwait(false);
            IIntentControllerBuilder right = await context.AddIntentControllerAsync(
                "RightArm",
                static controller => controller.Accepts<WaitIntentDataType>()).ConfigureAwait(false);
            return (left, right);
        }

        private static void SubmitAccepted(
            IRobotIntentBuildContext context,
            IIntentControllerBuilder controller,
            string intentId)
        {
            var sessionId = new NodeId(intentId + "-session", 2);
            Assert.That(controller.Host.RequestControl(context.Context, sessionId, out _), Is.True);
            IntentAdmission admission = controller.Host.SubmitIntent(context.Context, sessionId, new WaitIntentDataType
            {
                IntentId = intentId,
                Duration = 1.0
            });
            Assert.That(admission.Accepted, Is.True);
        }

        private static async Task WaitAsync(Func<bool> condition)
        {
            for (int ii = 0; ii < 500; ii++)
            {
                if (condition())
                {
                    return;
                }
                await Task.Delay(10).ConfigureAwait(false);
            }
            Assert.Fail("timed out waiting for the expected condition");
        }

        private readonly record struct ExecutionRecord(string IntentId, NodeId ControllerId, string ControllerName);

        private sealed class AttestingExecutor : IIntentExecutor, IRobotIntentCapabilityProvider
        {
            public AttestingExecutor(Func<string, RobotIntentProviderCapabilities> report)
            {
                m_report = report;
            }

            public List<string> CapabilityRequests { get; } = [];

            public ConcurrentQueue<ExecutionRecord> Records { get; } = new();

            public ValueTask<RobotIntentProviderCapabilities> GetCapabilitiesAsync(
                string controllerName,
                CancellationToken cancellationToken)
            {
                CapabilityRequests.Add(controllerName);
                return new ValueTask<RobotIntentProviderCapabilities>(m_report(controllerName));
            }

            public ValueTask<IntentOutcome> ExecuteAsync(
                IntentExecution execution,
                CancellationToken cancellationToken)
            {
                Records.Enqueue(new ExecutionRecord(
                    execution.IntentId,
                    execution.ControllerId,
                    execution.ControllerName));
                return new ValueTask<IntentOutcome>(IntentOutcome.Success);
            }

            public bool CanCancel(IntentExecution execution)
            {
                return true;
            }

            private readonly Func<string, RobotIntentProviderCapabilities> m_report;
        }

        private sealed class RobotIntentFixture : IAsyncDisposable
        {
            public RobotIntentFixture(IServiceProvider services)
            {
                m_services = services;
            }

            public RobotIntentNodeManager Manager { get; private set; } = null!;

            public async Task StartAsync()
            {
                m_fixture = new ServerFixture<StandardServer>(telemetry => new StandardServer(telemetry))
                {
                    AutoAccept = true,
                    SecurityNone = true
                };
                StandardServer server = await m_fixture.StartAsync().ConfigureAwait(false);
                Manager = new RobotIntentNodeManager(
                    server.CurrentInstance.AsNodeProviderContext(),
                    m_fixture.Config,
                    new IRobotIntentModelProvider[] { new RobotIntentModelProvider() },
                    new RobotIntentServerOptions(),
                    null,
                    m_services);
                await Manager.CreateAddressSpaceAsync(new Dictionary<NodeId, IList<IReference>>())
                    .ConfigureAwait(false);
            }

            public async ValueTask DisposeAsync()
            {
                if (Manager != null)
                {
                    await Manager.DisposeAsync().ConfigureAwait(false);
                }
                if (m_fixture != null)
                {
                    await m_fixture.StopAsync().ConfigureAwait(false);
                }
            }

            private readonly IServiceProvider m_services;
            private ServerFixture<StandardServer>? m_fixture;
        }

        private static readonly string[] s_armController = ["Arm"];
        private static readonly string[] s_leftController = ["LeftArm"];
        private static readonly string[] s_rightController = ["RightArm"];
        private static readonly string[] s_bothControllers = ["LeftArm", "RightArm"];
        private static readonly string[] s_refusedController = ["RefusedArm"];
        private static readonly string[] s_minimalFacets = ["RI-Base", "RI-Wait"];
        private static readonly BufferModeEnum[] s_abortingBuffer = [BufferModeEnum.Aborting];
        private static readonly BlockingModeEnum[] s_nonBlocking = [BlockingModeEnum.None];
    }
}
