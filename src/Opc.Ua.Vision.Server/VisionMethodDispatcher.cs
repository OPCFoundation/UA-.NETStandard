// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Server;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Wot;

namespace Opc.Ua.Vision.Server
{
    /// <summary>
    /// Wires the generated Vision method delegates to the injected
    /// providers, applies specification-mandated status codes, and
    /// records failures via the source-generated logger.
    /// </summary>
    internal sealed class VisionMethodDispatcher
    {
        public VisionMethodDispatcher(VisionRegistry registry, ILogger logger)
        {
            m_registry = registry;
            m_logger = logger;
        }

        public void AttachMediaMethods(NodeId sensorNodeId, VisionMediaManagementState media)
        {
            media.GetStreamEndpoint?.OnCall = CreateGetStreamEndpointHandler(sensorNodeId);
            media.ReleaseStreamEndpoint?.OnCall = CreateReleaseStreamEndpointHandler(sensorNodeId);
            media.ConfigureStreamEndpoint?.OnCall = CreateConfigureStreamEndpointHandler(sensorNodeId);
            media.SelectEndpoint?.OnCall = CreateSelectEndpointHandler(sensorNodeId);
            if (media.GetClip is { } getClip)
            {
                getClip.OnCall = CreateGetClipHandler(sensorNodeId);
                getClip.OnResponseBudgetFallback = WithoutInlineClip;
            }
        }

        public void AttachPipelineMethods(NodeId pipelineNodeId, InferencePipelineState pipeline)
        {
            pipeline.RunInference?.OnCall = CreateRunInferenceHandler(pipelineNodeId);
            pipeline.StartContinuous?.OnCall = CreateStartContinuousHandler(pipelineNodeId);
            pipeline.Stop?.OnCall = CreateStopHandler(pipelineNodeId);
        }

        public void AttachFeedbackMethods(NodeId pipelineNodeId, VisionFeedbackState feedback)
        {
            feedback.SubmitDetections?.OnCall = CreateSubmitDetectionsHandler(pipelineNodeId, feedback);
            feedback.SubmitCorrection?.OnCall = CreateSubmitCorrectionHandler(pipelineNodeId, feedback);
            feedback.SubmitImageReference?.OnCall = CreateSubmitImageReferenceHandler(pipelineNodeId, feedback);
        }

        /// <summary>
        /// Applies the advertised and effective server ByteString caps without enlarging the configured cap.
        /// </summary>
        internal static uint BoundInlineImageSize(
            uint limit, ServerObjectState? serverObject, IServiceMessageContext? messageContext)
        {
            uint advertised = serverObject?.ServerCapabilities?.MaxByteStringLength?.Value ?? 0;
            if (advertised > 0)
            {
                limit = Math.Min(limit, advertised);
            }
            int encoding = messageContext?.MaxByteStringLength ?? 0;
            return encoding > 0 ? Math.Min(limit, (uint)encoding) : limit;
        }

        private GetStreamEndpointMethodStateMethodCallHandler CreateGetStreamEndpointHandler(NodeId sensorNodeId)
        {
            return (context, method, objectId, endpoint, profileName, protocol) =>
                DispatchGetStreamEndpointAsync(sensorNodeId, endpoint, profileName, protocol, context);
        }

        private async ValueTask<GetStreamEndpointMethodStateResult> DispatchGetStreamEndpointAsync(
            NodeId sensorNodeId,
            NodeId endpoint,
            string profileName,
            VisionStreamProtocolEnum protocol,
            NodeCallbackContext context)
        {
            if (!IsOutOfBand(protocol))
            {
                return new GetStreamEndpointMethodStateResult { ServiceResult = StatusCodes.BadNotSupported };
            }
            if (!m_registry.TryGetSensor(sensorNodeId, out SensorRegistration? sensor) ||
                sensor?.MediaProvider is not { } provider)
            {
                m_logger.MediaProviderMissing(sensorNodeId);
                return new GetStreamEndpointMethodStateResult
                {
                    ServiceResult = StatusCodes.BadNotSupported
                };
            }
            (StreamEndpointState? selected, StatusCode status) = SelectEndpoint(
                sensor.StreamEndpoints,
                endpoint,
                sensor.Sensor.Media?.PreferredStreamEndpoint?.Value ?? NodeId.Null,
                stream => stream.StreamProtocol?.Value is { } offered && IsOutOfBand(offered)
                    ? offered == protocol ? 0 : 1
                    : -1,
                context.SystemContext.NamespaceUris);
            if (selected?.StreamProtocol?.Value is not { } selectedProtocol)
            {
                return new GetStreamEndpointMethodStateResult { ServiceResult = status };
            }
            try
            {
                string effectiveProfile = string.IsNullOrEmpty(profileName)
                    ? selected.DefaultProfileName?.Value ?? string.Empty
                    : profileName;
                VisionStreamLease lease = await provider.GetStreamAsync(
                    new VisionStreamRequest(selected.NodeId, effectiveProfile, selectedProtocol),
                    context.CancellationToken).ConfigureAwait(false);
                string? invalidLease = ServiceResult.IsGood(lease.ServiceResult)
                    ? GetInvalidLeaseReason(lease, selected.NodeId, selectedProtocol, context.Server)
                    : null;
                if (invalidLease != null)
                {
                    if (!lease.Session.SessionToken.IsEmpty)
                    {
                        ServiceResult cleanup = await provider.ReleaseStreamAsync(
                            lease.Session.SessionToken, CancellationToken.None).ConfigureAwait(false);
                        if (ServiceResult.IsBad(cleanup))
                        {
                            throw ServiceResultException.Create(
                                cleanup.StatusCode, "The provider could not release an invalid stream lease.");
                        }
                    }
                    throw new ServiceResultException(StatusCodes.BadInternalError, invalidLease);
                }
                return new GetStreamEndpointMethodStateResult
                {
                    ServiceResult = lease.ServiceResult,
                    Session = lease.Session,
                    SelectedEndpoint = ServiceResult.IsGood(lease.ServiceResult) ? selected.NodeId : NodeId.Null
                };
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
#pragma warning disable CA1031 // Do not catch general exception types.
            catch (System.Exception ex)
#pragma warning restore CA1031
            {
                m_logger.MethodFailed("GetStreamEndpoint", ex);
                return new GetStreamEndpointMethodStateResult
                {
                    ServiceResult = StatusCodes.BadInternalError
                };
            }
        }

        private static string? GetInvalidLeaseReason(
            VisionStreamLease lease, NodeId endpoint, VisionStreamProtocolEnum protocol, IServerInternal? server)
        {
            if ((!lease.EndpointOut.IsNull && lease.EndpointOut != endpoint) || lease.Session.Protocol != protocol)
            {
                return "The provider did not lease the selected endpoint and protocol.";
            }
            TimeProvider clock = (server as ITimeProviderProvider)?.TimeProvider ?? TimeProvider.System;
            return lease.Session.ExpiresAt <= DateTimeUtc.From(clock.GetUtcNow())
                ? "The provider did not supply a future stream lease expiry."
                : null;
        }

        private ReleaseStreamEndpointMethodStateMethodCallHandler CreateReleaseStreamEndpointHandler(NodeId sensorNodeId)
        {
            return async (context, method, objectId, sessionToken) =>
            {
                CancellationToken ct = context.CancellationToken;
                IVisionMediaProvider? provider = ResolveMediaProvider(sensorNodeId);
                if (provider == null)
                {
                    m_logger.MediaProviderMissing(sensorNodeId);
                    return new ReleaseStreamEndpointMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    };
                }
                try
                {
                    ServiceResult result = await provider.ReleaseStreamAsync(sessionToken, ct).ConfigureAwait(false);
                    return new ReleaseStreamEndpointMethodStateResult { ServiceResult = result };
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("ReleaseStreamEndpoint", ex);
                    return new ReleaseStreamEndpointMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInternalError
                    };
                }
            };
        }

        private ConfigureStreamEndpointMethodStateMethodCallHandler CreateConfigureStreamEndpointHandler(NodeId sensorNodeId)
        {
            return async (context, method, objectId, endpoint, codec, width, height, frameRate, bitrate) =>
            {
                CancellationToken ct = context.CancellationToken;
                IVisionMediaProvider? provider = ResolveMediaProvider(sensorNodeId);
                if (provider == null)
                {
                    m_logger.MediaProviderMissing(sensorNodeId);
                    return new ConfigureStreamEndpointMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    };
                }
                try
                {
                    ServiceResult result = await provider.ConfigureStreamAsync(
                        new VisionStreamConfigurationRequest(endpoint, codec, width, height, frameRate, bitrate),
                        ct).ConfigureAwait(false);
                    return new ConfigureStreamEndpointMethodStateResult { ServiceResult = result };
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("ConfigureStreamEndpoint", ex);
                    return new ConfigureStreamEndpointMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInternalError
                    };
                }
            };
        }

        private SelectEndpointMethodStateMethodCallHandler CreateSelectEndpointHandler(NodeId sensorNodeId)
        {
            return async (context, method, objectId, streamEndpoint, clipEndpoint) =>
            {
                CancellationToken ct = context.CancellationToken;
                if (!m_registry.TryGetSensor(sensorNodeId, out SensorRegistration? sensor) ||
                    sensor?.MediaProvider is not { } provider)
                {
                    m_logger.MediaProviderMissing(sensorNodeId);
                    return new SelectEndpointMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    };
                }
                StatusCode status = ValidatePreference(streamEndpoint, sensor.StreamEndpoints, sensor.ClipEndpoints);
                if (StatusCode.IsGood(status))
                {
                    status = ValidatePreference(clipEndpoint, sensor.ClipEndpoints, sensor.StreamEndpoints);
                }
                if (StatusCode.IsBad(status))
                {
                    return new SelectEndpointMethodStateResult { ServiceResult = status };
                }
                try
                {
                    ServiceResult result = await provider.SelectEndpointAsync(streamEndpoint, clipEndpoint, ct)
                        .ConfigureAwait(false);
                    if (ServiceResult.IsGood(result) && sensor.Sensor.Media is { } media)
                    {
                        if (media.PreferredStreamEndpoint != null && !streamEndpoint.IsNull)
                        {
                            media.PreferredStreamEndpoint.Value = streamEndpoint;
                            media.PreferredStreamEndpoint.ClearChangeMasks(context.SystemContext, false);
                        }
                        if (media.PreferredClipEndpoint != null && !clipEndpoint.IsNull)
                        {
                            media.PreferredClipEndpoint.Value = clipEndpoint;
                            media.PreferredClipEndpoint.ClearChangeMasks(context.SystemContext, false);
                        }
                    }
                    return new SelectEndpointMethodStateResult { ServiceResult = result };
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("SelectEndpoint", ex);
                    return new SelectEndpointMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInternalError
                    };
                }
            };
        }

        private GetClipMethodStateMethodCallHandler CreateGetClipHandler(NodeId sensorNodeId)
        {
            return async (context, method, objectId, endpoint, resultId, timestamp, format, requestInline) =>
            {
                if (string.IsNullOrEmpty(resultId) == timestamp.IsNull)
                {
                    return new GetClipMethodStateResult
                    {
                        ServiceResult = ServiceResult.Create(
                            StatusCodes.BadInvalidArgument, "Specify exactly one of ResultId and Timestamp.")
                    };
                }

                CancellationToken ct = context.CancellationToken;
                if (!m_registry.TryGetSensor(sensorNodeId, out SensorRegistration? sensor) ||
                    sensor?.MediaProvider is not { } provider)
                {
                    m_logger.MediaProviderMissing(sensorNodeId);
                    return new GetClipMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    };
                }
                (ClipEndpointState? clipEndpoint, StatusCode status) =
                    SelectEndpoint(
                        sensor.ClipEndpoints,
                        endpoint,
                        sensor.Sensor.Media?.PreferredClipEndpoint?.Value ?? NodeId.Null,
                        clip => clip.ClipFormat?.Value == format ? 0 : -1,
                        context.SystemContext.NamespaceUris);
                if (clipEndpoint == null)
                {
                    return new GetClipMethodStateResult { ServiceResult = status };
                }
                IServerInternal? server = context.Server;
                uint inlineLimit = BoundInlineImageSize(clipEndpoint.MaxInlineClipSize?.Value ?? 0,
                    server?.ServerObject, server?.MessageContext);
                bool requestProviderBytes = requestInline && inlineLimit != 0;
                try
                {
                    VisionClipResult clipResult = await provider.GetClipAsync(
                        new VisionClipRequest(clipEndpoint.NodeId, resultId, timestamp, format, requestProviderBytes),
                        ct).ConfigureAwait(false);
                    if (ServiceResult.IsGood(clipResult.ServiceResult) &&
                        !clipResult.EndpointOut.IsNull &&
                        clipResult.EndpointOut != clipEndpoint.NodeId)
                    {
                        return new GetClipMethodStateResult
                        {
                            ServiceResult = ServiceResult.Create(
                                StatusCodes.BadInternalError, "The provider returned a different clip endpoint.")
                        };
                    }
                    VisionImageReferenceDataType image = clipResult.Image;
                    ByteString inline = default;
                    if (ServiceResult.IsGood(clipResult.ServiceResult))
                    {
                        if (image.Clone() is not VisionImageReferenceDataType snapshot)
                        {
                            throw new InvalidOperationException("The provider's clip descriptor could not be copied.");
                        }
                        image = snapshot;
                        image.Digest = image.Digest.Copy();
                        bool oversize = clipResult.InlineImage.Length > inlineLimit ||
                            image.SizeBytes > inlineLimit;
                        if (!oversize)
                        {
                            inline = clipResult.InlineImage.Copy();
                        }
                        PublishLatestClip(context.SystemContext, clipEndpoint, image, inline, oversize,
                            requestProviderBytes);
                    }
                    return new GetClipMethodStateResult
                    {
                        ServiceResult = clipResult.ServiceResult,
                        Image = image,
                        SelectedEndpoint = clipEndpoint.NodeId,
                        InlineImage = requestProviderBytes ? inline : default
                    };
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("GetClip", ex);
                    return new GetClipMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInternalError
                    };
                }
            };
        }

        private static ArrayOf<Variant> WithoutInlineClip(ArrayOf<Variant> outputs)
        {
            if (outputs.Count == 3 &&
                outputs[0].TryGetStructure<VisionImageReferenceDataType>(out VisionImageReferenceDataType? image) &&
                Uri.TryCreate(image?.Uri, UriKind.Absolute, out _) &&
                outputs[2].TryGetValue(out ByteString inline) &&
                !inline.IsEmpty)
            {
                return [outputs[0], outputs[1], Variant.From(default(ByteString))];
            }
            return default;
        }

        private RunInferenceMethodStateMethodCallHandler CreateRunInferenceHandler(NodeId pipelineNodeId)
        {
            return async (context, method, objectId, timestamp) =>
            {
                CancellationToken ct = context.CancellationToken;
                if (!m_registry.TryGetPipeline(pipelineNodeId, out PipelineRegistration? pipeline) ||
                    pipeline == null)
                {
                    return new RunInferenceMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNodeIdUnknown
                    };
                }
                IVisionInferenceProvider? provider = pipeline.InferenceProvider;
                if (provider == null)
                {
                    m_logger.InferenceProviderMissing(pipelineNodeId);
                    return new RunInferenceMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    };
                }
                NodeId sensorNodeId = ReadPipelineSensor(pipeline.Pipeline);
                NodeId deploymentNodeId = ReadPipelineDeployment(pipeline.Pipeline);
                try
                {
                    VisionInferenceRunResult result = await provider.RunInferenceAsync(
                        new VisionInferenceRunRequest(pipelineNodeId, sensorNodeId, deploymentNodeId, timestamp),
                        ct).ConfigureAwait(false);
                    return new RunInferenceMethodStateResult
                    {
                        ServiceResult = result.ServiceResult,
                        ResultId = result.ResultId ?? string.Empty
                    };
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("RunInference", ex);
                    return new RunInferenceMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInternalError
                    };
                }
            };
        }

        private MethodCallHandler CreateStartContinuousHandler(NodeId pipelineNodeId)
        {
            return async (context, call) =>
            {
                CancellationToken ct = context.CancellationToken;
                if (!m_registry.TryGetPipeline(pipelineNodeId, out PipelineRegistration? pipeline) ||
                    pipeline == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }
                IVisionInferenceProvider? provider = pipeline.InferenceProvider;
                if (provider == null)
                {
                    m_logger.InferenceProviderMissing(pipelineNodeId);
                    return StatusCodes.BadNotSupported;
                }
                try
                {
                    return await provider.StartContinuousAsync(pipelineNodeId, ct).ConfigureAwait(false);
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("StartContinuous", ex);
                    return StatusCodes.BadInternalError;
                }
            };
        }

        private MethodCallHandler CreateStopHandler(NodeId pipelineNodeId)
        {
            return async (context, call) =>
            {
                CancellationToken ct = context.CancellationToken;
                if (!m_registry.TryGetPipeline(pipelineNodeId, out PipelineRegistration? pipeline) ||
                    pipeline == null)
                {
                    return StatusCodes.BadNodeIdUnknown;
                }
                IVisionInferenceProvider? provider = pipeline.InferenceProvider;
                if (provider == null)
                {
                    m_logger.InferenceProviderMissing(pipelineNodeId);
                    return StatusCodes.BadNotSupported;
                }
                try
                {
                    return await provider.StopAsync(pipelineNodeId, ct).ConfigureAwait(false);
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("Stop", ex);
                    return StatusCodes.BadInternalError;
                }
            };
        }

        private SubmitDetectionsMethodStateMethodCallHandler CreateSubmitDetectionsHandler(
            NodeId pipelineNodeId, VisionFeedbackState feedback)
        {
            return async (context, method, objectId, purpose, detections, frameRef, inlineImage, sceneIsEmpty) =>
            {
                if (RefusesFeedbackPurpose(feedback, purpose))
                {
                    return new SubmitDetectionsMethodStateResult { ServiceResult = StatusCodes.BadNotSupported };
                }
                CancellationToken ct = context.CancellationToken;
                IVisionFeedbackSink? sink = ResolveFeedbackSink(pipelineNodeId);
                if (sink == null)
                {
                    m_logger.FeedbackSinkMissing(pipelineNodeId);
                    return new SubmitDetectionsMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    };
                }
                if (ExceedsInlineFeedbackLimit(feedback, context.Server, inlineImage))
                {
                    return new SubmitDetectionsMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadEncodingLimitsExceeded
                    };
                }
                if (detections.Count == 0 != sceneIsEmpty)
                {
                    // Part 9.5. An empty Detections is accepted only when SceneIsEmpty
                    // says the frame was examined and found to contain nothing, and is
                    // refused otherwise - the flag is what tells a deliberate empty
                    // observation from a lost payload. The converse is equally
                    // inconsistent: SceneIsEmpty with detections attached asserts two
                    // contradictory things about the same frame.
                    return new SubmitDetectionsMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInvalidArgument
                    };
                }
                try
                {
                    ServiceResult result = await sink.SubmitDetectionsAsync(
                        new VisionSubmitDetectionsRequest(
                            pipelineNodeId,
                            purpose,
                            detections,
                            frameRef,
                            inlineImage,
                            sceneIsEmpty),
                        ct).ConfigureAwait(false);
                    if (ServiceResult.IsGood(result))
                    {
                        m_logger.FeedbackAccepted("SubmitDetections", pipelineNodeId);
                    }
                    return new SubmitDetectionsMethodStateResult { ServiceResult = result };
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("SubmitDetections", ex);
                    return new SubmitDetectionsMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInternalError
                    };
                }
            };
        }

        private SubmitCorrectionMethodStateMethodCallHandler CreateSubmitCorrectionHandler(
            NodeId pipelineNodeId, VisionFeedbackState feedback)
        {
            return async (context, method, objectId, resultId, purpose, detections,
                characteristics, reason, inlineImage, retractAll) =>
            {
                if (purpose != VisionFeedbackPurposeEnum.GroundTruthLabel)
                {
                    return new SubmitCorrectionMethodStateResult { ServiceResult = StatusCodes.BadNotSupported };
                }
                CancellationToken ct = context.CancellationToken;
                if (!m_registry.TryGetPipeline(pipelineNodeId, out PipelineRegistration? pipeline) ||
                    pipeline is not { FeedbackSink: { } sink })
                {
                    m_logger.FeedbackSinkMissing(pipelineNodeId);
                    return new SubmitCorrectionMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    };
                }
                if (ExceedsInlineFeedbackLimit(feedback, context.Server, inlineImage))
                {
                    return new SubmitCorrectionMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadEncodingLimitsExceeded
                    };
                }
                if (string.IsNullOrEmpty(resultId))
                {
                    // ResultId identifies the result being corrected. Forwarding an empty one
                    // would ask the sink to correct an unnamed result, so refuse instead of
                    // quietly substituting a value the caller never supplied.
                    return new SubmitCorrectionMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInvalidArgument
                    };
                }
                bool hasDetections = detections.Count > 0;
                bool hasCharacteristics = characteristics.Count > 0;
                if (retractAll)
                {
                    // Part 9.5. RetractAll asserts the referenced result should contain
                    // nothing at all, so carrying a replacement contradicts it.
                    if (hasDetections || hasCharacteristics)
                    {
                        return new SubmitCorrectionMethodStateResult
                        {
                            ServiceResult = StatusCodes.BadInvalidArgument
                        };
                    }
                }
                else if (hasDetections == hasCharacteristics)
                {
                    // Part 9.5 relaxed this to AT MOST one non-empty: both populated is
                    // still contradictory, and neither is only meaningful with RetractAll,
                    // which is the branch above.
                    return new SubmitCorrectionMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInvalidArgument
                    };
                }
                if (!pipeline.HasRetainedResult(context.SystemContext, resultId))
                {
                    return new SubmitCorrectionMethodStateResult { ServiceResult = StatusCodes.BadNotFound };
                }
                try
                {
                    ServiceResult result = await sink.SubmitCorrectionAsync(
                        new VisionSubmitCorrectionRequest(
                            pipelineNodeId,
                            resultId,
                            purpose,
                            detections,
                            characteristics,
                            reason,
                            inlineImage,
                            retractAll),
                        ct).ConfigureAwait(false);
                    if (ServiceResult.IsGood(result))
                    {
                        m_logger.FeedbackAccepted("SubmitCorrection", pipelineNodeId);
                    }
                    return new SubmitCorrectionMethodStateResult { ServiceResult = result };
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("SubmitCorrection", ex);
                    return new SubmitCorrectionMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInternalError
                    };
                }
            };
        }

        private static bool ExceedsInlineFeedbackLimit(
            VisionFeedbackState feedback, IServerInternal? server, ByteString image)
        {
            return !image.IsEmpty &&
                image.Length > BoundInlineImageSize(
                    feedback.MaxInlineFeedbackImageSize?.Value ?? 0, server?.ServerObject, server?.MessageContext);
        }

        private static bool RefusesFeedbackPurpose(VisionFeedbackState feedback, VisionFeedbackPurposeEnum purpose)
        {
            return purpose == VisionFeedbackPurposeEnum.Reconciliation ||
                (purpose == VisionFeedbackPurposeEnum.Overlay && feedback.OverlayEnabled?.Value == false);
        }

        private SubmitImageReferenceMethodStateMethodCallHandler CreateSubmitImageReferenceHandler(
            NodeId pipelineNodeId, VisionFeedbackState feedback)
        {
            return async (context, method, objectId, purpose, image, resultId) =>
            {
                if (RefusesFeedbackPurpose(feedback, purpose))
                {
                    return new SubmitImageReferenceMethodStateResult { ServiceResult = StatusCodes.BadNotSupported };
                }
                CancellationToken ct = context.CancellationToken;
                if (!m_registry.TryGetPipeline(pipelineNodeId, out PipelineRegistration? pipeline) ||
                    pipeline is not { FeedbackSink: { } sink })
                {
                    m_logger.FeedbackSinkMissing(pipelineNodeId);
                    return new SubmitImageReferenceMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadNotSupported
                    };
                }
                if (!string.IsNullOrEmpty(resultId) &&
                    !pipeline.HasRetainedResult(context.SystemContext, resultId))
                {
                    return new SubmitImageReferenceMethodStateResult { ServiceResult = StatusCodes.BadNotFound };
                }
                try
                {
                    ServiceResult result = await sink.SubmitImageReferenceAsync(
                        new VisionSubmitImageReferenceRequest(
                            pipelineNodeId,
                            purpose,
                            image,
                            resultId ?? string.Empty),
                        ct).ConfigureAwait(false);
                    if (ServiceResult.IsGood(result))
                    {
                        m_logger.FeedbackAccepted("SubmitImageReference", pipelineNodeId);
                    }
                    return new SubmitImageReferenceMethodStateResult { ServiceResult = result };
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // Do not catch general exception types.
                catch (System.Exception ex)
#pragma warning restore CA1031
                {
                    m_logger.MethodFailed("SubmitImageReference", ex);
                    return new SubmitImageReferenceMethodStateResult
                    {
                        ServiceResult = StatusCodes.BadInternalError
                    };
                }
            };
        }

        private IVisionMediaProvider? ResolveMediaProvider(NodeId sensorNodeId)
        {
            return m_registry.TryGetSensor(sensorNodeId, out SensorRegistration? sensor)
                ? sensor?.MediaProvider
                : null;
        }

        private IVisionFeedbackSink? ResolveFeedbackSink(NodeId pipelineNodeId)
        {
            return m_registry.TryGetPipeline(pipelineNodeId, out PipelineRegistration? pipeline)
                ? pipeline?.FeedbackSink
                : null;
        }

        private static bool IsOutOfBand(VisionStreamProtocolEnum protocol)
        {
            return (uint)protocol <= (uint)VisionStreamProtocolEnum.Other;
        }

        private static StatusCode ValidatePreference(
            NodeId requested,
            IReadOnlyList<MediaEndpointState> expected,
            IReadOnlyList<MediaEndpointState> other)
        {
            if (requested.IsNull)
            {
                return StatusCodes.Good;
            }
            foreach (MediaEndpointState endpoint in expected)
            {
                if (endpoint.NodeId == requested)
                {
                    return string.IsNullOrEmpty(endpoint.EndpointUri?.Value)
                        ? StatusCodes.BadNotSupported
                        : StatusCodes.Good;
                }
            }
            foreach (MediaEndpointState endpoint in other)
            {
                if (endpoint.NodeId == requested)
                {
                    return StatusCodes.BadTypeMismatch;
                }
            }
            return StatusCodes.BadNotFound;
        }

        private static (TEndpoint? Endpoint, StatusCode Status) SelectEndpoint<TEndpoint>(
            IReadOnlyList<TEndpoint> endpoints,
            NodeId requested,
            NodeId preferred,
            Func<TEndpoint, int> protocolRank,
            NamespaceTable namespaceUris)
            where TEndpoint : MediaEndpointState
        {
            TEndpoint? selected = null;
            int selectedRank = int.MaxValue;
            for (int ii = 0; ii < endpoints.Count; ii++)
            {
                TEndpoint candidate = endpoints[ii];
                int rank = string.IsNullOrEmpty(candidate.EndpointUri?.Value) ? -1 : protocolRank(candidate);
                if (!requested.IsNull)
                {
                    if (candidate.NodeId == requested)
                    {
                        return rank == 0 ? (candidate, StatusCodes.Good) : (null, StatusCodes.BadNotSupported);
                    }
                    continue;
                }
                if (rank < 0 || rank > selectedRank)
                {
                    continue;
                }
                if (selected == null ||
                    rank < selectedRank ||
                    candidate.NodeId == preferred ||
                    (selected.NodeId != preferred && CompareEndpoints(candidate, selected, namespaceUris) < 0))
                {
                    selected = candidate;
                    selectedRank = rank;
                }
            }
            return selected != null
                ? (selected, StatusCodes.Good)
                : (null, requested.IsNull ? StatusCodes.BadNotSupported : StatusCodes.BadNotFound);
        }

        private static int CompareEndpoints(
            MediaEndpointState left, MediaEndpointState right, NamespaceTable namespaceUris)
        {
            WotCodePointComparer comparer = WotCodePointComparer.Instance;
            int order = comparer.Compare(namespaceUris.GetString(left.BrowseName.NamespaceIndex),
                namespaceUris.GetString(right.BrowseName.NamespaceIndex));
            if (order != 0)
            {
                return order;
            }
            order = comparer.Compare(left.BrowseName.Name, right.BrowseName.Name);
            if (order != 0)
            {
                return order;
            }
            NodeId a = left.NodeId;
            NodeId b = right.NodeId;
            order = comparer.Compare(
                namespaceUris.GetString(a.NamespaceIndex), namespaceUris.GetString(b.NamespaceIndex));
            if (order != 0)
            {
                return order;
            }
            order = a.IdType.CompareTo(b.IdType);
            if (order != 0)
            {
                return order;
            }
            return a.IdType switch
            {
                IdType.String when a.TryGetValue(out string first) && b.TryGetValue(out string second) =>
                    comparer.Compare(first, second),
                IdType.Opaque when a.TryGetValue(out ByteString first) && b.TryGetValue(out ByteString second) =>
                    first.Span.SequenceCompareTo(second.Span),
                _ => a.WithNamespaceIndex(0).CompareTo(b.WithNamespaceIndex(0))
            };
        }

        /// <summary>
        /// Publishes the descriptor and updates the inline value independently of the Method response.
        /// </summary>
        private void PublishLatestClip(
            ISystemContext context,
            ClipEndpointState clip,
            VisionImageReferenceDataType image,
            ByteString inline,
            bool oversize,
            bool requestedBytes)
        {
            bool enabled = clip.InlineDeliveryEnabled?.Value == true;
            StatusCode inlineStatus = !enabled ? StatusCodes.BadNotSupported
                : oversize ? StatusCodes.BadEncodingLimitsExceeded
                : inline.IsEmpty ? StatusCodes.BadNoDataAvailable : StatusCodes.Good;
            VisionClipEnvelopeDataType? envelope = null;
            StatusCode envelopeStatus = inlineStatus;
            if (clip.LatestClipEnvelope != null && StatusCode.IsGood(inlineStatus))
            {
                var candidate = new VisionClipEnvelopeDataType
                {
                    Image = image,
                    Bytes = inline
                };
                if (VisionClipEnvelopeIntegrity.Matches(candidate))
                {
                    envelope = candidate;
                }
                else
                {
                    envelopeStatus = StatusCodes.BadSecurityChecksFailed;
                }
            }
            lock (m_clipPublicationLock)
            {
                if (clip.LatestClipMetadata is { } current &&
                    StatusCode.IsGood(current.StatusCode) &&
                    current.Value is { } currentImage &&
                    (currentImage.Timestamp > image.Timestamp ||
                        (!requestedBytes && enabled && !oversize && inline.IsEmpty && currentImage.IsEqual(image))))
                {
                    return;
                }
                if (clip.LatestClip != null)
                {
                    clip.LatestClip.Value = enabled ? inline : default;
                    clip.LatestClip.StatusCode = inlineStatus;
                    clip.LatestClip.Timestamp = image.Timestamp;
                }
                if (clip.LatestClipMetadata != null)
                {
                    clip.LatestClipMetadata.Value = image;
                    clip.LatestClipMetadata.StatusCode = StatusCodes.Good;
                    clip.LatestClipMetadata.Timestamp = image.Timestamp;
                }
                if (clip.LatestClipEnvelope != null)
                {
                    clip.LatestClipEnvelope.WrappedValue = envelope == null
                        ? Variant.Null
                        : Variant.FromStructure(envelope);
                    clip.LatestClipEnvelope.StatusCode = envelopeStatus;
                    clip.LatestClipEnvelope.Timestamp = image.Timestamp;
                }
                clip.LatestClip?.ClearChangeMasks(context, false);
                clip.LatestClipMetadata?.ClearChangeMasks(context, false);
                clip.LatestClipEnvelope?.ClearChangeMasks(context, false);
            }
        }

        private static NodeId ReadPipelineSensor(InferencePipelineState pipeline)
        {
            NodeId value = pipeline.Sensor?.Value ?? NodeId.Null;
            return value.IsNull ? NodeId.Null : value;
        }

        private static NodeId ReadPipelineDeployment(InferencePipelineState pipeline)
        {
            NodeId value = pipeline.Deployment?.Value ?? NodeId.Null;
            return value.IsNull ? NodeId.Null : value;
        }

        private readonly VisionRegistry m_registry;
        private readonly ILogger m_logger;
        private readonly Lock m_clipPublicationLock = new();
    }
}
