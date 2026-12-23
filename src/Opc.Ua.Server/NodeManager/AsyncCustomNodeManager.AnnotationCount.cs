// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server
{
    public partial class AsyncCustomNodeManager : IAnnotationTimestampSource
    {
        /// <inheritdoc/>
        async ValueTask<AnnotationTimestamps> IAnnotationTimestampSource.ReadAnnotationTimestampsAsync(
            IMonitoredItem monitoredItem,
            NodeHandle handle,
            DateTimeUtc startTime,
            DateTimeUtc endTime,
            bool readBefore,
            bool readAfter,
            CancellationToken cancellationToken)
        {
            if (handle.Node is not BaseVariableState variable ||
                (variable.AccessLevel & AccessLevels.HistoryRead) == 0 ||
                ResolveHistorianProvider(variable) is not { } provider ||
                provider is not IHistorianAnnotationProvider annotationProvider ||
                !await provider.IsHistorizingAsync(handle.NodeId, cancellationToken).ConfigureAwait(false))
            {
                // the count is 0 without annotation history, but only for a reader of the Value.
                using OperationContext reader = await AuthorizeAnnotationReadAsync(
                    monitoredItem, handle, readsHistory: false, cancellationToken).ConfigureAwait(false);
                return AnnotationTimestamps.None;
            }

            using OperationContext operationContext = await AuthorizeAnnotationReadAsync(
                monitoredItem, handle, readsHistory: true, cancellationToken).ConfigureAwait(false);
            ServerSystemContext context = SystemContext.Copy(operationContext);
            AnnotationTimestamps annotations = await HistorianDispatcher.ReadAnnotationTimestampsAsync(
                annotationProvider,
                new HistorianOperationContext(context, operationContext, variable, HistoryUpdateType.Insert),
                new HistorianAnnotationReadRequest
                {
                    NodeId = handle.NodeId,
                    StartTime = startTime,
                    EndTime = endTime,
                    MaxValues = 0,
                    IsForward = true
                },
                readBefore,
                readAfter,
                cancellationToken).ConfigureAwait(false);

            // the identity, the channel or the policy of the node can change during the read.
            using OperationContext current = await AuthorizeAnnotationReadAsync(
                monitoredItem, handle, readsHistory: true, cancellationToken).ConfigureAwait(false);
            return annotations;
        }

        /// <summary>
        /// Checks that the subscriber may read the Value of the node, as for a sample, and its
        /// history if <paramref name="readsHistory"/> is set. This includes the AccessRestrictions of the node and its namespace, which
        /// apply to the current channel of the subscriber.
        /// </summary>
        /// <returns>The current context of the subscriber.</returns>
        /// <exception cref="ServiceResultException">The subscriber may not read them.</exception>
        private async ValueTask<OperationContext> AuthorizeAnnotationReadAsync(
            IMonitoredItem monitoredItem,
            NodeHandle handle,
            bool readsHistory,
            CancellationToken cancellationToken)
        {
            // a session whose roles cannot be evaluated again keeps grants that are no longer valid.
            if (!MonitoredReadAuthorization.TryRefreshIdentity(Server, monitoredItem.Session))
            {
                throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
            }
            OperationContext operationContext = MonitoredReadAuthorization.CreateContext(monitoredItem);
            try
            {
                ServerSystemContext context = SystemContext.Copy(operationContext);
                ServiceResult authorization = await ValidateRolePermissionsAsync(
                    operationContext, handle.NodeId, PermissionType.Read, cancellationToken).ConfigureAwait(false);
                if (!ServiceResult.IsBad(authorization))
                {
                    authorization = await MonitoredReadAuthorization.ValidateAsync(
                        this, handle.Node!, context, Attributes.Value, cancellationToken).ConfigureAwait(false);
                }
                if (!ServiceResult.IsBad(authorization) && handle.Node is BaseVariableState variable)
                {
                    // the access levels a sample is read with, which the validation above leaves to the read.
                    authorization = (variable.AccessLevel & AccessLevels.CurrentRead) == 0
                        ? StatusCodes.BadNotReadable
                        : HistorianDispatcher.ValidateUserAccessLevel(context, variable, AccessLevels.CurrentRead);
                }
                if (readsHistory && !ServiceResult.IsBad(authorization))
                {
                    authorization = await ValidateHistoryAccessAsync(context, handle, cancellationToken)
                        .ConfigureAwait(false);
                }
                if (ServiceResult.IsBad(authorization))
                {
                    throw new ServiceResultException(authorization);
                }
                return operationContext;
            }
            catch
            {
                operationContext.Dispose();
                throw;
            }
        }
    }
}
