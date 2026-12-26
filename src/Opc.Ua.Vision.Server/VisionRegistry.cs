// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Server;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Server
{
    /// <summary>
    /// Tracks the sensors, pipelines, coordinate frames, feedback objects
    /// and provider bindings materialised inside a single Vision node
    /// manager.
    /// </summary>
    /// <remarks>
    /// The registry is the single source of truth for facet computation
    /// (<see cref="VisionFacetCalculator"/>), coordinate-frame math and
    /// method-dispatch to the injected providers.
    /// </remarks>
    internal sealed class VisionRegistry : IConformanceContributor
    {
        /// <inheritdoc/>
        public ArrayOf<QualifiedName> ConformanceUnits
        {
            get
            {
                IConformanceContributor[] contributors;
                lock (m_resourceGate)
                {
                    contributors = [.. m_machineVisionContributors];
                }
                var units = new List<QualifiedName>();
                foreach (IConformanceContributor contributor in contributors)
                {
                    foreach (QualifiedName unit in contributor.ConformanceUnits)
                    {
                        if (!units.Contains(unit))
                        {
                            units.Add(unit);
                        }
                    }
                }
                return units.ToArrayOf();
            }
        }

        /// <inheritdoc/>
        public ArrayOf<string> ServerProfiles => [];

        /// <summary>
        /// Gives an owned Vision resource the lifetime of its node manager.
        /// </summary>
        internal void AdoptResource(IAsyncDisposable resource)
        {
            lock (m_resourceGate)
            {
                m_ownedResources.Add(resource);
                if (resource is IConformanceContributor contributor)
                {
                    m_machineVisionContributors.Add(contributor);
                }
            }
        }

        /// <summary>
        /// Releases owned Vision resources and removes their conformance contributions.
        /// </summary>
        /// <exception cref="AggregateException"></exception>
        internal async ValueTask DisposeOwnedResourcesAsync()
        {
            IAsyncDisposable[] resources;
            lock (m_resourceGate)
            {
                resources = [.. m_ownedResources];
                m_ownedResources.Clear();
                m_machineVisionContributors.Clear();
            }
            List<Exception>? failures = null;
            for (int ii = resources.Length - 1; ii >= 0; ii--)
            {
                try
                {
                    await resources[ii].DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }
            if (failures != null)
            {
                throw new AggregateException("Vision resource disposal failed.", failures);
            }
        }

        public IReadOnlyDictionary<string, SensorRegistration> Sensors => m_sensorsByBrowseName;

        public IReadOnlyDictionary<NodeId, SensorRegistration> SensorsByNodeId => m_sensorsByNodeId;

        public IReadOnlyDictionary<string, PipelineRegistration> Pipelines => m_pipelinesByBrowseName;

        public IReadOnlyDictionary<NodeId, PipelineRegistration> PipelinesByNodeId => m_pipelinesByNodeId;

        public IReadOnlyDictionary<string, FrameRegistration> Frames => m_framesByBrowseName;

        public IReadOnlyDictionary<string, FrameRegistration> FramesByFrameId => m_framesByFrameId;


        public void AddSensor(SensorRegistration registration)
        {
            if (registration == null)
            {
                throw new ArgumentNullException(nameof(registration));
            }
            m_sensorsByBrowseName[registration.BrowseName] = registration;
            m_sensorsByNodeId[registration.NodeId] = registration;
        }

        public bool TryGetSensor(string browseName, out SensorRegistration? registration)
        {
            return m_sensorsByBrowseName.TryGetValue(browseName ?? string.Empty, out registration);
        }

        public bool TryGetSensor(NodeId nodeId, out SensorRegistration? registration)
        {
            if (nodeId.IsNull)
            {
                registration = null;
                return false;
            }
            return m_sensorsByNodeId.TryGetValue(nodeId, out registration);
        }

        public void AddPipeline(PipelineRegistration registration)
        {
            if (registration == null)
            {
                throw new ArgumentNullException(nameof(registration));
            }
            m_pipelinesByBrowseName[registration.BrowseName] = registration;
            m_pipelinesByNodeId[registration.NodeId] = registration;
        }

        public bool TryGetPipeline(string browseName, out PipelineRegistration? registration)
        {
            return m_pipelinesByBrowseName.TryGetValue(browseName ?? string.Empty, out registration);
        }

        public bool TryGetPipeline(NodeId nodeId, out PipelineRegistration? registration)
        {
            if (nodeId.IsNull)
            {
                registration = null;
                return false;
            }
            return m_pipelinesByNodeId.TryGetValue(nodeId, out registration);
        }

        public void AddFrame(FrameRegistration registration)
        {
            if (registration == null)
            {
                throw new ArgumentNullException(nameof(registration));
            }
            m_framesByBrowseName[registration.BrowseName] = registration;
            m_framesByFrameId[registration.FrameId] = registration;
        }

        public bool TryGetFrame(string browseName, out FrameRegistration? registration)
        {
            return m_framesByBrowseName.TryGetValue(browseName ?? string.Empty, out registration);
        }

        public bool TryGetFrameByFrameId(string frameId, out FrameRegistration? registration)
        {
            return m_framesByFrameId.TryGetValue(frameId ?? string.Empty, out registration);
        }

        public FrameRegistration? TryFindFrameByFrameId(string frameId)
        {
            return m_framesByFrameId.TryGetValue(frameId ?? string.Empty, out FrameRegistration? registration)
                ? registration
                : null;
        }

        public void AddDeferredExtrinsicResolution(
            ExtrinsicCalibrationState calibration,
            string sourceFrameId,
            string targetFrameId)
        {
            if (calibration == null)
            {
                return;
            }
            m_deferredExtrinsicResolutions.Add(new DeferredExtrinsic(calibration, sourceFrameId ?? string.Empty, targetFrameId ?? string.Empty));
        }

        public void ResolveDeferredExtrinsics()
        {
            foreach (DeferredExtrinsic deferred in m_deferredExtrinsicResolutions)
            {
                if (deferred.Calibration.SourceFrame != null &&
                    m_framesByFrameId.TryGetValue(deferred.SourceFrameId, out FrameRegistration? source))
                {
                    deferred.Calibration.SourceFrame.Value = source!.NodeId;
                }
                if (deferred.Calibration.TargetFrame != null &&
                    m_framesByFrameId.TryGetValue(deferred.TargetFrameId, out FrameRegistration? target))
                {
                    deferred.Calibration.TargetFrame.Value = target!.NodeId;
                }
            }
        }

        public IReadOnlyDictionary<string, VisionCoordinateFrameMath.CoordinateFrameSnapshot> ToFrameSnapshots()
        {
            var snapshots = new Dictionary<string, VisionCoordinateFrameMath.CoordinateFrameSnapshot>(
                StringComparer.Ordinal);
            foreach (KeyValuePair<string, FrameRegistration> pair in m_framesByFrameId)
            {
                snapshots.Add(pair.Key, new VisionCoordinateFrameMath.CoordinateFrameSnapshot(
                    pair.Value.FrameId,
                    pair.Value.Role,
                    pair.Value.ParentFrameId ?? string.Empty,
                    pair.Value.Transform));
            }
            return snapshots;
        }

        private readonly Dictionary<string, SensorRegistration> m_sensorsByBrowseName = new(StringComparer.Ordinal);
        private readonly Lock m_resourceGate = new();
        private readonly List<IAsyncDisposable> m_ownedResources = [];
        private readonly List<IConformanceContributor> m_machineVisionContributors = [];
        private readonly Dictionary<NodeId, SensorRegistration> m_sensorsByNodeId = [];
        private readonly Dictionary<string, PipelineRegistration> m_pipelinesByBrowseName = new(StringComparer.Ordinal);
        private readonly Dictionary<NodeId, PipelineRegistration> m_pipelinesByNodeId = [];
        private readonly Dictionary<string, FrameRegistration> m_framesByBrowseName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FrameRegistration> m_framesByFrameId = new(StringComparer.Ordinal);
        private readonly List<DeferredExtrinsic> m_deferredExtrinsicResolutions = [];

        private readonly struct DeferredExtrinsic
        {
            public DeferredExtrinsic(ExtrinsicCalibrationState calibration, string sourceFrameId, string targetFrameId)
            {
                Calibration = calibration;
                SourceFrameId = sourceFrameId;
                TargetFrameId = targetFrameId;
            }

            public ExtrinsicCalibrationState Calibration { get; }

            public string SourceFrameId { get; }

            public string TargetFrameId { get; }
        }
    }

    /// <summary>
    /// Metadata recorded per sensor.
    /// </summary>
    internal sealed class SensorRegistration
    {
        public SensorRegistration(
            string browseName,
            NodeId nodeId,
            VisionSensorState sensor,
            VisionSensorModalityEnum modality,
            VisionRealityKindEnum realityKind,
            IVisionMediaProvider? mediaProvider)
        {
            BrowseName = browseName;
            NodeId = nodeId;
            Sensor = sensor;
            Modality = modality;
            RealityKind = realityKind;
            MediaProvider = mediaProvider;
        }

        public string BrowseName { get; }

        public NodeId NodeId { get; }

        public VisionSensorState Sensor { get; }

        public VisionSensorModalityEnum Modality { get; }

        public VisionRealityKindEnum RealityKind { get; set; }

        public IVisionMediaProvider? MediaProvider { get; set; }

        public List<StreamEndpointState> StreamEndpoints { get; } = [];

        public List<ClipEndpointState> ClipEndpoints { get; } = [];
    }

    /// <summary>
    /// Metadata recorded per pipeline.
    /// </summary>
    internal sealed class PipelineRegistration
    {
        public PipelineRegistration(
            string browseName,
            NodeId nodeId,
            InferencePipelineState pipeline,
            IAddressSpaceEditor? addressSpace = null)
        {
            BrowseName = browseName;
            NodeId = nodeId;
            Pipeline = pipeline;
            m_addressSpace = addressSpace;
        }

        public string BrowseName { get; }

        public NodeId NodeId { get; }

        public InferencePipelineState Pipeline { get; }

        public IVisionInferenceProvider? InferenceProvider { get; set; }

        /// <summary>
        /// Indicates the configured location of the provider, not an advertised inference facet.
        /// </summary>
        public bool IsOnServer { get; init; } = true;

        public IVisionFeedbackSink? FeedbackSink { get; set; }

        /// <summary>
        /// The owned reconciliation publisher, when enabled for this pipeline.
        /// </summary>
        internal VisionReconciliationPublisher? Reconciliation { get; set; }

        /// <summary>
        /// Checks for a currently registered result retained under this pipeline's own Results folder.
        /// </summary>
        internal bool HasRetainedResult(ISystemContext context, string resultId)
        {
            if (m_addressSpace == null || Pipeline.Results is not { } results)
            {
                return false;
            }
            var children = new List<BaseInstanceState>();
            results.GetChildren(context, children);
            foreach (BaseInstanceState child in children)
            {
                if (child is VisionResultState result &&
                    string.Equals(result.ResultId?.Value, resultId, StringComparison.Ordinal) &&
                    ReferenceEquals(m_addressSpace.Find(result.NodeId), result))
                {
                    return true;
                }
            }
            return false;
        }

        private readonly IAddressSpaceEditor? m_addressSpace;
    }

    /// <summary>
    /// Metadata recorded per coordinate frame.
    /// </summary>
    internal sealed class FrameRegistration
    {
        public FrameRegistration(
            string browseName,
            NodeId nodeId,
            string frameId,
            VisionFrameRoleEnum role,
            string? parentFrameId,
            VisionPose3DDataType transform,
            CoordinateFrameState frame)
        {
            BrowseName = browseName;
            NodeId = nodeId;
            FrameId = frameId;
            Role = role;
            ParentFrameId = parentFrameId;
            Transform = transform;
            Frame = frame;
        }

        public string BrowseName { get; }

        public NodeId NodeId { get; }

        public string FrameId { get; }

        public VisionFrameRoleEnum Role { get; }

        public string? ParentFrameId { get; }

        public VisionPose3DDataType Transform { get; }

        public CoordinateFrameState Frame { get; }
    }
}
