// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.OpenUsd;

namespace Opc.Ua.OpenUsd.Server
{
    /// <summary>
    /// Reusable server-side authoring helpers for the draft OPC UA — OpenUSD
    /// Bindings companion model. They materialise an <c>OpenUsdRepresentation</c>
    /// AddIn on any Object, register it in the well-known discovery registry, and
    /// author live/alarm/history/command bindings (§5.4) and component/composition
    /// bindings (§5.12–5.14) on it. The mechanics are domain-agnostic; a concrete
    /// server supplies the represented nodes, prim paths, and binding parameters.
    /// </summary>
    public static class OpenUsdRepresentationAuthoring
    {
        /// <summary>
        /// Attaches an <c>OpenUsdRepresentation</c> AddIn to <paramref name="owner"/>
        /// (HasAddIn, browsable), pointing it at the given stage and prim path.
        /// The caller adds live/component bindings to the returned representation.
        /// </summary>
        /// <param name="context">The server system context.</param>
        /// <param name="owner">The Object the representation is attached to.</param>
        /// <param name="stage">NodeId of the target <c>OpenUsdStage</c>.</param>
        /// <param name="primPath">USD prim path the represented Object maps to.</param>
        /// <param name="ns">The OpenUSD companion namespace index.</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="context"/> or <paramref name="owner"/> is <see langword="null"/>.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="context"/> does not supply a NodeId factory.
        /// </exception>
        public static OpenUsdRepresentationState CreateRepresentation(
            this ISystemContext context,
            NodeState owner,
            NodeId stage,
            string primPath,
            ushort ns)
        {
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }
            if (owner is null)
            {
                throw new ArgumentNullException(nameof(owner));
            }

            _ = context.RequireNodeIdFactory();
            OpenUsdRepresentationState rep = context
                .CreateInstanceOfOpenUsdRepresentationType(
                    owner,
                    new QualifiedName("OpenUsdRepresentation", ns));
            // The instance factory leaves ReferenceTypeId = Null. The representation is
            // an AddIn, so it is mounted with HasAddIn rather than plain HasComponent:
            // HasAddIn is a subtype of HasComponent, so it stays browsable and still
            // aggregates, while saying which of the two it is.
            rep.ReferenceTypeId = ReferenceTypeIds.HasAddIn;
            owner.AddChild(rep);
            rep.CreateOrReplaceStage(context, null!).Value = stage;
            rep.CreateOrReplacePrimPath(context, null!).Value = primPath;
            return rep;
        }

        /// <summary>
        /// Adds the Organizes reference pair between the discovery registry
        /// (<c>Server/OpenUSD/Representations</c>) and a representation, so a generic
        /// connector discovers it without any domain knowledge (spec §4.2).
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="representation"/> is <see langword="null"/>.
        /// </exception>
        public static void RegisterInDiscovery(
            this OpenUsdRepresentationState representation,
            FolderState registry)
        {
            if (representation is null)
            {
                throw new ArgumentNullException(nameof(representation));
            }
            if (registry == null)
            {
                return;
            }
            registry.AddReference(ReferenceTypeIds.Organizes, false, representation.NodeId);
            representation.AddReference(ReferenceTypeIds.Organizes, true, registry.NodeId);
        }

        /// <summary>
        /// Authors a live binding on a representation. The <c>&lt;Binding&gt;</c>
        /// placeholder is instantiated then retyped to the concrete intent subtype
        /// (§5.4): ValueChange (default), Alarm, History, or Command. Common members
        /// are set on the base; intent-specific members (alarm aspect, command
        /// target/trigger) are added on the retyped subtype instance.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="context"/> is <see langword="null"/>;
        /// <paramref name="representation"/> is <see langword="null"/>.
        /// </exception>
        public static OpenUsdLiveBindingState AddLiveBinding(
            this OpenUsdRepresentationState representation,
            ISystemContext context,
            ushort ns,
            NodeId targetStage,
            string name,
            Guid bindingDefinitionId,
            NodeId sourceNodeId,
            string targetPrimPath,
            string targetPropertyName,
            string targetUsdTypeName,
            OpenUsdRenderTargetKindEnum? kind,
            double scale,
            uint bindingTypeId = Opc.Ua.OpenUsd.ObjectTypes.OpenUsdValueChangeBindingType,
            OpenUsdSignalRoleEnum signalRole = OpenUsdSignalRoleEnum.Observable,
            string? sourceSemanticId = null,
            OpenUsdAlarmAspectEnum? alarmAspect = null,
            NodeId commandTargetNodeId = default,
            string? commandTriggerPropertyName = null)
        {
            if (representation is null)
            {
                throw new ArgumentNullException(nameof(representation));
            }
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            // AddBinding_Placeholder instantiates the <Binding> placeholder as a HasComponent
            // child (browsable) and creates its mandatory base members. The binding
            // intent is the concrete subtype (§5.4): retype the instance to the
            // requested OpenUsd{ValueChange,Alarm,History,Command}BindingType.
            OpenUsdLiveBindingState b = representation.AddBinding_Placeholder(context, new QualifiedName(name, ns));
            b.TypeDefinitionId = new NodeId(bindingTypeId, ns);

            // Mandatory base members already exist on the instance; set their values.
            b.CreateOrReplaceBindingDefinitionId(context, null!).Value = new Uuid(bindingDefinitionId);
            b.CreateOrReplaceEnabled(context, null!).Value = true;
            b.CreateOrReplaceTargetStage(context, null!).Value = targetStage;
            b.CreateOrReplaceTargetPrimPath(context, null!).Value = targetPrimPath;
            b.CreateOrReplaceTargetPropertyName(context, null!).Value = targetPropertyName;
            b.CreateOrReplaceTargetUsdTypeName(context, null!).Value = targetUsdTypeName;

            // Optional base members are not auto-created; supply a generated node so the
            // member carries a valid BrowseName/ReferenceType and is browsable.
            if (!sourceNodeId.IsNull)
            {
                b.CreateOrReplaceSourceNodeId(
                    context,
                    context.CreateOpenUsdLiveBindingType_SourceNodeId(b, forInstance: true))
                    .Value = sourceNodeId;
            }
            // SignalRole is always asserted; the semantic id is set when provided.
            b.CreateOrReplaceSignalRole(
                context,
                context.CreateOpenUsdLiveBindingType_SignalRole(b, forInstance: true))
                .Value = signalRole;
            if (!string.IsNullOrEmpty(sourceSemanticId))
            {
                b.CreateOrReplaceSourceSemanticId(
                    context,
                    context.CreateOpenUsdLiveBindingType_SourceSemanticId(b, forInstance: true))
                    .Value = sourceSemanticId;
            }
            // Intent-specific members live only on the concrete subtype (§5.4); add them
            // directly to the retyped instance via the subtype's member factory.
            if (alarmAspect != null)
            {
                var ap = context.CreateOpenUsdAlarmBindingType_AlarmAspect(b, forInstance: true);
                b.AddChild(ap);
                ap.Value = alarmAspect.Value;
            }
            if (!commandTargetNodeId.IsNull)
            {
                var ct = context.CreateOpenUsdCommandBindingType_CommandTargetNodeId(b, forInstance: true);
                b.AddChild(ct);
                ct.Value = commandTargetNodeId;
            }
            if (!string.IsNullOrEmpty(commandTriggerPropertyName))
            {
                var tp = context.CreateOpenUsdCommandBindingType_CommandTriggerPropertyName(b, forInstance: true);
                b.AddChild(tp);
                tp.Value = commandTriggerPropertyName;
            }
            if (kind != null)
            {
                b.CreateOrReplaceRenderTargetKind(
                    context,
                    context.CreateOpenUsdLiveBindingType_RenderTargetKind(b, forInstance: true))
                    .Value = kind.Value;
            }
            b.CreateOrReplaceScale(
                context,
                context.CreateOpenUsdLiveBindingType_Scale(b, forInstance: true))
                .Value = scale;
            b.CreateOrReplaceBadQualityAction(
                context,
                context.CreateOpenUsdLiveBindingType_BadQualityAction(b, forInstance: true))
                .Value = OpenUsdBadQualityActionEnum.Skip;
            NodeId declarationId = context.AssignInstanceNodeId(b);
            context.AssignInstanceChildNodeIds(b, declarationId);
            return b;
        }

        /// <summary>
        /// Authors a component/composition binding on a representation. Instantiates
        /// the <c>&lt;Component&gt;</c> placeholder and sets its members (spec
        /// §5.12–5.14): cardinality, composition arc, target prim path, and the
        /// optional component representation / asset reference / dynamic tracking /
        /// cross-server location.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="context"/> is <see langword="null"/>;
        /// <paramref name="representation"/> is <see langword="null"/>.
        /// </exception>
        public static OpenUsdComponentBindingState AddComponentBinding(
            this OpenUsdRepresentationState representation,
            ISystemContext context,
            ushort ns,
            string name,
            Guid bindingDefinitionId,
            OpenUsdCardinalityEnum cardinality,
            OpenUsdCompositionArcEnum arc,
            string targetPrimPath,
            NodeId componentRepresentation = default,
            string? assetReference = null,
            bool dynamic = false,
            NodeId changeEventSource = default,
            string? componentServerUri = null,
            string? componentEndpointUrl = null,
            NodeId componentTypeDefinition = default)
        {
            return AddComponentBinding(
                representation, context, ns, name, ExpandedNodeId.Null, bindingDefinitionId, cardinality, arc,
                targetPrimPath, componentRepresentation, assetReference, dynamic, changeEventSource,
                componentServerUri, componentEndpointUrl, componentTypeDefinition);
        }

        /// <summary>
        /// Authors a component binding with the remote Object's URI-qualified identity.
        /// </summary>
        public static OpenUsdComponentBindingState AddComponentBinding(
            this OpenUsdRepresentationState representation,
            ISystemContext context,
            ushort ns,
            string name,
            ExpandedNodeId componentExpandedNodeId,
            Guid bindingDefinitionId,
            OpenUsdCardinalityEnum cardinality,
            OpenUsdCompositionArcEnum arc,
            string targetPrimPath,
            NodeId componentRepresentation = default,
            string? assetReference = null,
            bool dynamic = false,
            NodeId changeEventSource = default,
            string? componentServerUri = null,
            string? componentEndpointUrl = null,
            NodeId componentTypeDefinition = default)
        {
            if (representation is null)
            {
                throw new ArgumentNullException(nameof(representation));
            }
            if (context is null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            OpenUsdComponentBindingState b = representation.AddComponent_Placeholder(context, new QualifiedName(name, ns));
            b.CreateOrReplaceBindingDefinitionId(context, null!).Value = new Uuid(bindingDefinitionId);
            b.CreateOrReplaceEnabled(context, null!).Value = true;
            b.CreateOrReplaceCardinality(context, null!).Value = cardinality;
            b.CreateOrReplaceCompositionArc(context, null!).Value = arc;
            b.CreateOrReplaceTargetPrimPath(context, null!).Value = targetPrimPath;

            if (!componentRepresentation.IsNull)
            {
                b.CreateOrReplaceComponentRepresentation(
                    context,
                    context.CreateOpenUsdComponentBindingType_ComponentRepresentation(b, forInstance: true))
                    .Value = componentRepresentation;
            }
            if (!string.IsNullOrEmpty(assetReference))
            {
                b.CreateOrReplaceComponentAssetReference(
                    context,
                    context.CreateOpenUsdComponentBindingType_ComponentAssetReference(b, forInstance: true))
                    .Value = assetReference;
            }
            if (dynamic)
            {
                b.CreateOrReplaceDynamic(
                    context,
                    context.CreateOpenUsdComponentBindingType_Dynamic(b, forInstance: true))
                    .Value = true;
            }
            if (!changeEventSource.IsNull)
            {
                b.CreateOrReplaceChangeEventSource(
                    context,
                    context.CreateOpenUsdComponentBindingType_ChangeEventSource(b, forInstance: true))
                    .Value = changeEventSource;
            }
            if (!string.IsNullOrEmpty(componentServerUri))
            {
                b.CreateOrReplaceComponentServerUri(
                    context,
                    context.CreateOpenUsdComponentBindingType_ComponentServerUri(b, forInstance: true))
                    .Value = componentServerUri;
            }
            if (!string.IsNullOrEmpty(componentEndpointUrl))
            {
                b.CreateOrReplaceComponentEndpointUrl(
                    context,
                    context.CreateOpenUsdComponentBindingType_ComponentEndpointUrl(b, forInstance: true))
                    .Value = componentEndpointUrl;
            }
            if (!componentExpandedNodeId.IsNull)
            {
                // Instance bridge until the pinned Binding model declares this Property.
                var identity = new PropertyState<ExpandedNodeId>.Implementation<VariantBuilder>(b)
                {
                    BrowseName = new QualifiedName("ComponentExpandedNodeId", ns),
                    DisplayName = new LocalizedText("ComponentExpandedNodeId"),
                    ReferenceTypeId = ReferenceTypeIds.HasProperty,
                    TypeDefinitionId = VariableTypeIds.PropertyType,
                    DataType = Ua.DataTypeIds.ExpandedNodeId,
                    ValueRank = ValueRanks.Scalar,
                    AccessLevel = AccessLevels.CurrentRead,
                    UserAccessLevel = AccessLevels.CurrentRead,
                    Value = componentExpandedNodeId
                };
                b.AddChild(identity);
            }
            if (!componentTypeDefinition.IsNull)
            {
                b.CreateOrReplaceComponentTypeDefinition(
                    context,
                    context.CreateOpenUsdComponentBindingType_ComponentTypeDefinition(b, forInstance: true))
                    .Value = componentTypeDefinition;
            }
            NodeId declarationId = context.AssignInstanceNodeId(b);
            context.AssignInstanceChildNodeIds(b, declarationId);
            return b;
        }
    }
}
