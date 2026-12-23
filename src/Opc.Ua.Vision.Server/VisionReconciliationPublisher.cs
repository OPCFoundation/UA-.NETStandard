// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Server
{
    /// <summary>
    /// Publishes immutable reconciliation records for one pipeline and retains them in acceptance order.
    /// </summary>
    internal sealed class VisionReconciliationPublisher(
        InferencePipelineState pipeline,
        FolderState records,
        IVisionInspectionReconciliationSink authorizer,
        uint capacity,
        IAddressSpaceEditor addressSpace,
        TimeProvider timeProvider) : IAsyncDisposable
    {
        /// <summary>
        /// Adds a record for an authorized reconciliation of a result retained by this pipeline.
        /// </summary>
        public async ValueTask<SubmitInspectionResultMethodStateResult> SubmitAsync(
            NodeCallbackContext context,
            MethodState method,
            NodeId objectId,
            string resultId,
            VisionResultEvaluationEnum evaluation,
            ArrayOf<VisionCharacteristicDataType> characteristics)
        {
            ServiceResult authorization = await authorizer.AuthorizeReconciliationAsync(context, pipeline.NodeId)
                .ConfigureAwait(false);
            if (authorization == null || !ServiceResult.IsGood(authorization))
            {
                return new SubmitInspectionResultMethodStateResult
                {
                    ServiceResult = authorization != null && ServiceResult.IsBad(authorization)
                        ? authorization
                        : StatusCodes.BadUserAccessDenied
                };
            }
            if (string.IsNullOrEmpty(resultId) ||
                evaluation is not (VisionResultEvaluationEnum.Undefined or VisionResultEvaluationEnum.Ok or
                    VisionResultEvaluationEnum.NotOk or VisionResultEvaluationEnum.NotDecidable))
            {
                return new SubmitInspectionResultMethodStateResult
                {
                    ServiceResult = StatusCodes.BadInvalidArgument
                };
            }
            lock (m_lifetimeLock)
            {
                if (m_stopping)
                {
                    return new SubmitInspectionResultMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadShutdown
                    };
                }
                m_submissions++;
            }

            try
            {
                CancellationToken ct = context.CancellationToken;
                await m_publicationGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return await PublishAsync(context.SystemContext, resultId, evaluation, characteristics, ct)
                        .ConfigureAwait(false);
                }
                finally
                {
                    m_publicationGate.Release();
                }
            }
            finally
            {
                lock (m_lifetimeLock)
                {
                    if (--m_submissions == 0)
                    {
                        m_drained?.TrySetResult(true);
                    }
                }
            }
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            Task? drain = null;
            lock (m_lifetimeLock)
            {
                if (m_stopping)
                {
                    return;
                }
                m_stopping = true;
                if (m_submissions != 0)
                {
                    m_drained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    drain = m_drained.Task;
                }
            }
            if (drain != null)
            {
                await drain.ConfigureAwait(false);
            }
            m_publicationGate.Dispose();
        }

        private async ValueTask<SubmitInspectionResultMethodStateResult> PublishAsync(
            ISystemContext context,
            string resultId,
            VisionResultEvaluationEnum evaluation,
            ArrayOf<VisionCharacteristicDataType> characteristics,
            CancellationToken ct)
        {
            if (!HasRetainedResult(context, resultId))
            {
                return new SubmitInspectionResultMethodStateResult { ServiceResult = StatusCodes.BadNotFound };
            }

            var measurements = new VisionCharacteristicDataType[characteristics.Count];
            for (int ii = 0; ii < measurements.Length; ii++)
            {
                if (characteristics[ii]?.Clone() is not VisionCharacteristicDataType snapshot)
                {
                    return new SubmitInspectionResultMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInvalidArgument
                    };
                }
                measurements[ii] = snapshot;
            }

            var name = new QualifiedName(Guid.NewGuid().ToString("N"), records.NodeId.NamespaceIndex);
            VisionReconciliationState record = context.CreateInstanceOfVisionReconciliationType(records, name);
            record.ReferenceTypeId = ReferenceTypeIds.Organizes;
            record.ResultId!.Value = resultId;
            record.Evaluation!.Value = evaluation;
            record.Characteristics!.Value = measurements;
            record.SubmissionTime!.Value = timeProvider.GetUtcNow().UtcDateTime;
            SetReadOnly(record.ResultId);
            SetReadOnly(record.Evaluation);
            SetReadOnly(record.Characteristics);
            SetReadOnly(record.SubmissionTime);
            ct.ThrowIfCancellationRequested();

            // Once publication starts, cancellation must not interrupt the eviction and append.
            if (m_retained.Count >= capacity)
            {
                await addressSpace.RemoveNodeAsync(m_retained.Peek(), cancellationToken: CancellationToken.None)
                    .ConfigureAwait(false);
                m_retained.Dequeue();
            }
            NodeState published = await addressSpace.AddNodeAsync(record, new AddNodeOptions
            {
                ParentId = records.NodeId,
                ReferenceTypeId = ReferenceTypeIds.Organizes,
                NodeIds = NodeIdAssignment.Assign
            }, CancellationToken.None).ConfigureAwait(false);
            m_retained.Enqueue(published);
            return new SubmitInspectionResultMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Reconciliation = published.NodeId
            };
        }

        private bool HasRetainedResult(ISystemContext context, string resultId)
        {
            var children = new List<BaseInstanceState>();
            pipeline.Results?.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                if (child is VisionResultState result &&
                    string.Equals(result.ResultId?.Value, resultId, StringComparison.Ordinal) &&
                    ReferenceEquals(addressSpace.Find(result.NodeId), result))
                {
                    return true;
                }
            }
            return false;
        }

        private static void SetReadOnly(BaseVariableState variable)
        {
            variable.AccessLevel = AccessLevels.CurrentRead;
            variable.UserAccessLevel = AccessLevels.CurrentRead;
        }

        private readonly Lock m_lifetimeLock = new();
        private readonly SemaphoreSlim m_publicationGate = new(1, 1);
        private readonly Queue<NodeState> m_retained = new();
        private TaskCompletionSource<bool>? m_drained;
        private bool m_stopping;
        private int m_submissions;
    }
}
