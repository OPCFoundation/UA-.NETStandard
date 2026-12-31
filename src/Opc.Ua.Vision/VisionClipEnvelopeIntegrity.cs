// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using Opc.Ua.Vision.Perception;

namespace Opc.Ua.Vision
{
    /// <summary>
    /// Checks that a clip envelope describes one acquisition and its exact bytes.
    /// </summary>
    internal static class VisionClipEnvelopeIntegrity
    {
        /// <summary>
        /// Verifies the encoded size and declared SHA-2 digest without assuming a default algorithm.
        /// </summary>
        internal static bool Matches(VisionClipEnvelopeDataType envelope)
        {
            VisionImageReferenceDataType image = envelope.Image;
            ByteString bytes = envelope.Bytes;
            if (image == null ||
                string.IsNullOrEmpty(image.AcquisitionId) ||
                image.Digest.IsEmpty ||
                bytes.IsEmpty ||
                image.SizeBytes != bytes.Length)
            {
                return false;
            }
#if NET8_0_OR_GREATER
            byte[]? digest = image.DigestAlgorithm switch
            {
                "SHA-256" => SHA256.HashData(bytes.Span),
                "SHA-384" => SHA384.HashData(bytes.Span),
                "SHA-512" => SHA512.HashData(bytes.Span),
                _ => null
            };
#else
            using HashAlgorithm? algorithm = image.DigestAlgorithm switch
            {
                "SHA-256" => SHA256.Create(),
                "SHA-384" => SHA384.Create(),
                "SHA-512" => SHA512.Create(),
                _ => null
            };
            byte[]? digest = algorithm?.ComputeHash(bytes.Span.ToArray());
#endif
            return digest != null && image.Digest.Span.SequenceEqual(digest);
        }
    }
}
