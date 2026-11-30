// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;

namespace Opc.Ua.Server
{
    /// <summary>
    /// How a <see cref="FileTypeHandleTable{TState}"/> applies the
    /// <c>ActivityTimeout</c> of OPC 10000-12 §7.8.2.1 / §7.8.5.1.
    /// </summary>
    internal enum FileTypeActivityScope
    {
        /// <summary>Open handles never expire.</summary>
        None,

        /// <summary>
        /// Each handle has its own timer, re-armed by every Method call on that
        /// handle; an expiry closes only that handle (TrustList).
        /// </summary>
        PerHandle,

        /// <summary>
        /// One timer for the file, re-armed by every Method call on any handle;
        /// an expiry closes every open handle (ConfigurationFile).
        /// </summary>
        PerFile
    }

    /// <summary>
    /// How a <see cref="FileTypeHandleTable{TState}"/> allocates handle values.
    /// </summary>
    internal enum FileTypeHandleAllocation
    {
        /// <summary>Increasing nonzero values.</summary>
        Sequential,

        /// <summary>Random nonzero values.</summary>
        Random
    }

    /// <summary>
    /// Settings of a <see cref="FileTypeHandleTable{TState}"/>.
    /// </summary>
    internal sealed class FileTypeHandleTableOptions
    {
        /// <summary>
        /// The most handles (open or reserved) the file holds at once.
        /// <c>OpenCount</c> is a UInt16, so the default and the upper bound is
        /// <see cref="ushort.MaxValue"/>.
        /// </summary>
        public int MaxHandles { get; init; } = ushort.MaxValue;

        /// <summary>
        /// How handle values are allocated.
        /// </summary>
        public FileTypeHandleAllocation Allocation { get; init; }

        /// <summary>
        /// How the activity timeout applies.
        /// </summary>
        public FileTypeActivityScope ActivityScope { get; init; }

        /// <summary>
        /// The activity timeout in milliseconds, read whenever a timer is armed.
        /// A non-positive value disables the timeout.
        /// </summary>
        public Func<double>? ActivityTimeout { get; init; }
    }

    /// <summary>
    /// One handle of a <see cref="FileTypeHandleTable{TState}"/>.
    /// </summary>
    /// <typeparam name="TState">The owner's per-handle state.</typeparam>
    internal sealed class FileTypeHandle<TState>
        where TState : class
    {
        internal FileTypeHandle(uint id, NodeId sessionId, bool forWrite)
        {
            Id = id;
            SessionId = sessionId;
            ForWrite = forWrite;
        }

        /// <summary>The nonzero handle value returned to the Client.</summary>
        public uint Id { get; }

        /// <summary>The Session that opened the handle.</summary>
        public NodeId SessionId { get; }

        /// <summary>Whether the handle was opened for writing.</summary>
        public bool ForWrite { get; }

        /// <summary>
        /// Whether the open completed. A handle that is only reserved (its
        /// content is still being produced) is not visible to the Client.
        /// </summary>
        public bool IsOpen { get; internal set; }

        /// <summary>The owner's state, set when the open completes.</summary>
        public TState? State { get; internal set; }

        internal ITimer? ActivityTimer { get; set; }

        internal long ActivityGeneration { get; set; }
    }

    /// <summary>
    /// The handle table of one OPC UA FileType object (OPC 10000-20 §4.2,
    /// OPC 10000-5 Annex C). It owns the rules every FileType implementation
    /// of the server shares:
    /// <list type="bullet">
    /// <item>handle allocation and the handle limit;</item>
    /// <item>the open-mode rules: many readers or one writer, and an open
    /// file cannot be opened for writing (Bad_NotReadable / Bad_NotWritable);</item>
    /// <item>the Session ownership check: a handle is only valid in the Session
    /// that opened it;</item>
    /// <item>the <c>ActivityTimeout</c> of TrustList and ConfigurationFile.</item>
    /// </list>
    /// The owner keeps its content (streams, masks, transactions) in
    /// <typeparamref name="TState"/> and decides when a handle closes.
    /// </summary>
    /// <remarks>
    /// The table is not synchronized by itself. Every member whose name ends
    /// in <c>NoLock</c> requires the caller to hold the lock passed to the
    /// constructor; the activity timer takes that lock itself. The table never
    /// disposes owner state: <see cref="ExpiringNoLock"/> and
    /// <see cref="Expired"/> tell the owner which handles a timeout closed.
    /// </remarks>
    /// <typeparam name="TState">The owner's per-handle state.</typeparam>
    internal sealed class FileTypeHandleTable<TState>
        where TState : class
    {
        /// <summary>
        /// Creates a handle table guarded by <paramref name="syncRoot"/>.
        /// </summary>
        public FileTypeHandleTable(Lock syncRoot, FileTypeHandleTableOptions? options = null)
        {
            m_lock = syncRoot ?? throw new ArgumentNullException(nameof(syncRoot));
            options ??= new FileTypeHandleTableOptions();
            if (options.MaxHandles <= 0 || options.MaxHandles > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MaxHandles must be in 1..65535.");
            }
            m_maxHandles = options.MaxHandles;
            m_allocation = options.Allocation;
            m_scope = options.ActivityScope;
            m_activityTimeout = options.ActivityTimeout;
        }

        /// <summary>
        /// Called under the lock with the handles an activity timeout is about
        /// to close. Returning <see langword="false"/> vetoes the expiry (for
        /// example while an update applies the handle's content).
        /// </summary>
        public Func<bool>? CanExpireNoLock { get; set; }

        /// <summary>
        /// Called under the lock with the handles an activity timeout closed,
        /// after they were removed from the table.
        /// </summary>
        public Action<IReadOnlyList<FileTypeHandle<TState>>>? ExpiringNoLock { get; set; }

        /// <summary>
        /// Called outside the lock with the handles an activity timeout closed.
        /// </summary>
        public Action<IReadOnlyList<FileTypeHandle<TState>>>? Expired { get; set; }

        /// <summary>
        /// The number of handles, reserved ones included.
        /// </summary>
        public int CountNoLock => m_handles.Count;

        /// <summary>
        /// The number of handles whose open completed.
        /// </summary>
        public int OpenCountNoLock
        {
            get
            {
                int count = 0;
                foreach (FileTypeHandle<TState> handle in m_handles.Values)
                {
                    if (handle.IsOpen)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        /// <summary>
        /// The <c>OpenCount</c> property value: the completed opens, clamped
        /// to a UInt16.
        /// </summary>
        public ushort OpenCountValueNoLock => (ushort)Math.Min(OpenCountNoLock, ushort.MaxValue);

        /// <summary>
        /// Whether a handle (open or reserved) is open for writing.
        /// </summary>
        public bool HasWriterNoLock
        {
            get
            {
                foreach (FileTypeHandle<TState> handle in m_handles.Values)
                {
                    if (handle.ForWrite)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// The handles, reserved ones included. Enumerate under the lock and do
        /// not modify the table while enumerating.
        /// </summary>
        public IEnumerable<FileTypeHandle<TState>> HandlesNoLock => m_handles.Values;

        /// <summary>
        /// Checks the open-mode rules without reserving a handle.
        /// </summary>
        /// <param name="forWrite">Whether the open is for writing.</param>
        /// <returns>
        /// Good, Bad_NotReadable (a read while a writer exists),
        /// Bad_NotWritable (a write while any handle exists) or
        /// Bad_TooManyOperations (the handle limit is reached).
        /// </returns>
        public ServiceResult CheckOpenNoLock(bool forWrite)
        {
            // OPC 10000-20 §4.2.2: Clients can open the file several times for
            // reading, but a file that is open for writing cannot be opened
            // again (Bad_NotReadable for a read, Bad_NotWritable for a write),
            // and a file that is open at all cannot be opened for writing
            // (Bad_NotWritable). This also applies to the Session that holds
            // the open handle; no handle is ever evicted by a new open.
            if (HasWriterNoLock)
            {
                return forWrite
                    ? ServiceResult.Create(
                        StatusCodes.BadNotWritable,
                        "The file is already open for writing.")
                    : ServiceResult.Create(
                        StatusCodes.BadNotReadable,
                        "The file is open for writing and thus not readable.");
            }
            if (forWrite && m_handles.Count != 0)
            {
                return ServiceResult.Create(
                    StatusCodes.BadNotWritable,
                    "The file is already open and thus not writable.");
            }
            if (m_handles.Count >= m_maxHandles)
            {
                return ServiceResult.Create(
                    StatusCodes.BadTooManyOperations,
                    "The file handle limit of {0} was reached.",
                    m_maxHandles);
            }
            return ServiceResult.Good;
        }

        /// <summary>
        /// Applies the open-mode rules and reserves a handle for
        /// <paramref name="sessionId"/>. The reservation blocks conflicting
        /// opens but is invisible to Clients until <see cref="PublishNoLock"/>.
        /// </summary>
        public ServiceResult TryReserveNoLock(
            NodeId sessionId,
            bool forWrite,
            out FileTypeHandle<TState>? handle)
        {
            handle = null;
            ServiceResult result = CheckOpenNoLock(forWrite);
            if (ServiceResult.IsBad(result))
            {
                return result;
            }

            handle = new FileTypeHandle<TState>(AllocateIdNoLock(), sessionId, forWrite);
            m_handles.Add(handle.Id, handle);
            return ServiceResult.Good;
        }

        /// <summary>
        /// Reserves a handle like the overload without a state, and attaches
        /// the state <paramref name="createState"/> builds from the allocated
        /// handle value. The handle stays reserved until
        /// <see cref="PublishNoLock"/>.
        /// </summary>
        public ServiceResult TryReserveNoLock(
            NodeId sessionId,
            bool forWrite,
            Func<uint, TState> createState,
            out FileTypeHandle<TState>? handle)
        {
            ServiceResult result = TryReserveNoLock(sessionId, forWrite, out handle);
            if (ServiceResult.IsGood(result))
            {
                handle!.State = createState(handle.Id);
            }
            return result;
        }

        /// <summary>
        /// Reserves and publishes a handle in one step.
        /// </summary>
        public ServiceResult TryOpenNoLock(
            NodeId sessionId,
            bool forWrite,
            TState state,
            TimeProvider? timeProvider,
            out FileTypeHandle<TState>? handle)
        {
            ServiceResult result = TryReserveNoLock(sessionId, forWrite, out handle);
            if (ServiceResult.IsGood(result))
            {
                PublishNoLock(handle!, state, timeProvider);
            }
            return result;
        }

        /// <summary>
        /// Completes the open of a reserved handle and arms its activity timer.
        /// </summary>
        /// <returns>
        /// <see langword="false"/> when the reservation was removed in the
        /// meantime (its Session closed or the file was shut down).
        /// </returns>
        public bool PublishNoLock(FileTypeHandle<TState> handle, TState state, TimeProvider? timeProvider)
        {
            if (!ContainsNoLock(handle))
            {
                return false;
            }
            handle.State = state;
            handle.IsOpen = true;
            TouchNoLock(handle, timeProvider);
            return true;
        }

        /// <summary>
        /// Whether <paramref name="handle"/> is still in the table.
        /// </summary>
        public bool ContainsNoLock(FileTypeHandle<TState> handle)
        {
            return m_handles.TryGetValue(handle.Id, out FileTypeHandle<TState>? current) &&
                ReferenceEquals(current, handle);
        }

        /// <summary>
        /// Finds a handle without the ownership check (server-internal use).
        /// </summary>
        public FileTypeHandle<TState>? FindNoLock(uint id)
        {
            return m_handles.TryGetValue(id, out FileTypeHandle<TState>? handle) ? handle : null;
        }

        /// <summary>
        /// Resolves a Client-supplied handle value.
        /// </summary>
        /// <param name="callerSessionId">
        /// The calling Session, or <see langword="null"/> for a server-internal
        /// caller that may use every handle.
        /// </param>
        /// <param name="id">The handle value.</param>
        /// <param name="handle">The handle when the result is Good.</param>
        /// <param name="includeReserved">
        /// Whether a reserved (not yet open) handle resolves.
        /// </param>
        /// <returns>
        /// Good; Bad_InvalidArgument for an unknown handle (OPC 10000-20
        /// §4.2.3-§4.2.7: "Invalid file handle in the call"); or
        /// Bad_UserAccessDenied for a handle of another Session.
        /// </returns>
        public ServiceResult LookupNoLock(
            NodeId? callerSessionId,
            uint id,
            out FileTypeHandle<TState>? handle,
            bool includeReserved = false)
        {
            if (!m_handles.TryGetValue(id, out handle) || (!includeReserved && !handle.IsOpen))
            {
                handle = null;
                return ServiceResult.Create(StatusCodes.BadInvalidArgument, "Invalid file handle.");
            }
            if (callerSessionId is NodeId caller && !Utils.IsEqual(handle.SessionId, caller))
            {
                handle = null;
                return ServiceResult.Create(
                    StatusCodes.BadUserAccessDenied,
                    "The file handle belongs to another Session.");
            }
            return ServiceResult.Good;
        }

        /// <summary>
        /// Resolves a Client-supplied handle and checks its open mode.
        /// </summary>
        /// <returns>
        /// The results of the overload without a mode, or Bad_InvalidState when
        /// the handle was not opened for <paramref name="forWrite"/> access
        /// (OPC 10000-20 §4.2.4 / §4.2.5).
        /// </returns>
        public ServiceResult LookupNoLock(
            NodeId? callerSessionId,
            uint id,
            bool forWrite,
            out FileTypeHandle<TState>? handle)
        {
            ServiceResult result = LookupNoLock(callerSessionId, id, out handle);
            if (ServiceResult.IsBad(result))
            {
                return result;
            }
            if (handle!.ForWrite != forWrite)
            {
                handle = null;
                return ServiceResult.Create(
                    StatusCodes.BadInvalidState,
                    forWrite
                        ? "The file was not opened for writing."
                        : "The file was not opened for reading.");
            }
            return ServiceResult.Good;
        }

        /// <summary>
        /// Removes <paramref name="handle"/> and stops its activity timer.
        /// </summary>
        /// <returns>Whether the handle was still in the table.</returns>
        public bool RemoveNoLock(FileTypeHandle<TState> handle)
        {
            if (!ContainsNoLock(handle))
            {
                return false;
            }
            m_handles.Remove(handle.Id);
            StopTimerNoLock(handle);
            if (m_scope == FileTypeActivityScope.PerFile && m_handles.Count == 0)
            {
                StopFileTimerNoLock();
            }
            return true;
        }

        /// <summary>
        /// Removes every handle of <paramref name="sessionId"/>.
        /// </summary>
        public List<FileTypeHandle<TState>> RemoveSessionNoLock(NodeId sessionId, bool includeReserved = true)
        {
            return RemoveWhereNoLock(handle =>
                Utils.IsEqual(handle.SessionId, sessionId) && (includeReserved || handle.IsOpen));
        }

        /// <summary>
        /// Removes every handle.
        /// </summary>
        public List<FileTypeHandle<TState>> RemoveAllNoLock(bool includeReserved = true)
        {
            List<FileTypeHandle<TState>> removed = RemoveWhereNoLock(handle => includeReserved || handle.IsOpen);
            if (m_scope == FileTypeActivityScope.PerFile)
            {
                StopFileTimerNoLock();
            }
            return removed;
        }

        /// <summary>
        /// Records a Method call on <paramref name="handle"/>: re-arms the
        /// activity timer (OPC 10000-12 §7.8.2.1: the time since the last
        /// Method call).
        /// </summary>
        public void TouchNoLock(FileTypeHandle<TState> handle, TimeProvider? timeProvider)
        {
            switch (m_scope)
            {
                case FileTypeActivityScope.PerHandle:
                    RestartHandleTimerNoLock(handle, timeProvider ?? TimeProvider.System);
                    break;
                case FileTypeActivityScope.PerFile:
                    TouchFileNoLock(timeProvider);
                    break;
            }
        }

        /// <summary>
        /// Re-arms the file-wide activity timer while any handle is open
        /// (<see cref="FileTypeActivityScope.PerFile"/>), or stops it when none
        /// is.
        /// </summary>
        public void TouchFileNoLock(TimeProvider? timeProvider)
        {
            if (m_scope != FileTypeActivityScope.PerFile)
            {
                return;
            }
            double timeout = ActivityTimeout;
            if (timeout <= 0 || OpenCountNoLock == 0)
            {
                StopFileTimerNoLock();
                return;
            }

            // Advance the generation and capture it in the immutable timer
            // state, so a callback queued by the superseded timer is ignored.
            long generation = ++m_fileGeneration;
            m_fileTimer?.Dispose();
            m_fileTimer = (timeProvider ?? TimeProvider.System).CreateTimer(
                static state =>
                {
                    var timerState = (ActivityTimerState)state!;
                    timerState.Owner.OnFileTimerExpired(timerState.Generation);
                },
                new ActivityTimerState(this, null, generation),
                TimeSpan.FromMilliseconds(timeout),
                Timeout.InfiniteTimeSpan);
        }

        /// <summary>
        /// Stops the activity timer of <paramref name="handle"/>
        /// (<see cref="FileTypeActivityScope.PerHandle"/>) or of the file
        /// (<see cref="FileTypeActivityScope.PerFile"/>), superseding a
        /// callback that is already queued.
        /// </summary>
        public void SuspendNoLock(FileTypeHandle<TState>? handle)
        {
            if (m_scope == FileTypeActivityScope.PerFile)
            {
                StopFileTimerNoLock();
            }
            else if (handle != null)
            {
                StopTimerNoLock(handle);
            }
        }

        /// <summary>
        /// The activity timeout in milliseconds; non-positive when disabled.
        /// </summary>
        public double ActivityTimeout => m_activityTimeout?.Invoke() ?? 0;

        /// <summary>
        /// Runs the expiry of <paramref name="handle"/> (or, for a file-wide
        /// timeout, of the file) as if its activity timer had elapsed now.
        /// Exposed for tests; it uses the same generation check as the timer.
        /// </summary>
        /// <param name="handle">The handle; ignored for a file-wide timeout.</param>
        public void ExpireForInactivity(FileTypeHandle<TState>? handle)
        {
            long generation;
            lock (m_lock)
            {
                if (m_scope == FileTypeActivityScope.PerFile)
                {
                    generation = m_fileGeneration;
                }
                else if (handle != null && ContainsNoLock(handle))
                {
                    generation = handle.ActivityGeneration;
                }
                else
                {
                    return;
                }
            }

            if (m_scope == FileTypeActivityScope.PerFile)
            {
                OnFileTimerExpired(generation);
            }
            else
            {
                OnHandleTimerExpired(handle!, generation);
            }
        }

        private List<FileTypeHandle<TState>> RemoveWhereNoLock(Func<FileTypeHandle<TState>, bool> predicate)
        {
            List<FileTypeHandle<TState>> removed = [];
            foreach (FileTypeHandle<TState> handle in m_handles.Values)
            {
                if (predicate(handle))
                {
                    removed.Add(handle);
                }
            }
            foreach (FileTypeHandle<TState> handle in removed)
            {
                RemoveNoLock(handle);
            }
            return removed;
        }

        private uint AllocateIdNoLock()
        {
            uint id;
            do
            {
                id = m_allocation == FileTypeHandleAllocation.Random
                    ? BitConverter.ToUInt32(Nonce.CreateRandomNonceData(sizeof(uint)), 0)
                    : ++m_nextId;
            }
            while (id == 0 || m_handles.ContainsKey(id));
            return id;
        }

        private void RestartHandleTimerNoLock(FileTypeHandle<TState> handle, TimeProvider timeProvider)
        {
            StopTimerNoLock(handle);
            double timeout = ActivityTimeout;
            if (timeout <= 0)
            {
                return;
            }
            handle.ActivityTimer = timeProvider.CreateTimer(
                static state =>
                {
                    var timerState = (ActivityTimerState)state!;
                    timerState.Owner.OnHandleTimerExpired(timerState.Handle!, timerState.Generation);
                },
                new ActivityTimerState(this, handle, handle.ActivityGeneration),
                TimeSpan.FromMilliseconds(timeout),
                Timeout.InfiniteTimeSpan);
        }

        private static void StopTimerNoLock(FileTypeHandle<TState> handle)
        {
            handle.ActivityGeneration++;
            handle.ActivityTimer?.Dispose();
            handle.ActivityTimer = null;
        }

        private void StopFileTimerNoLock()
        {
            m_fileGeneration++;
            m_fileTimer?.Dispose();
            m_fileTimer = null;
        }

        private void OnHandleTimerExpired(FileTypeHandle<TState> handle, long generation)
        {
            List<FileTypeHandle<TState>> removed;
            lock (m_lock)
            {
                if (!ContainsNoLock(handle) ||
                    handle.ActivityGeneration != generation ||
                    CanExpireNoLock?.Invoke() == false)
                {
                    return;
                }
                RemoveNoLock(handle);
                removed = [handle];
                ExpiringNoLock?.Invoke(removed);
            }
            Expired?.Invoke(removed);
        }

        private void OnFileTimerExpired(long generation)
        {
            List<FileTypeHandle<TState>> removed;
            lock (m_lock)
            {
                if (generation != m_fileGeneration ||
                    OpenCountNoLock == 0 ||
                    CanExpireNoLock?.Invoke() == false)
                {
                    return;
                }
                removed = RemoveAllNoLock(includeReserved: false);
                ExpiringNoLock?.Invoke(removed);
            }
            Expired?.Invoke(removed);
        }

        private sealed class ActivityTimerState
        {
            public ActivityTimerState(FileTypeHandleTable<TState> owner, FileTypeHandle<TState>? handle, long generation)
            {
                Owner = owner;
                Handle = handle;
                Generation = generation;
            }

            public FileTypeHandleTable<TState> Owner { get; }

            public FileTypeHandle<TState>? Handle { get; }

            public long Generation { get; }
        }

        private readonly Lock m_lock;
        private readonly Dictionary<uint, FileTypeHandle<TState>> m_handles = [];
        private readonly int m_maxHandles;
        private readonly FileTypeHandleAllocation m_allocation;
        private readonly FileTypeActivityScope m_scope;
        private readonly Func<double>? m_activityTimeout;
        private uint m_nextId;
        private ITimer? m_fileTimer;
        private long m_fileGeneration;
    }

    /// <summary>
    /// The transfer limits shared by the server's FileType implementations.
    /// </summary>
    internal static class FileTypeTransferLimits
    {
        /// <summary>
        /// Validates the <c>Length</c> argument of <c>Read</c> and bounds it by
        /// the server's encoding limits, the node's <c>MaxByteStringLength</c>
        /// and <paramref name="contentLimit"/>.
        /// </summary>
        /// <param name="context">The calling context (server encoding limits).</param>
        /// <param name="length">The requested length.</param>
        /// <param name="maxByteStringLength">
        /// The node's <c>MaxByteStringLength</c> property; 0 when absent.
        /// </param>
        /// <param name="contentLimit">An owner limit; non-positive for none.</param>
        /// <param name="count">The bytes to read at most.</param>
        /// <returns>
        /// Good; Bad_InvalidArgument for a non-positive length; or
        /// Bad_EncodingLimitsExceeded when no data fits a response.
        /// </returns>
        public static ServiceResult ResolveReadCount(
            ISystemContext context,
            int length,
            uint maxByteStringLength,
            int contentLimit,
            out int count)
        {
            count = 0;
            if (length <= 0)
            {
                return ServiceResult.Create(StatusCodes.BadInvalidArgument, "The Read length must be positive.");
            }
            int limit = ReadLimit(context, maxByteStringLength, contentLimit);
            if (limit <= 0)
            {
                return ServiceResult.Create(
                    StatusCodes.BadEncodingLimitsExceeded,
                    "MaxMessageSize cannot hold a File Read response.");
            }
            count = Math.Min(length, limit);
            return ServiceResult.Good;
        }

        /// <summary>
        /// The largest chunk one <c>Read</c> response or <c>Write</c> request
        /// can carry: the server's ByteString and message limits, the node's
        /// <c>MaxByteStringLength</c> and <paramref name="contentLimit"/>.
        /// </summary>
        public static int ReadLimit(ISystemContext context, uint maxByteStringLength, int contentLimit)
        {
            int limit = ServerReadLimit(context);
            if (maxByteStringLength > 0)
            {
                limit = (int)Math.Min(limit, maxByteStringLength);
            }
            if (contentLimit > 0)
            {
                limit = Math.Min(limit, contentLimit);
            }
            return limit;
        }

        /// <summary>
        /// The read payload limit after the ByteString limit and the response
        /// overhead of the server's message context.
        /// </summary>
        public static int ServerReadLimit(ISystemContext context)
        {
            IServiceMessageContext? messageContext = (context as ServerSystemContext)?.Server.MessageContext;
            int limit = messageContext?.MaxByteStringLength ?? DefaultEncodingLimits.MaxByteStringLength;
            if (limit <= 0)
            {
                limit = DefaultEncodingLimits.MaxByteStringLength;
            }
            int messageLimit = messageContext?.MaxMessageSize ?? DefaultEncodingLimits.MaxMessageSize;
            if (messageLimit > 0)
            {
                // Binary CallResponse with one ByteString result and empty diagnostics.
                const int responseOverhead = 57;
                limit = Math.Min(limit, Math.Max(0, messageLimit - responseOverhead));
            }
            return limit;
        }

        /// <summary>
        /// The calling Session for the ownership check, or <see langword="null"/>
        /// for a server-internal (Session-less) context.
        /// </summary>
        public static NodeId? CallerSession(ISystemContext context)
        {
            return context is ISessionSystemContext session ? session.SessionId : null;
        }

        /// <summary>
        /// The calling Session, or <see cref="NodeId.Null"/>.
        /// </summary>
        public static NodeId SessionId(ISystemContext context)
        {
            return (context as ISessionSystemContext)?.SessionId ?? NodeId.Null;
        }
    }
}
