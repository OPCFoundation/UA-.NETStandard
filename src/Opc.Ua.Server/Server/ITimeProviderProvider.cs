// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Exposes the <see cref="TimeProvider"/> of a component.
    /// </summary>
    /// <remarks>
    /// The clock of a server is read through <see cref="IServerContext.TimeProvider"/>.
    /// The server does not probe for this interface, so implementing it next to
    /// <see cref="IServerInternal"/> has no effect on the clock the server uses.
    /// </remarks>
    [Obsolete("Use IServerContext.TimeProvider instead.")]
    public interface ITimeProviderProvider
    {
        /// <summary>
        /// Gets the server's <see cref="TimeProvider"/>; never
        /// <c>null</c>. Defaults to <see cref="TimeProvider.System"/>
        /// when the server was constructed without an explicit provider.
        /// </summary>
        TimeProvider TimeProvider { get; }
    }
}
