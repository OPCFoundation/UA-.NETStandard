// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Opc.Ua.Tests
{
    /// <summary>
    /// Records which requests reach response decoding and applies response-only quotas.
    /// </summary>
    internal sealed class TestResponseContextFactory : IResponseContextFactory
    {
        /// <summary>
        /// Selects the limits to override when decoding the next response.
        /// </summary>
        internal TestResponseContextFactory(int? maxArrayLength = null, int? maxMessageSize = null)
        {
            m_maxArrayLength = maxArrayLength;
            m_maxMessageSize = maxMessageSize;
        }

        /// <summary>
        /// Gets the number of decoder contexts requested by the transport.
        /// </summary>
        internal int CreateCount => Volatile.Read(ref m_createCount);

        /// <summary>
        /// Gets the optional generation check applied before physical dispatch.
        /// </summary>
        internal System.Action? OnDispatch { get; init; }

        /// <inheritdoc/>
        public void ValidateDispatch()
        {
            OnDispatch?.Invoke();
        }

        /// <inheritdoc/>
        public IServiceMessageContext Create(IServiceMessageContext source)
        {
            Interlocked.Increment(ref m_createCount);
            return new ServiceMessageContext(source, source.Telemetry)
            {
                MaxArrayLength = m_maxArrayLength ?? source.MaxArrayLength,
                MaxMessageSize = m_maxMessageSize ?? source.MaxMessageSize
            };
        }

        /// <summary>
        /// Maximum response array length, or null to keep the channel limit.
        /// </summary>
        private readonly int? m_maxArrayLength;

        /// <summary>
        /// Maximum response size in bytes, or null to keep the channel limit.
        /// </summary>
        private readonly int? m_maxMessageSize;

        /// <summary>
        /// Number of response contexts requested across concurrent dispatches.
        /// </summary>
        private int m_createCount;
    }
}
