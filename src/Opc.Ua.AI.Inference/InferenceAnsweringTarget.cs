// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua.AI.Inference
{
    /// <summary>
    /// Provider facts for the actual deployed target selected for execution.
    /// </summary>
    /// <remarks>
    /// Capture this target when dispatch commits to the actual model. Reuse it for executions
    /// against that immutable target, and create a new one for a substitution.
    /// </remarks>
    public sealed class InferenceAnsweringTarget
    {
        /// <summary>
        /// Captures the deployed target's metadata and defensively copies its digest.
        /// </summary>
        public InferenceAnsweringTarget(
            string deploymentId, string modelId, BackendModel model, DigestProvenanceEnum digestProvenance)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(deploymentId);
            ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(model.Version);
            ArgumentNullException.ThrowIfNull(model.DigestAlgorithm);

            if (model.Digest.IsEmpty
                ? digestProvenance != DigestProvenanceEnum.NotAvailable
                : model.Digest.Length < 32 ||
                    string.IsNullOrWhiteSpace(model.DigestAlgorithm) ||
                    digestProvenance is not (DigestProvenanceEnum.DeclaredBySource or
                        DigestProvenanceEnum.ComputedByServer or DigestProvenanceEnum.VerifiedOnStage))
            {
                throw new ArgumentException("Digest bytes, algorithm and evidence must agree.", nameof(model));
            }

            DeploymentId = deploymentId;
            m_identity = new InferenceModelIdentity(modelId, model.Version, new ByteString(model.Digest),
                model.DigestAlgorithm, digestProvenance);
            Model = new BackendModel
            {
                Name = model.Name,
                Publisher = model.Publisher,
                Version = model.Version,
                Framework = model.Framework,
                TaskKind = model.TaskKind,
                Quantization = model.Quantization,
                Digest = m_identity.Digest.Memory,
                DigestAlgorithm = model.DigestAlgorithm
            };
        }

        /// <summary>
        /// Gets the business identifier of the deployment that answered.
        /// </summary>
        public string DeploymentId { get; }

        /// <summary>
        /// Gets the actual producing model's identifier.
        /// </summary>
        public string ModelId => m_identity.ModelId;

        /// <summary>
        /// Gets the producing version, or an empty string when unavailable.
        /// </summary>
        public string Version => m_identity.Version;

        /// <summary>
        /// Gets the evidence class for the captured digest.
        /// </summary>
        public DigestProvenanceEnum DigestProvenance => m_identity.DigestProvenance;

        /// <summary>
        /// Gets the immutable identity of the model that executed.
        /// </summary>
        public InferenceModelIdentity CopyIdentity()
        {
            return m_identity;
        }

        /// <summary>
        /// Gets the target metadata for publishing the retained model.
        /// </summary>
        internal BackendModel Model { get; }

        private readonly InferenceModelIdentity m_identity;
    }
}
