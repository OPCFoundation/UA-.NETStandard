// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;

namespace Opc.Ua.PubSub.Udp.Dtls
{
    /// <summary>
    /// RFC 5869 HKDF and RFC 9147 §5.9 / RFC 8446 §7.1 HKDF-Expand-Label helpers.
    /// </summary>
    public static class DtlsHkdf
    {
        /// <summary>
        /// RFC 5869 HKDF-Extract.
        /// </summary>
        public static byte[] Extract(HashAlgorithmName hashAlgorithmName, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> inputKeyingMaterial)
        {
            int hashLength = GetHashLength(hashAlgorithmName);
            byte[] actualSalt = salt.IsEmpty ? new byte[hashLength] : salt.ToArray();
            byte[] keyingMaterial = inputKeyingMaterial.ToArray();
            try
            {
                using HMAC hmac = CreateHmac(hashAlgorithmName, actualSalt);
                return hmac.ComputeHash(keyingMaterial);
            }
            finally
            {
                CryptoUtils.ZeroMemory(actualSalt);
                CryptoUtils.ZeroMemory(keyingMaterial);
            }
        }

        /// <summary>
        /// RFC 5869 HKDF-Expand.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"></exception>
        /// <exception cref="CryptographicException"></exception>
        public static byte[] Expand(
            HashAlgorithmName hashAlgorithmName,
            ReadOnlySpan<byte> pseudoRandomKey,
            ReadOnlySpan<byte> info,
            int length)
        {
            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length));
            }

            int hashLength = GetHashLength(hashAlgorithmName);
            if (length > 255 * hashLength)
            {
                throw new ArgumentOutOfRangeException(nameof(length), "HKDF output is limited to 255 hash blocks.");
            }

            byte[] output = new byte[length];
            byte[] previous = [];
            byte[] pseudoRandomKeyCopy = pseudoRandomKey.ToArray();
            int offset = 0;
            byte counter = 1;
            try
            {
                using HMAC hmac = CreateHmac(hashAlgorithmName, pseudoRandomKeyCopy);
                while (offset < length)
                {
                    hmac.Initialize();
                    if (previous.Length > 0)
                    {
                        _ = hmac.TransformBlock(previous, 0, previous.Length, previous, 0);
                    }

                    byte[] infoBytes = info.ToArray();
                    try
                    {
                        if (infoBytes.Length > 0)
                        {
                            _ = hmac.TransformBlock(infoBytes, 0, infoBytes.Length, infoBytes, 0);
                        }

                        byte[] counterBytes = [counter];
                        _ = hmac.TransformFinalBlock(counterBytes, 0, counterBytes.Length);
                    }
                    finally
                    {
                        CryptoUtils.ZeroMemory(infoBytes);
                    }

                    byte[] block = hmac.Hash ?? throw new CryptographicException("HKDF HMAC did not produce a hash.");
                    CryptoUtils.ZeroMemory(previous);
                    previous = block;
                    int toCopy = Math.Min(previous.Length, length - offset);
                    Buffer.BlockCopy(previous, 0, output, offset, toCopy);
                    offset += toCopy;
                    counter++;
                }
            }
            finally
            {
                CryptoUtils.ZeroMemory(previous);
                CryptoUtils.ZeroMemory(pseudoRandomKeyCopy);
            }

            return output;
        }

        /// <summary>
        /// RFC 9147 §5.9 (DTLS 1.3) and RFC 8446 §7.1 HKDF-Expand-Label.
        /// </summary>
        /// <exception cref="ArgumentNullException"></exception>
        public static byte[] ExpandLabel(
            HashAlgorithmName hashAlgorithmName,
            ReadOnlySpan<byte> secret,
            string label,
            ReadOnlySpan<byte> context,
            int length)
        {
            if (label is null)
            {
                throw new ArgumentNullException(nameof(label));
            }

            // RFC 9147 §5.9: DTLS 1.3 replaces the TLS 1.3 "tls13 " prefix with "dtls13" (no trailing space).
            byte[] labelBytes = System.Text.Encoding.ASCII.GetBytes("dtls13" + label);
            byte[] info = new byte[2 + 1 + labelBytes.Length + 1 + context.Length];
            info[0] = (byte)(length >> 8);
            info[1] = (byte)length;
            info[2] = (byte)labelBytes.Length;
            Buffer.BlockCopy(labelBytes, 0, info, 3, labelBytes.Length);
            info[3 + labelBytes.Length] = (byte)context.Length;
            context.CopyTo(info.AsSpan(4 + labelBytes.Length));
            try
            {
                return Expand(hashAlgorithmName, secret, info, length);
            }
            finally
            {
                CryptoUtils.ZeroMemory(labelBytes);
                CryptoUtils.ZeroMemory(info);
            }
        }

        /// <summary>
        /// Hashes data with the selected SHA-2 algorithm.
        /// </summary>
        /// <exception cref="NotSupportedException"></exception>
        public static byte[] HashData(HashAlgorithmName hashAlgorithmName, ReadOnlySpan<byte> data)
        {
#if NET8_0_OR_GREATER
            return hashAlgorithmName.Name switch
            {
                "SHA256" => SHA256.HashData(data),
                "SHA384" => SHA384.HashData(data),
                _ => throw new NotSupportedException("Only SHA-256 and SHA-384 are supported for DTLS 1.3.")
            };
#else
            using HashAlgorithm hash = hashAlgorithmName.Name switch
            {
                "SHA256" => SHA256.Create(),
                "SHA384" => SHA384.Create(),
                _ => throw new NotSupportedException("Only SHA-256 and SHA-384 are supported for DTLS 1.3.")
            };
            return hash.ComputeHash(data.ToArray());
#endif
        }

        /// <summary>
        /// Gets the output size for a DTLS SHA-2 hash.
        /// </summary>
        /// <exception cref="NotSupportedException"></exception>
        public static int GetHashLength(HashAlgorithmName hashAlgorithmName)
        {
            return hashAlgorithmName.Name switch
            {
                "SHA256" => 32,
                "SHA384" => 48,
                _ => throw new NotSupportedException("Only SHA-256 and SHA-384 are supported for DTLS 1.3.")
            };
        }

        internal static HMAC CreateHmac(HashAlgorithmName hashAlgorithmName, byte[] key)
        {
            return hashAlgorithmName.Name switch
            {
                "SHA256" => new HMACSHA256(key),
                "SHA384" => new HMACSHA384(key),
                _ => throw new NotSupportedException("Only SHA-256 and SHA-384 are supported for DTLS 1.3.")
            };
        }
    }
}
