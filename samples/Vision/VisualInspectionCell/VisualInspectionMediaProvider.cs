// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Vision.Perception;
using Opc.Ua.Vision.Server;

namespace Vision.VisualInspectionCell
{
    internal sealed class VisualInspectionMediaProvider : IVisionMediaProvider
    {
        public VisualInspectionMediaProvider(
            VisualInspectionAnalysisService analysis,
            VisualInspectionResultPublisher publisher,
            ILogger<VisualInspectionMediaProvider> logger)
        {
            m_analysis = analysis ?? throw new ArgumentNullException(nameof(analysis));
            m_publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
            m_logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public ValueTask<VisionStreamLease> GetStreamAsync(
            VisionStreamRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = new VisionStreamSessionDataType
            {
                SessionToken = ByteString.Empty,
                Uri = string.Empty,
                Protocol = request.PreferredProtocol,
                ExpiresAt = DateTimeUtc.MinValue
            };
            return ValueTask.FromResult(new VisionStreamLease(
                new ServiceResult(StatusCodes.BadNotSupported,
                    LocalizedText.From("The visual-inspection sample serves still PNG fixture clips only.")),
                session,
                request.Endpoint));
        }

        public ValueTask<ServiceResult> ReleaseStreamAsync(
            ByteString sessionToken, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ServiceResult.Good);
        }

        public ValueTask<ServiceResult> ConfigureStreamAsync(
            VisionStreamConfigurationRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new ServiceResult(StatusCodes.BadNotSupported,
                LocalizedText.From("Fixture clips are static and cannot be reconfigured.")));
        }

        public ValueTask<ServiceResult> SelectEndpointAsync(
            NodeId streamEndpoint, NodeId clipEndpoint, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ServiceResult.Good);
        }

        public ValueTask<VisionClipResult> GetClipAsync(
            VisionClipRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fixture;
            VisionImageReferenceDataType? retainedFrame = null;
            if (m_publisher.TryGetPublished(request.ResultId, out PublishedInspectionResult? published) &&
                published != null &&
                !string.IsNullOrEmpty(published.FixtureName))
            {
                fixture = published.FixtureName;
                retainedFrame = published.FrameReference;
            }
            else if (!m_analysis.TryResolveFixtureName(request.ResultId, out fixture) &&
                !m_analysis.TryResolveFixtureFromUri(request.ResultId, out fixture))
            {
                return ValueTask.FromResult(new VisionClipResult(
                    new ServiceResult(StatusCodes.BadNodeIdUnknown,
                        LocalizedText.From("The requested inspection result has no fixture clip.")),
                    new VisionImageReferenceDataType(),
                    request.Endpoint,
                    ByteString.Empty));
            }
            string path = Path.Combine(m_analysis.FixtureDirectory, fixture);
            var png = ByteString.From(File.ReadAllBytes(path));
            if (retainedFrame is not null &&
                ((uint)png.Length != retainedFrame.SizeBytes ||
                    retainedFrame.DigestAlgorithm != "SHA-256" ||
                    !retainedFrame.Digest.Span.SequenceEqual(SHA256.HashData(png.Span))))
            {
                return ValueTask.FromResult(new VisionClipResult(
                    new ServiceResult(StatusCodes.BadSecurityChecksFailed,
                        LocalizedText.From("The fixture bytes have changed since the result's acquisition.")),
                    new VisionImageReferenceDataType(),
                    request.Endpoint,
                    ByteString.Empty));
            }
            DateTimeUtc timestamp = request.Timestamp.IsNull
                ? DateTimeUtc.From(DateTime.UnixEpoch)
                : request.Timestamp;
            VisionImageReferenceDataType image = retainedFrame ??
                VisualInspectionAnalysisService.CreateImageReference(fixture, timestamp, png);
            m_logger.FixtureClipServed(fixture, png.Length);
            return ValueTask.FromResult(new VisionClipResult(
                ServiceResult.Good,
                image,
                request.Endpoint,
                request.RequestInline ? png : ByteString.Empty));
        }

        public const string PixelFormat = "RGB8";
        public const uint Width = 800;
        public const uint Height = 600;

        private readonly VisualInspectionAnalysisService m_analysis;
        private readonly VisualInspectionResultPublisher m_publisher;
        private readonly ILogger<VisualInspectionMediaProvider> m_logger;
    }

    internal static partial class VisualInspectionMediaProviderLog
    {
        [LoggerMessage(EventId = VisualInspectionCellEventIds.Media + 1,
            Level = LogLevel.Information,
            Message = "Served fixture clip {FixtureName} ({Bytes} bytes).")]
        public static partial void FixtureClipServed(
            this ILogger<VisualInspectionMediaProvider> logger,
            string fixtureName,
            int bytes);
    }
}
