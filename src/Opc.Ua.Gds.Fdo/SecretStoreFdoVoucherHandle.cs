// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Enrollment;
using global::Fdo.Initialization;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Borrows a provisioned voucher secret from the host's protected secret registry for each HMAC operation.
    /// </summary>
    public sealed class SecretStoreFdoVoucherHandle : IFdoDeviceInitializeHmacSecret
    {
        /// <summary>
        /// Binds the handle to the provisioned secret identifier and HMAC-SHA-256 or HMAC-SHA-384.
        /// </summary>
        public SecretStoreFdoVoucherHandle(
            ISecretRegistry secrets, SecretIdentifier identifier, FdoDeviceHmacAlgorithm algorithm)
        {
            m_secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
            KeySizeInBytes = algorithm switch
            {
                FdoDeviceHmacAlgorithm.HmacSha256 => 32,
                FdoDeviceHmacAlgorithm.HmacSha384 => 64,
                _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
            };
            m_identifier = identifier;
            Algorithm = algorithm;
        }

        /// <inheritdoc/>
        public FdoDeviceHmacAlgorithm Algorithm { get; }

        /// <inheritdoc/>
        public int KeySizeInBytes { get; }

        /// <inheritdoc/>
        public async ValueTask<ReadOnlyMemory<byte>> ComputeAsync(
            ReadOnlyMemory<byte> encodedHeaderContents, CancellationToken cancellationToken)
        {
            using ISecret? secret = await m_secrets.GetAsync(m_identifier, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (secret == null || secret.Bytes.Length != KeySizeInBytes)
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError, "The provisioned FDO voucher secret is missing or invalid.");
            }
            return Algorithm == FdoDeviceHmacAlgorithm.HmacSha256
                ? HMACSHA256.HashData(secret.Bytes, encodedHeaderContents.Span)
                : HMACSHA384.HashData(secret.Bytes, encodedHeaderContents.Span);
        }

        private readonly ISecretRegistry m_secrets;
        private readonly SecretIdentifier m_identifier;
    }
}
