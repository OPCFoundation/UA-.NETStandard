// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// The base interface for client proxies.
    /// </summary>
    /// <remarks>
    /// Kept because the MigrationAnalyzer shims (IDiscoveryChannel,
    /// IRegistrationChannel, SessionChannel) derive from or extend it.
    /// </remarks>
    [Obsolete("Use ITransportChannel instead.")]
    public interface IChannelBase : IDisposable;

    /// <summary>
    /// Obsolete, use transport channel instead
    /// </summary>
    /// <remarks>
    /// Kept because the MigrationAnalyzer shim TraceableSession takes it.
    /// </remarks>
    [Obsolete("Use ITransportChannel instead.")]
    public interface ISessionChannel : IChannelBase;
}
