// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Client;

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
            (_, Variant direct) = await ReadTelemetryPropertyAsync(properties, "SourceNodeId", ct)
                .ConfigureAwait(false);
            (_, Variant path) = await ReadTelemetryPropertyAsync(properties, "SourceBrowsePath", ct)
                .ConfigureAwait(false);
            (_, Variant semantic) = await ReadTelemetryPropertyAsync(properties, "SourceSemanticId", ct)
                .ConfigureAwait(false);

            NodeId node = NodeId.Null;
            RelativePath? browsePath = null;
            string? semanticId = null;
            if ((!direct.IsNull && (!IsScalarOfType(direct, BuiltInType.NodeId) || !direct.TryGetValue(out node))) ||
                (!path.IsNull && !path.TryGetStructure<RelativePath>(m_session.MessageContext, out browsePath)) ||
                (!semantic.IsNull &&
                    (!IsScalarOfType(semantic, BuiltInType.String) ||
                        !semantic.TryGetValue(out semanticId))))
            {
                throw new ServiceResultException(StatusCodes.BadTypeMismatch);
            }
            if ((node.IsNull ? 0 : 1) +
                (browsePath is { Elements.Count: > 0 } ? 1 : 0) +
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

        /// <summary>
        /// Limits qualified scalar units to scalar-input conversion routes, never transform Scale.
        /// </summary>
        private static bool UsesQualifiedScalarUnits(BindingInfo binding)
        {
            return binding.Kind is OpenUsdRenderTargetKind.Custom or OpenUsdRenderTargetKind.Opacity or
                OpenUsdRenderTargetKind.DisplayColor or OpenUsdRenderTargetKind.EmissiveColor ||
                (binding.Kind == OpenUsdRenderTargetKind.Scale &&
                    binding.PropertyName is { Length: > 0 } property &&
                    !property.StartsWith("xformOp:", StringComparison.Ordinal));
        }

        /// <summary>
        /// Validates both declared scalar units before resolving a source.
        /// </summary>
        private async Task ReadTelemetryUnitsAsync(
            BindingInfo binding, ArrayOf<ReferenceDescription> properties, CancellationToken ct)
        {
            EUInformation? source = await ReadTelemetryUnitAsync(properties, "SourceEngineeringUnits", ct)
                .ConfigureAwait(false);
            EUInformation? target = await ReadTelemetryUnitAsync(properties, "TargetEngineeringUnits", ct)
                .ConfigureAwait(false);
            string? sourceCode = GetTelemetryUnitCode(source);
            string? targetCode = GetTelemetryUnitCode(target);
            binding.TelemetryUnitConversion = (sourceCode, targetCode) switch
            {
                _ when sourceCode == targetCode => (1.0, 0.0),
                (kUneceRadian, kUneceDegree) => (180.0 / Math.PI, 0.0),
                (kUneceDegree, kUneceRadian) => (Math.PI / 180.0, 0.0),
                ("CEL", "KEL") => (1.0, 273.15),
                ("KEL", "CEL") => (1.0, -273.15),
                _ => throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "Telemetry engineering units must be both absent or a supported pair.")
            };
            binding.SourceEngineeringUnits = source;
            binding.TargetEngineeringUnits = target;
        }

        /// <summary>
        /// Reads an optional qualified scalar EUInformation without accepting null as absence.
        /// </summary>
        private async Task<EUInformation?> ReadTelemetryUnitAsync(
            ArrayOf<ReferenceDescription> properties, string name, CancellationToken ct)
        {
            (bool found, Variant value) = await ReadTelemetryPropertyAsync(properties, name, ct).ConfigureAwait(false);
            if (!found)
            {
                return null;
            }
            return value.TryGetStructure<EUInformation>(m_session.MessageContext, out EUInformation? unit) ? unit :
                throw new ServiceResultException(StatusCodes.BadTypeMismatch, "A telemetry unit is not scalar.");
        }

        /// <summary>
        /// Accepts only the official UNECE namespace and a packed common code, not display text.
        /// </summary>
        private static string? GetTelemetryUnitCode(EUInformation? unit)
        {
            if (unit is null)
            {
                return null;
            }
            string code = UnitCode(unit);
            int packed = 0;
            foreach (char character in code)
            {
                if (character is not (>= 'A' and <= 'Z') and not (>= '0' and <= '9'))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError, "Invalid telemetry unit code.");
                }
                packed = (packed << 8) | character;
            }
            return unit.NamespaceUri == "http://www.opcfoundation.org/UA/units/un/cefact" &&
                code.Length is >= 1 and <= 3 &&
                packed == unit.UnitId ? code :
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "A telemetry unit must declare its packed code in the official UNECE namespace.");
        }

        /// <summary>
        /// Resolves exact mandatory target strings without normalizing slash aliases.
        /// </summary>
        private async Task ReadTelemetryTargetAsync(
            BindingInfo binding, ArrayOf<ReferenceDescription> properties, string? representationPath,
            CancellationToken ct)
        {
            string path = await ReadTelemetryTargetStringAsync(properties, "TargetPrimPath", ct).ConfigureAwait(false);
            if (path.Length == 0 || path[0] != '/')
            {
                if (representationPath is null || !IsCanonicalTelemetryPath(representationPath))
                {
                    throw new ServiceResultException(StatusCodes.BadConfigurationError,
                        "A relative or empty TargetPrimPath requires a canonical absolute representation PrimPath.");
                }
                path = path.Length == 0 ? representationPath : representationPath + "/" + path;
            }
            if (!IsCanonicalTelemetryPath(path))
            {
                throw new ServiceResultException(
                    StatusCodes.BadConfigurationError, "Invalid telemetry TargetPrimPath.");
            }
            string property = await ReadTelemetryTargetStringAsync(properties, "TargetPropertyName", ct)
                .ConfigureAwait(false);
            if (!UsdFileSink.IsValidPropertyName(property))
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError,
                    "Invalid telemetry TargetPropertyName.");
            }
            binding.PrimPath = path;
            binding.PropertyName = property;
        }

        /// <summary>
        /// Requires a canonical absolute path before using the sink's identifier and bounds checks.
        /// </summary>
        private static bool IsCanonicalTelemetryPath(string path)
        {
            return path.Length > 1 &&
                path.Length <= UsdFileSink.MaxPrimPathLength &&
                path[0] == '/' &&
                path[^1] != '/' &&
                path.IndexOf("//", StringComparison.Ordinal) < 0 &&
                UsdFileSink.IsValidPrimPath(path);
        }

        /// <summary>
        /// Reads an exact non-null scalar String, including a declared empty String.
        /// </summary>
        private async Task<string> ReadTelemetryTargetStringAsync(
            ArrayOf<ReferenceDescription> properties, string name, CancellationToken ct)
        {
            (bool found, Variant value) = await ReadTelemetryPropertyAsync(properties, name, ct).ConfigureAwait(false);
            if (!found)
            {
                throw new ServiceResultException(StatusCodes.BadConfigurationError, $"{name} is required.");
            }
            return IsScalarOfType(value, BuiltInType.String) &&
                value.TryGetValue(out string? text) &&
                text is not null ? text :
                throw new ServiceResultException(StatusCodes.BadTypeMismatch, $"{name} is not a scalar String.");
        }

        /// <summary>
        /// Checks the declared Variant kind before a conversion-capable accessor.
        /// </summary>
        private static bool IsScalarOfType(Variant value, BuiltInType type)
        {
            return value.TypeInfo.IsScalar && value.TypeInfo.BuiltInType == type;
        }
    }
}
