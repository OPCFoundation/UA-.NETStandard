// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision.Server
{
    /// <summary>
    /// Supplies the pixel and clip source that the Vision media manager
    /// serves. The Server never sees pixels — the provider supplies a
    /// leased URI for a live stream and optional inline bytes for a clip.
    /// </summary>
    /// <remarks>
    /// One provider instance is bound to one sensor. Providers must be
    /// thread-safe: OPC UA method calls arrive concurrently.
    /// </remarks>
    public interface IVisionMediaProvider
    {
        /// <summary>
        /// Leases a live-stream session against the requested endpoint and
        /// profile.
        /// </summary>
        /// <returns>
        /// A session descriptor with a URI, future expiry time and a per-session
        /// token the caller uses in
        /// <see cref="ReleaseStreamAsync"/>.
        /// </returns>
        /// <remarks>
        /// The provider owns the out-of-band session and must expire it at the
        /// returned time even if the caller never invokes <see cref="ReleaseStreamAsync"/>.
        /// </remarks>
        ValueTask<VisionStreamLease> GetStreamAsync(
            VisionStreamRequest request,
            CancellationToken cancellationToken);

        /// <summary>
        /// Releases a session previously granted by
        /// <see cref="GetStreamAsync"/>. Returns <see cref="ServiceResult.Good"/>
        /// even when the session is unknown so idempotent callers are safe.
        /// </summary>
        ValueTask<ServiceResult> ReleaseStreamAsync(
            ByteString sessionToken,
            CancellationToken cancellationToken);

        /// <summary>
        /// Applies the requested media configuration to a stream endpoint.
        /// Servers that only support single-shot configuration must return
        /// <see cref="StatusCodes.BadNotSupported"/>.
        /// </summary>
        ValueTask<ServiceResult> ConfigureStreamAsync(
            VisionStreamConfigurationRequest request,
            CancellationToken cancellationToken);

        /// <summary>
        /// Selects the preferred stream and clip endpoints on the media
        /// manager. This is a pure address-space update; providers may
        /// simply return <see cref="ServiceResult.Good"/>.
        /// </summary>
        ValueTask<ServiceResult> SelectEndpointAsync(
            NodeId streamEndpoint,
            NodeId clipEndpoint,
            CancellationToken cancellationToken);

        /// <summary>
        /// Fetches a clip and, if requested and permitted, encodes it as
        /// inline bytes.
        /// </summary>
        /// <remarks>
        /// The server omits oversized bytes from a successful GetClip response
        /// without discarding its descriptor. <c>InlineDeliveryEnabled</c> controls
        /// variable publication, not this Method's result.
        /// </remarks>
        ValueTask<VisionClipResult> GetClipAsync(
            VisionClipRequest request,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Supplies qualified, credential-free baseline media for a composed Vision sensor.
    /// </summary>
    /// <remarks>
    /// Implement this only after qualifying the bound endpoint and its UA media methods
    /// together against the applicable VIS-Media requirements. The provider must not
    /// return credential-bearing URIs. These checks report actual service availability
    /// for the named sensor and endpoint and must not perform I/O or start media.
    /// An ordinary media provider does not advertise any facet.
    /// </remarks>
    public interface IVisionBaselineMediaProvider : IVisionMediaProvider
    {
        /// <summary>
        /// Reports whether the named stream endpoint serves qualified RTSP/1.0.
        /// </summary>
        bool IsRtsp10Available(string sensorId, string endpointId);

        /// <summary>
        /// Reports whether the named clip endpoint serves qualified JPEG clips.
        /// </summary>
        bool IsJpegAvailable(string sensorId, string endpointId);
    }

    /// <summary>
    /// Input to <see cref="IVisionMediaProvider.GetStreamAsync"/>.
    /// </summary>
    /// <param name="Endpoint">The eligible stream endpoint selected by the server, never null.</param>
    /// <param name="ProfileName">
    /// The requested profile or the selected endpoint's configured default name.
    /// Empty asks the provider to use its own default for that endpoint.
    /// </param>
    /// <param name="PreferredProtocol">
    /// The selected endpoint's protocol, including any server-selected fallback.
    /// </param>
    public readonly record struct VisionStreamRequest(
        NodeId Endpoint,
        string ProfileName,
        VisionStreamProtocolEnum PreferredProtocol);

    /// <summary>
    /// Result of <see cref="IVisionMediaProvider.GetStreamAsync"/>.
    /// </summary>
    /// <param name="ServiceResult">The provider's result.</param>
    /// <param name="Session">The granted session for the selected protocol.</param>
    /// <param name="EndpointOut">
    /// The request endpoint, or a null NodeId to use the endpoint already selected by the server.
    /// </param>
    public sealed record VisionStreamLease(
        ServiceResult ServiceResult,
        VisionStreamSessionDataType Session,
        NodeId EndpointOut);

    /// <summary>
    /// Input to <see cref="IVisionMediaProvider.ConfigureStreamAsync"/>.
    /// </summary>
    public readonly record struct VisionStreamConfigurationRequest(
        NodeId Endpoint,
        VisionVideoCodecEnum Codec,
        uint Width,
        uint Height,
        double FrameRate,
        uint Bitrate);

    /// <summary>
    /// Input to <see cref="IVisionMediaProvider.GetClipAsync"/>.
    /// </summary>
    /// <param name="Endpoint">The eligible clip endpoint selected by the server, never null.</param>
    /// <param name="ResultId">The retained result identifier, or empty when selecting by time.</param>
    /// <param name="Timestamp">The time selector, or UA zero time when selecting by result identifier.</param>
    /// <param name="Format">The requested clip encoding.</param>
    /// <param name="RequestInline">Whether the caller requests inline delivery.</param>
    public readonly record struct VisionClipRequest(
        NodeId Endpoint,
        string ResultId,
        DateTimeUtc Timestamp,
        VisionClipFormatEnum Format,
        bool RequestInline);

    /// <summary>
    /// Result of <see cref="IVisionMediaProvider.GetClipAsync"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="InlineImage"/> should be the default (null) <see cref="ByteString"/>
    /// when the caller did not request inline bytes or when the provider
    /// cannot supply them. If the payload exceeds the endpoint's limit, the
    /// server omits it from the Method response and reports overflow on the
    /// enabled inline publication variable.
    /// </remarks>
    /// <param name="ServiceResult">The provider's result.</param>
    /// <param name="Image">The image reference.</param>
    /// <param name="EndpointOut">
    /// The request endpoint, or a null NodeId to use the endpoint already selected by the server.
    /// </param>
    /// <param name="InlineImage">The encoded clip when requested and available.</param>
    public sealed record VisionClipResult(
        ServiceResult ServiceResult,
        VisionImageReferenceDataType Image,
        NodeId EndpointOut,
        ByteString InlineImage);
}
