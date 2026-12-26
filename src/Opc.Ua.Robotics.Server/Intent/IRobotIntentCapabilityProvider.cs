// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.RobotIntent.Server
{
    /// <summary>
    /// Supplies the execution capabilities of the selected executor for an individual controller.
    /// </summary>
    /// <remarks>
    /// Implement this interface on the same instance that implements <see cref="IIntentExecutor"/>.
    /// This contract does not attest transport fencing, safety observations, or stack conformance.
    /// </remarks>
    public interface IRobotIntentCapabilityProvider
    {
        /// <summary>
        /// Gets the supported intents and execution options before the controller is published.
        /// </summary>
        ValueTask<RobotIntentProviderCapabilities> GetCapabilitiesAsync(
            string controllerName,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Execution capabilities reported by an application adapter for one controller.
    /// </summary>
    public sealed record RobotIntentProviderCapabilities
    {
        /// <summary>
        /// Gets the concrete intent types, modes, and per-type features this adapter can execute.
        /// </summary>
        public ArrayOf<DeclaredCapability> Intents { get; init; } = ArrayOf<DeclaredCapability>.Empty;

        /// <summary>
        /// Gets whether the adapter implements continuous blending.
        /// </summary>
        public bool BlendingSupported { get; init; }

        /// <summary>
        /// Gets whether the adapter supports declared path and trajectory execution.
        /// </summary>
        public bool TrajectorySupported { get; init; }

        /// <summary>
        /// Gets whether the adapter regulates force.
        /// </summary>
        public bool ForceControlSupported { get; init; }

        /// <summary>
        /// Gets the facets the application explicitly attests for the controller.
        /// Only facets also supported by local declarations can be published.
        /// </summary>
        public ArrayOf<string> Facets { get; init; } = ArrayOf<string>.Empty;
    }
}
