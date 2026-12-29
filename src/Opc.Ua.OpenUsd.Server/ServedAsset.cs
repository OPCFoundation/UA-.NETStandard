// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.OpenUsd.Server
{
    /// <summary>
    /// One artist-authored USD layer the server delivers through the address space
    /// (spec §5.15, conformance unit OU-AssetDelivery).
    /// </summary>
    public sealed class ServedAsset
    {
        /// <summary>
        /// Creates a layer for publication as part of a stage closure.
        /// </summary>
        public ServedAsset(
            string identifier,
            OpenUsdAssetKindEnum kind,
            ByteString bytes,
            string mediaType = "model/vnd.usda")
        {
            Identifier = identifier;
            Kind = kind;
            Bytes = bytes;
            MediaType = mediaType;
        }

        /// <summary>
        /// Gets the authored layer identifier.
        /// </summary>
        public string Identifier { get; }

        /// <summary>
        /// Gets the layer's role in the closure.
        /// </summary>
        public OpenUsdAssetKindEnum Kind { get; }

        /// <summary>
        /// Gets the layer bytes supplied by the host.
        /// </summary>
        public ByteString Bytes { get; }

        /// <summary>
        /// Gets the media type of the layer.
        /// </summary>
        public string MediaType { get; }
    }
}
