// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Robotics.Server;
using Opc.Ua.Robotics.Server.Builders;
using Opc.Ua.RobotIntent;
using Opc.Ua.RobotIntent.Server;
using Opc.Ua.Server;
using Opc.Ua.Tests;
using RiDataTypeIds = Opc.Ua.RobotIntent.DataTypeIds;
using RiNamespaces = Opc.Ua.RobotIntent.Namespaces;

namespace Opc.Ua.Robotics.Tests
{
    /// <summary>
    /// Verifies Robot Intent method bindings accept their generated argument shape.
    /// </summary>
    [TestFixture]
    public class IntentBuilderMethodBindingTests
    {
        [SetUp]
        public void SetUp()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create(true);
            ServiceMessageContext messageContext = ServiceMessageContext.Create(telemetry);
            messageContext.NamespaceUris.Append(RiNamespaces.RobotIntent);
            messageContext.Factory.Builder.AddOpcUaRobotIntent().Commit();
            m_context = new SystemContext(telemetry)
            {
                NamespaceUris = messageContext.NamespaceUris,
                EncodeableFactory = messageContext.Factory
            };

            m_controller = CreateControllerWithBuilderMethodDefinitions();

            m_host = new IntentControllerHost(
                m_controller,
                new CompletingExecutor(),
                (_, _) => default,
                Options());
            m_host.Start(m_context);
        }

        [TearDown]
        public void TearDown()
        {
            m_host?.Dispose();
        }

        [TestCaseSource(nameof(MethodCalls))]
        public async Task BoundMethodReturnsGoodForGeneratedArgumentShape(BoundMethodCall methodCall)
        {
            (ServiceResult result, int outputCount) = await methodCall.InvokeAsync(
                m_controller,
                m_context).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result), Is.True, $"{methodCall.Name} returned {result}.");
                Assert.That(outputCount, Is.EqualTo(methodCall.GetOutputArgumentCount(m_controller)), methodCall.Name);
            });
        }

        private static IEnumerable<BoundMethodCall> MethodCalls()
        {
            yield return Call(
                "RequestControl",
                async (controller, context) =>
                {
                    Assert.That(controller.RequestControl!.OnCall, Is.Not.Null);
                    Assert.That(controller.RequestControl.InputArguments, Is.Null);
                    RequestControlMethodStateResult result = await controller.RequestControl.OnCall!(
                        new NodeCallbackContext(context),
                        controller.RequestControl,
                        controller.NodeId).ConfigureAwait(false);
                    return (result.ServiceResult, 2);
                },
                controller => controller.RequestControl!.OutputArguments!.Value.Count);
            yield return Call(
                "ReleaseControl",
                async (controller, context) =>
                {
                    Assert.That(controller.ReleaseControl!.OnCall, Is.Not.Null);
                    Assert.That(controller.ReleaseControl.InputArguments, Is.Null);
                    Assert.That(controller.ReleaseControl.OutputArguments, Is.Null);
                    var outputs = new List<Variant>();
                    ServiceResult result = await controller.ReleaseControl.InvokeOnCallAsync(
                        context,
                        controller.NodeId,
                        [],
                        outputs).ConfigureAwait(false);
                    return (result, outputs.Count);
                },
                controller => controller.ReleaseControl!.OutputArguments?.Value.Count ?? 0);
            yield return Call(
                "SubmitIntent",
                async (controller, context) =>
                {
                    Assert.That(controller.SubmitIntent!.OnCall, Is.Not.Null);
                    SubmitIntentMethodStateResult result = await controller.SubmitIntent.OnCall!(
                        new NodeCallbackContext(context),
                        controller.SubmitIntent,
                        controller.NodeId,
                        Move()).ConfigureAwait(false);
                    Assert.Multiple(() =>
                    {
                        Assert.That(result.Accepted, Is.False);
                        Assert.That(result.IntentId, Is.Empty);
                        Assert.That(result.Operation.IsNull, Is.True);
                        Assert.That(result.Failure, Is.EqualTo(IntentFailureEnum.ControlNotOwned));
                        Assert.That(result.Message.Text, Is.Not.Null.And.Not.Empty);
                    });
                    return (result.ServiceResult, 5);
                },
                controller => controller.SubmitIntent!.OutputArguments!.Value.Count);
            yield return Call(
                "CancelIntent",
                async (controller, context) =>
                {
                    Assert.That(controller.CancelIntent!.OnCall, Is.Not.Null);
                    CancelIntentMethodStateResult result = await controller.CancelIntent.OnCall!(
                        new NodeCallbackContext(context),
                        controller.CancelIntent,
                        controller.NodeId,
                        "missing",
                        StopModeEnum.OnPath).ConfigureAwait(false);
                    return (result.ServiceResult, 1);
                },
                controller => controller.CancelIntent!.OutputArguments!.Value.Count);
            yield return Call(
                "CancelAll",
                async (controller, context) =>
                {
                    Assert.That(controller.CancelAll!.OnCall, Is.Not.Null);
                    CancelAllMethodStateResult result = await controller.CancelAll.OnCall!(
                        new NodeCallbackContext(context),
                        controller.CancelAll,
                        controller.NodeId,
                        StopModeEnum.OnPath).ConfigureAwait(false);
                    return (result.ServiceResult, 1);
                },
                controller => controller.CancelAll!.OutputArguments!.Value.Count);
            yield return Call(
                "Pause",
                async (controller, context) =>
                {
                    Assert.That(controller.Pause!.OnCall, Is.Not.Null);
                    PauseMethodStateResult result = await controller.Pause.OnCall!(
                        new NodeCallbackContext(context),
                        controller.Pause,
                        controller.NodeId).ConfigureAwait(false);
                    return (result.ServiceResult, 1);
                },
                controller => controller.Pause!.OutputArguments!.Value.Count);
            yield return Call(
                "Resume",
                async (controller, context) =>
                {
                    Assert.That(controller.Resume!.OnCall, Is.Not.Null);
                    ResumeMethodStateResult result = await controller.Resume.OnCall!(
                        new NodeCallbackContext(context),
                        controller.Resume,
                        controller.NodeId).ConfigureAwait(false);
                    return (result.ServiceResult, 1);
                },
                controller => controller.Resume!.OutputArguments!.Value.Count);
            yield return Call(
                "Retry",
                async (controller, context) =>
                {
                    Assert.That(controller.Retry!.OnCall, Is.Not.Null);
                    RetryMethodStateResult result = await controller.Retry.OnCall!(
                        new NodeCallbackContext(context),
                        controller.Retry,
                        controller.NodeId,
                        "missing").ConfigureAwait(false);
                    Assert.That(result.NewIntentId, Is.Empty);
                    return (result.ServiceResult, 5);
                },
                controller => controller.Retry!.OutputArguments!.Value.Count);
            yield return Call(
                "SubmitMission",
                async (controller, context) =>
                {
                    Assert.That(controller.SubmitMission!.OnCall, Is.Not.Null);
                    SubmitMissionMethodStateResult result = await controller.SubmitMission.OnCall!(
                        new NodeCallbackContext(context),
                        controller.SubmitMission,
                        controller.NodeId,
                        new MissionDataType { MissionId = Guid.NewGuid().ToString("N") }).ConfigureAwait(false);
                    return (result.ServiceResult, 5);
                },
                controller => controller.SubmitMission!.OutputArguments!.Value.Count);
            yield return Call(
                "UpdateMission",
                async (controller, context) =>
                {
                    Assert.That(controller.UpdateMission!.OnCall, Is.Not.Null);
                    UpdateMissionMethodStateResult result = await controller.UpdateMission.OnCall!(
                        new NodeCallbackContext(context),
                        controller.UpdateMission,
                        controller.NodeId,
                        "missing",
                        1,
                        [],
                        []).ConfigureAwait(false);
                    return (result.ServiceResult, 2);
                },
                controller => controller.UpdateMission!.OutputArguments!.Value.Count);
            yield return Call(
                "CancelMission",
                async (controller, context) =>
                {
                    Assert.That(controller.CancelMission!.OnCall, Is.Not.Null);
                    CancelMissionMethodStateResult result = await controller.CancelMission.OnCall!(
                        new NodeCallbackContext(context),
                        controller.CancelMission,
                        controller.NodeId,
                        "missing",
                        StopModeEnum.OnPath).ConfigureAwait(false);
                    return (result.ServiceResult, 1);
                },
                controller => controller.CancelMission!.OutputArguments!.Value.Count);
            yield return Call(
                "OpenRealTimeChannel",
                async (controller, context) =>
                {
                    Assert.That(controller.OpenRealTimeChannel!.OnCall, Is.Not.Null);
                    OpenRealTimeChannelMethodStateResult result = await controller.OpenRealTimeChannel.OnCall!(
                        new NodeCallbackContext(context),
                        controller.OpenRealTimeChannel,
                        controller.NodeId,
                        "test-channel",
                        10.0).ConfigureAwait(false);
                    return (result.ServiceResult, 5);
                },
                controller => controller.OpenRealTimeChannel!.OutputArguments!.Value.Count);
            yield return Call(
                "CloseRealTimeChannel",
                async (controller, context) =>
                {
                    Assert.That(controller.CloseRealTimeChannel!.OnCall, Is.Not.Null);
                    CloseRealTimeChannelMethodStateResult result = await controller.CloseRealTimeChannel.OnCall!(
                        new NodeCallbackContext(context),
                        controller.CloseRealTimeChannel,
                        controller.NodeId,
                        "test-channel").ConfigureAwait(false);
                    return (result.ServiceResult, 1);
                },
                controller => controller.CloseRealTimeChannel!.OutputArguments!.Value.Count);
        }

        private static BoundMethodCall Call(
            string name,
            Func<IntentControllerState, SystemContext, ValueTask<(ServiceResult Result, int OutputCount)>> invokeAsync,
            Func<IntentControllerState, int> getOutputArgumentCount)
        {
            return new BoundMethodCall(name, invokeAsync, getOutputArgumentCount);
        }

        private static IntentControllerHostOptions Options()
        {
            var options = new IntentControllerHostOptions
            {
                MissionsSupported = true,
                MissionHorizonSupported = true,
                RealTimeChannelsSupported = true,
                AxisCount = 6,
                MaxQueueDepth = 4
            };
            options.Accept(RiDataTypeIds.LinearMoveIntentDataType);
            options.Channels.Add(new DeclaredChannel
            {
                ChannelId = "test-channel",
                EndpointUrl = "udp://239.0.0.40:4840",
                Transport = RealTimeTransportEnum.OpcUaFx,
                Initiator = ChannelInitiatorEnum.Client,
                RequiredMode = OperationalModeEnum.AutomaticExternal
            });
            return options;
        }

        private IntentControllerState CreateControllerWithBuilderMethodDefinitions()
        {
            RobotIntentRootState root = OpcUaRobotIntentExtensions.CreateInstanceOfRobotIntentRootType(
                m_context,
                null!,
                new QualifiedName("RobotIntent", 1));
            root.CreateOrReplaceControllers(m_context, null);
            var context = new Mock<IRobotIntentBuildContext>(MockBehavior.Strict);
            context.SetupGet(static c => c.Context).Returns(m_context);
            context.SetupGet(static c => c.Root).Returns(root);
            context.SetupGet(static c => c.InstanceNamespaceIndex).Returns((ushort)1);
            var builder = new IntentControllerBuilder(context.Object, "Controller");
            builder.State.Capabilities!.MissionsSupported!.Value = true;
            builder.State.Capabilities.MissionHorizonSupported!.Value = true;
            builder.AddRealTimeChannel(
                "FastChannel",
                "test-channel",
                RealTimeTransportEnum.OpcUaFx,
                "udp://239.0.0.40:4840");
            builder.Accepts<LinearMoveIntentDataType>(pauseSupported: true, retrySupported: true);
            InvokeBuilderMethod(builder, "EnsureOptionalMethods");
            InvokeBuilderMethod(builder, "EnsureMethodArguments");
            return builder.State;
        }

        private static void InvokeBuilderMethod(IntentControllerBuilder builder, string methodName)
        {
            typeof(IntentControllerBuilder)
                .GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(builder, []);
        }

        private static LinearMoveIntentDataType Move()
        {
            return new LinearMoveIntentDataType
            {
                IntentId = "move",
                BufferMode = BufferModeEnum.Aborting,
                Target = new Pose3DDataType
                {
                    FrameId = "base",
                    Position = new[] { 0.1, 0.0, 0.1 },
                    Orientation = new[] { 0.0, 0.0, 0.0, 1.0 }
                }
            };
        }

        private SystemContext m_context = null!;
        private IntentControllerState m_controller = null!;
        private IntentControllerHost m_host = null!;

        public sealed record BoundMethodCall(
            string Name,
            Func<IntentControllerState, SystemContext, ValueTask<(ServiceResult Result, int OutputCount)>> InvokeAsync,
            Func<IntentControllerState, int> GetOutputArgumentCount);

        private sealed class CompletingExecutor : IIntentExecutor
        {
            public ValueTask<IntentOutcome> ExecuteAsync(
                IntentExecution execution,
                CancellationToken cancellationToken)
            {
                return new ValueTask<IntentOutcome>(IntentOutcome.Success);
            }

            public bool CanCancel(IntentExecution execution)
            {
                return true;
            }
        }
    }
}
