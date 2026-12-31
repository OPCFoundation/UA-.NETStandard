// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

namespace Opc.Ua.XRegistry.Client
{
    /// <summary>
    /// Keeps an allocation and its file operations on the generation that issued the write handle.
    /// </summary>
    internal sealed class ResourceWriteOperation
    {
        private ResourceWriteOperation(CallOwner owner, GroupTypeClient group)
        {
            Owner = owner;
            m_group = new GroupTypeClient(owner.Client, group.ObjectId, group.Telemetry)
            {
                ValidateOwner = owner.IsCurrent
            };
        }

        /// <summary>
        /// Gets the issuing client and its dispatch guard for domain-specific group proxies.
        /// </summary>
        internal CallOwner Owner { get; }

        /// <summary>
        /// Borrows one owner until the handle is released or handed to the caller.
        /// </summary>
        /// <typeparam name="T">The result of the resource operation.</typeparam>
        internal static ValueTask<T> RunAsync<T>(
            GroupTypeClient group, Func<ResourceWriteOperation, ValueTask<T>> operation, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return SessionRequestContext.WithHandleOwnerAsync(group.Session,
                owner => operation(new ResourceWriteOperation(owner, group)), ct);
        }

        /// <summary>
        /// Creates a resource Version and requests its write handle.
        /// </summary>
        internal ValueTask<(NodeId, string, uint)> CreateResourceAsync(
            string resourceId, string versionId, CancellationToken ct)
        {
            return AcquireAsync(() => m_group.CreateResourceAsync(resourceId, versionId, true, ct),
                nodeIndex: 0, handleIndex: 2);
        }

        /// <summary>
        /// Requests a write handle whether the Version is new or already exists.
        /// </summary>
        internal ValueTask<(NodeId, string, uint, bool)> GetOrCreateResourceAsync(
            string resourceId, string versionId, CancellationToken ct)
        {
            return AcquireAsync(() => m_group.GetOrCreateResourceAsync(resourceId, versionId, true, ct),
                nodeIndex: 0, handleIndex: 2);
        }

        /// <summary>
        /// Compensates only the allocating Call, never a later transfer or Close.
        /// </summary>
        /// <typeparam name="T">The projected outputs of the allocating method.</typeparam>
        internal async ValueTask<T> AcquireAsync<T>(Func<ValueTask<T>> allocate, int nodeIndex, int handleIndex)
        {
            try
            {
                return await allocate().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IReceivedCallFailure { Call: { } call } failure &&
                StatusCode.IsNotBad(call.ResponseHeader.ServiceResult) &&
                FileTypeStreamExtensions.TryGetReceivedCall(ex, out CallMethodResult? result))
            {
                ArrayOf<Variant> outputs = result.OutputArguments;
                if (outputs.Count > nodeIndex &&
                    outputs.Count > handleIndex &&
                    outputs[nodeIndex].TryGetValue(out NodeId id) &&
                    !id.IsNull &&
                    outputs[handleIndex].TryGetValue(out uint handle) &&
                    handle != 0)
                {
                    await FileTypeStreamExtensions.CloseUndeliveredHandleAsync(Owner, id, handle, failure)
                        .ConfigureAwait(false);
                }
                throw;
            }
        }

        /// <summary>
        /// Releases a projected handle if the remaining work before handoff fails.
        /// </summary>
        internal ValueTask CloseAfterFailureAsync(NodeId version, uint handle, Exception error)
        {
            return error is IReceivedCallFailure failure
                ? FileTypeStreamExtensions.CloseUndeliveredHandleAsync(Owner, version, handle, failure)
                : GetResource(version).CloseAfterFailureAsync(handle);
        }

        /// <summary>
        /// Binds the exact file returned by the group to the issuing owner.
        /// </summary>
        internal ResourceTypeClient GetResource(NodeId resourceNodeId)
        {
            if (resourceNodeId.IsNull)
            {
                throw new ArgumentException("A resource NodeId is required.", nameof(resourceNodeId));
            }
            return new ResourceTypeClient(Owner.Client, resourceNodeId, m_group.Telemetry)
            {
                ValidateOwner = Owner.IsCurrent
            };
        }

        private readonly GroupTypeClient m_group;
    }
}
