// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua
{
    /// <summary>
    /// Defines internal functions to implement RSA cryptography.
    /// </summary>
    internal static class RsaUtils
    {
        public enum Padding
        {
            Pkcs1,
            OaepSHA1,
            OaepSHA256
        }

        internal static RSAEncryptionPadding GetRSAEncryptionPadding(Padding padding)
        {
            switch (padding)
            {
                case Padding.Pkcs1:
                    return RSAEncryptionPadding.Pkcs1;
                case Padding.OaepSHA1:
                    return RSAEncryptionPadding.OaepSHA1;
                case Padding.OaepSHA256:
                    return RSAEncryptionPadding.OaepSHA256;
                default:
                    throw ServiceResultException.Unexpected($"Unexpected Padding {padding}");
            }
        }

        /// <summary>
        /// Return the plaintext block size for RSA OAEP encryption.
        /// </summary>
        internal static int GetPlainTextBlockSize(
            Certificate encryptingCertificate,
            Padding padding)
        {
            using RSA? rsa = encryptingCertificate.GetRSAPublicKey();
            return GetPlainTextBlockSize(rsa, padding);
        }

        /// <summary>
        /// Return the plaintext block size for RSA OAEP encryption.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal static int GetPlainTextBlockSize(RSA? rsa, Padding padding)
        {
            if (rsa != null)
            {
                switch (padding)
                {
                    case Padding.Pkcs1:
                        return (rsa.KeySize / 8) - 11;
                    case Padding.OaepSHA1:
                        return (rsa.KeySize / 8) - 42;
                    case Padding.OaepSHA256:
                        return (rsa.KeySize / 8) - 66;
                    default:
                        throw ServiceResultException.Unexpected($"Unexpected Padding {padding}");
                }
            }
            return -1;
        }

        /// <summary>
        /// Return the ciphertext block size for RSA OAEP encryption.
        /// </summary>
        internal static int GetCipherTextBlockSize(Certificate encryptingCertificate)
        {
            using RSA? rsa = encryptingCertificate.GetRSAPublicKey();
            return GetCipherTextBlockSize(rsa);
        }

        /// <summary>
        /// Return the ciphertext block size for RSA OAEP encryption.
        /// </summary>
        internal static int GetCipherTextBlockSize(RSA? rsa)
        {
            if (rsa != null)
            {
                return rsa.KeySize / 8;
            }
            return -1;
        }

        /// <summary>
        /// Returns the length of a RSA PKCS#1 v1.5 signature of a digest.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal static int GetSignatureLength(Certificate signingCertificate)
        {
            using RSA rsa =
                signingCertificate.GetRSAPublicKey()
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "No public key for certificate.");
            return rsa.KeySize / 8;
        }

        /// <summary>
        /// Computes a RSA signature.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal static byte[] Rsa_Sign(
            ArraySegment<byte> dataToSign,
            Certificate signingCertificate,
            HashAlgorithmName hashAlgorithm,
            RSASignaturePadding rsaSignaturePadding)
        {
            // extract the private key.
            using RSA rsa =
                signingCertificate.GetRSAPrivateKey()
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "No private key for certificate.");

            // create the signature.
            return rsa.SignData(
                dataToSign.GetArray(),
                dataToSign.Offset,
                dataToSign.Count,
                hashAlgorithm,
                rsaSignaturePadding);
        }

        /// <summary>
        /// Verifies a RSA signature.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal static bool Rsa_Verify(
            ArraySegment<byte> dataToVerify,
            byte[] signature,
            Certificate signingCertificate,
            HashAlgorithmName hashAlgorithm,
            RSASignaturePadding rsaSignaturePadding)
        {
            // extract the public key.
            using RSA rsa =
                signingCertificate.GetRSAPublicKey()
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "No public key for certificate.");

            // verify signature.
            return rsa.VerifyData(
                dataToVerify.GetArray(),
                dataToVerify.Offset,
                dataToVerify.Count,
                signature,
                hashAlgorithm,
                rsaSignaturePadding);
        }

        /// <summary>
        /// Encrypts the data using RSA encryption.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal static byte[] Encrypt(
            ReadOnlySpan<byte> dataToEncrypt,
            Certificate encryptingCertificate,
            Padding padding,
            ILogger logger)
        {
            using RSA rsa =
                encryptingCertificate.GetRSAPublicKey()
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "No public key for certificate.");

            int plaintextBlockSize = GetPlainTextBlockSize(rsa, padding);
            int blockCount = ((dataToEncrypt.Length + 4) / plaintextBlockSize) + 1;
            int plainTextSize = blockCount * plaintextBlockSize;
            int cipherTextSize = blockCount * GetCipherTextBlockSize(rsa);

            byte[] plainText = new byte[plainTextSize];

            // encode length.
            plainText[0] = (byte)(0x000000FF & dataToEncrypt.Length);
            plainText[1] = (byte)((0x0000FF00 & dataToEncrypt.Length) >> 8);
            plainText[2] = (byte)((0x00FF0000 & dataToEncrypt.Length) >> 16);
            plainText[3] = (byte)((0xFF000000 & dataToEncrypt.Length) >> 24);

            // copy data.
            dataToEncrypt.CopyTo(plainText.AsSpan(4, dataToEncrypt.Length));

            byte[] buffer = new byte[cipherTextSize];
            ArraySegment<byte> cipherText = Encrypt(
                new ArraySegment<byte>(plainText),
                rsa,
                padding,
                new ArraySegment<byte>(buffer),
                logger);
            System.Diagnostics.Debug.Assert(cipherText.Count == buffer.Length);
            Array.Clear(plainText, 0, plainText.Length);

            return buffer;
        }

        /// <summary>
        /// Encrypts the data using RSA PKCS#1 v1.5 or OAEP encryption.
        /// </summary>
        private static ArraySegment<byte> Encrypt(
            ArraySegment<byte> dataToEncrypt,
            RSA rsa,
            Padding padding,
            ArraySegment<byte> outputBuffer,
            ILogger logger)
        {
            int inputBlockSize = GetPlainTextBlockSize(rsa, padding);
            int outputBlockSize = GetCipherTextBlockSize(rsa);

            // verify the input data is the correct block size.
            if (dataToEncrypt.Count % inputBlockSize != 0)
            {
                logger.RsaUtilsLogMessage0(dataToEncrypt.Count, inputBlockSize);
            }

            byte[]? encryptedBuffer = outputBuffer.Array;
            RSAEncryptionPadding rsaPadding = GetRSAEncryptionPadding(padding);

            using (var ostrm = new MemoryStream(
                encryptedBuffer!,
                outputBuffer.Offset,
                outputBuffer.Count))
            {
                // encrypt body.
                byte[] input = new byte[inputBlockSize];

                for (int ii = dataToEncrypt.Offset;
                    ii < dataToEncrypt.Offset + dataToEncrypt.Count;
                    ii += inputBlockSize)
                {
                    Array.Copy(dataToEncrypt.GetArray(), ii, input, 0, input.Length);
                    byte[] cipherText = rsa.Encrypt(input, rsaPadding);
                    ostrm.Write(cipherText, 0, cipherText.Length);
                }
            }

            // return buffer
            return new ArraySegment<byte>(
                encryptedBuffer!,
                outputBuffer.Offset,
                dataToEncrypt.Count / inputBlockSize * outputBlockSize);
        }

        /// <summary>
        /// Decrypts the data using RSA encryption.
        /// </summary>
        /// <param name="dataToDecrypt">The cipher text.</param>
        /// <param name="encryptingCertificate">
        /// The certificate whose private key decrypts.
        /// </param>
        /// <param name="padding">The padding that was applied.</param>
        /// <param name="logger">Records a block size mismatch.</param>
        /// <param name="maxPlainTextLength">
        /// The longest plaintext the caller accepts. A cipher text with more RSA
        /// blocks than that needs is rejected before the first private-key
        /// operation.
        /// </param>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="CryptographicException">The ciphertext or plaintext framing is invalid.</exception>
        internal static byte[] Decrypt(
            ArraySegment<byte> dataToDecrypt,
            Certificate encryptingCertificate,
            Padding padding,
            ILogger logger,
            int maxPlainTextLength = int.MaxValue)
        {
            using RSA rsa =
                encryptingCertificate.GetRSAPrivateKey()
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "No private key for certificate.");

            return Decrypt(dataToDecrypt, rsa, padding, logger, maxPlainTextLength);
        }

        /// <summary>
        /// Decrypts the data with a private key the caller owns.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="CryptographicException">The ciphertext or plaintext framing is invalid.</exception>
        private static byte[] Decrypt(
            ArraySegment<byte> dataToDecrypt,
            RSA rsa,
            Padding padding,
            ILogger logger,
            int maxPlainTextLength)
        {
            int cipherTextBlockSize = GetCipherTextBlockSize(rsa);
            if (dataToDecrypt.Count == 0 || dataToDecrypt.Count % cipherTextBlockSize != 0)
            {
                throw new CryptographicException("Could not decrypt data.");
            }

            int plainTextBlockSize = GetPlainTextBlockSize(rsa, padding);
            IdentityTokenLimits.ThrowIfRsaCipherTextTooLong(
                dataToDecrypt.Count,
                cipherTextBlockSize,
                plainTextBlockSize,
                maxPlainTextLength);

            int plainTextSize = dataToDecrypt.Count / cipherTextBlockSize * plainTextBlockSize;

            byte[] buffer = new byte[plainTextSize];
            try
            {
                ArraySegment<byte> plainText = Decrypt(
                    dataToDecrypt,
                    rsa,
                    padding,
                    new ArraySegment<byte>(buffer),
                    logger);
                return DecodePlainText(plainText.AsSpan());
            }
            finally
            {
                CryptoUtils.ZeroMemory(buffer);
            }
        }

        /// <summary>
        /// Decrypts the message using RSA encryption without occupying the
        /// calling thread when the private key is served over a network.
        /// </summary>
        /// <param name="dataToDecrypt">The cipher text.</param>
        /// <param name="encryptingCertificate">
        /// The certificate whose private key decrypts.
        /// </param>
        /// <param name="padding">The padding that was applied.</param>
        /// <param name="logger">Records a block size mismatch.</param>
        /// <param name="maxPlainTextLength">
        /// The longest plaintext the caller accepts. A cipher text with more RSA
        /// blocks than that needs is rejected before the first private-key
        /// operation.
        /// </param>
        /// <param name="ct">Cancels the operation.</param>
        /// <returns>The plain text.</returns>
        /// <exception cref="ServiceResultException"></exception>
        /// <remarks>
        /// The returned task completes synchronously unless the private key
        /// declares <see cref="IAsyncRsaKey"/>, so a software key behaves exactly
        /// as it does through the synchronous overload.
        /// </remarks>
        internal static ValueTask<byte[]> DecryptAsync(
            ArraySegment<byte> dataToDecrypt,
            Certificate encryptingCertificate,
            Padding padding,
            ILogger logger,
            int maxPlainTextLength = int.MaxValue,
            CancellationToken ct = default)
        {
            RSA rsa =
                encryptingCertificate.GetRSAPrivateKey()
                ?? throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "No private key for certificate.");

            if (rsa is IAsyncRsaKey asyncRsa)
            {
                return DecryptWithAsyncRsaAsync(
                    rsa, asyncRsa, dataToDecrypt, padding, logger, maxPlainTextLength, ct);
            }

            byte[] plainText;
            using (rsa)
            {
                plainText = Decrypt(dataToDecrypt, rsa, padding, logger, maxPlainTextLength);
            }

            return new ValueTask<byte[]>(plainText);
        }

        internal static async ValueTask<byte[]> DecryptWithAsyncRsaAsync(
            RSA owned,
            IAsyncRsaKey key,
            ArraySegment<byte> dataToDecrypt,
            Padding padding,
            ILogger logger,
            int maxPlainTextLength,
            CancellationToken ct)
        {
            using (owned)
            {
                int inputBlockSize = GetCipherTextBlockSize(owned);
                int outputBlockSize = GetPlainTextBlockSize(owned, padding);

                if (dataToDecrypt.Count == 0 || dataToDecrypt.Count % inputBlockSize != 0)
                {
                    logger.RsaUtilsLogMessage1(dataToDecrypt.Count, inputBlockSize);
                    throw new CryptographicException("Could not decrypt data.");
                }

                IdentityTokenLimits.ThrowIfRsaCipherTextTooLong(
                    dataToDecrypt.Count,
                    inputBlockSize,
                    outputBlockSize,
                    maxPlainTextLength);

                RSAEncryptionPadding rsaPadding = GetRSAEncryptionPadding(padding);
                byte[] buffer = new byte[dataToDecrypt.Count / inputBlockSize * outputBlockSize];

                try
                {
                    int written = 0;
                    byte[] input = new byte[inputBlockSize];

                    for (int ii = dataToDecrypt.Offset;
                        ii < dataToDecrypt.Offset + dataToDecrypt.Count;
                        ii += inputBlockSize)
                    {
                        Array.Copy(dataToDecrypt.GetArray(), ii, input, 0, input.Length);

                        byte[] plainTextBlock = await key
                            .DecryptAsync(input, rsaPadding, ct)
                            .ConfigureAwait(false);

                        try
                        {
                            Array.Copy(plainTextBlock, 0, buffer, written, plainTextBlock.Length);
                            written += plainTextBlock.Length;
                        }
                        finally
                        {
                            CryptoUtils.ZeroMemory(plainTextBlock);
                        }
                    }

                    return DecodePlainText(buffer.AsSpan(0, written));
                }
                finally
                {
                    Array.Clear(buffer, 0, buffer.Length);
                }
            }
        }

        /// <summary>
        /// Decodes RSA plaintext framing without exposing whether padding or the embedded length was invalid.
        /// </summary>
        /// <exception cref="CryptographicException">The plaintext length prefix is invalid.</exception>
        private static byte[] DecodePlainText(ReadOnlySpan<byte> plaintext)
        {
            if (plaintext.Length < sizeof(int))
            {
                throw new CryptographicException("Could not decrypt data.");
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian(plaintext);
            if (length < 0 || length > plaintext.Length - sizeof(int))
            {
                throw new CryptographicException("Could not decrypt data.");
            }

            return plaintext.Slice(sizeof(int), length).ToArray();
        }

        /// <summary>
        /// Decrypts the message using RSA encryption.
        /// </summary>
        private static ArraySegment<byte> Decrypt(
            ArraySegment<byte> dataToDecrypt,
            RSA rsa,
            Padding padding,
            ArraySegment<byte> outputBuffer,
            ILogger logger)
        {
            int inputBlockSize = GetCipherTextBlockSize(rsa);
            int outputBlockSize = GetPlainTextBlockSize(rsa, padding);

            // verify the input data is the correct block size.
            if (dataToDecrypt.Count % inputBlockSize != 0)
            {
                logger.RsaUtilsLogMessage1(dataToDecrypt.Count, inputBlockSize);
            }

            byte[]? decryptedBuffer = outputBuffer.Array;
            RSAEncryptionPadding rsaPadding = GetRSAEncryptionPadding(padding);
            int written;

            using (var ostrm = new MemoryStream(
                decryptedBuffer!,
                outputBuffer.Offset,
                outputBuffer.Count))
            {
                // decrypt body.
                byte[] input = new byte[inputBlockSize];
                for (int ii = dataToDecrypt.Offset;
                    ii < dataToDecrypt.Offset + dataToDecrypt.Count;
                    ii += inputBlockSize)
                {
                    Array.Copy(dataToDecrypt.GetArray(), ii, input, 0, input.Length);
                    byte[] plainText = rsa.Decrypt(input, rsaPadding);
                    try
                    {
                        ostrm.Write(plainText, 0, plainText.Length);
                    }
                    finally
                    {
                        CryptoUtils.ZeroMemory(plainText);
                    }
                }
                written = (int)ostrm.Position;
            }

            // return buffers.
            return new ArraySegment<byte>(
                decryptedBuffer!,
                outputBuffer.Offset,
                written);
        }

        /// <summary>
        /// Tests for RSASignaturePadding.Pss support by verifying a known signature,
        /// some platforms do not support it.
        /// </summary>
        /// <remarks>
        /// The probe runs once in every process that builds a security configuration. Signing would
        /// need a private key, and generating one takes tens of milliseconds, which was the largest single
        /// cost of configuring an application. The key pair behind the values is discarded.
        /// </remarks>
        internal static bool TryVerifyKnownRSAPssSignature()
        {
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportParameters(new RSAParameters
                {
                    Modulus = Convert.FromBase64String(kPssProbeModulus),
                    Exponent = [0x01, 0x00, 0x01]
                });
                byte[] data = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
                return rsa.VerifyData(
                    data,
                    Convert.FromBase64String(kPssProbeSignature),
                    HashAlgorithmName.SHA256,
                    RSASignaturePadding.Pss);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Lazy helper to allow runtime to check for Pss support.
        /// </summary>
        internal static readonly Lazy<bool> IsSupportingRSAPssSign = new(() =>
        {
#if NETFRAMEWORK
            // The Pss check returns false on .Net4.6/4.7, although it is always supported with certs.
            // but not supported with Mono
            return !Utils.IsRunningOnMono();
#else
            return TryVerifyKnownRSAPssSignature();
#endif
        });

        /// <summary>
        /// The public modulus of the 2048 bit key that signed <see cref="kPssProbeSignature"/>.
        /// </summary>
        private const string kPssProbeModulus =
            "ttCRlcdlzgS32K4KzJR0V99u/V9RskylLziY7UpXPB83iOLHo4CHA0QHVBgIHjoP8nisfO+OKT7Gl7+lG68T/B3/dUtEz4Jn" +
            "YFnLldUrupDLDKuhch3if5JTyLpZiW8J/9518bNiYSLVQZ+IzpchGQHpcjSPrCU1KnVnMzqMOoXICgDL7arDv+YVHRF7Bh6B" +
            "oFhWREaeenjGFFBorweufFqjKLgQN66Dt9K8zL6R50IYe3GIhkEbogK+vZ7UnveUH27O1RxmcSMfcX/tgbg1O70b5iSZX0Cm" +
            "QU8iJl07bJzOZQk1fsY8OwAwDU7EQrKlcjKExLDwhko2MTZGFiXMDQ==";

        /// <summary>
        /// The RSASSA-PSS signature (SHA-256, 32 byte salt) of the bytes 0 to 15.
        /// </summary>
        private const string kPssProbeSignature =
            "T53A95GmtoHw2sioXCHx9vkJUBdChdXkEZyK9G6ytOwo1RYfss1REffIyMLhCiRdRxhjEcGIF4NwI8p07xxpmubQjMj3AFb9" +
            "OOLjn/icfhzRcjMwPaBNC9vRUn+gUz+Ju7yP9cHq997YTUNuucvclTZpK3DL7galoDn0ZD/D2IGdwExetTATwKPOYvlXdXFR" +
            "EvoXtVAXy4g4//x5uPlUca5QJYYWzbuElLiv1slTAVPWsBl9/9TyaKmerQHCwviQQHViyVfd8SoI4u1AQ44r7cImtjLxNUyP" +
            "6FUYctp1EKU3lJ255rLGdZHegdcje1rmPSILNEuteFdVBkftywLTnA==";
    }

    /// <summary>
    /// Source-generated log messages for RsaUtils.
    /// </summary>
    internal static partial class RsaUtilsLog
    {
        [LoggerMessage(EventId = CoreEventIds.RsaUtils + 0, Level = LogLevel.Error,
            Message = "Message is not an integral multiple of the block size. Length = {Length}, " +
                "BlockSize = {BlockSize}.")]
        public static partial void RsaUtilsLogMessage0(
            this ILogger logger,
            int length,
            int blockSize);

        [LoggerMessage(EventId = CoreEventIds.RsaUtils + 1, Level = LogLevel.Error,
            Message = "Message is not an integral multiple of the block size. Length = {Length}, " +
                "BlockSize = {BlockSize}.")]
        public static partial void RsaUtilsLogMessage1(
            this ILogger logger,
            int length,
            int blockSize);
    }

}
