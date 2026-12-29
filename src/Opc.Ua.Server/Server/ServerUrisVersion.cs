// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Maintains the <c>Server.UrisVersion</c> Property (Part 5 §6.3.1): every change of
    /// the server's NamespaceUris or ServerUris table raises it to a greater value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The value is a <c>VersionTime</c> (Part 4 §7.43), the seconds since
    /// 2000-01-01T00:00Z. Changes are detected with the mutation versions of the two
    /// tables, so the update is idempotent and can be called after any code that may have
    /// appended a namespace or server URI.
    /// </para>
    /// <para>
    /// Until the server has started (<see cref="MarkStartedAsync"/>, or it was seen
    /// <see cref="IServerInternal.IsRunning"/>) no Client can read the value, so the changes
    /// made while it starts are folded into the start time instead of each adding one: the
    /// startup burst of namespace registrations does not move the value ahead of the
    /// clock. After that, including while requests are halted (Suspended, Test, Failed), a
    /// change sets the larger of the previous value
    /// plus one and the current time. The value only runs ahead of the clock when more
    /// changes are made at runtime than seconds pass; a server restarted while it is ahead,
    /// or whose clock was set back, reports an older value than the previous run until the
    /// clock catches up, unless it has an <see cref="IUrisVersionStore"/>. With one it starts
    /// at a greater value than the last one saved, and saves each value before a Client can
    /// read it.
    /// </para>
    /// <para>
    /// A change is saved in the background, so nothing that changes a table or processes a
    /// request blocks on the store. Until the new value is saved the Property has the
    /// previous one, but that one is no longer accepted (<see cref="IsCurrent"/>).
    /// </para>
    /// <para>
    /// Whoever raised the value reports it once it is saved. The save does not wait for
    /// that, so a handler of the change may change a table as well and wait for its version.
    /// </para>
    /// </remarks>
    internal static class ServerUrisVersion
    {
        /// <summary>
        /// Raises the UrisVersion when a table changed since the last call and reports the
        /// change to the monitored items of the Property. With an
        /// <see cref="IUrisVersionStore"/> both are done in the background once the value is
        /// saved, and a report that failed is repeated with the next call, such as the next
        /// read of the Property.
        /// </summary>
        /// <param name="server">The server.</param>
        public static void Update(IServerInternal server)
        {
            PropertyState<uint>? urisVersion = Advance(server) ?? TakeUnreported(server);
            if (urisVersion == null)
            {
                return;
            }
            if (server.TryGetUrisVersionStore() == null)
            {
                urisVersion.ClearChangeMasks(server.DefaultSystemContext, false);
                return;
            }
            _ = ReportWhenSavedAsync(server, urisVersion);
        }

        /// <summary>
        /// Raises the UrisVersion like <see cref="Update"/> and waits until it can be read.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="cancellationToken">Cancels the wait, but not the update.</param>
        public static Task UpdateAsync(IServerInternal server, CancellationToken cancellationToken)
        {
            Update(server);
            return WhenSavedAsync(server, cancellationToken);
        }

        /// <summary>
        /// Waits until the <see cref="IUrisVersionStore"/> has the value of the last change
        /// and Clients can read it.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="cancellationToken">Cancels the wait, but not the update.</param>
        public static Task WhenSavedAsync(IServerInternal server, CancellationToken cancellationToken)
        {
            return GetProperty(server) is { } urisVersion
                ? WhenSaved(urisVersion).WaitAsync(cancellationToken)
                : Task.CompletedTask;
        }

        /// <summary>
        /// Records that the server finished starting, so later changes each raise the
        /// UrisVersion, and reports a change made since the last update. The value is saved
        /// when the task completes.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="cancellationToken">Cancels the wait, but not the update.</param>
        public static Task MarkStartedAsync(IServerInternal server, CancellationToken cancellationToken)
        {
            if (GetProperty(server) is { } urisVersion)
            {
                Tracker tracker = GetTracker(urisVersion);
                lock (tracker.Gate)
                {
                    Start(server, urisVersion, tracker);
                }
            }
            return UpdateAsync(server, cancellationToken);
        }

        /// <summary>
        /// Reads the least value a server may start with: greater than any it had before.
        /// </summary>
        /// <param name="store">The store of the server.</param>
        /// <param name="telemetry">The telemetry context of the server.</param>
        /// <param name="cancellationToken">Cancels the start of the server.</param>
        /// <returns>The value, or 0 if the store has none or fails.</returns>
        public static async ValueTask<uint> LoadNextAsync(
            IUrisVersionStore store,
            ITelemetryContext telemetry,
            CancellationToken cancellationToken)
        {
            try
            {
                uint last = await store.LoadAsync(cancellationToken).ConfigureAwait(false);
                return last is 0 or uint.MaxValue ? 0 : last + 1;
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                CreateLogger(telemetry).UrisVersionLoadFailed(e);
                return 0;
            }
        }

        /// <summary>
        /// Raises the UrisVersion when a table changed since the last call. The change masks
        /// of the Property are updated but not cleared; the caller reports the change.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <returns>The Property when its value was raised; otherwise <c>null</c>. A value
        /// that has to be saved first is set later: the caller reports it after
        /// <see cref="WhenSavedAsync"/>.</returns>
        public static PropertyState<uint>? Advance(IServerInternal server)
        {
            PropertyState<uint>? urisVersion = GetProperty(server);
            if (urisVersion == null)
            {
                return null;
            }

            Tracker tracker = GetTracker(urisVersion);
            lock (tracker.Gate)
            {
                if (!tracker.Started && server!.IsRunning)
                {
                    Start(server, urisVersion, tracker);
                }

                // read inside the gate, a concurrent caller must not record older versions.
                long namespaceVersion = server!.NamespaceUris.Version;
                long serverVersion = server.ServerUris.Version;
                if (tracker.Initialized &&
                    tracker.NamespaceVersion == namespaceVersion &&
                    tracker.ServerVersion == serverVersion)
                {
                    return null;
                }

                DateTime utcNow = ((server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System)
                    .GetUtcNow()
                    .UtcDateTime;
                uint previous = tracker.Saving == null ? urisVersion.Value : tracker.Latest;
                uint versionTime = ToVersionTime(utcNow);
                if (!tracker.Initialized)
                {
                    versionTime = Math.Max(versionTime, server.GetFirstUrisVersion());
                }
                uint value;
                if (tracker.Started)
                {
                    uint next = previous == uint.MaxValue ? 1 : previous + 1;
                    value = Math.Max(next, versionTime);
                }
                else
                {
                    // not readable before the first start: fold startup changes into the
                    // start time.
                    value = Math.Max(previous, versionTime);
                }

                tracker.NamespaceVersion = namespaceVersion;
                tracker.ServerVersion = serverVersion;
                tracker.Initialized = true;
                tracker.Latest = value;
                tracker.Changed = utcNow;
                if (value == previous)
                {
                    return null;
                }

                if (tracker.Started && server.TryGetUrisVersionStore() is { } store)
                {
                    BeginSave(server, store, urisVersion, tracker);
                    return urisVersion;
                }
                Publish(urisVersion, tracker, value);
                return urisVersion;
            }
        }

        /// <summary>
        /// Whether a version is that of the current tables. It is not once a table has
        /// changed, even if the new version cannot be read yet.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="urisVersion">The version.</param>
        public static bool IsCurrent(IServerInternal server, uint urisVersion)
        {
            if (GetProperty(server) is not { } property)
            {
                return false;
            }
            Tracker tracker = GetTracker(property);
            lock (tracker.Gate)
            {
                return tracker.NamespaceVersion == server.NamespaceUris.Version &&
                    tracker.ServerVersion == server.ServerUris.Version &&
                    urisVersion == property.Value &&
                    urisVersion == tracker.Latest;
            }
        }

        /// <summary>
        /// Checks the urisVersion of a SessionlessInvoke envelope (OPC 10000-4 §6.3.2). The
        /// value 0 is ignored: the envelope lists the URIs instead.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Called once the routing view of the request is pinned. A NodeManager that is added
        /// extends the tables before its view is published, so a version that is still current
        /// covers every namespace and server of the pinned view.
        /// </para>
        /// <para>
        /// §6.3.3 names the result Bad_VersionTimeInvalid, but the StatusCodes of OPC 10000-6
        /// (1.05.07) assign no value to it, so the closest one is returned.
        /// </para>
        /// </remarks>
        /// <param name="server">The server.</param>
        /// <param name="urisVersion">The version.</param>
        /// <exception cref="ServiceResultException">The version is not that of the Server.</exception>
        public static void Validate(IServerInternal server, uint urisVersion)
        {
            if (urisVersion != 0 && !IsCurrent(server, urisVersion))
            {
                // the Client reads the UrisVersion next
                Update(server);
                throw ServiceResultException.Create(
                    StatusCodes.BadInvalidArgument,
                    "Bad_VersionTimeInvalid: the urisVersion {0} is not the UrisVersion of the Server.",
                    urisVersion);
            }
        }

        /// <summary>
        /// Checks a version like <see cref="Validate"/>, but refuses it only once the new one
        /// can be read, which is what the Client does next.
        /// </summary>
        /// <param name="server">The server.</param>
        /// <param name="urisVersion">The version.</param>
        /// <param name="cancellationToken">Cancels the request.</param>
        /// <exception cref="ServiceResultException">The version is not that of the Server.</exception>
        public static async ValueTask ValidateAsync(
            IServerInternal server,
            uint urisVersion,
            CancellationToken cancellationToken)
        {
            if (urisVersion != 0 && !IsCurrent(server, urisVersion))
            {
                await UpdateAsync(server, cancellationToken).ConfigureAwait(false);
                Validate(server, urisVersion);
            }
        }

        /// <summary>
        /// Converts a UTC time to a <c>VersionTime</c>, the seconds since 2000-01-01T00:00Z.
        /// </summary>
        /// <param name="utcNow">The UTC time.</param>
        /// <returns>The VersionTime; never 0, which means no version information.</returns>
        internal static uint ToVersionTime(DateTime utcNow)
        {
            double seconds = (utcNow - s_versionTimeBase).TotalSeconds;
            if (seconds < 1)
            {
                return 1;
            }
            return seconds >= uint.MaxValue ? uint.MaxValue : (uint)seconds;
        }

        /// <summary>
        /// Ends the time in which no Client can read the value. Called inside the gate.
        /// </summary>
        private static void Start(IServerInternal server, PropertyState<uint> urisVersion, Tracker tracker)
        {
            if (tracker.Started)
            {
                return;
            }
            tracker.Started = true;
            if (tracker.Initialized && server.TryGetUrisVersionStore() is { } store)
            {
                BeginSave(server, store, urisVersion, tracker);
            }
        }

        /// <summary>
        /// Saves the latest value unless a save is running, which then continues with it.
        /// Called inside the gate.
        /// </summary>
        private static void BeginSave(
            IServerInternal server,
            IUrisVersionStore store,
            PropertyState<uint> urisVersion,
            Tracker tracker)
        {
            if (tracker.Saving != null)
            {
                return;
            }
            // what waits for it, such as a handler of the change, does not run on the thread
            // that completes it.
            var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tracker.Saving = saved.Task;
            // not on this thread: the store must not run inside the gate.
            _ = Task.Run(() => SaveAsync(server, store, urisVersion, tracker, saved));
        }

        /// <summary>
        /// Saves and then publishes the latest value until there is no newer one. Never fails.
        /// </summary>
        private static async Task SaveAsync(
            IServerInternal server,
            IUrisVersionStore store,
            PropertyState<uint> urisVersion,
            Tracker tracker,
            TaskCompletionSource<bool> saved)
        {
            while (true)
            {
                uint value;
                lock (tracker.Gate)
                {
                    value = tracker.Latest;
                }

                try
                {
                    await store.SaveAsync(value).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    CreateLogger(server.Telemetry).UrisVersionSaveFailed(e, value);
                }

                bool isLatest;
                lock (tracker.Gate)
                {
                    if (urisVersion.Value != value)
                    {
                        Publish(urisVersion, tracker, value);
                    }
                    isLatest = tracker.Latest == value;
                    if (isLatest)
                    {
                        tracker.Saving = null;
                    }
                }
                if (isLatest)
                {
                    saved.SetResult(true);
                    return;
                }
            }
        }

        /// <summary>
        /// Reports a change once its value is saved. Never fails: a change that could not be
        /// reported keeps its change masks and is reported by the next <see cref="Update"/>.
        /// </summary>
        private static async Task ReportWhenSavedAsync(IServerInternal server, PropertyState<uint> urisVersion)
        {
            await WhenSaved(urisVersion).ConfigureAwait(false);
            try
            {
                await urisVersion
                    .ClearChangeMasksAsync(server.DefaultSystemContext, false, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Tracker tracker = GetTracker(urisVersion);
                lock (tracker.Gate)
                {
                    tracker.Unreported = true;
                }
                CreateLogger(server.Telemetry).UrisVersionReportFailed(e, urisVersion.Value);
            }
        }

        /// <summary>
        /// Gets the Property if its last report failed. The caller repeats the report.
        /// </summary>
        private static PropertyState<uint>? TakeUnreported(IServerInternal server)
        {
            if (GetProperty(server) is not { } urisVersion)
            {
                return null;
            }
            Tracker tracker = GetTracker(urisVersion);
            lock (tracker.Gate)
            {
                bool unreported = tracker.Unreported;
                tracker.Unreported = false;
                return unreported ? urisVersion : null;
            }
        }

        private static Task WhenSaved(PropertyState<uint> urisVersion)
        {
            Tracker tracker = GetTracker(urisVersion);
            lock (tracker.Gate)
            {
                return tracker.Saving ?? Task.CompletedTask;
            }
        }

        private static void Publish(PropertyState<uint> urisVersion, Tracker tracker, uint value)
        {
            urisVersion.Value = value;
            urisVersion.Timestamp = tracker.Changed;
            urisVersion.UpdateChangeMasks(NodeStateChangeMasks.Value);
        }

        private static ILogger CreateLogger(ITelemetryContext telemetry)
        {
            return telemetry.CreateLogger(typeof(ServerUrisVersion).FullName!);
        }

        private static PropertyState<uint>? GetProperty(IServerInternal? server)
        {
            return server?.TryGetServerNodeManager()?
                .FindPredefinedNode<ServerObjectState>(ObjectIds.Server)?
                .UrisVersion;
        }

        private static Tracker GetTracker(PropertyState<uint> urisVersion)
        {
            return s_trackers.GetValue(urisVersion, _ => new Tracker());
        }

        /// <summary>
        /// The table versions the value was last raised for.
        /// </summary>
        private sealed class Tracker
        {
            public readonly Lock Gate = new();
            public bool Initialized;
            public bool Started;
            public long NamespaceVersion;
            public long ServerVersion;

            /// <summary>
            /// The version of the tables; the Property has an older one until it is saved.
            /// </summary>
            public uint Latest;

            /// <summary>
            /// When <see cref="Latest"/> was set.
            /// </summary>
            public DateTime Changed;

            /// <summary>
            /// Completes when <see cref="Latest"/> is saved and can be read; <c>null</c> if it is.
            /// </summary>
            public Task? Saving;

            /// <summary>
            /// Whether the last report of a saved value failed.
            /// </summary>
            public bool Unreported;
        }

        private static readonly DateTime s_versionTimeBase = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly ConditionalWeakTable<PropertyState<uint>, Tracker> s_trackers = new();
    }

    /// <summary>
    /// Source-generated log messages for <see cref="ServerUrisVersion"/>.
    /// </summary>
    internal static partial class ServerUrisVersionLog
    {
        [LoggerMessage(EventId = ServerEventIds.ServerUrisVersion + 0, Level = LogLevel.Error,
            Message = "Server - Could not load the UrisVersion of the previous run; it starts with the current time.")]
        public static partial void UrisVersionLoadFailed(this ILogger logger, Exception ex);

        [LoggerMessage(EventId = ServerEventIds.ServerUrisVersion + 1, Level = LogLevel.Error,
            Message = "Server - Could not save the UrisVersion {UrisVersion}.")]
        public static partial void UrisVersionSaveFailed(this ILogger logger, Exception ex, uint urisVersion);

        [LoggerMessage(EventId = ServerEventIds.ServerUrisVersion + 2, Level = LogLevel.Error,
            Message = "Server - Could not report the UrisVersion {UrisVersion} to the monitored items.")]
        public static partial void UrisVersionReportFailed(this ILogger logger, Exception ex, uint urisVersion);
    }
}
