// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.AI.Server
{
    /// <summary>
    /// How the sample is configured.
    /// </summary>
    /// <remarks>
    /// There is deliberately no second management API. The specification's own
    /// Methods are the control plane, and everything here is startup configuration -
    /// which backend to reach, which deployments to publish, and how the simulated
    /// scenarios behave.
    /// </remarks>
    public sealed class AIOptions
    {
        /// <summary>
        /// Configuration section this binds from.
        /// </summary>
        public const string SectionName = "AiModelManagement";

        /// <summary>
        /// Allows anonymous sessions to request inference, for example on a test host.
        /// Host policy, deployment permissions and ownership checks still apply.
        /// </summary>
        public bool AllowAnonymousInference { get; set; }

        /// <summary>
        /// Identifier of the primary deployment, as published through
        /// <c>DeploymentType.DeploymentId</c>.
        /// </summary>
        public string PrimaryDeploymentId { get; set; } = "primary";

        /// <summary>
        /// Identifier of the deployment the primary falls back to.
        /// </summary>
        public string FallbackDeploymentId { get; set; } = "fallback";

        /// <summary>
        /// Whether to publish a fallback deployment and wire
        /// <c>FallsBackTo</c> from the primary to it.
        /// </summary>
        /// <remarks>
        /// Worth having as a switch because the fallback path is the one whose
        /// failure is invisible: a fallback that answers without reporting the
        /// substituted model in <c>ModelUsed</c> looks perfectly healthy.
        /// </remarks>
        public bool EnableFallback { get; set; } = true;

        /// <summary>
        /// Gets or sets the operator-attested, known jurisdiction for both trusted exact inline providers.
        /// </summary>
        /// <remarks>
        /// This must name a documented jurisdiction and match both backend declarations exactly.
        /// Null leaves exact inline fallback disabled. The stock on-premises and unknown labels are not accepted.
        /// </remarks>
        public string? ExactInlineFallbackJurisdiction { get; set; }

        /// <summary>
        /// Whether to publish a catalogue and an import job (scenario 4.4).
        /// </summary>
        public bool EnableCatalogue { get; set; } = true;

        /// <summary>
        /// Whether to publish a learning job (scenario 4.7).
        /// </summary>
        public bool EnableLearningLoop { get; set; } = true;

        /// <summary>
        /// Lifetime of an idle transfer and retention interval after completion,
        /// failure or cancellation. Active execution renews the deadline.
        /// </summary>
        public TimeSpan TransferExpiry { get; set; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// How long a simulated asynchronous inference takes, so that a client can
        /// observe the job lifecycle rather than the job completing before it has
        /// subscribed.
        /// </summary>
        public TimeSpan AsyncInferenceDelay { get; set; } = TimeSpan.FromSeconds(3);

        /// <summary>
        /// Largest payload the Server will accept through a chunked transfer.
        /// </summary>
        /// <remarks>
        /// A transfer exists because a payload was too large to pass inline, so the
        /// bound that matters is not the inline one. Without a second bound here
        /// "too large for inline" would mean "unbounded", which is a worse answer
        /// than the limit it was meant to relax.
        /// </remarks>
        public ulong MaxTransferSize { get; set; } = 64 * 1024 * 1024;

        /// <summary>
        /// How many transfers may be open at once.
        /// </summary>
        public int MaxConcurrentTransfers { get; set; } = 16;

        /// <summary>
        /// How long an inference started through a transfer may run.
        /// </summary>
        public TimeSpan TransferInferenceTimeout { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Maximum number of asynchronous jobs, including running jobs. At capacity the server
        /// reclaims the oldest completed job or refuses new work if all jobs are running.
        /// </summary>
        /// <remarks>
        /// A job retains its request and its response, so an uncapped set grows in
        /// bytes as well as in nodes, and any session that can call InvokeAsync can
        /// grow it. Transfers already have both an expiry and a cap; jobs need the
        /// same for the same reason.
        /// </remarks>
        public int MaxRetainedJobs { get; set; } = 64;

        /// <summary>
        /// Identifier of the model source this Server consumes from.
        /// </summary>
        public string SourceId { get; set; } = "model-source";

        /// <summary>
        /// Captures the scalar settings for a server definition.
        /// </summary>
        internal AIOptions Snapshot()
        {
            if (TransferExpiry < TimeSpan.FromMilliseconds(1) || TransferExpiry.TotalMilliseconds > uint.MaxValue - 1)
            {
                throw new ArgumentOutOfRangeException(nameof(TransferExpiry));
            }
            return (AIOptions)MemberwiseClone();
        }
    }
}
