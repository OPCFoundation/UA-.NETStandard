// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Rolls back a failed configure step of the activation.
    /// </summary>
    internal static class XRegistryNodeManagerStartup
    {
        public static async ValueTask RunAsync(
            Func<CancellationToken, ValueTask> initialize,
            Func<CancellationToken, ValueTask> rollback,
            CancellationToken cancellationToken)
        {
            bool completed = false;
            try
            {
                await initialize(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                completed = true;
            }
            finally
            {
                if (!completed)
                {
                    await rollback(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }
}
