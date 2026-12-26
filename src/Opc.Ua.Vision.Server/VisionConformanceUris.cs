// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Vision.Server
{
    /// <summary>
    /// URIs and names of the conformance facets defined by OPC UA — Vision
    /// clause 11.
    /// </summary>
    public static class VisionConformanceUris
    {
        /// <summary>
        /// Base URI for Vision facets.
        /// </summary>
        public const string FacetBase = "http://opcfoundation.org/UA/Vision/Facet/";

        /// <summary>
        /// Vision facet names from clause 11.2.
        /// </summary>
        public static class FacetNames
        {
            /// <summary>
            /// Mandatory facet requiring the well-known Vision root, a
            /// sensor with core members, and both mandatory media facets.
            /// </summary>
            public const string Base = "VIS-Base";

            /// <summary>
            /// Sensor parameters facet (§5.5).
            /// </summary>
            public const string SensorParams = "VIS-Sensor-Params";

            /// <summary>
            /// Optics and illumination facet (§5.7).
            /// </summary>
            public const string Optics = "VIS-Optics";

            /// <summary>
            /// RTSP stream endpoint facet (§6.2).
            /// </summary>
            public const string MediaRtsp = "VIS-Media-Rtsp";

            /// <summary>
            /// JPEG clip endpoint facet (§6.2).
            /// </summary>
            public const string MediaJpeg = "VIS-Media-Jpeg";

            /// <summary>
            /// Inline clip delivery facet (§6.4).
            /// </summary>
            public const string MediaInline = "VIS-Media-Inline";

            /// <summary>
            /// Stream configuration and selection facet (§6.5).
            /// </summary>
            public const string EndpointConfig = "VIS-Endpoint-Config";

            /// <summary>
            /// Coordinate frames and calibration facet (§5.8).
            /// </summary>
            public const string Calibration = "VIS-Calibration";

            /// <summary>
            /// Inspection result facet (§7.2).
            /// </summary>
            public const string ResultInspection = "VIS-Result-Inspection";

            /// <summary>
            /// Detection result facet (§7.3).
            /// </summary>
            public const string ResultDetection = "VIS-Result-Detection";

            /// <summary>
            /// Vision event publication facet.
            /// </summary>
            public const string Events = "VIS-Events";

            /// <summary>
            /// Feedback and return-path facet (§9).
            /// </summary>
            public const string Feedback = "VIS-Feedback";

            /// <summary>
            /// On-server inference facet (§8.2).
            /// </summary>
            public const string InferenceOnServer = "VIS-Inference-OnServer";

            /// <summary>
            /// Off-server inference facet (§8.2).
            /// </summary>
            public const string InferenceOffServer = "VIS-Inference-OffServer";

            /// <summary>
            /// Simulated-sensor facet (§4.3, §10).
            /// </summary>
            public const string Simulation = "VIS-Simulation";

            /// <summary>
            /// Feedback-driven learning facet (§9.5.1).
            /// </summary>
            public const string Learning = "VIS-Learning";

            /// <summary>
            /// OpenUSD scene interop facet (Annex C).
            /// </summary>
            public const string InteropScene = "VIS-Interop-Scene";

            /// <summary>
            /// OPC 40100 interop facet (Annex D).
            /// </summary>
            public const string Interop40100 = "VIS-Interop-40100";

            /// <summary>
            /// Robot Intent interop facet (Annex I).
            /// </summary>
            public const string InteropRobotIntent = "VIS-Interop-RobotIntent";
        }


        /// <summary>
        /// Vision facet URIs, one per name in <see cref="FacetNames"/>.
        /// </summary>
        public static class Facets
        {
            /// <summary>
            /// Base facet.
            /// </summary>
            public const string Base = FacetBase + FacetNames.Base;

            /// <summary>
            /// Sensor parameters facet.
            /// </summary>
            public const string SensorParams = FacetBase + FacetNames.SensorParams;

            /// <summary>
            /// Optics facet.
            /// </summary>
            public const string Optics = FacetBase + FacetNames.Optics;

            /// <summary>
            /// RTSP stream facet.
            /// </summary>
            public const string MediaRtsp = FacetBase + FacetNames.MediaRtsp;

            /// <summary>
            /// JPEG clip facet.
            /// </summary>
            public const string MediaJpeg = FacetBase + FacetNames.MediaJpeg;

            /// <summary>
            /// Inline media facet.
            /// </summary>
            public const string MediaInline = FacetBase + FacetNames.MediaInline;

            /// <summary>
            /// Endpoint configuration facet.
            /// </summary>
            public const string EndpointConfig = FacetBase + FacetNames.EndpointConfig;

            /// <summary>
            /// Calibration facet.
            /// </summary>
            public const string Calibration = FacetBase + FacetNames.Calibration;

            /// <summary>
            /// Inspection result facet.
            /// </summary>
            public const string ResultInspection = FacetBase + FacetNames.ResultInspection;

            /// <summary>
            /// Detection result facet.
            /// </summary>
            public const string ResultDetection = FacetBase + FacetNames.ResultDetection;

            /// <summary>
            /// Vision events facet.
            /// </summary>
            public const string Events = FacetBase + FacetNames.Events;

            /// <summary>
            /// Feedback facet.
            /// </summary>
            public const string Feedback = FacetBase + FacetNames.Feedback;

            /// <summary>
            /// On-server inference facet.
            /// </summary>
            public const string InferenceOnServer = FacetBase + FacetNames.InferenceOnServer;

            /// <summary>
            /// Off-server inference facet.
            /// </summary>
            public const string InferenceOffServer = FacetBase + FacetNames.InferenceOffServer;

            /// <summary>
            /// Simulation facet.
            /// </summary>
            public const string Simulation = FacetBase + FacetNames.Simulation;

            /// <summary>
            /// Learning facet.
            /// </summary>
            public const string Learning = FacetBase + FacetNames.Learning;

            /// <summary>
            /// OpenUSD scene interop facet.
            /// </summary>
            public const string InteropScene = FacetBase + FacetNames.InteropScene;

            /// <summary>
            /// OPC 40100 interop facet.
            /// </summary>
            public const string Interop40100 = FacetBase + FacetNames.Interop40100;

            /// <summary>
            /// Robot Intent interop facet.
            /// </summary>
            public const string InteropRobotIntent = FacetBase + FacetNames.InteropRobotIntent;
        }

        /// <summary>
        /// Returns the ordered list of every facet name defined by the
        /// specification.
        /// </summary>
        public static ArrayOf<string> AllFacets { get; } = new string[]
        {
            FacetNames.Base,
            FacetNames.SensorParams,
            FacetNames.Optics,
            FacetNames.MediaRtsp,
            FacetNames.MediaJpeg,
            FacetNames.MediaInline,
            FacetNames.EndpointConfig,
            FacetNames.Calibration,
            FacetNames.ResultInspection,
            FacetNames.ResultDetection,
            FacetNames.Events,
            FacetNames.Feedback,
            FacetNames.InferenceOnServer,
            FacetNames.InferenceOffServer,
            FacetNames.Simulation,
            FacetNames.Learning,
            FacetNames.InteropScene,
            FacetNames.Interop40100,
            FacetNames.InteropRobotIntent
        };
    }
}
