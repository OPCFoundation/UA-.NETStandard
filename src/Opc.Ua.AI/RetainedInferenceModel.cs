// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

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
        public InferenceModelIdentity CopyIdentity() => m_identity;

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

    /// <summary>
    /// Receives an opaque capability for one accepted inference invocation.
    /// </summary>
    /// <remarks>
    /// The producer invokes this module before returning the accepted result. Only this exact invocation callback
    /// can acquire a model hold; raw ModelUsed NodeIds and <see cref="IRetainedInferenceModelSource"/> metadata
    /// cannot create one.
    /// </remarks>
    public interface IRetainedInferenceModelConsumer
    {
        /// <summary>
        /// Adopts or declines the exact retained-model dependency presented by the producer.
        /// </summary>
        /// <param name="invocation">The capability for this accepted invocation.</param>
        /// <param name="cancellationToken">Cancels the dependent adoption before the result is accepted.</param>
        ValueTask OnRetainedInferenceModelAsync(
            RetainedInferenceModelInvocation invocation,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Retires every dependent that can retain this producer before ordered server withdrawal.
        /// </summary>
        /// <returns>Completion after every accepted hold owned by this module has been released.</returns>
        ValueTask RetireRetainedInferenceModelsAsync();
    }

    /// <summary>
    /// Owns the sole acquisition opportunity for one exact retained-model result.
    /// </summary>
    /// <remarks>
    /// The producer seals the capability after the consumer callback. A stale, replayed, or foreign invocation
    /// cannot acquire a route dependency. Acquired holds are idempotently released by their owners.
    /// </remarks>
    public sealed class RetainedInferenceModelInvocation : IDisposable
    {
        /// <summary>
        /// Creates an invocation capability around the producer's exact registered-generation admission.
        /// </summary>
        internal RetainedInferenceModelInvocation(
            RetainedInferenceModel model,
            Func<Action?> acquire)
        {
            Model = model ?? throw new ArgumentNullException(nameof(model));
            m_acquire = acquire ?? throw new ArgumentNullException(nameof(acquire));
        }

        /// <summary>
        /// Gets the retained model belonging to this invocation.
        /// </summary>
        public RetainedInferenceModel Model { get; }

        /// <summary>
        /// Attempts the sole hold acquisition while this invocation remains admitted.
        /// </summary>
        public bool TryAcquireHold([NotNullWhen(true)] out IRetainedInferenceModelHold? hold)
        {
            lock (m_lock)
            {
                hold = null;
                if (m_state != 0 || m_hold is not null)
                {
                    return false;
                }
                Action? release = m_acquire();
                if (release is null)
                {
                    return false;
                }
                m_hold = new RetainedInferenceModelHold(release);
                hold = m_hold;
                return true;
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Rollback();
        }

        /// <summary>
        /// Commits dependent ownership and permanently seals the capability.
        /// </summary>
        internal void Commit()
        {
            lock (m_lock)
            {
                if (m_state != 0)
                {
                    throw new InvalidOperationException("The retained-model invocation is already completed.");
                }
                m_state = 1;
            }
        }

        /// <summary>
        /// Releases a hold acquired during an invocation that was aborted or cancelled.
        /// </summary>
        internal void Rollback()
        {
            RetainedInferenceModelHold? hold;
            lock (m_lock)
            {
                if (m_state != 0)
                {
                    return;
                }
                m_state = 2;
                hold = m_hold;
            }
            hold?.Dispose();
        }

        private readonly Func<Action?> m_acquire;
        private readonly Lock m_lock = new();
        private RetainedInferenceModelHold? m_hold;
        private int m_state;

        /// <summary>
        /// Adapts the server-owned route admission to the dependent's public lifetime handle.
        /// </summary>
        private sealed class RetainedInferenceModelHold(Action release) :
            IRetainedInferenceModelHold
        {
            /// <inheritdoc/>
            public void Dispose()
            {
                lock (m_lock)
                {
                    if (m_release is { } release)
                    {
                        m_release = null;
                        release();
                    }
                }
            }

            private Action? m_release = release ?? throw new ArgumentNullException(nameof(release));
            private readonly Lock m_lock = new();
        }
    }

    /// <summary>
    /// Retains one exact producer generation and ModelType node until the dependent is retired or disposed.
    /// </summary>
    public interface IRetainedInferenceModelHold : IDisposable
    {
    }
}
