// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server.Hosting
{
    /// <summary>
    /// Runs the startup tasks of a hosted server in registration order.
    /// </summary>
    internal static class ServerStartupTaskRunner
    {
        /// <summary>
        /// Runs <paramref name="startupTasks"/> one after the other. The first failure is
        /// reported through <paramref name="logFailure"/> and thrown; a cancellation
        /// through <paramref name="ct"/> is thrown without being reported.
        /// </summary>
        public static async Task RunAsync(
            IEnumerable<IServerStartupTask> startupTasks,
            StandardServer server,
            Action<Exception, string?> logFailure,
            CancellationToken ct)
        {
            foreach (IServerStartupTask startupTask in startupTasks)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    await startupTask
                        .OnServerStartedAsync(server.CurrentInstance, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logFailure(ex, startupTask.GetType().FullName);
                    throw;
                }
            }
        }
    }
}
