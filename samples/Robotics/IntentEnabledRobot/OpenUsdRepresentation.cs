// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.OpenUsd;
using Opc.Ua.OpenUsd.Samples;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;
using ReferenceTypeIds = Opc.Ua.ReferenceTypeIds;

namespace Robotics.IntentEnabledRobot
{
    /// <summary>
    /// Registers the hosted stage for the intent sample.
    /// </summary>
    public static class IntentOpenUsdHosting
    {
        /// <summary>
        /// The workbench, arm and gripper.
        /// </summary>
        internal static SampleOpenUsdStage Stage { get; } = new("intent-robots", "BenchStage",
            [("Bench.usda", ["arm.usda", "gripper.usda"]), ("arm.usda", []), ("gripper.usda", [])]);

        /// <summary>
        /// Adds the sample's Registry and hosted stage.
        /// </summary>
        public static IOpcUaServerBuilder AddIntentOpenUsd(this IOpcUaServerBuilder builder)
        {
            return Stage.Register(builder);
        }
    }

    /// <summary>
    /// Publishes the OpenUSD representation for the minimal Robot Intent sample.
    /// </summary>
    public sealed partial class IntentRobotCell
    {
        private async ValueTask MaterialiseOpenUsdFacilityAsync(CancellationToken cancellationToken)
        {
            if (m_openUsdMounts is not null)
            {
                (m_openUsdRoot, m_cellStage) = await IntentOpenUsdHosting.Stage
                    .PublishAsync(m_openUsdMounts, cancellationToken).ConfigureAwait(false);
                m_logger.MaterialisedOpenUsdFacility(m_openUsdRoot.NodeId, m_cellStage.NodeId);
            }
        }

        private async ValueTask MaterialiseRepresentationsAsync(CancellationToken cancellationToken)
        {
            if (m_cellStage == null || m_openUsdRoot == null)
            {
                return;
            }

            ushort usdNs = (ushort)Manager.Context.NamespaceUris.GetIndex(Opc.Ua.OpenUsd.Namespaces.OpenUSD);
            List<OpenUsdRepresentationState> representations = [];

            OpenUsdRepresentationState controllerRep = AttachRepresentation(
                Controller.State, "/World/IntentCommand", usdNs);
            CreateBinding(controllerRep, usdNs, "GripperOpenSignal", GuidFor("gripper-open"),
                m_gripperOpenValue?.NodeId ?? NodeId.Null, "/World/IntentCommand", "inputs:gripperOpen", "bool",
                OpenUsdRenderTargetKindEnum.Custom, 1.0);
            CreateBinding(controllerRep, usdNs, "BenchLightSignal", GuidFor("bench-light"),
                m_benchLightValue?.NodeId ?? NodeId.Null, "/World", "inputs:benchLight", "bool",
                OpenUsdRenderTargetKindEnum.Custom, 1.0);
            CreateBinding(controllerRep, usdNs, "HeldPartPosition", GuidFor("payload:held:position"),
                m_heldPartPositionValue?.NodeId ?? NodeId.Null, "/World/Payloads/HeldPart", "xformOp:translate",
                "double3", OpenUsdRenderTargetKindEnum.Translation, 1.0);
            CreateBinding(controllerRep, usdNs, "HeldPartVisibility", GuidFor("payload:held:visibility"),
                m_heldPartVisibleValue?.NodeId ?? NodeId.Null, "/World/Payloads/HeldPart", "visibility", "token",
                OpenUsdRenderTargetKindEnum.Visibility, 1.0);
            for (int ii = 0; ii < s_payloadSlotPrimPaths.Length && ii < m_payloadSlotFilledValues.Count; ii++)
            {
                CreateBinding(controllerRep, usdNs, $"PayloadSlot{ii + 1:00}Visibility",
                    GuidFor($"payload:slot:{ii + 1:00}:visibility"),
                    m_payloadSlotFilledValues[ii]?.NodeId ?? NodeId.Null, s_payloadSlotPrimPaths[ii],
                    "visibility", "token", OpenUsdRenderTargetKindEnum.Visibility, 1.0);
            }
            representations.Add(controllerRep);

            int axisIndex = 0;
            foreach (global::Opc.Ua.RobotIntent.AxisState axis in Axes)
            {
                OpenUsdRepresentationState axisRep = AttachRepresentation(axis, s_axisUsd[axisIndex].PrimPath, usdNs);
                CreateBinding(
                    axisRep, usdNs, $"{s_axisUsd[axisIndex].Name}Rotation", GuidFor(s_axisUsd[axisIndex].Name),
                    axis.Position?.NodeId ?? NodeId.Null, s_axisUsd[axisIndex].PrimPath, s_axisUsd[axisIndex].RotateOp,
                    "double", OpenUsdRenderTargetKindEnum.Rotation, 1.0);
                representations.Add(axisRep);
                axisIndex++;
            }

            foreach ((string Name, string PrimPath, double X, double Y, double Z, double Rz) in s_locations)
            {
                global::Opc.Ua.RobotIntent.LocationState? state = FindLocation(Name);
                if (state == null)
                {
                    continue;
                }
                OpenUsdRepresentationState locationRep = AttachRepresentation(state, PrimPath, usdNs);
                CreateBinding(locationRep, usdNs, $"{Name}LocationNode", GuidFor("location:" + Name),
                    state.NodeId, PrimPath, "inputs:robotIntentLocation", "token",
                    OpenUsdRenderTargetKindEnum.Custom, 1.0, sourceSemanticId: "RobotIntent.Location");
                representations.Add(locationRep);
            }

            foreach (OpenUsdRepresentationState representation in representations)
            {
                _ = await Manager.AddressSpace.AddNodeAsync(
                    representation,
                    new AddNodeOptions { ParentId = representation.Parent!.NodeId, NodeIds = NodeIdAssignment.Assign },
                    cancellationToken).ConfigureAwait(false);
                if (m_openUsdRoot?.Representations is { } registry)
                {
                    await Manager.AddressSpace.AddReferenceAsync(representation.NodeId, ReferenceTypeIds.Organizes,
                        true, registry.NodeId, cancellationToken).ConfigureAwait(false);
                }
            }
            m_logger.MaterialisedRepresentations(representations.Count, LocationNodes.Count);
        }

        private global::Opc.Ua.RobotIntent.LocationState? FindLocation(string name)
        {
            foreach (global::Opc.Ua.RobotIntent.LocationState location in Locations)
            {
                if (string.Equals(location.LocationId?.Value, name, StringComparison.Ordinal))
                {
                    return location;
                }
            }
            return null;
        }

        private OpenUsdRepresentationState AttachRepresentation(NodeState owner, string primPath, ushort ns)
        {
            return AttachRepresentation(SystemContext, m_cellStage!, owner, primPath, ns);
        }

        internal static OpenUsdRepresentationState AttachRepresentation(
            ISystemContext context,
            OpenUsdStageState stage,
            NodeState owner,
            string primPath,
            ushort ns)
        {
            return context.CreateRepresentation(owner, stage.NodeId, primPath, ns);
        }

        private OpenUsdLiveBindingState CreateBinding(
            OpenUsdRepresentationState rep,
            ushort ns,
            string name,
            Guid bindingDefinitionId,
            NodeId sourceNodeId,
            string targetPrimPath,
            string targetPropertyName,
            string targetUsdTypeName,
            OpenUsdRenderTargetKindEnum? kind,
            double scale,
            string? sourceSemanticId = null)
        {
            OpenUsdLiveBindingState binding = rep.AddLiveBinding(
                SystemContext,
                ns,
                m_cellStage!.NodeId,
                name,
                bindingDefinitionId,
                sourceNodeId,
                targetPrimPath,
                targetPropertyName,
                targetUsdTypeName,
                kind,
                scale,
                sourceSemanticId: sourceSemanticId);
            AssignInstanceSubtree(binding, rep);
            return binding;
        }

        private void AssignInstanceSubtree(BaseInstanceState node, NodeState referenceRoot)
        {
            NodeId previousNodeId = SystemContext.AssignInstanceNodeId(node);
            SystemContext.AssignInstanceChildNodeIds(node, previousNodeId, referenceRoot);
        }

        private static readonly string[] s_payloadSlotPrimPaths =
        [
            "/World/Payloads/FixtureStack/Slot01",
            "/World/Payloads/FixtureStack/Slot02",
            "/World/Payloads/FixtureStack/Slot03",
            "/World/Payloads/FixtureStack/Slot04",
            "/World/Payloads/FixtureStack/Slot05",
            "/World/Payloads/FixtureStack/Slot06",
            "/World/Payloads/FixtureStack/Slot07",
            "/World/Payloads/FixtureStack/Slot08"
        ];

        private OpenUsdRootState? m_openUsdRoot;
        private OpenUsdStageState? m_cellStage;
    }

    internal static partial class OpenUsdRepresentationLog
    {
        [LoggerMessage(EventId = IntentEnabledRobotEventIds.OpenUsdRepresentation + 1,
            Level = LogLevel.Information,
            Message = "Materialised OpenUSD facility (root {RootId}, stage {StageId}).")]
        public static partial void MaterialisedOpenUsdFacility(this ILogger logger, NodeId rootId, NodeId stageId);

        [LoggerMessage(EventId = IntentEnabledRobotEventIds.OpenUsdRepresentation + 3,
            Level = LogLevel.Information,
            Message = "Materialised {RepresentationCount} OpenUSD representations with " +
                "{LocationCount} target mappings.")]
        public static partial void MaterialisedRepresentations(
            this ILogger logger, int representationCount, int locationCount);
    }
}
