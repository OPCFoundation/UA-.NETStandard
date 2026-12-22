// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;

namespace Opc.Ua
{
    /// <summary>
    /// Constants and helpers shared by the 2.0.3 to 2.1 migration shims.
    /// </summary>
    /// <remarks>
    /// The shims restore public API that 2.0.3 shipped without
    /// <c>[Obsolete]</c> and 2.1 removed. Each shim keeps its 2.0.3 signature,
    /// forwards to the 2.1 replacement and is marked <c>[Obsolete]</c> with
    /// the replacement, so a project upgraded to 2.1 builds again and the
    /// warnings show what to change. Move to the replacements and remove the
    /// compile asset afterwards.
    /// </remarks>
    internal static class MigrationShim
    {
        /// <summary>
        /// Prefix of every shim's obsolete message.
        /// </summary>
        internal const string Removed = "Removed in 2.1 and restored by the migration shim. ";

        /// <summary>
        /// Link to the value source and method binding migration notes.
        /// </summary>
        internal const string NodeStateGuide =
            " See https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/migrate/2.1/node-managers.md#value-sources-and-method-binding";

        /// <summary>
        /// Link to the server monitored item migration notes.
        /// </summary>
        internal const string MonitoredItemGuide =
            " See https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#server-monitored-items";

        /// <summary>
        /// Link to the configuration migration notes.
        /// </summary>
        internal const string ConfigurationGuide =
            " See https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#removed-obsolete-api";

        /// <summary>
        /// Link to the custom certificate store type migration notes.
        /// </summary>
        internal const string CertificateStoreGuide =
            " See https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#custom-certificate-store-types";

        /// <summary>
        /// Obsolete message of the synchronous history continuation point
        /// members, with the link to their migration notes.
        /// </summary>
        internal const string HistoryContinuationAsyncOnly =
            "History continuation points are asynchronous only in 2.1; await the Async member instead." +
            " See https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#custom-history-continuation-stores";

        /// <summary>
        /// Link to the notes on the server node manager that replaced the
        /// core, diagnostics and configuration node managers.
        /// </summary>
        internal const string ServerNodeManagerGuide =
            " See https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#one-servernodemanager-replaces-the-system-node-managers";

        /// <summary>
        /// Link to the notes on the removed synchronous node manager API.
        /// </summary>
        internal const string NodeManagerGuide =
            " See https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/migrate/2.1/node-managers.md#removed-synchronous-api";

        /// <summary>
        /// Blocks on a value task the way the 2.0.3 synchronous members did.
        /// </summary>
        /// <typeparam name="T">The result type.</typeparam>
        internal static T Wait<T>(ValueTask<T> task)
        {
            return task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();
        }

        /// <summary>
        /// Blocks on a value task the way the 2.0.3 synchronous members did.
        /// </summary>
        internal static void Wait(ValueTask task)
        {
            if (task.IsCompletedSuccessfully)
            {
                return;
            }
            task.AsTask().GetAwaiter().GetResult();
        }
    }
}
