// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.OpenUsd.Client
{
    public sealed partial class OpenUsdConnector
    {
        /// <summary>
        /// Reads all qualified telemetry metadata before making a source available for resolution.
        /// </summary>
        private async Task ReadQualifiedLiveMetadataAsync(
            BindingInfo binding, ArrayOf<ReferenceDescription> properties, CancellationToken ct)
        {
            binding.Scale = await ReadTelemetryCoefficientAsync(properties, "Scale", 1.0, ct).ConfigureAwait(false);
            binding.Offset = await ReadTelemetryCoefficientAsync(properties, "Offset", 0.0, ct).ConfigureAwait(false);
            (_, Variant direct) = await ReadTelemetryPropertyAsync(properties, "SourceNodeId", ct).ConfigureAwait(false);
            (_, Variant path) = await ReadTelemetryPropertyAsync(properties, "SourceBrowsePath", ct).ConfigureAwait(false);
            (_, Variant semantic) = await ReadTelemetryPropertyAsync(properties, "SourceSemanticId", ct)
                .ConfigureAwait(false);

            NodeId node = NodeId.Null;
            RelativePath? browsePath = null;
            string? semanticId = null;
            if ((!direct.IsNull && !direct.TryGetValue(out node)) ||
                (!path.IsNull && !path.TryGetStructure(m_session.MessageContext, out browsePath)) ||
                (!semantic.IsNull && !semantic.TryGetValue(out semanticId)))
            {
                throw new ServiceResultException(StatusCodes.BadTypeMismatch);
            }
            if ((node.IsNull ? 0 : 1) + (browsePath is { Elements.Count: > 0 } ? 1 : 0) +
                (string.IsNullOrEmpty(semanticId) ? 0 : 1) != 1)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError);
            }
            binding.SourceNodeId = node;
            binding.SourceBrowsePath = browsePath is { Elements.Count: > 0 } ? browsePath : null;
            binding.SourceSemanticId = semanticId;
        }

        /// <summary>
        /// Reads the mandatory activation declaration before any other telemetry values.
        /// </summary>
        private async Task<bool> ReadTelemetryEnabledAsync(
            ArrayOf<ReferenceDescription> properties, CancellationToken ct)
        {
            (bool found, Variant value) = await ReadTelemetryPropertyAsync(properties, "Enabled", ct)
                .ConfigureAwait(false);
            if (!found)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError, "Enabled is required.");
            }
            return value.TryGetValue(out bool enabled) ? enabled :
                throw new ServiceResultException(StatusCodes.BadTypeMismatch, "Enabled is not a scalar Boolean.");
        }

        /// <summary>
        /// Browses exactly the descriptor's forward HasProperty Variable declarations.
        /// </summary>
        private async Task<ArrayOf<ReferenceDescription>> BrowseTelemetryPropertiesAsync(
            NodeId descriptorId, CancellationToken ct)
        {
            m_remotePeer?.RequireCurrent();
            (ArrayOf<ArrayOf<ReferenceDescription>> results, ArrayOf<ServiceResult> errors) =
                await m_session.ManagedBrowseAsync(null, null, [descriptorId], 0, BrowseDirection.Forward,
                    ReferenceTypeIds.HasProperty, false, (uint)NodeClass.Variable, ct).ConfigureAwait(false);
            m_remotePeer?.RequireCurrent();
            if (errors.Count != 1 || results.Count != 1)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }
            if (ServiceResult.IsNotGood(errors[0]))
            {
                throw new ServiceResultException(errors[0]);
            }
            return results[0];
        }

        /// <summary>
        /// Defaults an absent coefficient, not a malformed or non-Good declaration.
        /// </summary>
        private async Task<double> ReadTelemetryCoefficientAsync(
            ArrayOf<ReferenceDescription> properties, string name, double defaultValue, CancellationToken ct)
        {
            (bool found, Variant value) = await ReadTelemetryPropertyAsync(properties, name, ct).ConfigureAwait(false);
            if (!found)
            {
                return defaultValue;
            }
            if (!value.TryGetValue(out double coefficient))
            {
                throw new ServiceResultException(StatusCodes.BadTypeMismatch);
            }
            return coefficient.IsFinite() ? coefficient : throw new ServiceResultException(StatusCodes.BadOutOfRange);
        }

        /// <summary>
        /// Reuses qualified property lookup while retaining the admitted remote session check around each read.
        /// </summary>
        private async Task<(bool Found, Variant Value)> ReadTelemetryPropertyAsync(
            ArrayOf<ReferenceDescription> properties, string name, CancellationToken ct)
        {
            m_remotePeer?.RequireCurrent();
            var value = await ReadComponentSelectorPropertyAsync(properties, name, ct).ConfigureAwait(false);
            m_remotePeer?.RequireCurrent();
            return value;
        }
    }
}
