// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Client;

namespace Opc.Ua.WotCon.Bindings.OpcUa
{
    internal sealed partial class OpcUaWotBindingChannel
    {
        private async ValueTask<DataChangeFilter> CreatePercentDeadbandFilterAsync(
            NodeId variable,
            (double Percentage, double Minimum, double Maximum) authored,
            PathSessionState state,
            CancellationToken cancellationToken)
        {
            ValidatePathSessionState(state);
            if (m_requirePercentDeadbandRangeWitness)
            {
                await ValidatePercentDeadbandRangeAsync(
                    variable, authored.Minimum, authored.Maximum, state, cancellationToken).ConfigureAwait(false);
            }
            return new DataChangeFilter
            {
                Trigger = DataChangeTrigger.StatusValue,
                DeadbandType = (uint)DeadbandType.Percent,
                DeadbandValue = authored.Percentage
            };
        }

        private async ValueTask ValidatePercentDeadbandRangeAsync(
            NodeId variable,
            double advertisedLow,
            double advertisedHigh,
            PathSessionState state,
            CancellationToken cancellationToken)
        {
            NodeId typeDefinition = await ReadPercentReferenceAsync(
                variable, Types.ReferenceTypeIds.HasTypeDefinition, NodeClass.VariableType, default, state,
                cancellationToken).ConfigureAwait(false);
            if (!await m_session.NodeCache.IsTypeOfAsync(
                typeDefinition, VariableTypeIds.AnalogItemType, cancellationToken).ConfigureAwait(false))
            {
                throw new ServiceResultException(
                    StatusCodes.BadMonitoredItemFilterUnsupported, "Percent deadband requires a live AnalogItem.");
            }
            ValidatePathSessionState(state);
            NodeId euRange = await ReadPercentReferenceAsync(
                variable, Types.ReferenceTypeIds.HasProperty, NodeClass.Variable,
                new QualifiedName(Ua.BrowseNames.EURange), state, cancellationToken).ConfigureAwait(false);
            ArrayOf<ReadValueId> requests =
            [
                new ReadValueId { NodeId = variable, AttributeId = Attributes.DataType },
                new ReadValueId { NodeId = euRange, AttributeId = Attributes.DataType },
                new ReadValueId { NodeId = euRange, AttributeId = Attributes.Value }
            ];
            ReadResponse response = await m_session.ReadAsync(
                null, 0, TimestampsToReturn.Neither, requests, cancellationToken).ConfigureAwait(false);
            ValidatePathSessionState(state);
            ResponseHeader header = response.ResponseHeader;
            if (StatusCode.IsBad(header.ServiceResult))
            {
                ValidateDiagnosticIndexes(header.ServiceDiagnostics, header.StringTable.Count);
                throw new ServiceResultException(new ServiceResult(
                    header.ServiceResult, header.ServiceDiagnostics, header.StringTable));
            }
            ClientBase.ValidateResponse(response.Results, requests);
            ClientBase.ValidateDiagnosticInfos(response.DiagnosticInfos, requests);
            for (int i = 0; i < response.Results.Count; i++)
            {
                StatusCode status = response.Results[i].StatusCode;
                if (!StatusCode.IsGood(status))
                {
                    if (StatusCode.IsBad(status))
                    {
                        if (!response.DiagnosticInfos.IsEmpty)
                        {
                            ValidateDiagnosticIndexes(response.DiagnosticInfos[i], header.StringTable.Count);
                        }
                        throw new ServiceResultException(
                            ClientBase.GetResult(status, i, response.DiagnosticInfos, header));
                    }
                    throw new ServiceResultException(
                        StatusCodes.BadNoData, "The live Percent deadband metadata does not have Good quality.");
                }
            }
            if (!response.Results[0].WrappedValue.TryGetValue(out NodeId dataType) ||
                dataType.IsNull ||
                !await m_session.NodeCache.IsTypeOfAsync(
                    dataType, Types.DataTypeIds.Number, cancellationToken).ConfigureAwait(false) ||
                !response.Results[1].WrappedValue.TryGetValue(out NodeId rangeType) ||
                rangeType != Ua.DataTypeIds.Range ||
                !response.Results[2].WrappedValue.TryGetStructure<Range>(state.CreateContext(), out Range? range) ||
                range is null ||
                double.IsNaN(range.Low) ||
                double.IsInfinity(range.Low) ||
                double.IsNaN(range.High) ||
                double.IsInfinity(range.High) ||
                range.Low > range.High)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDeadbandFilterInvalid,
                    "The live AnalogItem must be numeric and expose a valid EURange.");
            }
            ValidatePathSessionState(state);
            if (range.Low != advertisedLow || range.High != advertisedHigh)
            {
                m_logger.PercentDeadbandRangeMismatch(advertisedLow, advertisedHigh, range.Low, range.High);
            }
        }

        private async ValueTask<NodeId> ReadPercentReferenceAsync(
            NodeId variable,
            NodeId referenceType,
            NodeClass nodeClass,
            QualifiedName browseName,
            PathSessionState state,
            CancellationToken cancellationToken)
        {
            NodeId found = default;
            int remainingReferences = 10000;
            await foreach (ReferenceDescription reference in m_session.EnumerateReferencesAsync(
                variable, referenceType, includeSubtypes: referenceType == Types.ReferenceTypeIds.HasProperty,
                ct: cancellationToken).ConfigureAwait(false))
            {
                ValidatePathSessionState(state);
                if (--remainingReferences < 0)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "The Percent deadband metadata browse exceeded its bound.");
                }
                if (reference is null)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadUnknownResponse,
                        "The Percent deadband metadata browse returned a missing reference.");
                }
                if (!browseName.IsNull && reference.BrowseName != browseName)
                {
                    continue;
                }
                var candidate = ExpandedNodeId.ToNodeId(reference.NodeId, state.NamespaceUris);
                if (!reference.IsForward ||
                    reference.NodeClass != nodeClass ||
                    reference.NodeId.ServerIndex != 0 ||
                    candidate.IsNull ||
                    !found.IsNull)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadDeadbandFilterInvalid, "Percent deadband metadata must be unique and local.");
                }
                found = candidate;
            }
            ValidatePathSessionState(state);
            return !found.IsNull
                ? found
                : throw new ServiceResultException(
                    StatusCodes.BadDeadbandFilterInvalid,
                    "The selected Variable lacks required Percent deadband metadata.");
        }
    }

    internal static partial class OpcUaWotBindingChannelLog
    {
        /// <summary>
        /// Reports a known advertised EURange mismatch without modifying the requested Percent deadband.
        /// </summary>
        [LoggerMessage(
            EventId = WotConBindingsEventIds.OpcUaWotBindingChannel + 3,
            Level = LogLevel.Warning,
            Message = "The advertised Percent-deadband EURange [{AdvertisedLow}, {AdvertisedHigh}] differs from " +
                "the live EURange [{LiveLow}, {LiveHigh}]. The native request keeps the authored percentage.")]
        public static partial void PercentDeadbandRangeMismatch(
            this ILogger logger, double advertisedLow, double advertisedHigh, double liveLow, double liveHigh);
    }
}
