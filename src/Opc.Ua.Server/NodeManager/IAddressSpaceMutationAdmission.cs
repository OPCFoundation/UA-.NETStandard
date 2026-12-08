// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// Admits work that mutates the serving address space, without exposing how the host
    /// serializes such mutations.
    /// </summary>
    internal interface IAddressSpaceMutationAdmission
    {
        /// <summary>
        /// Completes when no address-space mutation is admitted. A new mutation can be
        /// admitted again as soon as this returns.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        ValueTask WaitUntilIdleAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Admits one address-space mutation if none is admitted, without waiting.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>
        /// The admission, released when disposed, or <c>null</c> when another mutation is admitted.
        /// </returns>
        IDisposable? TryAdmit(CancellationToken cancellationToken);
    }
}
