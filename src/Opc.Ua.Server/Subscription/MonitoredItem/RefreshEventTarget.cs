// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.Server
{
    /// <summary>
    /// A RefreshStartEvent or RefreshEndEvent as it is held by the event queues.
    /// </summary>
    /// <remarks>
    /// Every refresh raises its own two events, which stay referenced by the queues to resolve
    /// the event fields again when the select clauses change. The event nodes take several
    /// kilobytes, so only the values of the fields are kept once the event was queued, and the
    /// event is created again in the rare case that it is read later.
    /// </remarks>
    internal sealed class RefreshEventTarget : IFilterTarget
    {
        /// <summary>
        /// Creates the target for an event that is about to be queued.
        /// </summary>
        /// <param name="context">The system context of the server.</param>
        /// <param name="e">The initialized event.</param>
        /// <param name="createEvent">Creates an uninitialized event of the same type.</param>
        public RefreshEventTarget(ISystemContext context, BaseEventState e, Func<BaseEventState> createEvent)
        {
            m_context = context;
            m_event = e;
            m_createEvent = createEvent;
            m_eventType = e.TypeDefinitionId;

            // looked up by name: the children that Initialize creates have no browse name.
            var fields = new List<KeyValuePair<QualifiedName, Variant>>(s_fieldNames.Length);
            foreach (string name in s_fieldNames)
            {
                var browseName = new QualifiedName(name);
                if (e.FindChild(context, browseName) is BaseVariableState variable)
                {
                    fields.Add(new KeyValuePair<QualifiedName, Variant>(browseName, variable.WrappedValue));
                }
            }
            m_fields = [.. fields];
        }

        /// <summary>
        /// Drops the event node after the event was queued.
        /// </summary>
        public void ReleaseEvent()
        {
            m_event = null;
        }

        /// <inheritdoc/>
        public bool IsTypeOf(IFilterContext context, NodeId typeDefinitionId)
        {
            return typeDefinitionId.IsNull || context.TypeTree.IsTypeOf(m_eventType, typeDefinitionId);
        }

        /// <inheritdoc/>
        public Variant GetAttributeValue(
            IFilterContext context,
            NodeId typeDefinitionId,
            ArrayOf<QualifiedName> relativePath,
            uint attributeId,
            NumericRange indexRange)
        {
            return GetEvent().GetAttributeValue(context, typeDefinitionId, relativePath, attributeId, indexRange);
        }

        /// <summary>
        /// Returns the event, which is created again when it was released. It is then only
        /// kept until the next garbage collection, for the other select clauses.
        /// </summary>
        private BaseEventState GetEvent()
        {
            BaseEventState? e = m_event;
            if (e != null)
            {
                return e;
            }

            WeakReference<BaseEventState>? recreated = m_recreated;
            if (recreated != null && recreated.TryGetTarget(out e))
            {
                return e;
            }

            e = m_createEvent();
            e.Initialize(m_context, null, EventSeverity.Low, default);
            foreach (KeyValuePair<QualifiedName, Variant> field in m_fields)
            {
                e.SetChildValue(m_context, field.Key, field.Value, false);
            }
            m_recreated = new WeakReference<BaseEventState>(e);
            return e;
        }

        /// <summary>
        /// The fields of a refresh event, whose types add none to the BaseEventType.
        /// </summary>
        private static readonly string[] s_fieldNames =
        [
            BrowseNames.EventId,
            BrowseNames.EventType,
            BrowseNames.SourceNode,
            BrowseNames.SourceName,
            BrowseNames.Time,
            BrowseNames.ReceiveTime,
            BrowseNames.LocalTime,
            BrowseNames.Message,
            BrowseNames.Severity
        ];

        private readonly ISystemContext m_context;
        private readonly Func<BaseEventState> m_createEvent;
        private readonly NodeId m_eventType;
        private readonly KeyValuePair<QualifiedName, Variant>[] m_fields;
        private volatile BaseEventState? m_event;
        private volatile WeakReference<BaseEventState>? m_recreated;
    }
}
