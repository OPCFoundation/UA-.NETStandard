// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;

namespace Opc.Ua.Tests
{
    /// <summary>
    /// Records which requests reach response decoding and applies response-only quotas.
    /// </summary>
    internal sealed class TestResponseContextFactory(
        int? maxArrayLength = null,
        int? maxMessageSize = null) : IResponseContextFactory
    {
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
                MaxArrayLength = maxArrayLength ?? source.MaxArrayLength,
                MaxMessageSize = maxMessageSize ?? source.MaxMessageSize
            };
        }

        private int m_createCount;
    }
}
