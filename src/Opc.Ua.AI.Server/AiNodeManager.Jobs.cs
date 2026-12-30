// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        /// <summary>
        /// Starts an inference that outlives the call that asked for it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The job NodeId comes back immediately and the result arrives on the job.
        /// This is what makes a long inference usable from a client that cannot hold
        /// a call open for minutes - and, more importantly, what makes the result
        /// survive the client that requested it disconnecting.
        /// </para>
        /// <para>
        /// <c>AiJobType</c> is a Part 10 <c>ProgramStateMachineType</c>, so the
        /// lifecycle is the one clients already know: Ready, Running, and then
        /// Halted whether it succeeded or not. Nothing new to learn, which is the
        /// reason the specification reused it.
        /// </para>
        /// </remarks>
        private async ValueTask<InvokeAsyncMethodStateResult> StartJobAsync(
            ISystemContext context,
            MethodState method,
            NodeId objectId,
            ByteString payload,
            string payloadUri,
            string contentType,
            ArrayOf<KeyValuePair> parameters,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            DeploymentState? deployment = FindDeployment(objectId);
            if (deployment is null)
            {
                return new InvokeAsyncMethodStateResult
                {
                    ServiceResult = StatusCodes.BadNodeIdUnknown,
                    Job = NodeId.Null
                };
            }

            // Clause 8.4, as for Invoke: exactly one of Payload and PayloadUri.
            if (payload.IsNull == string.IsNullOrEmpty(payloadUri))
            {
                return new InvokeAsyncMethodStateResult
                {
                    ServiceResult = StatusCodes.BadInvalidArgument,
                    Job = NodeId.Null
                };
            }

            if (!string.IsNullOrEmpty(payloadUri))
            {
                return new InvokeAsyncMethodStateResult
                {
                    ServiceResult = StatusCodes.BadNotSupported,
                    Job = NodeId.Null
                };
            }

            ServiceResult access = await AuthorizeDeploymentAsync(context, deployment, method.NodeId, ct)
                .ConfigureAwait(false);
            if (!ServiceResult.IsGood(access))
            {
                return new InvokeAsyncMethodStateResult { ServiceResult = access, Job = NodeId.Null };
            }

            StatusCode validation = ValidateRequest(context, BindingFor(deployment), payload, parameters,
                out Dictionary<string, string> normalized);
            if (StatusCode.IsBad(validation))
            {
                return new InvokeAsyncMethodStateResult { ServiceResult = validation, Job = NodeId.Null };
            }

            InferenceOwner? owner = CaptureOwner(context, sessionBound: false);
            if (owner is null)
            {
                return new InvokeAsyncMethodStateResult
                {
                    ServiceResult = StatusCodes.BadUserAccessDenied,
                    Job = NodeId.Null
                };
            }

            InferenceJobState job;
            NodeId stale = NodeId.Null;

            lock (m_sync)
            {
                // Removing a running node would not stop its provider work.
                if (m_jobs.Count >= m_options.MaxRetainedJobs)
                {
                    int index = m_jobs.FindIndex(static candidate =>
                        candidate.CurrentState!.Id!.Value == Ua.ObjectIds.ProgramStateMachineType_Halted);
                    if (index < 0)
                    {
                        return new InvokeAsyncMethodStateResult
                        {
                            ServiceResult = StatusCodes.BadTooManyOperations,
                            Job = NodeId.Null
                        };
                    }
                    InferenceJobState completed = m_jobs[index];
                    stale = completed.NodeId;
                    Child<FolderState>(m_root!, BrowseNames.Jobs).RemoveChild(completed);
                    m_jobs.RemoveAt(index);
                }

                string jobId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

                job = new InferenceJobState(null);
                SystemContext.CreateInstance(
                    job,
                    new QualifiedName("Job_" + jobId, NamespaceIndex),
                    new LocalizedText("Job " + jobId));

                Child<PropertyState<string>>(job, BrowseNames.JobId).Value = jobId;
                Child<PropertyState<NodeId>>(job, BrowseNames.Deployment).Value =
                    deployment.NodeId;
                Child<PropertyState<ByteString>>(job, BrowseNames.RequestPayload).Value = payload;
                Child<PropertyState<string>>(job, BrowseNames.RequestContentType).Value =
                    contentType;
                Child<PropertyState<DateTimeUtc>>(job, BrowseNames.StartedAt).Value =
                    DateTime.UtcNow;
                Child<PropertyState<double>>(job, BrowseNames.Progress).Value = 0;

                // Materialised before the node is indexed, for the same reason the
                // transfer does it: a member created after the fact is invisible to
                // a client, and a job whose result never appears is a worse failure
                // than one that fails.
                Child<PropertyState<ByteString>>(job, BrowseNames.ResponsePayload);
                Child<PropertyState<string>>(job, BrowseNames.ResponseContentType);
                Child<PropertyState<NodeId>>(job, BrowseNames.ModelUsed);
                Child<PropertyState<UsageDataType>>(job, BrowseNames.Usage);
                Child<PropertyState<FinishReasonEnum>>(job, BrowseNames.FinishReason);
                Child<PropertyState<LocalizedText>>(job, BrowseNames.LastError);
                Child<PropertyState<DateTimeUtc>>(job, BrowseNames.FinishedAt);

                job.CurrentState!.Value = new LocalizedText("Running");
                job.CurrentState!.Id!.Value = Ua.ObjectIds.ProgramStateMachineType_Running;

                ProtectOwnedTree(job, owner);
                Child<FolderState>(m_root!, BrowseNames.Jobs).AddChild(job);
                AddressSpace.AddNode(job, new AddNodeOptions { EmitModelChange = false });
                m_jobs.Add(job);
            }

            // Fire and forget by design: the caller has its NodeId and the result
            // belongs to the job. Faults are recorded on the job rather than thrown
            // into a void, so an unobserved task cannot swallow one.
            byte[] body = payload.Memory.ToArray();
            OperationContext? operation = (context as ServerSystemContext)?.OperationContext;
            ISession? session = operation?.Session;
            SecureChannelContext? channel = operation?.ChannelContext;
            NodeId methodId = method.NodeId;
            _ = Task.Run(
                () => RunJobAsync(job, deployment, methodId, owner, session, channel, body, contentType, normalized),
                CancellationToken.None);

            if (!stale.IsNull)
            {
                // Once the new job is published, client cancellation cannot abandon cleanup.
                await AddressSpace.RemoveNodeAsync(stale, CancellationToken.None).ConfigureAwait(false);
            }

            return new InvokeAsyncMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Job = job.NodeId
            };
        }

        private async Task RunJobAsync(
            InferenceJobState job,
            DeploymentState deployment,
            NodeId methodId,
            InferenceOwner owner,
            ISession? session,
            SecureChannelContext? channel,
            byte[] payload,
            string contentType,
            IReadOnlyDictionary<string, string> parameters)
        {
            try
            {
                // The delay exists so a client can observe Running before Halted.
                // A job that completes before its NodeId reaches the caller would
                // demonstrate nothing about the lifecycle it is here to show.
                if (m_options.AsyncInferenceDelay > TimeSpan.Zero)
                {
                    await Task.Delay(m_options.AsyncInferenceDelay).ConfigureAwait(false);
                }

                // The admitting Call has returned. Use a fresh authorization snapshot, not its
                // disposed request lifetime or the identity that was effective before the delay.
                using OperationContext? dispatch = session != null && channel != null
                    ? new OperationContext(
                        new RequestHeader(), channel, RequestType.Call, RequestLifetime.None, session)
                    : null;
                ServerSystemContext caller = dispatch == null ? SystemContext : SystemContext.Copy(dispatch);
                if (!owner.SessionId.IsNull &&
                    (dispatch?.ChannelContext == null ||
                        dispatch.Session.SecureChannelId != dispatch.ChannelContext.SecureChannelId ||
                        !IsOwner(caller, owner) ||
                        !ServiceResult.IsGood(await AuthorizeDeploymentAsync(
                            caller, deployment, methodId, CancellationToken.None).ConfigureAwait(false))))
                {
                    lock (m_sync)
                    {
                        Child<PropertyState<LocalizedText>>(job, BrowseNames.LastError).Value =
                            new LocalizedText("Inference is no longer authorized.");
                        CompleteJob(job);
                    }
                    return;
                }

                InferenceOutcome outcome = await RunWithFallbackAsync(
                    caller,
                    methodId,
                    deployment,
                    payload,
                    contentType,
                    parameters,
                    m_options.TransferInferenceTimeout.TotalMilliseconds,
                    CancellationToken.None).ConfigureAwait(false);

                lock (m_sync)
                {
                    if (outcome.Result.Ok)
                    {
                        Child<PropertyState<ByteString>>(job, BrowseNames.ResponsePayload)
                            .Value = new ByteString(outcome.Result.Payload.ToArray());
                        Child<PropertyState<string>>(job, BrowseNames.ResponseContentType)
                            .Value = outcome.Result.ContentType;
                        Child<PropertyState<NodeId>>(job, BrowseNames.ModelUsed).Value =
                            outcome.ModelUsed;
                        Child<PropertyState<UsageDataType>>(job, BrowseNames.Usage).Value =
                            ToUsage(outcome.Result);
                        Child<PropertyState<FinishReasonEnum>>(job, BrowseNames.FinishReason)
                            .Value = ToFinishReason(outcome.Result.Finish);
                    }
                    else
                    {
                        Child<PropertyState<LocalizedText>>(job, BrowseNames.LastError).Value =
                            new LocalizedText(outcome.Result.Message ?? "Inference failed.");
                    }

                    CompleteJob(job);
                }
            }
#pragma warning disable CA1031 // a background job records its fault rather than crashing the Server
            catch (Exception ex)
#pragma warning restore CA1031
            {
                m_logger.LogError(ex, "Asynchronous inference job failed.");

                lock (m_sync)
                {
                    Child<PropertyState<LocalizedText>>(job, BrowseNames.LastError).Value =
                        new LocalizedText(ex.Message);
                    CompleteJob(job);
                }
            }
        }

        /// <summary>
        /// Moves a job to Halted and stamps when it finished.
        /// </summary>
        /// <remarks>
        /// Halted regardless of outcome, which is the Part 10 lifecycle rather than
        /// an opinion about the result: whether the inference succeeded is answered
        /// by whether <c>ResponsePayload</c> or <c>LastError</c> is set, not by the
        /// state the program ended in.
        /// </remarks>
        private void CompleteJob(InferenceJobState job)
        {
            Child<PropertyState<double>>(job, BrowseNames.Progress).Value = 100;
            Child<PropertyState<DateTimeUtc>>(job, BrowseNames.FinishedAt).Value =
                DateTime.UtcNow;

            job.CurrentState!.Value = new LocalizedText("Halted");
            job.CurrentState!.Id!.Value = Ua.ObjectIds.ProgramStateMachineType_Halted;

            job.ClearChangeMasks(SystemContext, true);
        }
    }
}
