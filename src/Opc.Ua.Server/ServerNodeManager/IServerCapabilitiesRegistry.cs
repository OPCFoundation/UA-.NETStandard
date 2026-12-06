// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Server
{
    /// <summary>
    /// The server capabilities in namespace 0: <c>Server/ServerCapabilities</c> (aggregate
    /// functions, modelling rules, conformance units and server profiles), the
    /// <c>HistoryServerCapabilities</c> and the Server object EventNotifier. Hosted by the
    /// server node manager (<see cref="IServerNodeManager.Capabilities"/>).
    /// </summary>
    public interface IServerCapabilitiesRegistry
    {
        /// <summary>
        /// Adds an aggregate function to the server capabilities object.
        /// </summary>
        ValueTask AddAggregateFunctionAsync(
            NodeId aggregateId,
            string aggregateName,
            bool isHistorical,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Adds a modelling rule to the server capabilities object.
        /// </summary>
        ValueTask AddModellingRuleAsync(NodeId modellingRuleId, string modellingRuleName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Publishes the supported conformance units to
        /// <c>Server/ServerCapabilities/ConformanceUnits</c> and merges the
        /// enabled server profiles into <c>Server/ServerCapabilities/ServerProfileArray</c>
        /// (per OPC UA Part 7). Profiles present before the first call (e.g. from
        /// configuration) are preserved; the merged profiles of an earlier call
        /// are replaced, so a profile left out is withdrawn.
        /// </summary>
        ValueTask PublishConformanceUnitsAsync(
            ArrayOf<QualifiedName> conformanceUnits,
            ArrayOf<string> serverProfiles,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the default history capabilities object.
        /// </summary>
        ValueTask<HistoryServerCapabilitiesState> GetDefaultHistoryCapabilitiesAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Updates the Server object EventNotifier based on history capabilities.
        /// </summary>
        ValueTask UpdateServerEventNotifierAsync(CancellationToken cancellationToken = default);
    }
}
