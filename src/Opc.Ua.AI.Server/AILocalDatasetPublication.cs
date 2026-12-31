// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using System.Threading;

namespace Opc.Ua.AI.Server
{
    /// <summary>
    /// Application-owned, single-use publication of one immutable local Dataset.
    /// </summary>
    /// <remarks>
    /// The application supplies the bytes and their metadata, keeps the publication alive,
    /// and revokes it before withdrawing the Dataset or reassigning the owner account.
    /// Only one AI node manager can admit it. Revocation and manager shutdown are permanent.
    /// The server publishes metadata, not the artifact bytes.
    /// </remarks>
    public sealed class AILocalDatasetPublication
    {
        /// <summary>
        /// Takes an owned copy of a nonempty local artifact of at most 1 MiB and its expected SHA-256.
        /// </summary>
        /// <param name="datasetId">The application-issued Dataset identifier.</param>
        /// <param name="version">The immutable artifact version within that identity.</param>
        /// <param name="sourceKind">The application's attested sample provenance.</param>
        /// <param name="sampleCount">The application's count of samples in the artifact.</param>
        /// <param name="ownerUserName">The exact, non-reassigned server username allowed to read.</param>
        /// <param name="artifact">The artifact bytes; the server does not interpret or retrieve them.</param>
        /// <param name="expectedSha256">The SHA-256 of the bytes from the application.</param>
        public AILocalDatasetPublication(
            string datasetId,
            string version,
            DatasetSourceEnum sourceKind,
            ulong sampleCount,
            string ownerUserName,
            ByteString artifact,
            ByteString expectedSha256)
        {
            ValidateText(datasetId, nameof(datasetId));
            ValidateText(version, nameof(version));
            ValidateText(ownerUserName, nameof(ownerUserName));
            if (sourceKind is not (DatasetSourceEnum.Real or DatasetSourceEnum.Synthetic or DatasetSourceEnum.Mixed))
            {
                throw new ArgumentOutOfRangeException(nameof(sourceKind));
            }
            if (sampleCount == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sampleCount));
            }
            if (artifact.Length is 0 or > 1024 * 1024)
            {
                throw new ArgumentException("The local Dataset artifact must contain 1 to 1048576 bytes.",
                    nameof(artifact));
            }
            if (expectedSha256.Length != 32)
            {
                throw new ArgumentException("The expected SHA-256 must contain 32 bytes.", nameof(expectedSha256));
            }

            DatasetId = datasetId;
            Version = version;
            SourceKind = sourceKind;
            SampleCount = sampleCount;
            OwnerUserName = ownerUserName;
            m_artifact = artifact.Memory.Span.ToArray();
            m_expectedSha256 = expectedSha256.Memory.Span.ToArray();
        }

        /// <summary>
        /// Application-issued identity of the frozen Dataset.
        /// </summary>
        internal string DatasetId { get; }

        /// <summary>
        /// Application-issued immutable version.
        /// </summary>
        internal string Version { get; }

        /// <summary>
        /// Attested sample provenance.
        /// </summary>
        internal DatasetSourceEnum SourceKind { get; }

        /// <summary>
        /// Attested sample count.
        /// </summary>
        internal ulong SampleCount { get; }

        /// <summary>
        /// Exact username provisioned by the application for this publication.
        /// </summary>
        internal string OwnerUserName { get; }

        /// <summary>
        /// Permanently withdraws authority to discover or read the Dataset.
        /// </summary>
        public void Revoke()
        {
            Interlocked.Exchange(ref m_binding, s_revoked);
        }

        /// <summary>
        /// Verifies the artifact and admits it to exactly one manager lifetime.
        /// </summary>
        internal ByteString Bind(object owner)
        {
            byte[] actual = SHA256.HashData(m_artifact);
            if (!actual.AsSpan().SequenceEqual(m_expectedSha256))
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "The local Dataset artifact does not match the expected SHA-256.");
            }

            object? previous = Interlocked.CompareExchange(ref m_binding, owner, null);
            if (previous is not null)
            {
                throw new ServiceResultException(StatusCodes.BadInvalidState, ReferenceEquals(previous, s_revoked)
                    ? "The local Dataset publication was revoked."
                    : "The local Dataset publication already belongs to a node manager.");
            }

            return ByteString.From(actual);
        }

        /// <summary>
        /// Copies the expected artifact digest, verified before publication by <see cref="Bind"/>.
        /// </summary>
        internal ByteString CopyDigest()
        {
            return ByteString.From(m_expectedSha256.AsSpan());
        }

        /// <summary>
        /// Checks the exact current publication binding, not a Dataset identifier or NodeId.
        /// </summary>
        internal bool IsCurrent(object owner)
        {
            return ReferenceEquals(Volatile.Read(ref m_binding), owner);
        }

        /// <summary>
        /// Ends this binding without affecting a publication admitted by another manager.
        /// </summary>
        internal void EndBinding(object owner)
        {
            Interlocked.CompareExchange(ref m_binding, s_revoked, owner);
        }

        private static void ValidateText(string value, string parameter)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                value.Length > 256 ||
                !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException("Use 1 to 256 characters without surrounding whitespace.", parameter);
            }
        }

        /// <summary>
        /// Sentinel for a permanently ended publication.
        /// </summary>
        private static readonly object s_revoked = new();
        private readonly byte[] m_artifact;
        private readonly byte[] m_expectedSha256;
        private object? m_binding;
    }
}
