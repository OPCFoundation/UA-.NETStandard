// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.Types;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        /// <inheritdoc/>
        public override async ValueTask DeleteAddressSpaceAsync(CancellationToken cancellationToken = default)
        {
            await base.DeleteAddressSpaceAsync(cancellationToken).ConfigureAwait(false);
            EndLocalDatasetBinding();
        }

        private DatasetState? BuildLocalDataset()
        {
            if (m_localDataset is not { } publication)
            {
                return null;
            }

            ByteString digest = publication.Bind(m_localDatasetOwner);
            var dataset = new DatasetState(null);
            var browseName = new QualifiedName("LocalDataset", NamespaceIndex);
            dataset.Create(SystemContext, NewLocalDatasetNodeId(), browseName, new LocalizedText(browseName.Name),
                false);

            Child<PropertyState<string>>(dataset, BrowseNames.DatasetId).Value = publication.DatasetId;
            Child<PropertyState<string>>(dataset, BrowseNames.Version).Value = publication.Version;
            Child<PropertyState<DatasetSourceEnum>>(dataset, BrowseNames.SourceKind).Value = publication.SourceKind;
            Child<PropertyState<ulong>>(dataset, BrowseNames.SampleCount).Value = publication.SampleCount;
            Child<PropertyState<ByteString>>(dataset, BrowseNames.Digest).Value = digest;

            ProtectLocalPublicationNode(dataset, dataset, publication);
            var properties = new List<BaseInstanceState>();
            dataset.GetChildren(SystemContext, properties);
            foreach (BaseInstanceState property in properties)
            {
                property.NodeId = NewLocalDatasetNodeId();
                ProtectLocalPublicationNode(dataset, property, publication);
            }
            Child<FolderState>(m_root!, BrowseNames.Datasets).AddChild(dataset);
            return dataset;
        }

        private void ProtectLocalPublicationNode(
            DatasetState dataset,
            NodeState node,
            AILocalDatasetPublication publication)
        {
            node.IsPartOfTypeHierarchy = false;
            node.WriteMask = AttributeWriteMask.None;
            node.UserWriteMask = AttributeWriteMask.None;

            NodeAttributeEventHandler<ArrayOf<RolePermissionType>>? readRoles = node.OnReadRolePermissions;
            node.OnReadRolePermissions = (context, target, ref permissions) =>
            {
                if (!CanReadLocalDataset(context, dataset, target, publication))
                {
                    permissions = s_deniedPermissions;
                    return ServiceResult.Good;
                }

                return readRoles?.Invoke(context, target, ref permissions) ?? ServiceResult.Good;
            };

            if (node is BaseVariableState variable)
            {
                variable.AccessLevel = AccessLevels.CurrentRead;
                variable.UserAccessLevel = AccessLevels.CurrentRead;
                Variant frozen = variable.WrappedValue;
                variable.ValueSource = new CallbackValueSource((context, target, _) =>
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    return ValueTask.FromResult(CanReadLocalDataset(context.SystemContext, dataset, target, publication)
                        ? new ValueReadResult(frozen)
                        : new ValueReadResult(Variant.Null) { Result = StatusCodes.BadUserAccessDenied });
                });
            }
        }

        private bool CanReadLocalDataset(
            ISystemContext context,
            DatasetState dataset,
            NodeState target,
            AILocalDatasetPublication publication)
        {
            // Both identities must still name the same authenticated user. The effective identity can change
            // independently of the token used to activate the Session.
            return context is ServerSystemContext
            {
                OperationContext:
                {
                    Session: { } session,
                    ChannelContext.EndpointDescription.SecurityMode: MessageSecurityMode.SignAndEncrypt
                } operation
            } &&
                ReferenceEquals(operation.UserIdentity, session.EffectiveIdentity) &&
                session.IdentityToken is { Token: UserNameIdentityToken user } &&
                string.Equals(publication.OwnerUserName, user.UserName, StringComparison.Ordinal) &&
                TryGetCaller(context, out _, out string? callerKey) &&
                callerKey is not null &&
                operation.UserIdentity.TokenHandler is { } effectiveToken &&
                ClientUserIdResolver.TryResolveContinuityKey(
                    effectiveToken, operation.UserIdentity, out string? effectiveKey) &&
                string.Equals(callerKey, effectiveKey, StringComparison.Ordinal) &&
                ReferenceEquals(FindPredefinedNode<DatasetState>(dataset.NodeId), dataset) &&
                ReferenceEquals(FindPredefinedNode<NodeState>(target.NodeId), target) &&
                publication.IsCurrent(m_localDatasetOwner);
        }

        private NodeId NewLocalDatasetNodeId()
        {
            // An old instance identifier must not resolve to a new publication after a restart.
            return new NodeId(Guid.NewGuid(), NamespaceIndex);
        }

        private void EndLocalDatasetBinding()
        {
            m_localDataset?.EndBinding(m_localDatasetOwner);
        }

        private readonly AILocalDatasetPublication? m_localDataset;
        private readonly object m_localDatasetOwner = new();
    }
}
