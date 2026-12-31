// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;

namespace Opc.Ua.AI
{
    /// <summary>
    /// The five invocation-time identity facts, independent of the generated wire model.
    /// </summary>
    public sealed class InferenceModelIdentity
    {
        /// <summary>
        /// Takes an owned copy of the captured identity.
        /// </summary>
        internal InferenceModelIdentity(
            string modelId, string version, ByteString digest, string digestAlgorithm, DigestProvenanceEnum provenance)
        {
            ModelId = modelId;
            Version = version;
            m_digest = digest.Copy();
            DigestAlgorithm = digestAlgorithm;
            DigestProvenance = provenance;
        }

        /// <summary>
        /// Gets the actual producing model's identifier.
        /// </summary>
        public string ModelId { get; }

        /// <summary>
        /// Gets the producing version, or an empty string when unavailable.
        /// </summary>
        public string Version { get; }

        /// <summary>
        /// Gets a defensive copy of the captured artifact digest.
        /// </summary>
        public ByteString Digest => m_digest.Copy();

        /// <summary>
        /// Gets the reported digest algorithm.
        /// </summary>
        public string DigestAlgorithm { get; }

        /// <summary>
        /// Gets the evidence class for the captured digest.
        /// </summary>
        public DigestProvenanceEnum DigestProvenance { get; }

        private readonly ByteString m_digest;
    }

    /// <summary>
    /// An exact producing model and its local ModelType reference.
    /// </summary>
    public sealed class RetainedInferenceModel
    {
        /// <summary>
        /// Associates captured evidence with the model node published by the local producer.
        /// </summary>
        internal RetainedInferenceModel(
            NodeId deploymentNodeId, string deploymentId, NodeId modelNodeId, InferenceModelIdentity identity)
        {
            DeploymentNodeId = deploymentNodeId;
            DeploymentId = deploymentId;
            ModelNodeId = modelNodeId;
            m_identity = identity;
        }

        /// <summary>
        /// Gets the local deployment that answered.
        /// </summary>
        public NodeId DeploymentNodeId { get; }

        /// <summary>
        /// Gets the business identifier of the deployment that answered.
        /// </summary>
        public string DeploymentId { get; }

        /// <summary>
        /// Gets the local ModelType instance retained for the producer's lifetime.
        /// </summary>
        public NodeId ModelNodeId { get; }

        /// <summary>
        /// Gets the immutable captured identity without consulting AddressSpace state.
        /// </summary>
        public InferenceModelIdentity CopyIdentity()
        {
            return m_identity;
        }

        private readonly InferenceModelIdentity m_identity;
    }

    /// <summary>
    /// Resolves historical model references issued by the same local producer.
    /// </summary>
    public interface IRetainedInferenceModelSource
    {
        /// <summary>
        /// Resolves an accepted result's ModelUsed, never the deployment's current UsesModel.
        /// Keep the producer alive while consuming results still reference its models.
        /// </summary>
        bool TryGetRetainedInferenceModel(NodeId modelUsed, [NotNullWhen(true)] out RetainedInferenceModel? model);
    }
}
