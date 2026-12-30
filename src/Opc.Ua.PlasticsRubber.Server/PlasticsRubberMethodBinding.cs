// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.PlasticsRubber.Server
{
    /// <summary>
    /// Owns cancellation, authorization and asynchronous execution for one common capability.
    /// </summary>
    internal sealed class PlasticsRubberMethodBinding : IAsyncDisposable
    {
        /// <summary>
        /// Creates a binding for a registered common-model instance.
        /// </summary>
        internal PlasticsRubberMethodBinding(
            BaseObjectState node,
            ISystemContext context,
            IPlasticsRubberAccessPolicy accessPolicy,
            bool suppressCacheUpdate = false)
        {
            m_node = node ?? throw new ArgumentNullException(nameof(node));
            m_context = context ?? throw new ArgumentNullException(nameof(context));
            m_accessPolicy = accessPolicy ?? throw new ArgumentNullException(nameof(accessPolicy));
            m_suppressCacheUpdate = suppressCacheUpdate;
            m_disposal = new Lazy<Task>(DisposeCoreAsync);
        }

        /// <summary>
        /// Binds a parameterless standard method to an asynchronous provider operation.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="action"/> compares equal to <see langword="null"/>;
        /// <paramref name="method"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal void Bind(
            MethodState method,
            Func<PlasticsRubberRequestContext, CancellationToken, ValueTask> action)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }
            if (action == null)
            {
                throw new ArgumentNullException(nameof(action));
            }
            if (method.OnCall != null)
            {
                throw new InvalidOperationException("The method already has a handler.");
            }
            method.OnCall = async (context, call) =>
            {
                if (!call.InputArguments.IsEmpty)
                {
                    return StatusCodes.BadTooManyArguments;
                }
                return await ExecuteAsync(context, call.ObjectId, method.NodeId, action, context.CancellationToken)
                    .ConfigureAwait(false);
            };
            method.Executable = true;
            method.UserExecutable = true;
            m_methods.Add(method);
        }

        /// <summary>
        /// Executes an authorized operation of a method or value callback.
        /// </summary>
        internal ValueTask<ServiceResult> ExecuteAsync(
            NodeCallbackContext context,
            NodeId targetId,
            NodeId memberId,
            Func<PlasticsRubberRequestContext, CancellationToken, ValueTask> action,
            CancellationToken cancellationToken)
        {
            return ExecuteAsync(context.SystemContext, targetId, memberId, action, cancellationToken);
        }

        /// <summary>
        /// Executes an authorized operation without converting provider failures into success.
        /// </summary>
        internal ValueTask<ServiceResult> ExecuteAsync(
            ISystemContext context,
            NodeId targetId,
            NodeId memberId,
            Func<PlasticsRubberRequestContext, CancellationToken, ValueTask> action,
            CancellationToken cancellationToken)
        {
            if (targetId != m_node.NodeId)
            {
                return new ValueTask<ServiceResult>(StatusCodes.BadNodeIdInvalid);
            }
            return RunAsync(async token =>
            {
                var request = new PlasticsRubberRequestContext(context, targetId);
                await m_accessPolicy.AuthorizeAsync(request, memberId, token).ConfigureAwait(false);
                await action(request, token).ConfigureAwait(false);
            }, cancellationToken);
        }

        /// <summary>
        /// Serializes an authoritative server-side publication with service requests and disposal.
        /// </summary>
        internal async ValueTask<ServiceResult> RunAsync(
            Func<CancellationToken, ValueTask> action,
            CancellationToken cancellationToken)
        {
            CancellationToken stopping;
            lock (m_lifecycle)
            {
                if (m_disposed != 0)
                {
                    return StatusCodes.BadInvalidState;
                }
                m_requests++;
                stopping = m_stopping.Token;
            }
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping);
                await m_gate.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref m_disposed) != 0)
                    {
                        // the request was admitted before disposal started, so disposal
                        // cancelled it. SemaphoreSlim observes a cancelled wait on a thread
                        // pool hop and still grants the gate when the active request
                        // releases it first; report that request as cancelled too.
                        throw new OperationCanceledException(
                            "The binding was disposed while the request was queued.",
                            stopping);
                    }
                    await action(linked.Token).ConfigureAwait(false);
                    return ServiceResult.Good;
                }
                catch (ServiceResultException exception)
                {
                    return exception.Result;
                }
                finally
                {
                    m_gate.Release();
                }
            }
            finally
            {
                lock (m_lifecycle)
                {
                    m_requests--;
                    if (m_requests == 0 && m_disposed != 0)
                    {
                        m_drained.TrySetResult(true);
                    }
                }
            }
        }

        /// <summary>
        /// Binds an authorized scalar write that is acknowledged only after the provider commits it.
        /// </summary>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="variable"/> compares equal to <see langword="null"/>.
        /// </exception>
        internal void BindWrite(
            BaseVariableState variable,
            Func<PlasticsRubberRequestContext, Variant, CancellationToken, ValueTask> write)
        {
            if (variable == null)
            {
                throw new ArgumentNullException(nameof(variable));
            }
            if (variable.ValueSource is ExternalValueSource or CallbackValueSource { Write: not null })
            {
                throw new InvalidOperationException("The variable already has a write handler.");
            }
            variable.ValueSource = new CallbackValueSource(
                (variable.ValueSource as CallbackValueSource)?.Read,
                async (context, _, writeRequest) =>
                {
                    if (!writeRequest.IndexRange.IsNull)
                    {
                        return new AttributeWriteResult(StatusCodes.BadIndexRangeInvalid);
                    }
                    Variant value = writeRequest.Value;
                    ServiceResult result = await ExecuteAsync(
                        context,
                        m_node.NodeId,
                        variable.NodeId,
                        (request, token) => write(request, value, token),
                        context.CancellationToken).ConfigureAwait(false);
                    return new AttributeWriteResult(result) { SuppressCacheUpdate = m_suppressCacheUpdate };
                })
            {
                // Index range writes are rejected by the callback itself (BadIndexRangeInvalid).
                SupportsIndexRangeWrites = true
            };
            variable.AccessLevel |= AccessLevels.CurrentWrite;
            variable.UserAccessLevel |= AccessLevels.CurrentWrite;
            m_variables.Add(variable);
        }

        /// <summary>
        /// Includes a typed generated method in this capability's disposal lifecycle.
        /// </summary>
        internal void Track(MethodState method)
        {
            method.Executable = true;
            method.UserExecutable = true;
            m_methods.Add(method);
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            try
            {
                await m_disposal.Value.ConfigureAwait(false);
            }
            finally
            {
                if (Interlocked.Exchange(ref m_resourcesDisposed, 1) == 0)
                {
                    m_gate.Dispose();
                    m_stopping.Dispose();
                }
            }
        }

        /// <summary>
        /// Cancels and drains every registered request before releasing its synchronization resources.
        /// </summary>
        private async Task DisposeCoreAsync()
        {
            Task drained;
            lock (m_lifecycle)
            {
                m_disposed = 1;
                drained = m_requests == 0 ? Task.CompletedTask : m_drained.Task;
            }
            try
            {
                try
                {
                    m_stopping.Cancel();
                }
                finally
                {
                    await drained.ConfigureAwait(false);
                }
            }
            finally
            {
                foreach (MethodState method in m_methods)
                {
                    method.Executable = false;
                    method.UserExecutable = false;
                    method.ClearChangeMasks(m_context, false);
                }
                foreach (BaseVariableState variable in m_variables)
                {
                    variable.AccessLevel &= unchecked((byte)~AccessLevels.CurrentWrite);
                    variable.UserAccessLevel &= unchecked((byte)~AccessLevels.CurrentWrite);
                    variable.ClearChangeMasks(m_context, false);
                }
            }
        }

        /// <summary>
        /// The bound instance.
        /// </summary>
        private readonly BaseObjectState m_node;

        /// <summary>Whether an external publisher owns scalar value updates after command completion.</summary>
        private readonly bool m_suppressCacheUpdate;

        /// <summary>
        /// The owner context used when disabling methods.
        /// </summary>
        private readonly ISystemContext m_context;

        /// <summary>
        /// The explicitly supplied authorization policy.
        /// </summary>
        private readonly IPlasticsRubberAccessPolicy m_accessPolicy;

        /// <summary>
        /// The methods owned by this binding.
        /// </summary>
        private readonly List<MethodState> m_methods = [];

        /// <summary>
        /// The writable variables owned by this binding.
        /// </summary>
        private readonly List<BaseVariableState> m_variables = [];

        /// <summary>
        /// Serializes asynchronous requests to this capability.
        /// </summary>
        private readonly SemaphoreSlim m_gate = new(1, 1);

        /// <summary>
        /// Stops in-flight provider operations before disposal waits for them.
        /// </summary>
        private readonly CancellationTokenSource m_stopping = new();

        /// <summary>
        /// Serializes request registration against terminal disposal.
        /// </summary>
        private readonly Lock m_lifecycle = new();

        /// <summary>
        /// Completes after all active and queued calls have left their finally blocks.
        /// </summary>
        private readonly TaskCompletionSource<bool> m_drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Shares the same terminal operation between concurrent disposers.
        /// </summary>
        private readonly Lazy<Task> m_disposal;

        /// <summary>
        /// The number of registered calls, including callers waiting at the execution gate.
        /// </summary>
        private int m_requests;

        /// <summary>
        /// Whether disposal has started.
        /// </summary>
        private int m_disposed;

        /// <summary>
        /// Claims resource release after the shared drain has completed.
        /// </summary>
        private int m_resourcesDisposed;
    }
}
