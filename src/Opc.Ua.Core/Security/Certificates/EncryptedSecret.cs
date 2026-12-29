// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;
#if CURVE25519
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
#endif

namespace Opc.Ua
{
    /// <summary>
    /// Utility class for encrypting and decrypting secrets using Elliptic Curve Cryptography (ECC).
    /// </summary>
    public sealed class EncryptedSecret : IDisposable
    {
        private static readonly TimeSpan s_rsaEncryptedSecretMaxClockSkew = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan s_rsaEncryptedSecretMaxTokenAge = TimeSpan.FromHours(1);

        /// <summary>
        /// ECC encrypted secrets use the same one-hour age window as RSA encrypted secrets
        /// to preserve consistent token replay tolerance across both encryption formats.
        /// </summary>
        private static readonly TimeSpan s_eccEncryptedSecretMaxTokenAge = TimeSpan.FromHours(1);

        /// <summary>
        /// Create secret
        /// </summary>
        public EncryptedSecret(
            IServiceMessageContext context,
            string securityPolicyUri,
            CertificateCollection? senderIssuerCertificates,
            Certificate receiverCertificate,
            Nonce? receiverNonce,
            Certificate? senderCertificate,
            Nonce? senderNonce,
            ICertificateValidatorEx? validator = null,
            bool doNotEncodeSenderCertificate = false)
            : this(
                context, securityPolicyUri, senderIssuerCertificates, receiverCertificate, receiverNonce,
                senderCertificate, senderNonce, validator, doNotEncodeSenderCertificate, null)
        {
        }

        /// <summary>
        /// Configures secret processing with the negotiated policy and an optional symmetric-decryption implementation.
        /// </summary>
        internal EncryptedSecret(
            IServiceMessageContext context,
            string securityPolicyUri,
            CertificateCollection? senderIssuerCertificates,
            Certificate receiverCertificate,
            Nonce? receiverNonce,
            Certificate? senderCertificate,
            Nonce? senderNonce,
            ICertificateValidatorEx? validator,
            bool doNotEncodeSenderCertificate,
            Func<ArraySegment<byte>, SecurityPolicyInfo, byte[], byte[], ArraySegment<byte>>? decrypt)
        {
            SenderCertificate = senderCertificate;
            SenderIssuerCertificates = senderIssuerCertificates;
            DoNotEncodeSenderCertificate = doNotEncodeSenderCertificate;
            SenderNonce = senderNonce;
            ReceiverNonce = receiverNonce;
            ReceiverCertificate = receiverCertificate;
            Validator = validator;
            SecurityPolicy = SecurityPolicies.Default.GetInfo(securityPolicyUri)
                ?? throw new ArgumentException(
                    $"Cannot resolve SecurityPolicy '{securityPolicyUri}'.",
                    nameof(securityPolicyUri));
            Context = context;
            m_decrypt = decrypt ?? DecryptSymmetricPayload;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            DisposeOwnedSenderState();
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Creates an <see cref="EncryptedSecret"/> instance for RSAEncryptedSecret encryption/decryption.
        /// </summary>
        public static EncryptedSecret CreateForRsa(
            IServiceMessageContext context,
            string securityPolicyUri,
            Certificate receiverCertificate,
            Nonce? receiverNonce = null)
        {
            return new EncryptedSecret(
                context: context,
                securityPolicyUri: securityPolicyUri,
                senderIssuerCertificates: null,
                receiverCertificate: receiverCertificate,
                receiverNonce: receiverNonce,
                senderCertificate: null,
                senderNonce: null);
        }

        /// <summary>
        /// Creates an <see cref="EncryptedSecret"/> instance for ECC-based encryption and decryption operations.
        /// </summary>
        public static EncryptedSecret CreateForEcc(
            IServiceMessageContext context,
            string securityPolicyUri,
            CertificateCollection senderIssuerCertificates,
            Certificate receiverCertificate,
            Nonce receiverNonce,
            Certificate senderCertificate,
            Nonce senderNonce,
            ICertificateValidatorEx? validator = null,
            bool doNotEncodeSenderCertificate = false)
        {
            return new EncryptedSecret(
                context: context,
                securityPolicyUri: securityPolicyUri,
                senderIssuerCertificates: senderIssuerCertificates,
                receiverCertificate: receiverCertificate,
                receiverNonce: receiverNonce,
                senderCertificate: senderCertificate,
                senderNonce: senderNonce,
                validator: validator,
                doNotEncodeSenderCertificate: doNotEncodeSenderCertificate);
        }

        /// <summary>
        /// Gets or sets the X.509 certificate of the sender.
        /// </summary>
        public Certificate? SenderCertificate { get; private set; }

        /// <summary>
        /// Gets or sets the collection of X.509 certificates of the sender's issuer.
        /// </summary>
        public CertificateCollection? SenderIssuerCertificates { get; private set; }

        /// <summary>
        /// Gets or sets a value indicating whether the sender's certificate should not be encoded.
        /// </summary>
        public bool DoNotEncodeSenderCertificate { get; }

        /// <summary>
        /// Gets or sets the nonce of the sender.
        /// </summary>
        public Nonce? SenderNonce { get; private set; }

        /// <summary>
        /// Gets or sets the nonce of the receiver.
        /// </summary>
        public Nonce? ReceiverNonce { get; }

        /// <summary>
        /// Gets or sets the X.509 certificate of the receiver.
        /// </summary>
        public Certificate ReceiverCertificate { get; }

        /// <summary>
        /// Gets or sets the certificate validator.
        /// </summary>
        public ICertificateValidatorEx? Validator { get; }

        /// <summary>
        /// Gets the negotiated security policy.
        /// </summary>
        public SecurityPolicyInfo SecurityPolicy { get; }

        /// <summary>
        /// Service message context to use
        /// </summary>
        public IServiceMessageContext Context { get; }

        private static readonly byte[] s_secretLabel = System.Text.Encoding.UTF8.GetBytes("opcua-secret");
        private bool m_ownsSenderCertificate;
        private bool m_ownsSenderIssuerCertificates;
        private bool m_ownsSenderNonce;

        private void ReplaceSenderCertificate(Certificate? senderCertificate, bool owns)
        {
            if (ReferenceEquals(SenderCertificate, senderCertificate) && m_ownsSenderCertificate == owns)
            {
                return;
            }

            DisposeOwnedSenderCertificate();
            SenderCertificate = senderCertificate;
            m_ownsSenderCertificate = owns;
        }

        /// <summary>
        /// Without a validator the embedded sender certificate cannot be
        /// validated, so it must be the certificate the caller expects (e.g.
        /// the client certificate of the secure channel, OPC 10000-4 7.40.2.5);
        /// otherwise any self-generated certificate would be accepted to verify
        /// the signature.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void ThrowIfUnexpectedSenderCertificate(CertificateCollection senderCertificateChain)
        {
            if (SenderCertificate != null &&
                !Utils.IsEqual(senderCertificateChain[0].RawData, SenderCertificate.RawData))
            {
                throw new ServiceResultException(
                    StatusCodes.BadCertificateInvalid,
                    "The sender certificate does not match the expected sender certificate.");
            }
        }

        /// <summary>
        /// Takes (AddRef'd) ownership of the leaf and the issuers of a
        /// validated sender certificate chain.
        /// </summary>
        private void AdoptSenderCertificateChain(CertificateCollection senderCertificateChain)
        {
            Certificate? senderCertificateToReplace = senderCertificateChain[0].AddRef();
            try
            {
                ReplaceSenderCertificate(senderCertificateToReplace, owns: true);
                senderCertificateToReplace = null;
            }
            finally
            {
                senderCertificateToReplace?.Dispose();
            }

            CertificateCollection? senderIssuerCertificates = null;
            try
            {
                senderIssuerCertificates = [];

                for (int ii = 1; ii < senderCertificateChain.Count; ii++)
                {
                    senderIssuerCertificates.Add(senderCertificateChain[ii]);
                }

                ReplaceSenderIssuerCertificates(senderIssuerCertificates, owns: true);
                senderIssuerCertificates = null;
            }
            finally
            {
                senderIssuerCertificates?.Dispose();
            }
        }

        private void ReplaceSenderIssuerCertificates(
            CertificateCollection? senderIssuerCertificates,
            bool owns)
        {
            if (ReferenceEquals(SenderIssuerCertificates, senderIssuerCertificates) &&
                m_ownsSenderIssuerCertificates == owns)
            {
                return;
            }

            DisposeOwnedSenderIssuerCertificates();
            SenderIssuerCertificates = senderIssuerCertificates;
            m_ownsSenderIssuerCertificates = owns;
        }

        private void ReplaceSenderNonce(Nonce? senderNonce, bool owns)
        {
            if (ReferenceEquals(SenderNonce, senderNonce) && m_ownsSenderNonce == owns)
            {
                return;
            }

            DisposeOwnedSenderNonce();
            SenderNonce = senderNonce;
            m_ownsSenderNonce = owns;
        }

        private void DisposeOwnedSenderState()
        {
            DisposeOwnedSenderNonce();
            DisposeOwnedSenderIssuerCertificates();
            DisposeOwnedSenderCertificate();
        }

        private void DisposeOwnedSenderCertificate()
        {
            if (m_ownsSenderCertificate)
            {
                SenderCertificate?.Dispose();
                SenderCertificate = null;
                m_ownsSenderCertificate = false;
            }
        }

        private void DisposeOwnedSenderIssuerCertificates()
        {
            if (m_ownsSenderIssuerCertificates)
            {
                SenderIssuerCertificates?.Dispose();
                SenderIssuerCertificates = null;
                m_ownsSenderIssuerCertificates = false;
            }
        }

        private void DisposeOwnedSenderNonce()
        {
            if (m_ownsSenderNonce)
            {
                SenderNonce?.Dispose();
                SenderNonce = null;
                m_ownsSenderNonce = false;
            }
        }

        /// <summary>
        /// Creates the encrypting key and initialization vector (IV) for Elliptic Curve Cryptography (ECC) encryption or decryption.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        private static void CreateKeysForEcc(
            SecurityPolicyInfo securityPolicy,
            Nonce localNonce,
            Nonce remoteNonce,
            bool forDecryption,
            out byte[] encryptingKey,
            out byte[] iv)
        {
            int encryptingKeySize = securityPolicy.SymmetricEncryptionKeyLength;
            int blockSize = securityPolicy.InitializationVectorLength;

            encryptingKey = new byte[encryptingKeySize];
            iv = new byte[blockSize];

            byte[]? secret = null;
            byte[]? keyData = null;
            bool created = false;
            try
            {
                CryptoTrace.Value("SenderNonce", forDecryption ? remoteNonce.Data : localNonce.Data);
                CryptoTrace.Value("ReceiverNonce", forDecryption ? localNonce.Data : remoteNonce.Data);
                secret = localNonce.GenerateSecret(remoteNonce, null) ??
                    throw new InvalidOperationException("Failed to generate secret.");
                CryptoTrace.Value("IKM", secret);
                byte[] keyLength = BitConverter.GetBytes((ushort)(encryptingKeySize + blockSize));
                byte[] salt = Utils.Append(
                    keyLength,
                    s_secretLabel,
                    forDecryption ? remoteNonce.Data : localNonce.Data,
                    forDecryption ? localNonce.Data : remoteNonce.Data);
                CryptoTrace.Value("Salt", salt);
                keyData = localNonce.DeriveKeyData(
                    secret,
                    salt,
                    securityPolicy.KeyDerivationAlgorithm,
                    encryptingKeySize + blockSize);
                Buffer.BlockCopy(keyData, 0, encryptingKey, 0, encryptingKey.Length);
                Buffer.BlockCopy(keyData, encryptingKeySize, iv, 0, iv.Length);
                CryptoTrace.Value("KeyData", keyData);
                CryptoTrace.Value("EncryptingKey", encryptingKey);
                CryptoTrace.Value("InitializationVector", iv);
                created = true;
            }
            finally
            {
                ZeroMemory(secret);
                ZeroMemory(keyData);
                if (!created)
                {
                    ZeroMemory(encryptingKey);
                    ZeroMemory(iv);
                }
            }
        }

        /// <summary>
        /// Encrypts a secret using the specified nonce.
        /// Dispatches to RSA encoding when <see cref="SecurityPolicyInfo.EphemeralKeyAlgorithm"/> is
        /// <see cref="CertificateKeyAlgorithm.None"/>, otherwise dispatches to ECC encoding.
        /// </summary>
        /// <param name="secret">The secret to encrypt.</param>
        /// <param name="nonce">The nonce to use for encryption.</param>
        /// <returns>The encrypted secret.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public byte[] Encrypt(byte[] secret, byte[] nonce)
        {
            if (SecurityPolicy.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None)
            {
                return EncryptRsa(secret, nonce);
            }

            if (SenderCertificate == null)
            {
                throw new ServiceResultException(StatusCodes.BadCertificateInvalid, "Sender certificate is required for ECC encryption.");
            }

            int signatureLength = CryptoUtils.GetSignatureLength(SenderCertificate!);

            using var encoder = new BinaryEncoder(Context);

            // write header.
            encoder.WriteNodeId(null, DataTypeIds.EccEncryptedSecret);
            encoder.WriteByte(null, (byte)ExtensionObjectEncoding.Binary);

            int lengthPosition = encoder.Position;
            encoder.WriteUInt32(null, 0);

            encoder.WriteString(null, SecurityPolicy.Uri);

            byte[]? senderCertificate = null;

            if (!DoNotEncodeSenderCertificate)
            {
                senderCertificate = SenderCertificate!.RawData;

                if (SenderIssuerCertificates != null && SenderIssuerCertificates.Count > 0)
                {
                    int blobSize = senderCertificate.Length;

                    foreach (Certificate issuer in SenderIssuerCertificates)
                    {
                        blobSize += issuer.RawData.Length;
                    }

                    byte[] blob = new byte[blobSize];
                    Buffer.BlockCopy(senderCertificate, 0, blob, 0, senderCertificate.Length);

                    int pos = senderCertificate.Length;

                    foreach (Certificate issuer in SenderIssuerCertificates)
                    {
                        byte[] data = issuer.RawData;
                        Buffer.BlockCopy(data, 0, blob, pos, data.Length);
                        pos += data.Length;
                    }

                    senderCertificate = blob;
                }
            }

            encoder.WriteByteString(null, senderCertificate);
            encoder.WriteDateTime(null, DateTime.UtcNow);

            if (ReceiverNonce?.Data == null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadArgumentsMissing,
                    "The receiver did not provide an ephemeral key.");
            }

            if (SenderNonce?.Data == null)
            {
                throw new ServiceResultException(
                    StatusCodes.BadArgumentsMissing,
                    "The sender nonce is required for ECC encryption.");
            }

            byte[] senderNonce = SenderNonce!.Data;
            byte[] receiverNonce = ReceiverNonce!.Data;

            encoder.WriteUInt16(null, (ushort)(senderNonce.Length + receiverNonce.Length + 8));
            int senderNonceStart = encoder.Position;
            encoder.WriteByteString(null, senderNonce);
            int senderNonceEnd = encoder.Position;
            encoder.WriteByteString(null, receiverNonce);
            int receiverNonceEnd = encoder.Position;

            // create keys.
            CryptoTrace.Begin($"EccEncryptedSecret Encrypt {SecurityPolicy.Uri}");
            CreateKeysForEcc(
                SecurityPolicy,
                SenderNonce,
                ReceiverNonce,
                false,
                out byte[] encryptingKey,
                out byte[] iv);

            byte[] message;
            int tagLength = 0;
            int endOfSecret;

            // The scope opens as soon as the key and IV exist. Laying the message
            // out between here and the encryption allocates and writes, and any
            // of it can throw; the derived key material has to be cleared on
            // that path as well as after a successful encryption.
            try
            {
                // reserves space for padding and tag that is added by SymmetricEncryptAndSign.
                int startOfSecret = encoder.Position;
                encoder.WriteByteString(null, nonce);
                encoder.WriteByteString(null, secret);

                int paddingCount = 0;

                switch (SecurityPolicy.SymmetricEncryptionAlgorithm)
                {
                    case SymmetricEncryptionAlgorithm.Aes128Cbc:
                    case SymmetricEncryptionAlgorithm.Aes256Cbc:
                        paddingCount = GetPaddingCount(SecurityPolicy.InitializationVectorLength, secret.Length, encoder.Position - startOfSecret);
                        tagLength = 0;
                        break;
                    case SymmetricEncryptionAlgorithm.Aes128Gcm:
                    case SymmetricEncryptionAlgorithm.Aes256Gcm:
                    case SymmetricEncryptionAlgorithm.ChaCha20Poly1305:
                        paddingCount = GetPaddingCount(16, secret.Length, encoder.Position - startOfSecret);
                        tagLength = SecurityPolicy.SymmetricSignatureLength;
                        break;
                }

                for (int ii = 0; ii < paddingCount; ii++)
                {
                    encoder.WriteByte(null, (byte)paddingCount);
                }

                encoder.WriteByte(null, (byte)paddingCount);
                encoder.WriteByte(null, 0);

                endOfSecret = encoder.Position;

                // save space for tag.
                for (int ii = 0; ii < tagLength; ii++)
                {
                    encoder.WriteByte(null, 0xAB);
                }

                // save space for signature.
                for (int ii = 0; ii < signatureLength; ii++)
                {
                    encoder.WriteByte(null, 0xDE);
                }

                message = encoder.CloseAndReturnBuffer()!;
                int length = message.Length - lengthPosition - 4;

                message[lengthPosition++] = (byte)(length & 0xFF);
                message[lengthPosition++] = (byte)((length & 0xFF00) >> 8);
                message[lengthPosition++] = (byte)((length & 0xFF0000) >> 16);
                message[lengthPosition++] = (byte)((length & 0xFF000000) >> 24);

                CryptoTrace.Value("AdditionalData", message.AsSpan(0, startOfSecret));
                CryptoTrace.Value("PlainText", message.AsSpan(startOfSecret, endOfSecret - startOfSecret));

                if (SecurityPolicy.SymmetricEncryptionAlgorithm is
                    SymmetricEncryptionAlgorithm.Aes128Cbc or SymmetricEncryptionAlgorithm.Aes256Cbc)
                {
                    EncryptCbcWithoutPadding(
                        new ArraySegment<byte>(message, startOfSecret, endOfSecret - startOfSecret),
                        encryptingKey,
                        iv);
                }
                else
                {
                    _ = CryptoUtils.SymmetricEncryptAndSign(
                        new ArraySegment<byte>(message, startOfSecret, endOfSecret - startOfSecret),
                        SecurityPolicy,
                        encryptingKey,
                        iv);
                }

                CryptoTrace.Value(
                    "EncryptedData",
                    message.AsSpan(startOfSecret, endOfSecret - startOfSecret + tagLength));
            }
            finally
            {
                // Matches the decrypt side: the derived key and IV are finished
                // with once the body is encrypted, or once laying it out failed.
                CryptoUtils.ZeroMemory(encryptingKey);
                CryptoUtils.ZeroMemory(iv);
            }

            var dataToSign = new ArraySegment<byte>(message, 0, message.Length - signatureLength);

            byte[]? signature = CryptoUtils.Sign(
                dataToSign,
                SenderCertificate,
                SecurityPolicy.AsymmetricSignatureAlgorithm) ??
                throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed, "Failed to sign data.");

            Buffer.BlockCopy(
                signature!,
                0,
                message,
                endOfSecret + tagLength,
                signatureLength);

            CryptoTrace.Value("SignedData", dataToSign);
            CryptoTrace.Value("Signature", signature);
            CryptoTrace.End();

            return message;
        }

        /// <summary>
        /// Encrypts a secret using RSAEncryptedSecret format.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        public byte[] EncryptRsa(byte[] secret, byte[] nonce)
        {
            if (SecurityPolicy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None)
            {
                throw new ServiceResultException(StatusCodes.BadSecurityPolicyRejected);
            }

            if (ReceiverCertificate == null)
            {
                throw new ServiceResultException(StatusCodes.BadCertificateInvalid);
            }

            byte[]? signingKey = null;
            byte[]? encryptingKey = null;
            byte[]? iv = null;
            byte[]? keyData = null;
            byte[]? encryptedPayload = null;

            try
            {
                signingKey = Nonce.CreateRandomNonceData(SecurityPolicy.DerivedSignatureKeyLength, false);
                encryptingKey = Nonce.CreateRandomNonceData(SecurityPolicy.SymmetricEncryptionKeyLength, false);
                iv = Nonce.CreateRandomNonceData(SecurityPolicy.InitializationVectorLength, false);
                using (var keyDataEncoder = new BinaryEncoder(Context))
                {
                    keyDataEncoder.WriteByteString(null, signingKey);
                    keyDataEncoder.WriteByteString(null, encryptingKey);
                    keyDataEncoder.WriteByteString(null, iv);
                    keyData = keyDataEncoder.CloseAndReturnBuffer();
                }

                byte[] encryptedKeyData = EncryptRsaRaw(keyData!);

                using var payloadEncoder = new BinaryEncoder(Context);
                payloadEncoder.WriteByteString(null, nonce ?? []);
                payloadEncoder.WriteByteString(null, secret);
                byte[]? payload = payloadEncoder.CloseAndReturnBuffer();

                int blockSize = SecurityPolicy.InitializationVectorLength;
                int paddingSize = blockSize - ((payload!.Length + sizeof(ushort)) % blockSize);
                paddingSize %= blockSize;

                encryptedPayload = new byte[payload.Length + paddingSize + sizeof(ushort)];
                Buffer.BlockCopy(payload, 0, encryptedPayload, 0, payload.Length);

                for (int ii = payload.Length; ii < payload.Length + paddingSize; ii++)
                {
                    encryptedPayload[ii] = (byte)(paddingSize & 0xFF);
                }

                encryptedPayload[payload.Length + paddingSize] = (byte)(paddingSize & 0xFF);
                encryptedPayload[payload.Length + paddingSize + 1] = (byte)((paddingSize >> 8) & 0xFF);

                EncryptCbcWithoutPadding(
                    new ArraySegment<byte>(encryptedPayload, 0, encryptedPayload.Length),
                    encryptingKey,
                    iv);

                ZeroMemory(payload);

                using var encoder = new BinaryEncoder(Context);
                encoder.WriteNodeId(null, DataTypeIds.RsaEncryptedSecret);
                encoder.WriteByte(null, (byte)ExtensionObjectEncoding.Binary);
                int lengthPosition = encoder.Position;
                encoder.WriteUInt32(null, 0);
                encoder.WriteString(null, SecurityPolicy.Uri);
                encoder.WriteByteString(null, ComputeSha1Hash(ReceiverCertificate.RawData));
                encoder.WriteDateTime(null, DateTime.UtcNow);
                encoder.WriteUInt16(null, (ushort)encryptedKeyData.Length);

                for (int ii = 0; ii < encryptedKeyData.Length; ii++)
                {
                    encoder.WriteByte(null, encryptedKeyData[ii]);
                }

                for (int ii = 0; ii < encryptedPayload!.Length; ii++)
                {
                    encoder.WriteByte(null, encryptedPayload[ii]);
                }

                for (int ii = 0; ii < SecurityPolicy.SymmetricSignatureLength; ii++)
                {
                    encoder.WriteByte(null, 0);
                }

                byte[]? encodedSecret = encoder.CloseAndReturnBuffer();
                int extensionObjectLength = encodedSecret!.Length - lengthPosition - 4;
                encodedSecret[lengthPosition++] = (byte)(extensionObjectLength & 0xFF);
                encodedSecret[lengthPosition++] = (byte)((extensionObjectLength >> 8) & 0xFF);
                encodedSecret[lengthPosition++] = (byte)((extensionObjectLength >> 16) & 0xFF);
                encodedSecret[lengthPosition] = (byte)((extensionObjectLength >> 24) & 0xFF);

                int signatureStart = encodedSecret.Length - SecurityPolicy.SymmetricSignatureLength;
                if (SecurityPolicy.SymmetricSignatureLength > 0)
                {
                    using HMAC hmac = SecurityPolicy.CreateSignatureHmac(signingKey) ??
                        throw new ServiceResultException(
                            StatusCodes.BadSecurityChecksFailed,
                            "The security policy does not support symmetric signatures required for RSAEncryptedSecret creation.");
                    byte[] signature = hmac.ComputeHash(encodedSecret, 0, signatureStart);
                    Buffer.BlockCopy(
                        signature,
                        0,
                        encodedSecret,
                        signatureStart,
                        Math.Min(signature.Length, SecurityPolicy.SymmetricSignatureLength));
                }

                return encodedSecret;
            }
            finally
            {
                if (signingKey != null)
                {
                    ZeroMemory(signingKey);
                }

                if (encryptingKey != null)
                {
                    ZeroMemory(encryptingKey);
                }

                if (iv != null)
                {
                    ZeroMemory(iv);
                }

                if (keyData != null)
                {
                    ZeroMemory(keyData);
                }

                ZeroMemory(encryptedPayload);
            }
        }

        /// <summary>
        /// Tries to decrypt an RSAEncryptedSecret payload.
        /// </summary>
        /// <param name="encodedSecret">The encoded RSA encrypted secret.</param>
        /// <param name="expectedNonce">
        /// The expected nonce, or <see langword="null"/> to skip the nonce check.
        /// An empty array requires an empty nonce.
        /// </param>
        /// <param name="secret">
        /// The caller-owned plaintext buffer on success, or <see langword="null"/> on failure.
        /// The caller must clear the buffer after use.
        /// </param>
        /// <returns><see langword="true"/> if the payload was decrypted; otherwise, <see langword="false"/>.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public bool TryDecryptRsa(byte[] encodedSecret, byte[]? expectedNonce, out byte[]? secret)
        {
            secret = null;

            if (SecurityPolicy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None)
            {
                return false;
            }

            if (ReceiverCertificate == null || encodedSecret == null || encodedSecret.Length < 8)
            {
                return false;
            }

            using var decoder = new BinaryDecoder(encodedSecret, Context);
            NodeId typeId = decoder.ReadNodeId(null);

            if (typeId != DataTypeIds.RsaEncryptedSecret)
            {
                return false;
            }

            var encoding = (ExtensionObjectEncoding)decoder.ReadByte(null);
            if (encoding != ExtensionObjectEncoding.Binary)
            {
                throw new ServiceResultException(StatusCodes.BadDataEncodingUnsupported);
            }

            int endOfSecret = checked((int)decoder.ReadUInt32(null) + decoder.Position);
            if (endOfSecret > encodedSecret.Length || endOfSecret <= decoder.Position)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            string? encryptedSecretPolicyUri = decoder.ReadString(null);
            if (!string.Equals(encryptedSecretPolicyUri, SecurityPolicy.Uri, StringComparison.Ordinal))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    "Unexpected encrypted secret security policy: {0}",
                    encryptedSecretPolicyUri ?? "null");
            }

            ByteString certificateHash = decoder.ReadByteString(null);
            if (certificateHash.Length > 0)
            {
                byte[] actualCertificateHash = ComputeSha1Hash(ReceiverCertificate.RawData);
                if (!Utils.IsEqual(certificateHash.ToArray(), actualCertificateHash))
                {
                    throw new ServiceResultException(StatusCodes.BadCertificateInvalid);
                }
            }

            var signingTime = (DateTime)decoder.ReadDateTime(null);
            DateTime now = DateTime.UtcNow;
            // Accept tokens from the recent past to account for transit/processing delays while
            // only allowing a small future clock skew to prevent replay with future-dated tokens.
            if (signingTime < now - s_rsaEncryptedSecretMaxTokenAge ||
                signingTime > now + s_rsaEncryptedSecretMaxClockSkew)
            {
                throw new ServiceResultException(StatusCodes.BadInvalidTimestamp);
            }

            ushort keyDataLength = decoder.ReadUInt16(null);
            if (keyDataLength == 0 || decoder.Position + keyDataLength > endOfSecret)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            int keyDataStart = decoder.Position;
            _ = decoder.BaseStream.Seek(keyDataLength, SeekOrigin.Current);

            int signatureLength = SecurityPolicy.SymmetricSignatureLength;
            int signatureStart = endOfSecret - signatureLength;
            if (signatureStart <= decoder.Position)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            byte[]? keyData = null;
            byte[]? signingKey = null;
            byte[]? encryptingKey = null;
            byte[]? iv = null;
            byte[]? encryptedPayload = null;
            byte[]? payload = null;
            byte[]? decrypted = null;

            try
            {
                // A KeyData that fails RSA unpadding or does not hold the expected keys must
                // be indistinguishable from one whose keys fail the signature check
                // (OPC 10000-4 7.40.2.1): the receiver has to decrypt the KeyData before it
                // can verify the Signature (7.40.2.3), so any difference in the error or in
                // the steps run is a decryption oracle on the receiver key. Invalid KeyData
                // is therefore replaced with random keys, the signature is still computed,
                // and every such failure ends in the same Bad_SecurityChecksFailed.
                bool keyDataValid;
                try
                {
                    keyData = DecryptRsaRaw(new ArraySegment<byte>(encodedSecret, keyDataStart, keyDataLength));
                    keyDataValid = TryParseRsaKeyData(keyData, out signingKey, out encryptingKey, out iv);
                }
                catch (CryptographicException)
                {
                    keyDataValid = false;
                }

                if (!keyDataValid)
                {
                    ZeroMemory(signingKey);
                    ZeroMemory(encryptingKey);
                    ZeroMemory(iv);
                    signingKey = Nonce.CreateRandomNonceData(SecurityPolicy.DerivedSignatureKeyLength, false);
                    encryptingKey = Nonce.CreateRandomNonceData(SecurityPolicy.SymmetricEncryptionKeyLength, false);
                    iv = Nonce.CreateRandomNonceData(SecurityPolicy.InitializationVectorLength, false);
                }

                int notValid = keyDataValid ? 0 : 1;

                if (signatureLength > 0)
                {
                    using HMAC hmac = SecurityPolicy.CreateSignatureHmac(signingKey!) ??
                        throw new ServiceResultException(
                            StatusCodes.BadSecurityChecksFailed,
                            "The security policy does not support symmetric signatures required for RSAEncryptedSecret validation.");

                    byte[] expectedSignature = hmac.ComputeHash(encodedSecret, 0, signatureStart);
                    notValid |= expectedSignature.Length == signatureLength ? 0 : 1;

                    for (int ii = 0; ii < signatureLength; ii++)
                    {
                        byte expectedByte = ii < expectedSignature.Length ? expectedSignature[ii] : (byte)0;
                        notValid |= expectedByte ^ encodedSecret[signatureStart + ii];
                    }
                }

                if (notValid != 0)
                {
                    throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed);
                }

                int encryptedPayloadStart = decoder.Position;
                int encryptedPayloadLength = signatureStart - encryptedPayloadStart;
                encryptedPayload = new byte[encryptedPayloadLength];
                Buffer.BlockCopy(encodedSecret, encryptedPayloadStart, encryptedPayload, 0, encryptedPayloadLength);
                DecryptCbcWithoutPadding(
                    new ArraySegment<byte>(encryptedPayload, 0, encryptedPayload.Length),
                    encryptingKey!,
                    iv!);
                payload = encryptedPayload;

                using var payloadDecoder = new BinaryDecoder(payload, Context);

                ByteString actualNonce = payloadDecoder.ReadByteString(null);
                if (expectedNonce != null && !Utils.IsEqual(actualNonce.ToArray(), expectedNonce))
                {
                    throw new ServiceResultException(StatusCodes.BadNonceInvalid);
                }

                decrypted = payloadDecoder.ReadByteString(null).ToArray();
                int paddingStart = payloadDecoder.Position;
                if (payload.Length < paddingStart + sizeof(ushort))
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError);
                }

                int paddingCount = payload[^2] | (payload[^1] << 8);
                if (paddingCount != payload.Length - paddingStart - sizeof(ushort))
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError);
                }

                for (int ii = 0; ii < paddingCount; ii++)
                {
                    if (payload[paddingStart + ii] != (byte)(paddingCount & 0xFF))
                    {
                        throw new ServiceResultException(StatusCodes.BadDecodingError);
                    }
                }

                secret = decrypted;
                decrypted = null;
                return true;
            }
            finally
            {
                // never leave a secret that failed validation behind.
                ZeroMemory(decrypted);

                if (keyData != null)
                {
                    ZeroMemory(keyData);
                }

                ZeroMemory(signingKey);
                ZeroMemory(encryptingKey);
                ZeroMemory(iv);
                ZeroMemory(encryptedPayload);
                ZeroMemory(payload);
            }
        }

        /// <summary>
        /// Parses the decrypted KeyData of an RSAEncryptedSecret and checks the key sizes
        /// against the security policy.
        /// </summary>
        /// <returns><c>false</c> when the KeyData does not hold exactly the expected keys.</returns>
        private bool TryParseRsaKeyData(
            byte[] keyData,
            out byte[]? signingKey,
            out byte[]? encryptingKey,
            out byte[]? iv)
        {
            signingKey = null;
            encryptingKey = null;
            iv = null;

            try
            {
                using var keyDataDecoder = new BinaryDecoder(keyData, Context);
                signingKey = keyDataDecoder.ReadByteString(null).ToArray();
                encryptingKey = keyDataDecoder.ReadByteString(null).ToArray();
                iv = keyDataDecoder.ReadByteString(null).ToArray();
                return keyDataDecoder.Position == keyData.Length &&
                    signingKey.Length == SecurityPolicy.DerivedSignatureKeyLength &&
                    encryptingKey.Length == SecurityPolicy.SymmetricEncryptionKeyLength &&
                    iv.Length == SecurityPolicy.InitializationVectorLength;
            }
            catch (Exception ex) when (ex is
                ServiceResultException or
                IOException or
                ArgumentException or
                OverflowException)
            {
                return false;
            }
        }

        /// <summary>
        /// Tries to decrypt the encrypted secret and returns the plain secret.
        /// </summary>
        /// <param name="encryptedSecret">The encrypted secret bytes.</param>
        /// <param name="expectedNonce">The expected nonce, or null when the protocol does not check it.</param>
        /// <param name="secret">The decrypted secret when decryption succeeds.</param>
        /// <returns>
        /// <c>true</c> if decryption succeeds; otherwise <c>false</c>.
        /// Routes to RSA or ECC decryption based on the configured security policy.
        /// </returns>
        public bool TryDecrypt(byte[] encryptedSecret, byte[]? expectedNonce, out byte[]? secret)
        {
            secret = null;

            if (encryptedSecret == null)
            {
                return false;
            }

            try
            {
                if (SecurityPolicy.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None)
                {
                    return TryDecryptRsa(encryptedSecret, expectedNonce, out secret);
                }

                secret = Decrypt(
                    DateTime.UtcNow - s_eccEncryptedSecretMaxTokenAge,
                    expectedNonce,
                    encryptedSecret,
                    0,
                    encryptedSecret.Length,
                    Context.Telemetry);
                return true;
            }
            catch (Exception ex) when (ex is
                ServiceResultException or
                CryptographicException or
                IOException or
                FormatException or
                ArgumentException or
                OverflowException)
            {
                return false;
            }
        }

        /// <summary>
        /// Async variant of <see cref="TryDecrypt"/>. Awaits the sender certificate validation
        /// rather than blocking on it inside the cryptographic decode loop.
        /// </summary>
        /// <param name="encryptedSecret">The encoded encrypted secret.</param>
        /// <param name="expectedNonce">
        /// The expected nonce, or <see langword="null"/> to skip the nonce check.
        /// For an RSA encrypted secret, an empty array requires an empty nonce.
        /// </param>
        /// <param name="cancellationToken">The token used to cancel certificate validation.</param>
        /// <returns>
        /// The success flag and a caller-owned plaintext buffer on success.
        /// The caller must clear the buffer after use.
        /// </returns>
        public async ValueTask<(bool Success, byte[]? Secret)> TryDecryptAsync(
            byte[] encryptedSecret,
            byte[]? expectedNonce,
            CancellationToken cancellationToken = default)
        {
            if (encryptedSecret == null)
            {
                return (false, null);
            }

            try
            {
                if (SecurityPolicy.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None)
                {
                    bool ok = TryDecryptRsa(encryptedSecret, expectedNonce, out byte[]? rsaSecret);
                    return (ok, rsaSecret);
                }

                byte[] secret = await DecryptAsync(
                    DateTime.UtcNow - s_eccEncryptedSecretMaxTokenAge,
                    expectedNonce,
                    encryptedSecret,
                    0,
                    encryptedSecret.Length,
                    Context.Telemetry,
                    cancellationToken).ConfigureAwait(false);
                return (true, secret);
            }
            catch (Exception ex) when (ex is
                ServiceResultException or
                CryptographicException or
                IOException or
                FormatException or
                ArgumentException or
                OverflowException)
            {
                return (false, null);
            }
        }

        private static int GetPaddingCount(int blockSize, int secretLength, int dataLength)
        {
            dataLength += 2; // add padding size

            int paddingCount =
                dataLength % blockSize == 0
                ? 0
                : blockSize - (dataLength % blockSize);

            if (paddingCount + secretLength < blockSize)
            {
                paddingCount += blockSize;
            }

            return paddingCount;
        }

        private byte[] EncryptRsaRaw(byte[] plainText)
        {
            using RSA rsa = ReceiverCertificate.GetRSAPublicKey()
                ?? throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed, "No public key for certificate.");
            return TransformRsaBlocks(plainText, rsa, GetRsaEncryptionPadding(), encrypt: true);
        }

        private byte[] DecryptRsaRaw(ArraySegment<byte> cipherText)
        {
            using RSA rsa = ReceiverCertificate.GetRSAPrivateKey()
                ?? throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed, "No private key for certificate.");
            RSAEncryptionPadding padding = GetRsaEncryptionPadding();

            // The KeyData holds the signing key, the encrypting key and the IV, each as
            // a ByteString, so its encrypted size follows from the policy and the
            // receiver key alone. Rejecting any other length before a private-key
            // operation bounds the work a sender can force, and the length is public.
            int cipherTextBlockSize = rsa.KeySize / 8;
            int plainTextLength = (3 * sizeof(int)) +
                SecurityPolicy.DerivedSignatureKeyLength +
                SecurityPolicy.SymmetricEncryptionKeyLength +
                SecurityPolicy.InitializationVectorLength;
            int plainTextBlockSize = GetRsaPlainTextBlockSize(cipherTextBlockSize, padding);
            int expectedLength =
                (plainTextLength + plainTextBlockSize - 1) / plainTextBlockSize * cipherTextBlockSize;
            if (cipherText.Count != expectedLength)
            {
                throw new CryptographicException("Unexpected KeyData length.");
            }

            return TransformRsaBlocks(cipherText, rsa, padding, encrypt: false);
        }

        private static int GetRsaPlainTextBlockSize(int cipherTextBlockSize, RSAEncryptionPadding padding)
        {
            return padding.Mode switch
            {
                RSAEncryptionPaddingMode.Pkcs1 => cipherTextBlockSize - 11,
                RSAEncryptionPaddingMode.Oaep when padding.OaepHashAlgorithm == HashAlgorithmName.SHA1 => cipherTextBlockSize - 42,
                RSAEncryptionPaddingMode.Oaep when padding.OaepHashAlgorithm == HashAlgorithmName.SHA256 => cipherTextBlockSize - 66,
                _ => throw new NotSupportedException($"Unsupported RSA padding mode '{padding.Mode}'.")
            };
        }

        private RSAEncryptionPadding GetRsaEncryptionPadding()
        {
            return SecurityPolicy.AsymmetricEncryptionAlgorithm switch
            {
                AsymmetricEncryptionAlgorithm.RsaOaepSha1 => RSAEncryptionPadding.OaepSHA1,
                AsymmetricEncryptionAlgorithm.RsaPkcs15Sha1 => RSAEncryptionPadding.Pkcs1,
                _ => RSAEncryptionPadding.OaepSHA256
            };
        }

        internal static byte[] TransformRsaBlocks(
            ReadOnlySpan<byte> input,
            RSA rsa,
            RSAEncryptionPadding padding,
            bool encrypt)
        {
            int cipherTextBlockSize = rsa.KeySize / 8;
            int plainTextBlockSize = GetRsaPlainTextBlockSize(cipherTextBlockSize, padding);
            int inputBlockSize = encrypt ? plainTextBlockSize : cipherTextBlockSize;

            if (!encrypt && input.Length % cipherTextBlockSize != 0)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            using var output = new MemoryStream();
            CryptographicException? decryptFailure = null;

            try
            {
                for (int offset = 0; offset < input.Length; offset += inputBlockSize)
                {
                    int count = Math.Min(inputBlockSize, input.Length - offset);
                    byte[] transformed;
                    if (encrypt)
                    {
                        transformed = rsa.Encrypt(input.Slice(offset, count).ToArray(), padding);
                    }
                    else
                    {
                        try
                        {
                            transformed = rsa.Decrypt(input.Slice(offset, count).ToArray(), padding);
                        }
                        catch (CryptographicException ex)
                        {
                            // Keep decrypting the remaining blocks: stopping at the first block
                            // with bad padding would make the number of private-key operations
                            // (and so the response time) reveal the padding validity of the
                            // earlier blocks.
                            decryptFailure ??= ex;
                            continue;
                        }
                    }

                    if (decryptFailure == null)
                    {
                        output.Write(transformed, 0, transformed.Length);
                    }

                    CryptoUtils.ZeroMemory(transformed);
                }

                if (decryptFailure != null)
                {
                    throw new CryptographicException("RSA decryption failed.", decryptFailure);
                }

                return output.ToArray();
            }
            finally
            {
                Array.Clear(output.GetBuffer(), 0, (int)output.Length);
            }
        }

        private static void EncryptCbcWithoutPadding(ArraySegment<byte> payload, byte[] encryptingKey, byte[] iv)
        {
            byte[] data = payload.Array ?? throw new ArgumentNullException(nameof(payload));
            if (payload.Count % iv.Length != 0)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError);
            }

#pragma warning disable CA5401 // Symmetric encryption uses non-default initialization vector
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = encryptingKey;
            aes.IV = iv;
            using ICryptoTransform encryptor = aes.CreateEncryptor();
#pragma warning restore CA5401
            int bytesEncrypted = encryptor.TransformBlock(
                data,
                payload.Offset,
                payload.Count,
                data,
                payload.Offset);
            if (bytesEncrypted != payload.Count)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingError);
            }
        }

        /// <summary>
        /// Decrypts the payload without removing the encrypted-secret padding validated by the decoder.
        /// </summary>
        internal static ArraySegment<byte> DecryptSymmetricPayload(
            ArraySegment<byte> data,
            SecurityPolicyInfo policy,
            byte[] encryptingKey,
            byte[] iv)
        {
            return policy.SymmetricEncryptionAlgorithm is
                SymmetricEncryptionAlgorithm.Aes128Cbc or SymmetricEncryptionAlgorithm.Aes256Cbc
                ? DecryptCbcWithoutPadding(data, encryptingKey, iv)
                : CryptoUtils.SymmetricDecryptAndVerify(data, policy, encryptingKey, iv);
        }

        private static ArraySegment<byte> DecryptCbcWithoutPadding(
            ArraySegment<byte> cipherText,
            byte[] encryptingKey,
            byte[] iv)
        {
            byte[] data = cipherText.Array ?? throw new ArgumentNullException(nameof(cipherText));
            if (cipherText.Count % iv.Length != 0)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

#pragma warning disable CA5401 // Symmetric encryption uses non-default initialization vector
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            aes.Key = encryptingKey;
            aes.IV = iv;
            using ICryptoTransform decryptor = aes.CreateDecryptor();
#pragma warning restore CA5401
            int bytesDecrypted = decryptor.TransformBlock(
                data,
                cipherText.Offset,
                cipherText.Count,
                data,
                cipherText.Offset);
            if (bytesDecrypted != cipherText.Count)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            return new ArraySegment<byte>(data, 0, cipherText.Offset + cipherText.Count);
        }

        /// <summary>
        /// Verifies the header for an ECC encrypted message and returns the encrypted data.
        /// </summary>
        /// <param name="dataToDecrypt">The data to decrypt.</param>
        /// <param name="earliestTime">The earliest time allowed for the message signing time.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The encrypted data.</returns>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="ArgumentNullException"></exception>
        private async ValueTask<ArraySegment<byte>> VerifyHeaderForEccAsync(
            ArraySegment<byte> dataToDecrypt,
            DateTime earliestTime,
            ITelemetryContext telemetry,
            CancellationToken cancellationToken)
        {
            byte[] decryptArray = dataToDecrypt.Array ?? throw new ArgumentNullException(nameof(dataToDecrypt));

            using var decoder = new BinaryDecoder(
                decryptArray,
                dataToDecrypt.Offset,
                dataToDecrypt.Count,
                Context);
            NodeId typeId = decoder.ReadNodeId(null);

            if (typeId != DataTypeIds.EccEncryptedSecret)
            {
                throw new ServiceResultException(StatusCodes.BadDataTypeIdUnknown);
            }

            var encoding = (ExtensionObjectEncoding)decoder.ReadByte(null);

            if (encoding != ExtensionObjectEncoding.Binary)
            {
                throw new ServiceResultException(StatusCodes.BadDataEncodingUnsupported);
            }

            int length = (int)decoder.ReadUInt32(null) + decoder.Position;

            string? encryptedSecretPolicyUri = decoder.ReadString(null);
            if (!string.Equals(encryptedSecretPolicyUri, SecurityPolicy.Uri, StringComparison.Ordinal) ||
                SecurityPolicy.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None)
            {
                throw new ServiceResultException(StatusCodes.BadSecurityPolicyRejected);
            }

            // extract the send certificate and any chain.
            ByteString senderCertificate = decoder.ReadByteString(null);

            if (senderCertificate.Length == 0)
            {
                if (SenderCertificate == null)
                {
                    throw new ServiceResultException(StatusCodes.BadCertificateInvalid);
                }
            }
            else
            {
                using CertificateCollection senderCertificateChain = Utils.ParseCertificateChainBlob(
                    senderCertificate.ToArray(),
                    telemetry);

                // validate the sender before it replaces the expected sender
                // certificate (OPC 10000-6 6.8.3).
                if (Validator != null)
                {
                    CertificateValidationResult result = await Validator
                        .ValidateAsync(senderCertificateChain, ct: cancellationToken)
                        .ConfigureAwait(false);
                    result.ThrowIfInvalid();
                }
                else
                {
                    ThrowIfUnexpectedSenderCertificate(senderCertificateChain);
                }

                AdoptSenderCertificateChain(senderCertificateChain);
            }

            // extract the send certificate and any chain.
            var signingTime = (DateTime)decoder.ReadDateTime(null);

            if (signingTime < earliestTime)
            {
                throw new ServiceResultException(StatusCodes.BadInvalidTimestamp);
            }

            // extract the key data length.
            ushort headerLength = decoder.ReadUInt16(null);

            if (headerLength == 0 || headerLength > length)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            // read the key data.
            ByteString senderPublicKey = decoder.ReadByteString(null);
            ByteString receiverPublicKey = decoder.ReadByteString(null);

            if (headerLength != senderPublicKey.Length + receiverPublicKey.Length + 8)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "Unexpected key data length");
            }

            int startOfEncryption = decoder.Position;

            Nonce? senderNonceToReplace = null;
            try
            {
#pragma warning disable CA2000 // Ownership transfers to EncryptedSecret through ReplaceSenderNonce.
                senderNonceToReplace = Nonce.CreateResponderNonce(SecurityPolicy, senderPublicKey.ToArray());
#pragma warning restore CA2000
                ReplaceSenderNonce(senderNonceToReplace, owns: true);
                senderNonceToReplace = null;
            }
            finally
            {
                senderNonceToReplace?.Dispose();
            }

            if (!Utils.IsEqual(receiverPublicKey.ToArray(), ReceiverNonce?.Data))
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "Unexpected receiver nonce.");
            }

            // check the signature.
            int signatureLength = CryptoUtils.GetSignatureLength(SenderCertificate!);

            if (signatureLength >= length)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            byte[] signature = new byte[signatureLength];

            Buffer.BlockCopy(
                decryptArray,
                dataToDecrypt.Offset + dataToDecrypt.Count - signatureLength,
                signature,
                0,
                signatureLength);

            var dataToSign = new ArraySegment<byte>(
                decryptArray,
                dataToDecrypt.Offset,
                dataToDecrypt.Count - signatureLength);

            CryptoTrace.Begin($"EccEncryptedSecret Verify {SecurityPolicy.Uri}");
            CryptoTrace.Value("SenderNonce", senderPublicKey.Span);
            CryptoTrace.Value("ReceiverNonce", receiverPublicKey.Span);
            CryptoTrace.Value("SignedData", dataToSign);
            CryptoTrace.Value("Signature", signature);
            CryptoTrace.End();

            if (!CryptoUtils.Verify(dataToSign, signature, SenderCertificate!, SecurityPolicy.AsymmetricSignatureAlgorithm))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "Could not verify signature.");
            }

            // extract the encrypted data.
            return new ArraySegment<byte>(
                decryptArray,
                dataToDecrypt.Offset + startOfEncryption,
                dataToDecrypt.Count - startOfEncryption - signatureLength);
        }

        /// <summary>
        /// Verifies the header for an ECC encrypted message and returns the encrypted data.
        /// </summary>
        /// <param name="dataToDecrypt">The data to decrypt.</param>
        /// <param name="earliestTime">The earliest time allowed for the message signing time.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <returns>The encrypted data.</returns>
        /// <exception cref="ServiceResultException"></exception>
        /// <exception cref="ArgumentNullException"></exception>
        private ArraySegment<byte> VerifyHeaderForEcc(
            ArraySegment<byte> dataToDecrypt,
            DateTime earliestTime,
            ITelemetryContext telemetry)
        {
            byte[] decryptArray = dataToDecrypt.Array ?? throw new ArgumentNullException(nameof(dataToDecrypt));

            using var decoder = new BinaryDecoder(
                decryptArray,
                dataToDecrypt.Offset,
                dataToDecrypt.Count,
                Context);
            NodeId typeId = decoder.ReadNodeId(null);

            if (typeId != DataTypeIds.EccEncryptedSecret)
            {
                throw new ServiceResultException(StatusCodes.BadDataTypeIdUnknown);
            }

            var encoding = (ExtensionObjectEncoding)decoder.ReadByte(null);

            if (encoding != ExtensionObjectEncoding.Binary)
            {
                throw new ServiceResultException(StatusCodes.BadDataEncodingUnsupported);
            }

            int length = (int)decoder.ReadUInt32(null) + decoder.Position;

            string? encryptedSecretPolicyUri = decoder.ReadString(null);
            if (!string.Equals(encryptedSecretPolicyUri, SecurityPolicy.Uri, StringComparison.Ordinal) ||
                SecurityPolicy.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None)
            {
                throw new ServiceResultException(StatusCodes.BadSecurityPolicyRejected);
            }

            // extract the send certificate and any chain.
            ByteString senderCertificate = decoder.ReadByteString(null);

            if (senderCertificate.Length == 0)
            {
                if (SenderCertificate == null)
                {
                    throw new ServiceResultException(StatusCodes.BadCertificateInvalid);
                }
            }
            else
            {
                using CertificateCollection senderCertificateChain = Utils.ParseCertificateChainBlob(
                    senderCertificate.ToArray(),
                    telemetry);

                // validate the sender before it replaces the expected sender
                // certificate (OPC 10000-6 6.8.3).
                if (Validator != null)
                {
#pragma warning disable CA2025 // Do not pass 'IDisposable' instances into unawaited tasks
                    CertificateValidationResult result = Validator
                        .ValidateAsync(senderCertificateChain, default)
                        .GetAwaiter()
                        .GetResult();
#pragma warning restore CA2025 // Do not pass 'IDisposable' instances into unawaited tasks
                    result.ThrowIfInvalid();
                }
                else
                {
                    ThrowIfUnexpectedSenderCertificate(senderCertificateChain);
                }

                AdoptSenderCertificateChain(senderCertificateChain);
            }

            // extract the send certificate and any chain.
            var signingTime = (DateTime)decoder.ReadDateTime(null);

            if (signingTime < earliestTime)
            {
                throw new ServiceResultException(StatusCodes.BadInvalidTimestamp);
            }

            // extract the key data length.
            ushort headerLength = decoder.ReadUInt16(null);

            if (headerLength == 0 || headerLength > length)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            // read the key data.
            int senderNonceStart = decoder.Position;
            ByteString senderPublicKey = decoder.ReadByteString(null);
            int senderNonceEnd = decoder.Position;
            ByteString receiverPublicKey = decoder.ReadByteString(null);
            int receiverNonceEnd = decoder.Position;

            if (headerLength != senderPublicKey.Length + receiverPublicKey.Length + 8)
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "Unexpected key data length");
            }

            int startOfEncryption = decoder.Position;

            Nonce? senderNonceToReplace = null;
            try
            {
#pragma warning disable CA2000 // Ownership transfers to EncryptedSecret through ReplaceSenderNonce.
                senderNonceToReplace = Nonce.CreateResponderNonce(SecurityPolicy, senderPublicKey.ToArray());
#pragma warning restore CA2000
                ReplaceSenderNonce(senderNonceToReplace, owns: true);
                senderNonceToReplace = null;
            }
            finally
            {
                senderNonceToReplace?.Dispose();
            }

            if (!Utils.IsEqual(receiverPublicKey.ToArray(), ReceiverNonce?.Data))
            {
                throw new ServiceResultException(
                    StatusCodes.BadDecodingError,
                    "Unexpected receiver nonce.");
            }

            // check the signature.
            int signatureLength = CryptoUtils.GetSignatureLength(SenderCertificate!);

            if (signatureLength >= length)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError);
            }

            byte[] signature = new byte[signatureLength];

            Buffer.BlockCopy(
                decryptArray,
                dataToDecrypt.Offset + dataToDecrypt.Count - signatureLength,
                signature,
                0,
                signatureLength);

            var dataToSign = new ArraySegment<byte>(
                decryptArray,
                dataToDecrypt.Offset,
                dataToDecrypt.Count - signatureLength);

            CryptoTrace.Begin($"EccEncryptedSecret Verify {SecurityPolicy.Uri}");
            CryptoTrace.Value("SenderNonce", senderPublicKey.Span);
            CryptoTrace.Value("ReceiverNonce", receiverPublicKey.Span);
            CryptoTrace.Value("SignedData", dataToSign);
            CryptoTrace.Value("Signature", signature);
            CryptoTrace.End();

            if (!CryptoUtils.Verify(dataToSign, signature, SenderCertificate!, SecurityPolicy.AsymmetricSignatureAlgorithm))
            {
                throw new ServiceResultException(
                    StatusCodes.BadSecurityChecksFailed,
                    "Could not verify signature.");
            }

            // extract the encrypted data.
            return new ArraySegment<byte>(
                decryptArray,
                dataToDecrypt.Offset + startOfEncryption,
                dataToDecrypt.Count - startOfEncryption - signatureLength);
        }

        /// <summary>
        /// Decrypts the specified data using the ECC algorithm.
        /// </summary>
        /// <param name="earliestTime">The earliest time allowed for the message.</param>
        /// <param name="expectedNonce">The expected nonce, or null when the protocol does not check it.</param>
        /// <param name="data">The data to decrypt.</param>
        /// <param name="offset">The offset of the data to decrypt.</param>
        /// <param name="count">The number of bytes to decrypt.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The decrypted data.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public async ValueTask<byte[]> DecryptAsync(
            DateTime earliestTime,
            byte[]? expectedNonce,
            byte[] data,
            int offset,
            int count,
            ITelemetryContext telemetry,
            CancellationToken cancellationToken = default)
        {
            ArraySegment<byte> dataToDecrypt = await VerifyHeaderForEccAsync(
                new ArraySegment<byte>(data, offset, count),
                earliestTime,
                telemetry,
                cancellationToken).ConfigureAwait(false);

            return DecryptVerifiedEcc(dataToDecrypt, expectedNonce);
        }

        /// <summary>
        /// Decrypts the specified data using the ECC algorithm.
        /// </summary>
        /// <param name="earliestTime">The earliest time allowed for the message.</param>
        /// <param name="expectedNonce">The expected nonce, or null when the protocol does not check it.</param>
        /// <param name="data">The data to decrypt.</param>
        /// <param name="offset">The offset of the data to decrypt.</param>
        /// <param name="count">The number of bytes to decrypt.</param>
        /// <param name="telemetry">The telemetry context to use to create obvservability instruments</param>
        /// <returns>The decrypted data.</returns>
        /// <exception cref="ServiceResultException"></exception>
        public byte[] Decrypt(
            DateTime earliestTime,
            byte[]? expectedNonce,
            byte[] data,
            int offset,
            int count,
            ITelemetryContext telemetry)
        {
            ArraySegment<byte> dataToDecrypt = VerifyHeaderForEcc(
                new ArraySegment<byte>(data, offset, count),
                earliestTime,
                telemetry);

            return DecryptVerifiedEcc(dataToDecrypt, expectedNonce);
        }

        /// <summary>
        /// Decrypts a verified ECC payload, validates its nonce and padding, and clears temporary secret material.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private byte[] DecryptVerifiedEcc(ArraySegment<byte> dataToDecrypt, byte[]? expectedNonce)
        {
            if (ReceiverNonce == null || SenderNonce == null)
            {
                throw new ServiceResultException(StatusCodes.BadArgumentsMissing, "Receiver and sender nonces are required for ECC decryption.");
            }

            byte[]? encryptingKey = null;
            byte[]? iv = null;
            ByteString actualNonce = default;
            ByteString key = default;
            try
            {
                CryptoTrace.Begin($"EccEncryptedSecret Decrypt {SecurityPolicy.Uri}");
                CreateKeysForEcc(SecurityPolicy, ReceiverNonce, SenderNonce, true, out encryptingKey, out iv);
                CryptoTrace.Value("AdditionalData", dataToDecrypt.Array.AsSpan(0, dataToDecrypt.Offset));
                CryptoTrace.Value("EncryptedData", dataToDecrypt);
                ArraySegment<byte> plainText = m_decrypt(dataToDecrypt, SecurityPolicy, encryptingKey, iv);
                CryptoTrace.Value(
                    "PlainText",
                    plainText.AsSpan(dataToDecrypt.Offset, plainText.Count - dataToDecrypt.Offset));
                using var decoder = new BinaryDecoder(
                    plainText.GetArray(),
                    plainText.Offset + dataToDecrypt.Offset,
                    plainText.Count - dataToDecrypt.Offset,
                    Context);
                actualNonce = decoder.ReadByteString(null);

                if (expectedNonce != null && expectedNonce.Length > 0)
                {
                    int notvalid = expectedNonce.Length == actualNonce.Length ? 0 : 1;
                    for (int ii = 0; ii < expectedNonce.Length && ii < actualNonce.Length; ii++)
                    {
                        notvalid |= expectedNonce[ii] ^ actualNonce.Span[ii];
                    }

                    if (notvalid != 0)
                    {
                        throw new ServiceResultException(StatusCodes.BadNonceInvalid);
                    }
                }

                key = decoder.ReadByteString(null);
                byte paddingCount = decoder.ReadByte(null);

                int error = 0;
                for (int ii = 0; ii < paddingCount; ii++)
                {
                    byte padding = decoder.ReadByte(null);
                    error |= padding ^ paddingCount;
                }

                byte highByte = decoder.ReadByte(null);

                if (error != 0 || highByte != 0)
                {
                    throw new ServiceResultException(StatusCodes.BadDecodingError);
                }

                CryptoTrace.End();
                return key.ToArray();
            }
#if OPCUA_CRYPTOTRACE
            catch (Exception e)
            {
                CryptoTrace.Fail(e);
                throw;
            }
#endif
            finally
            {
                ZeroMemory(encryptingKey);
                ZeroMemory(iv);
                ClearDecodedBytes(actualNonce);
                ClearDecodedBytes(key);
                // Decryption can fail after overwriting the input, without
                // returning a plaintext segment. Clear the original payload.
                CryptoUtils.ZeroMemory(dataToDecrypt.AsSpan());
            }
        }

        /// <summary>
        /// Computes the SHA-1 hash required by the OPC UA RSAEncryptedSecret certificate hash field.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> is <c>null</c>.</exception>
        private static byte[] ComputeSha1Hash(byte[] data)
        {
            if (data == null)
            {
                throw new ArgumentNullException(nameof(data));
            }

#pragma warning disable CA5350 // Do Not Use Weak Cryptographic Algorithms
#if NET8_0_OR_GREATER
            return SHA1.HashData(data);
#else
            using var sha1 = SHA1.Create();
            return sha1.ComputeHash(data);
#endif
#pragma warning restore CA5350 // Do Not Use Weak Cryptographic Algorithms
        }

        /// <summary>
        /// Performs authenticated symmetric decryption using the derived key and initialization vector.
        /// </summary>
        private readonly Func<ArraySegment<byte>, SecurityPolicyInfo, byte[], byte[], ArraySegment<byte>> m_decrypt;

        /// <summary>
        /// Erases the exclusively owned backing array of a byte string allocated while decoding a secret.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        private static void ClearDecodedBytes(ByteString value)
        {
            if (value.IsEmpty)
            {
                return;
            }
            // BinaryDecoder allocates these byte strings; no caller owns or shares their backing arrays.
            if (!System.Runtime.InteropServices.MemoryMarshal.TryGetArray(value.Memory, out ArraySegment<byte> bytes))
            {
                throw new InvalidOperationException("Decoded secret bytes must have an owned array buffer.");
            }
            CryptoUtils.ZeroMemory(bytes.AsSpan());
        }

        private static void ZeroMemory(byte[]? buffer)
        {
            if (buffer == null)
            {
                return;
            }

            CryptoUtils.ZeroMemory(buffer);
        }
    }
}
