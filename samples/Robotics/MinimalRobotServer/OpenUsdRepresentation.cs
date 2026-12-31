// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.OpenUsd;
using Opc.Ua.OpenUsd.Samples;
using Opc.Ua.OpenUsd.Server;
using Opc.Ua.Server;
using Opc.Ua.Server.Hosting;

namespace Robotics
{
    /// <summary>
    /// Registers the hosted cell stage for the robotics sample.
    /// </summary>
    public static class RobotOpenUsdHosting
    {
        /// <summary>
        /// The cell, its robot and the attached tool.
        /// </summary>
        internal static SampleOpenUsdStage Stage { get; } = new("robots", "RobotCellStage",
            [("Cell.usda", ["robot.usda"]), ("robot.usda", ["tool.usda"]), ("tool.usda", [])]);

        /// <summary>
        /// Adds the sample's Registry and hosted stage.
        /// </summary>
        public static IOpcUaServerBuilder AddRobotOpenUsd(this IOpcUaServerBuilder builder)
        {
            return Stage.Register(builder);
        }
    }

    /// <summary>
    /// Wires the draft OPC UA — OpenUSD Bindings companion model onto the Robotics
    /// server: the well-known OpenUSD facility (stage + representation registries),
    /// a RobotCellStage descriptor, and the generic representation/binding helpers
    /// used by RobotCell.cs.
    /// </summary>
    public sealed partial class RobotCell
    {
        private OpenUsdRootState? m_openUsdRoot;
        private OpenUsdStageState? m_cellStage;

        private async ValueTask MaterialiseOpenUsdFacilityAsync(
            CancellationToken cancellationToken)
        {
            (m_openUsdRoot, m_cellStage) = await RobotOpenUsdHosting.Stage
                .PublishAsync(m_openUsdMounts, cancellationToken).ConfigureAwait(false);
            m_logger.MaterialisedOpenUsdFacility(m_openUsdRoot.NodeId, m_cellStage.NodeId);
        }

        /// <summary>
        /// Attaches an OpenUsdRepresentation AddIn to an Object and registers it in the
        /// discovery registry (Server/OpenUSD/Representations, Organizes). Returns the
        /// representation so the caller can add live/component bindings to it.
        /// </summary>
        /// <param name="owner"></param>
        /// <param name="primPath"></param>
        /// <param name="ns"></param>
        /// <returns></returns>
        private OpenUsdRepresentationState AttachRepresentation(
            NodeState owner, string primPath, ushort ns)
        {
            OpenUsdRepresentationState rep = SystemContext.CreateRepresentation(
                owner, m_cellStage!.NodeId, primPath, ns);
            return rep;
        }

        /// <summary>
        /// Adds the Organizes reference pair between the discovery registry and a
        /// representation, so a generic connector discovers it without domain knowledge.
        /// </summary>
        /// <param name="rep"></param>
        private ValueTask OrganiseRepresentationAsync(
            OpenUsdRepresentationState rep, CancellationToken cancellationToken)
        {
            FolderState? registry = m_openUsdRoot?.Representations;
            if (registry == null)
            {
                return default;
            }
            return Manager.AddressSpace.AddReferenceAsync(rep.NodeId, ReferenceTypeIds.Organizes, true,
                registry.NodeId, cancellationToken);
        }

        /// <summary>
        /// Instantiates the OpenUsdLiveBinding &lt;Binding&gt; placeholder as a concrete
        /// browsable child of a representation and sets its members (spec §5.4/§5.10/§5.11).
        /// Thin adapter over the reusable Opc.Ua.OpenUsd.Server authoring API: binds the
        /// cell stage and forwards. The binding-authoring logic lives in the SDK
        /// (OpenUsdRepresentationAuthoring.AddLiveBinding), not in this sample.
        /// </summary>
        /// <param name="rep"></param>
        /// <param name="ns"></param>
        /// <param name="name"></param>
        /// <param name="bindingDefinitionId"></param>
        /// <param name="sourceNodeId"></param>
        /// <param name="targetPrimPath"></param>
        /// <param name="targetPropertyName"></param>
        /// <param name="targetUsdTypeName"></param>
        /// <param name="kind"></param>
        /// <param name="scale"></param>
        /// <param name="bindingTypeId"></param>
        /// <param name="signalRole"></param>
        /// <param name="alarmAspect"></param>
        /// <param name="commandTargetNodeId"></param>
        /// <param name="commandTriggerPropertyName"></param>
        /// <returns></returns>
        private OpenUsdLiveBindingState CreateBinding(
            OpenUsdRepresentationState rep, ushort ns, string name,
            Guid bindingDefinitionId, NodeId sourceNodeId, string targetPrimPath,
            string targetPropertyName, string targetUsdTypeName,
            OpenUsdRenderTargetKindEnum? kind, double scale,
            uint bindingTypeId = Opc.Ua.OpenUsd.ObjectTypes.OpenUsdValueChangeBindingType,
            OpenUsdSignalRoleEnum signalRole = OpenUsdSignalRoleEnum.Observable,
            OpenUsdAlarmAspectEnum? alarmAspect = null,
            NodeId commandTargetNodeId = default,
            string? commandTriggerPropertyName = null)
        {
            OpenUsdLiveBindingState binding = rep.AddLiveBinding(
                SystemContext, ns, m_cellStage!.NodeId, name, bindingDefinitionId, sourceNodeId,
                targetPrimPath, targetPropertyName, targetUsdTypeName, kind, scale,
                bindingTypeId, signalRole, alarmAspect: alarmAspect,
                commandTargetNodeId: commandTargetNodeId, commandTriggerPropertyName: commandTriggerPropertyName);
            AssignInstanceSubtree(binding, rep);
            return binding;
        }

        /// <summary>
        /// Declares a static local component or collection selected by its qualified BrowseName.
        /// </summary>
        /// <param name="rep"></param>
        /// <param name="ns"></param>
        /// <param name="name"></param>
        /// <param name="bindingDefinitionId"></param>
        /// <param name="cardinality"></param>
        /// <param name="arc"></param>
        /// <param name="targetPrimPath"></param>
        /// <param name="componentBrowseName">The child Object for One or the container for Many.</param>
        /// <param name="assetReference"></param>
        /// <param name="componentTypeDefinition"></param>
        private void CreateComponentBinding(
            OpenUsdRepresentationState rep, ushort ns, string name, Guid bindingDefinitionId,
            OpenUsdCardinalityEnum cardinality, OpenUsdCompositionArcEnum arc, string targetPrimPath,
            QualifiedName componentBrowseName, string? assetReference = null,
            NodeId componentTypeDefinition = default)
        {
            OpenUsdComponentBindingState binding = rep.AddComponentBinding(
                SystemContext, ns, name, bindingDefinitionId, cardinality, arc, targetPrimPath,
                assetReference: assetReference, componentTypeDefinition: componentTypeDefinition);
            binding.CreateOrReplaceComponentBrowsePath(
                SystemContext,
                SystemContext.CreateOpenUsdComponentBindingType_ComponentBrowsePath(binding, forInstance: true))
                .Value = new RelativePath
                {
                    Elements = [new RelativePathElement
                    {
                        ReferenceTypeId = ReferenceTypeIds.HasComponent,
                        IncludeSubtypes = true,
                        TargetName = componentBrowseName
                    }]
                };
            AssignInstanceSubtree(binding, rep);
        }
    }

    internal static partial class OpenUsdRepresentationLog
    {
        [LoggerMessage(EventId = MinimalRobotServerEventIds.OpenUsdRepresentation + 1,
            Level = LogLevel.Information,
            Message = "Materialised OpenUSD facility (root {RootId}, RobotCellStage {StageId}).")]
        public static partial void MaterialisedOpenUsdFacility(
            this ILogger logger, NodeId rootId, NodeId stageId);
    }
}
