// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Server
{
    /// <summary>
    /// Evaluates the qualified baseline shared by standalone and hosted Vision composition.
    /// </summary>
    internal static class VisionFacetCalculator
    {
        /// <summary>
        /// Returns no Vision facets unless every published sensor supplies both baseline media capabilities.
        /// </summary>
        internal static ArrayOf<string> Compute(
            VisionRootState? root,
            ISystemContext context,
            VisionRegistry registry,
            Func<NodeState, bool> isRegistered)
        {
            if (root?.Sensors is not FolderState sensors ||
                root.NodeId != ExpandedNodeId.ToNodeId(Perception.ObjectIds.Vision, context.NamespaceUris) ||
                root.TypeDefinitionId != ExpandedNodeId.ToNodeId(
                    Perception.ObjectTypeIds.VisionRootType, context.NamespaceUris) ||
                !isRegistered(root) ||
                !isRegistered(sensors))
            {
                return [];
            }

            var children = new List<BaseInstanceState>();
            sensors.GetChildren(context, children);
            var sensorIds = new HashSet<string>(StringComparer.Ordinal);
            bool baselineQualified = true;
            foreach (BaseInstanceState child in children)
            {
                if (child is not VisionSensorState sensor ||
                    sensor is not (ImageSensorState or Depth3DSensorState) ||
                    !registry.TryGetSensor(child.NodeId, out SensorRegistration? registration) ||
                    !ReferenceEquals(sensor, registration?.Sensor) ||
                    !isRegistered(sensor) ||
                    sensor.SensorId?.Value is not { Length: > 0 } sensorId ||
                    string.IsNullOrWhiteSpace(sensorId) ||
                    !sensorIds.Add(sensorId) ||
                    sensor.RealityKind is not { } reality ||
                    !Enum.IsDefined(typeof(VisionRealityKindEnum), reality.Value) ||
                    sensor.Modality is not { } modality ||
                    !Enum.IsDefined(typeof(VisionSensorModalityEnum), modality.Value) ||
                    sensor.Media is not { } media ||
                    !isRegistered(media) ||
                    media.GetStreamEndpoint?.OnCall is null ||
                    media.ReleaseStreamEndpoint?.OnCall is null ||
                    media.GetClip?.OnCall is null ||
                    registration!.MediaProvider is not IVisionBaselineMediaProvider provider ||
                    !HasDistinctEndpointIds(registration) ||
                    !HasQualifiedRtsp(registration, media, provider, sensorId, isRegistered) ||
                    !HasQualifiedJpeg(registration, media, provider, sensorId, isRegistered))
                {
                    baselineQualified = false;
                }
            }
            List<string> profiles = baselineQualified && sensorIds.Count > 0
                ? new List<string>(s_baseline.ToArray() ?? [])
                : [];
            foreach (PipelineRegistration pipeline in registry.Pipelines.Values)
            {
                if (!HasQualifiedInference(pipeline, registry, isRegistered))
                {
                    continue;
                }
                string profile = pipeline.IsOnServer
                    ? VisionConformanceUris.Facets.InferenceOnServer
                    : VisionConformanceUris.Facets.InferenceOffServer;
                if (!profiles.Contains(profile))
                {
                    profiles.Add(profile);
                }
            }
            return profiles.ToArrayOf();
        }

        private static bool HasQualifiedInference(
            PipelineRegistration pipeline,
            VisionRegistry registry,
            Func<NodeState, bool> isRegistered)
        {
            if (pipeline.InferenceProvider == null ||
                !registry.TryGetPipeline(pipeline.NodeId, out PipelineRegistration? registeredPipeline) ||
                !ReferenceEquals(pipeline, registeredPipeline) ||
                !isRegistered(pipeline.Pipeline) ||
                pipeline.Pipeline.Results is not { } results ||
                !isRegistered(results) ||
                pipeline.Pipeline.Sensor?.Value is not { } sensorNodeId ||
                sensorNodeId.IsNull ||
                !registry.TryGetSensor(sensorNodeId, out SensorRegistration? sensor) ||
                !isRegistered(sensor!.Sensor))
            {
                return false;
            }
            if (pipeline.IsOnServer)
            {
                return pipeline.Pipeline.RunInference?.OnCall != null &&
                    pipeline.Pipeline.StartContinuous?.OnCall != null &&
                    pipeline.Pipeline.Stop?.OnCall != null;
            }
            return pipeline.FeedbackSink != null &&
                pipeline.Pipeline.Feedback is { } feedback &&
                isRegistered(feedback) &&
                feedback.SubmitDetections?.OnCall != null &&
                feedback.SubmitCorrection?.OnCall != null &&
                feedback.SubmitImageReference?.OnCall != null;
        }

        private static bool HasDistinctEndpointIds(SensorRegistration sensor)
        {
            var identifiers = new HashSet<string>(StringComparer.Ordinal);
            foreach (StreamEndpointState endpoint in sensor.StreamEndpoints)
            {
                if (!TryAddEndpointId(endpoint))
                {
                    return false;
                }
            }
            foreach (ClipEndpointState endpoint in sensor.ClipEndpoints)
            {
                if (!TryAddEndpointId(endpoint))
                {
                    return false;
                }
            }
            return true;

            bool TryAddEndpointId(MediaEndpointState endpoint) =>
                endpoint.EndpointId?.Value is { } id && !string.IsNullOrWhiteSpace(id) && identifiers.Add(id);
        }

        private static bool HasQualifiedRtsp(
            SensorRegistration sensor,
            VisionMediaManagementState media,
            IVisionBaselineMediaProvider provider,
            string sensorId,
            Func<NodeState, bool> isRegistered)
        {
            if (media.StreamEndpoints is not { } folder || !isRegistered(folder))
            {
                return false;
            }
            foreach (StreamEndpointState endpoint in sensor.StreamEndpoints)
            {
                if (ReferenceEquals(endpoint.Parent, folder) &&
                    isRegistered(endpoint) &&
                    IsServing(endpoint) &&
                    endpoint.StreamProtocol?.Value == VisionStreamProtocolEnum.Rtsp &&
                    endpoint.ProtocolVersion is { Value: null or "" or "1.0" } &&
                    endpoint.SecureTransport != null &&
                    !string.IsNullOrWhiteSpace(endpoint.EndpointUri?.Value) &&
                    endpoint.EndpointId?.Value is { Length: > 0 } endpointId &&
                    !string.IsNullOrWhiteSpace(endpointId) &&
                    provider.IsRtsp10Available(sensorId, endpointId))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasQualifiedJpeg(
            SensorRegistration sensor,
            VisionMediaManagementState media,
            IVisionBaselineMediaProvider provider,
            string sensorId,
            Func<NodeState, bool> isRegistered)
        {
            if (media.ClipEndpoints is not { } folder || !isRegistered(folder))
            {
                return false;
            }
            foreach (ClipEndpointState endpoint in sensor.ClipEndpoints)
            {
                if (ReferenceEquals(endpoint.Parent, folder) &&
                    isRegistered(endpoint) &&
                    IsServing(endpoint) &&
                    endpoint.ClipFormat?.Value == VisionClipFormatEnum.Jpeg &&
                    endpoint.SecureTransport != null &&
                    !string.IsNullOrWhiteSpace(endpoint.EndpointUri?.Value) &&
                    endpoint.EndpointId?.Value is { Length: > 0 } endpointId &&
                    !string.IsNullOrWhiteSpace(endpointId) &&
                    provider.IsJpegAvailable(sensorId, endpointId))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsServing(MediaEndpointState endpoint)
        {
            return endpoint.State?.Value is VisionEndpointStateEnum.Ready or VisionEndpointStateEnum.Active
                or VisionEndpointStateEnum.Degraded;
        }

        private static readonly ArrayOf<string> s_baseline =
        [
            VisionConformanceUris.Facets.Base,
            VisionConformanceUris.Facets.MediaJpeg,
            VisionConformanceUris.Facets.MediaRtsp
        ];
    }
}
