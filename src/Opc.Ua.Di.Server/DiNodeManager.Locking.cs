// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Di.Server.Locking;
using Opc.Ua.Server;

namespace Opc.Ua.Di.Server
{
    public partial class DiNodeManager
    {
        /// <summary>
        /// Binds an element's DI Lock and admits UA writes and calls throughout its owned subtree
        /// through the supplied activity service. Reads and browsing remain available. Direct
        /// application handles are trusted and do not pass through UA request admission.
        /// </summary>
        /// <param name="element">The element with a materialized Lock child.</param>
        /// <param name="service">The existing lock service with request-activity support.</param>
        /// <param name="cancellationToken">The registration cancellation token.</param>
        /// <returns>A registration owned until the element's cleanup has finished.</returns>
        /// <exception cref="ArgumentNullException">
        /// Any of the following is true:
        /// <paramref name="element"/> compares equal to <see langword="null"/>;
        /// <paramref name="service"/> compares equal to <see langword="null"/>.
        /// </exception>
        public async ValueTask<IDisposable> RegisterLockableElementAsync(
            TopologyElementState element,
            ILockActivityService service,
            CancellationToken cancellationToken = default)
        {
            if (element == null)
            {
                throw new ArgumentNullException(nameof(element));
            }
            if (service == null)
            {
                throw new ArgumentNullException(nameof(service));
            }
            if (element.NodeId.IsNull ||
                element.Lock == null ||
                service.LockDuration <= TimeSpan.Zero)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError);
            }
            await m_lockConfiguration.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                lock (m_lockRegistrationsGate)
                {
                    if (m_lockRegistrations.ContainsKey(element.NodeId))
                    {
                        throw new InvalidOperationException("The DI element already has lock admission.");
                    }
                }
                await EnsureLockTimeoutAsync(service.LockDuration, cancellationToken).ConfigureAwait(false);
                element.Lock.BindToLockService(element.NodeId, service);
                if (element.Lock.BreakLock is { } breakLock && breakLock.RolePermissions.Count == 0)
                {
                    breakLock.RolePermissions =
                    [
                        new RolePermissionType
                        {
                            RoleId = global::Opc.Ua.ObjectIds.WellKnownRole_SecurityAdmin,
                            Permissions = (uint)(PermissionType.Browse | PermissionType.Call)
                        },
                        new RolePermissionType
                        {
                            RoleId = global::Opc.Ua.ObjectIds.WellKnownRole_ConfigureAdmin,
                            Permissions = (uint)(PermissionType.Browse | PermissionType.Call)
                        }
                    ];
                }
                var registration = new LockRegistration(this, element, service);
                lock (m_lockRegistrationsGate)
                {
                    m_lockRegistrations.Add(element.NodeId, registration);
                }
                return registration;
            }
            finally
            {
                m_lockConfiguration.Release();
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Every operation is routed to this node manager; the read activity of each locked
        /// element above a predefined node is entered before the base read and held until it
        /// returns.
        /// </remarks>
        public override async ValueTask ReadAsync(
            OperationContext context,
            double maxAge,
            ReadOnlyMemory<ReadOperation> operations,
            CancellationToken cancellationToken = default)
        {
            var activities = new List<IDisposable>();
            try
            {
                ServerSystemContext systemContext = SystemContext.Copy(context);
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    // the routed node is the node the base read reads; look it up only when it is not routed.
                    ReadOperation operation = operations.Span[ii];
                    if ((operation.Node ?? FindPredefinedNode<NodeState>(operation.Request.NodeId)) is { } node)
                    {
                        EnterLockActivities(node, systemContext, activities,
                            exemptLockMethods: false, modifying: false);
                    }
                }
                await base.ReadAsync(context, maxAge, operations, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                ReleaseLockActivities(activities);
            }
        }

        /// <inheritdoc/>
        /// <remarks>
        /// Every operation is routed to this node manager. A write below a locked element
        /// the session may not modify is answered with the lock error and not passed to the
        /// base write; the admitted activities are held until the base write returns.
        /// </remarks>
        public override async ValueTask WriteAsync(
            OperationContext context,
            ReadOnlyMemory<WriteOperation> operations,
            CancellationToken cancellationToken = default)
        {
            var activities = new List<IDisposable>();
            try
            {
                ServerSystemContext systemContext = SystemContext.Copy(context);

                // the admitted operations, only copied once a write is rejected.
                WriteOperation[]? admitted = null;
                int admittedCount = 0;
                for (int ii = 0; ii < operations.Length; ii++)
                {
                    WriteOperation operation = operations.Span[ii];
                    // the routed node is the node the base write writes; look it up only when it is not routed.
                    NodeState? node = operation.Node ?? FindPredefinedNode<NodeState>(operation.Request.NodeId);
                    if (node != null)
                    {
                        try
                        {
                            EnterLockActivities(node, systemContext, activities, exemptLockMethods: false);
                        }
                        catch (ServiceResultException failure)
                        {
                            operation.SetError(failure.Result);
                            if (admitted == null)
                            {
                                admitted = new WriteOperation[operations.Length - 1];
                                operations.Span.Slice(0, ii).CopyTo(admitted);
                                admittedCount = ii;
                            }
                            continue;
                        }
                    }
                    if (admitted != null)
                    {
                        admitted[admittedCount++] = operation;
                    }
                }
                ReadOnlyMemory<WriteOperation> toWrite = admitted == null
                    ? operations
                    : new ReadOnlyMemory<WriteOperation>(admitted, 0, admittedCount);
                if (!toWrite.IsEmpty)
                {
                    await base.WriteAsync(context, toWrite, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                ReleaseLockActivities(activities);
            }
        }

        /// <inheritdoc/>
        protected override IDisposable? BeginBrowseActivity(ISystemContext context, NodeState source)
        {
            var activities = new List<IDisposable>();
            try
            {
                EnterLockActivities(source, context, activities, exemptLockMethods: false, modifying: false);
                return activities.Count == 0 ? null : new BrowseActivity(activities);
            }
            catch
            {
                ReleaseLockActivities(activities);
                throw;
            }
        }

        /// <inheritdoc/>
        protected override async ValueTask<ServiceResult> CallAsync(
            ISystemContext context,
            CallMethodRequest methodToCall,
            MethodState method,
            CallMethodResult result,
            CancellationToken cancellationToken = default)
        {
            var activities = new List<IDisposable>();
            try
            {
                EnterLockActivities(method, context, activities, exemptLockMethods: true);
                return await base.CallAsync(context, methodToCall, method, result, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ServiceResultException failure)
            {
                result.StatusCode = failure.StatusCode;
                return failure.Result;
            }
            finally
            {
                ReleaseLockActivities(activities);
            }
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing)
                {
                    List<IDisposable> registrations;
                    lock (m_lockRegistrationsGate)
                    {
                        registrations = [.. m_lockRegistrations.Values];
                    }
                    try
                    {
                        ReleaseLockActivities(registrations);
                    }
                    finally
                    {
                        m_lockConfiguration.Dispose();
                    }
                }
            }
            finally
            {
                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// Creates the server-wide DI inactivity property, rejecting conflicting per-element timeouts.
        /// </summary>
        private async ValueTask EnsureLockTimeoutAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            ServerCapabilitiesState capabilities = Context.Services.ServerNodeManager
                .FindPredefinedNode<ServerCapabilitiesState>(global::Opc.Ua.ObjectIds.Server_ServerCapabilities) ??
                throw new ServiceResultException(StatusCodes.BadConfigurationError);
            var name = new QualifiedName("MaxInactiveLockTime", Context.NamespaceUris.GetIndexOrAppend(DiNamespaceUri));
            NodeState? existing = FindPredefinedNode<NodeState>(NodeId.Create(
                Opc.Ua.Di.Variables.MaxInactiveLockTime, DiNamespaceUri, Context.NamespaceUris)) ??
                capabilities.FindChild(SystemContext, name);
            if (existing != null)
            {
                if (existing is not BaseVariableState property ||
                    (!property.Value.IsNull &&
                        (!property.Value.TryGetValue(out double configuredDuration) ||
                            (configuredDuration > 0 && configuredDuration != duration.TotalMilliseconds))))
                {
                    throw new ServiceResultException(
                        StatusCodes.BadConfigurationError, "All DI locks must use the advertised inactivity timeout.");
                }
                property.Value = Variant.From(duration.TotalMilliseconds);
                return;
            }
            var timeout = new PropertyState(capabilities)
            {
                NodeId = new NodeId("DI.MaxInactiveLockTime", InstanceNamespaceIndex),
                BrowseName = name,
                DisplayName = new LocalizedText(name.Name),
                ReferenceTypeId = Opc.Ua.Types.ReferenceTypeIds.HasProperty,
                TypeDefinitionId = Opc.Ua.Types.VariableTypeIds.PropertyType,
                DataType = Opc.Ua.Types.DataTypeIds.Duration,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentRead,
                UserAccessLevel = AccessLevels.CurrentRead,
                Value = Variant.From(duration.TotalMilliseconds),
                StatusCode = StatusCodes.Good
            };
            await AddressSpace.AddNodeAsync(timeout, cancellationToken).ConfigureAwait(false);
            capabilities.AddChild(timeout);
        }

        /// <summary>
        /// Checks every registered ancestor, including nodes added after device publication.
        /// </summary>
        private void EnterLockActivities(
            NodeState node,
            ISystemContext context,
            List<IDisposable> activities,
            bool exemptLockMethods,
            bool modifying = true)
        {
            if (ReferenceEquals(context, SystemContext))
            {
                return;
            }
            NodeState? current = node;
            LockingServicesState? lockMethods = null;
            while (current != null)
            {
                if (exemptLockMethods && current is LockingServicesState methods)
                {
                    lockMethods = methods;
                }
                LockRegistration? registration;
                lock (m_lockRegistrationsGate)
                {
                    m_lockRegistrations.TryGetValue(current.NodeId, out registration);
                }
                if (registration != null)
                {
                    registration.AttachSessionManager();
                    if (!ReferenceEquals(registration.Element.Lock, lockMethods))
                    {
                        IDisposable? activity = registration.Service.EnterActivity(
                            context, registration.Element.NodeId, modifying);
                        if (activity != null)
                        {
                            activities.Add(activity);
                        }
                    }
                }
                current = (current as BaseInstanceState)?.Parent;
            }
        }

        /// <summary>
        /// Completes request activity in reverse admission order.
        /// </summary>
        private static void ReleaseLockActivities(List<IDisposable> activities)
        {
            List<Exception>? errors = null;
            for (int ii = activities.Count - 1; ii >= 0; ii--)
            {
                try
                {
                    activities[ii].Dispose();
                }
                catch (Exception error)
                {
                    (errors ??= []).Add(error);
                }
            }
            if (errors != null)
            {
                throw new AggregateException(errors);
            }
        }

        /// <summary>Serializes configuration, including the shared inactivity property.</summary>
        private readonly SemaphoreSlim m_lockConfiguration = new(1, 1);

        /// <summary>Protects registration lookup without invoking provider callbacks.</summary>
        private readonly Lock m_lockRegistrationsGate = new();

        /// <summary>The registered topology roots, independent of subtree publication time.</summary>
        private readonly Dictionary<NodeId, LockRegistration> m_lockRegistrations = [];

        /// <summary>
        /// Retains owner browse activity until reference traversal and browser cleanup finish.
        /// </summary>
        private sealed class BrowseActivity(List<IDisposable> activities) : IDisposable
        {
            /// <inheritdoc/>
            public void Dispose()
            {
                ReleaseLockActivities(activities);
            }
        }

        /// <summary>
        /// Owns the root's session-close subscription and lock-admission registration.
        /// </summary>
        private sealed class LockRegistration : IDisposable
        {
            /// <summary>
            /// Subscribes to session closure for this element.
            /// </summary>
            public LockRegistration(DiNodeManager owner, TopologyElementState element, ILockActivityService service)
            {
                m_owner = owner;
                Element = element;
                Service = service;
                AttachSessionManager();
            }

            /// <summary>
            /// Gets the protected element.
            /// </summary>
            public TopologyElementState Element { get; }

            /// <summary>
            /// Gets the shared lock and activity authority.
            /// </summary>
            public ILockActivityService Service { get; }

            /// <summary>
            /// Attaches once the server has created its session manager, before the first lock request.
            /// </summary>
            public void AttachSessionManager()
            {
                DiNodeManager? owner = Volatile.Read(ref m_owner);
                if (owner == null)
                {
                    return;
                }
                lock (owner.m_lockRegistrationsGate)
                {
                    if (m_owner != null && m_sessions == null && owner.Context.Services.SessionManager is { } sessions)
                    {
                        m_sessions = sessions;
                        sessions.SessionClosing += OnSessionClosing;
                    }
                }
            }

            /// <inheritdoc/>
            public void Dispose()
            {
                DiNodeManager? owner = Volatile.Read(ref m_owner);
                if (owner == null ||
                    !ReferenceEquals(Interlocked.CompareExchange(ref m_owner, null, owner), owner))
                {
                    return;
                }
                try
                {
                    Service.ReleaseElement(Element.NodeId);
                }
                catch
                {
                    Interlocked.CompareExchange(ref m_owner, owner, null);
                    throw;
                }
                lock (owner.m_lockRegistrationsGate)
                {
                    if (m_sessions != null)
                    {
                        m_sessions.SessionClosing -= OnSessionClosing;
                        m_sessions = null;
                    }
                    owner.m_lockRegistrations.Remove(Element.NodeId);
                }
            }

            /// <summary>
            /// Releases the closing session after any admitted activity drains.
            /// </summary>
            private void OnSessionClosing(ISession session, SessionEventReason reason)
            {
                Service.ReleaseSession(Element.NodeId, session.Id);
            }

            /// <summary>The owner, cleared on withdrawal.</summary>
            private DiNodeManager? m_owner;

            /// <summary>The session lifetime source retained by this registration.</summary>
            private ISessionManager? m_sessions;
        }
    }
}
