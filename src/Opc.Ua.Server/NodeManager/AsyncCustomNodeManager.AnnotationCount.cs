// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server.Historian;

namespace Opc.Ua.Server
{
    public partial class AsyncCustomNodeManager : IAnnotationTimestampSource
    {
        /// <inheritdoc/>
        async ValueTask<List<DateTimeUtc>> IAnnotationTimestampSource.ReadAnnotationTimestampsAsync(
            IMonitoredItem monitoredItem,
            NodeHandle handle,
            DateTimeUtc startTime,
            DateTimeUtc endTime,
            CancellationToken cancellationToken)
        {
            if (handle.Node is not BaseVariableState variable ||
                (variable.AccessLevel & AccessLevels.HistoryRead) == 0 ||
                ResolveHistorianProvider(variable) is not { } provider ||
                provider is not IHistorianAnnotationProvider annotationProvider ||
                !await provider.IsHistorizingAsync(handle.NodeId, cancellationToken).ConfigureAwait(false))
            {
                return [];
            }

            using OperationContext operationContext = MonitoredReadAuthorization.CreateContext(monitoredItem);
            ServerSystemContext context = SystemContext.Copy(operationContext);
            if (!await CanReadInitialHistoryAsync(context, handle, cancellationToken).ConfigureAwait(false))
            {
                throw new ServiceResultException(StatusCodes.BadUserAccessDenied);
            }

            return await HistorianDispatcher.ReadAnnotationTimestampsAsync(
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
                cancellationToken).ConfigureAwait(false);
        }
    }
}
