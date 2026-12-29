// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Manages the server side of a UA TCP channel.
    /// </summary>
    public partial class UaSCUaBinaryChannel
    {
        /// <summary>
        /// Returns the endpoint description selected by the client.
        /// </summary>
        /// <remarks>
        /// Deliberately lock-free. This publishes a single reference, so a
        /// volatile read and write give the same visibility the gate did, and
        /// taking the gate here made every gate-holding caller that reads the
        /// property a re-entrant one — <c>ConnectAsync</c> reads it four times
        /// while holding it.
        /// </remarks>
        public EndpointDescription? EndpointDescription
        {
            get => Volatile.Read(ref m_selectedEndpoint);
            protected set => Volatile.Write(ref m_selectedEndpoint, value);
        }

        /// <summary>
        /// The certificate for the server.
        /// </summary>
        internal Certificate? ServerCertificate { get; private set; }

        /// <summary>
        /// The server certificate chain.
        /// </summary>
        protected CertificateCollection? ServerCertificateChain { get; set; }

        /// <summary>
        /// The security mode used with the channel.
        /// </summary>
        protected MessageSecurityMode SecurityMode { get; private set; }

        /// <summary>
        /// The security policy used with the channel.
        /// </summary>
        protected string SecurityPolicyUri
        {
            get => SecurityPolicy?.Uri ?? string.Empty;
            private set => SecurityPolicy = SecurityPolicyRegistry.GetInfo(value);
        }

        /// <summary>
        /// The security policy used with the channel.
        /// </summary>
        protected SecurityPolicyInfo? SecurityPolicy { get; private set; }

        /// <summary>
        /// Whether the channel is restricted to discovery operations.
        /// </summary>
        protected bool DiscoveryOnly { get; private set; }

        /// <summary>
        /// The certificate for the client.
        /// </summary>
        internal Certificate? ClientCertificate { get; set; }

        /// <summary>
        /// The DER encoding of <see cref="ClientCertificate"/>, copied once per certificate.
        /// </summary>
        /// <remarks>
        /// Certificate.RawData returns a new copy on every access; the listener needs the
        /// bytes for every request it dispatches. The array never leaves the stack:
        /// <see cref="SecureChannelContext"/> exposes it as a read-only ByteString view.
        /// </remarks>
        internal byte[]? ClientCertificateRawData => GetCachedRawData(ClientCertificate, ref m_clientCertificateRawData);

        /// <summary>
        /// The DER encoding of <see cref="ServerCertificate"/>, copied once per certificate.
        /// </summary>
        internal byte[]? ServerCertificateRawData => GetCachedRawData(ServerCertificate, ref m_serverCertificateRawData);

        /// <summary>
        /// The client certificate chain.
        /// </summary>
        internal CertificateCollection? ClientCertificateChain { get; set; }

        /// <summary>
        /// The security policy the channel negotiated, for the paths that
        /// cannot proceed without one.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The registry the channel was built against does not carry the
        /// negotiated policy.
        /// </exception>
        private SecurityPolicyInfo NegotiatedSecurityPolicy
            => SecurityPolicy ??
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    "Unsupported security policy.");

        /// <summary>
        /// Checks that the connection can carry the OpenSecureChannel messages
        /// of the SecurityPolicy of the channel: a post-quantum policy needs a
        /// connection negotiated with Hello2 and Acknowledge2, and the chunk
        /// size for the OpenSecureChannel messages is at least the
        /// MinimumChunkSize of the policy (OPC 10000-6, SecurityPolicy,
        /// Hello Message and Hello2 Message).
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The connection does not meet the requirements of the SecurityPolicy.
        /// </exception>
        protected void ValidateMinimumChunkSize()
        {
            SecurityPolicyInfo? securityPolicy = SecurityPolicy;
            if (securityPolicy == null || SecurityMode == MessageSecurityMode.None)
            {
                return;
            }

            if (securityPolicy.IsPqc && !UsesHello2)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    "The security policy {0} requires a connection negotiated with a Hello2 message.",
                    securityPolicy.Name);
            }

            int minimumChunkSize = securityPolicy.MinimumChunkSize;
            if (AsymmetricSendBufferSize < minimumChunkSize ||
                AsymmetricReceiveBufferSize < minimumChunkSize)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    "The chunk sizes of the connection for OpenSecureChannel messages (send {0}, " +
                    "receive {1} bytes) are below the minimum chunk size of the security policy {2} ({3} bytes).",
                    AsymmetricSendBufferSize,
                    AsymmetricReceiveBufferSize,
                    securityPolicy.Name,
                    minimumChunkSize);
            }
        }

        /// <summary>
        /// Returns the largest MinimumChunkSize of the SecurityPolicies of the
        /// endpoints the channel serves, which is the smallest chunk size for
        /// OpenSecureChannel messages the server has to be able to accept.
        /// </summary>
        protected int GetEndpointMinimumChunkSize()
        {
            int minimumChunkSize = TcpMessageLimits.MinBufferSize;
            if (m_endpoints != null)
            {
                foreach (EndpointDescription endpoint in m_endpoints)
                {
                    if (string.IsNullOrEmpty(endpoint.SecurityPolicyUri))
                    {
                        continue;
                    }
                    SecurityPolicyInfo? policy = SecurityPolicyRegistry.GetInfo(endpoint.SecurityPolicyUri!);
                    if (policy != null && policy.MinimumChunkSize > minimumChunkSize)
                    {
                        minimumChunkSize = policy.MinimumChunkSize;
                    }
                }
            }
            return Math.Min(minimumChunkSize, TcpMessageLimits.MaxBufferSize);
        }

        private bool UsesKeyAgreement => SecurityPolicy?.EphemeralKeyAlgorithm is
            CertificateKeyAlgorithm.RSADH or
            CertificateKeyAlgorithm.NistP256 or
            CertificateKeyAlgorithm.NistP384 or
            CertificateKeyAlgorithm.BrainpoolP256r1 or
            CertificateKeyAlgorithm.BrainpoolP384r1 or
            CertificateKeyAlgorithm.Curve25519 or
            CertificateKeyAlgorithm.Curve448 or
            CertificateKeyAlgorithm.MLKem;

        /// <summary>
        /// Builds a new owned collection holding the entry's certificate
        /// followed by its issuer chain (<c>[leaf, ...issuers]</c>) for wire
        /// transmission. The caller owns and must dispose the result.
        /// </summary>
        private static CertificateCollection BuildServerCertificateChain(CertificateEntry entry)
        {
            var chain = new CertificateCollection { entry.Certificate };
            foreach (Certificate issuer in entry.IssuerChain)
            {
                chain.Add(issuer);
            }
            return chain;
        }

        /// <summary>
        /// Returns the thumbprint as a uppercase string.
        /// </summary>
        protected static string GetThumbprintString(ByteString thumbprint)
        {
            var builder = new StringBuilder(thumbprint.Length * 2);

            for (int ii = 0; ii < thumbprint.Length; ii++)
            {
                builder.AppendFormat(CultureInfo.InvariantCulture, "{0:X2}", thumbprint[ii]);
            }

            return builder.ToString();
        }

        /// <summary>
        /// Returns the thumbprint as a uppercase string.
        /// </summary>
        protected static byte[]? GetThumbprintBytes(string? thumbprint)
        {
            if (thumbprint == null)
            {
                return null;
            }

            byte[] bytes = new byte[thumbprint.Length / 2];

            for (int ii = 0; ii < thumbprint.Length - 1; ii += 2)
            {
                bytes[ii / 2] = Convert.ToByte(thumbprint.Substring(ii, 2), 16);
            }

            return bytes;
        }

        /// <summary>
        /// Compares two certificates.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected static void CompareCertificates(
            Certificate? expected,
            Certificate? actual,
            bool allowNull)
        {
            bool equal = true;

            if (expected == null)
            {
                equal = actual == null;

                // accept everything if no expected certificate and nulls are allowed.
                if (allowNull)
                {
                    equal = true;
                }
            }
            else if (actual == null)
            {
                equal = allowNull;
            }
            else if (!Utils.IsEqual(expected.RawData, actual.RawData))
            {
                equal = false;
            }

            if (!equal)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadCertificateInvalid,
                    "Certificate mismatch. Expecting '{0}'/{1},. Received '{2}'/{3}.",
                    expected != null ? expected.Subject : "(null)",
                    expected != null ? expected.Thumbprint : "(null)",
                    actual != null ? actual.Subject : "(null)",
                    actual != null ? actual.Thumbprint : "(null)");
            }
        }

        /// <summary>
        /// Creates the local nonce.
        /// </summary>
        /// <param name="certificate">The local certificate.</param>
        /// <param name="responder">
        /// <see langword="true"/> when the nonce answers the remote nonce that
        /// was already accepted by <see cref="ValidateNonce"/>, which is the
        /// ServerNonce of an OpenSecureChannel response. A policy that uses a
        /// key encapsulation mechanism needs the remote EphemeralKey to create it.
        /// </param>
        protected byte[]? CreateNonce(Certificate? certificate, bool responder = false)
        {
            SecurityPolicyInfo? securityPolicy = SecurityPolicy;
            if (securityPolicy == null)
            {
                return null;
            }

            if (securityPolicy.UsesKeyEncapsulation)
            {
                return CreateLocalNonce(securityPolicy, responder);
            }

            switch (securityPolicy.CertificateKeyFamily)
            {
                case CertificateKeyFamily.RSA:
                    if (securityPolicy.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.RSADH)
                    {
                        return CreateLocalNonce(securityPolicy);
                    }
                    // Basic128Rsa15 is the only RSA based security policy that allows nonces
                    // with a length less than 32 bytes for compatibility reasons.
                    bool enforceMinimumLength = !securityPolicy.Uri.Equals(
                        SecurityPolicies.Basic128Rsa15,
                        StringComparison.Ordinal);
                    return Nonce.CreateRandomNonceData(
                        securityPolicy.SecureChannelNonceLength,
                        enforceMinimumLength);
                case CertificateKeyFamily.ECC:
                    return CreateLocalNonce(securityPolicy);
                default:
                    return null;
            }
        }

        /// <summary>
        /// Validates the nonce.
        /// </summary>
        /// <param name="certificate">The remote certificate.</param>
        /// <param name="nonce">The nonce received from the peer.</param>
        /// <param name="responder">
        /// <see langword="true"/> when the nonce is the answer to the local
        /// nonce, which is the ServerNonce of an OpenSecureChannel response.
        /// </param>
        protected bool ValidateNonce(Certificate? certificate, byte[] nonce, bool responder = false)
        {
            // no nonce needed for no security.
            if (SecurityMode == MessageSecurityMode.None)
            {
                return true;
            }

            SecurityPolicyInfo? securityPolicy = SecurityPolicy;
            if (securityPolicy == null)
            {
                return false;
            }

            // check the length.
            int expectedLength = responder
                ? securityPolicy.ResponderNonceLength
                : securityPolicy.SecureChannelNonceLength;

            if (nonce == null || nonce.Length != expectedLength)
            {
                return false;
            }

            if (securityPolicy.UsesKeyEncapsulation)
            {
                // The checks on the EphemeralKey or the ciphertext reject a bad
                // value by throwing, as for the other key-agreement policies.
                try
                {
                    CreateRemoteNonce(securityPolicy, nonce, responder);
                    return true;
                }
                catch (ArgumentException e)
                {
                    m_logger.UaSCChannelNonceRejected(e);
                    return false;
                }
            }

            // A nonce the peer chose is data, not a programming error: the
            // key-agreement checks inside CreateNonce reject an out-of-range
            // Diffie-Hellman value or an off-curve point by throwing, and this
            // method's contract is to answer false so the caller can report
            // BadNonceInvalid rather than a generic internal error.
            try
            {
                switch (securityPolicy.CertificateKeyFamily)
                {
                    case CertificateKeyFamily.RSA:
                        if (securityPolicy.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.RSADH)
                        {
                            CreateRemoteNonce(securityPolicy, nonce);
                            return true;
                        }

                        // try to catch programming errors by rejecting nonces with all zeros.
                        for (int ii = 0; ii < nonce.Length; ii++)
                        {
                            if (nonce[ii] != 0)
                            {
                                return true;
                            }
                        }
                        break;
                    case CertificateKeyFamily.ECC:
                        CreateRemoteNonce(securityPolicy, nonce);
                        return true;
                }
            }
            catch (ArgumentException e)
            {
                m_logger.UaSCChannelNonceRejected(e);
            }

            return false;
        }

        /// <summary>
        /// Replaces the ephemeral key-agreement nonces with the objects owned by the reconnect token.
        /// </summary>
        /// <exception cref="ObjectDisposedException"></exception>
        protected void ReplaceNonces(ChannelToken token)
        {
            if (!UsesKeyAgreement)
            {
                return;
            }

            (Nonce localNonce, Nonce remoteNonce) = token.TakeNonces();
            lock (m_nonceLock)
            {
                if (m_noncesDisposed)
                {
                    localNonce.Dispose();
                    remoteNonce.Dispose();
                    throw new ObjectDisposedException(nameof(UaSCUaBinaryChannel));
                }
                m_localNonce?.Dispose();
                m_remoteNonce?.Dispose();
                m_localNonce = localNonce;
                m_remoteNonce = remoteNonce;
            }
        }

        /// <summary>
        /// Moves key-agreement ownership out of a temporary channel before it is retired.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private protected void TransferNonces(ChannelToken token)
        {
            if (!UsesKeyAgreement)
            {
                return;
            }

            lock (m_nonceLock)
            {
                if (m_localNonce == null || m_remoteNonce == null)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadNonceInvalid,
                        "The reconnecting channel does not own both key-agreement nonces.");
                }
                token.SetNonces(m_localNonce, m_remoteNonce);
                m_localNonce = null;
                m_remoteNonce = null;
            }
        }

        private byte[]? CreateLocalNonce(SecurityPolicyInfo securityPolicy, bool responder = false)
        {
            lock (m_nonceLock)
            {
                if (m_noncesDisposed)
                {
                    throw new ObjectDisposedException(nameof(UaSCUaBinaryChannel));
                }
                Nonce localNonce = responder
                    ? Nonce.CreateResponderNonce(securityPolicy, m_remoteNonce)
                    : Nonce.CreateNonce(securityPolicy);
                m_localNonce?.Dispose();
                m_localNonce = localNonce;
                return localNonce.Data;
            }
        }

        private static Nonce ParseRemoteNonce(SecurityPolicyInfo securityPolicy, byte[] data, bool responder)
        {
            if (responder)
            {
                return Nonce.CreateResponderNonce(securityPolicy, data);
            }

            return Nonce.CreateNonce(securityPolicy, data);
        }

        private void CreateRemoteNonce(SecurityPolicyInfo securityPolicy, byte[] data, bool responder = false)
        {
            lock (m_nonceLock)
            {
                if (m_noncesDisposed)
                {
                    throw new ObjectDisposedException(nameof(UaSCUaBinaryChannel));
                }
                Nonce remoteNonce = ParseRemoteNonce(securityPolicy, data, responder);
                m_remoteNonce?.Dispose();
                m_remoteNonce = remoteNonce;
            }
        }

        /// <summary>
        /// Returns the plain text block size for key in the specified certificate.
        /// </summary>
        protected int GetPlainTextBlockSize(Certificate? receiverCertificate)
        {
            SecurityPolicyInfo? securityPolicy = SecurityPolicy;
            if (securityPolicy == null)
            {
                return 1;
            }

            if (securityPolicy.AsymmetricSignatureAlgorithm == AsymmetricSignatureAlgorithm.None ||
                securityPolicy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None)
            {
                return 1;
            }

            switch (securityPolicy.AsymmetricEncryptionAlgorithm)
            {
                case AsymmetricEncryptionAlgorithm.RsaOaepSha1:
                    return RsaUtils.GetPlainTextBlockSize(
                        receiverCertificate!,
                        RsaUtils.Padding.OaepSHA1);
                case AsymmetricEncryptionAlgorithm.RsaOaepSha256:
                    return RsaUtils.GetPlainTextBlockSize(
                        receiverCertificate!,
                        RsaUtils.Padding.OaepSHA256);
                case AsymmetricEncryptionAlgorithm.RsaPkcs15Sha1:
                    return RsaUtils.GetPlainTextBlockSize(
                        receiverCertificate!,
                        RsaUtils.Padding.Pkcs1);
                default:
                    return 1;
            }
        }

        /// <summary>
        /// Returns the cipher text block size for key in the specified certificate.
        /// </summary>
        protected int GetCipherTextBlockSize(Certificate? receiverCertificate)
        {
            SecurityPolicyInfo? securityPolicy = SecurityPolicy;
            if (securityPolicy == null)
            {
                return 1;
            }

            if (securityPolicy.AsymmetricSignatureAlgorithm == AsymmetricSignatureAlgorithm.None ||
                securityPolicy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None)
            {
                return 1;
            }

            switch (securityPolicy.AsymmetricEncryptionAlgorithm)
            {
                case AsymmetricEncryptionAlgorithm.RsaOaepSha1:
                case AsymmetricEncryptionAlgorithm.RsaOaepSha256:
                case AsymmetricEncryptionAlgorithm.RsaPkcs15Sha1:
                    return RsaUtils.GetCipherTextBlockSize(receiverCertificate!);
                default:
                    return 1;
            }
        }

        /// <summary>
        /// Calculates the size of the asymmetric security header.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected int GetAsymmetricHeaderSize(
            string securityPolicyUri,
            Certificate? senderCertificate)
        {
            int headerSize = 0;

            headerSize += TcpMessageLimits.BaseHeaderSize;
            headerSize += TcpMessageLimits.StringLengthSize;

            if (securityPolicyUri != null)
            {
                headerSize += Encoding.UTF8.GetByteCount(securityPolicyUri);
            }

            headerSize += TcpMessageLimits.StringLengthSize;
            headerSize += TcpMessageLimits.StringLengthSize;

            if (SecurityMode != MessageSecurityMode.None)
            {
                headerSize += senderCertificate?.RawData.Length ?? 0;
                headerSize += TcpMessageLimits.CertificateThumbprintSize;
            }

            if (headerSize >=
                AsymmetricSendBufferSize -
                TcpMessageLimits.SequenceHeaderSize -
                GetAsymmetricSignatureSize(senderCertificate) -
                1)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInternalError,
                    "AsymmetricSecurityHeader is {0} bytes which is too large for the send buffer size of {1} bytes.",
                    headerSize,
                    AsymmetricSendBufferSize);
            }

            return headerSize;
        }

        /// <summary>
        /// Get asymmetric header size
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected int GetAsymmetricHeaderSize(
            string securityPolicyUri,
            Certificate? senderCertificate,
            int senderCertificateSize)
        {
            int headerSize = 0;

            headerSize += TcpMessageLimits.BaseHeaderSize;
            headerSize += TcpMessageLimits.StringLengthSize;

            if (securityPolicyUri != null)
            {
                headerSize += Encoding.UTF8.GetByteCount(securityPolicyUri);
            }

            headerSize += TcpMessageLimits.StringLengthSize;
            headerSize += TcpMessageLimits.StringLengthSize;

            if (SecurityMode != MessageSecurityMode.None)
            {
                headerSize += senderCertificateSize;
                headerSize += TcpMessageLimits.CertificateThumbprintSize;
            }

            if (headerSize >=
                AsymmetricSendBufferSize -
                TcpMessageLimits.SequenceHeaderSize -
                GetAsymmetricSignatureSize(senderCertificate) -
                1)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInternalError,
                    "AsymmetricSecurityHeader is {0} bytes which is too large for the send buffer size of {1} bytes.",
                    headerSize,
                    AsymmetricSendBufferSize);
            }

            return headerSize;
        }

        /// <summary>
        /// Calculates the size of the footer with an asymmetric signature.
        /// </summary>
        protected int GetAsymmetricSignatureSize(Certificate? senderCertificate)
        {
            SecurityPolicyInfo? securityPolicy = SecurityPolicy;
            if (securityPolicy == null)
            {
                return 0;
            }

            switch (securityPolicy.AsymmetricSignatureAlgorithm)
            {
                case AsymmetricSignatureAlgorithm.RsaPkcs15Sha1:
                case AsymmetricSignatureAlgorithm.RsaPkcs15Sha256:
                case AsymmetricSignatureAlgorithm.RsaPssSha256:
                    return RsaUtils.GetSignatureLength(senderCertificate!);
                case AsymmetricSignatureAlgorithm.EcdsaSha256:
                case AsymmetricSignatureAlgorithm.EcdsaSha384:
                case AsymmetricSignatureAlgorithm.EcdsaPure25519:
                case AsymmetricSignatureAlgorithm.EcdsaPure448:
                case AsymmetricSignatureAlgorithm.MLDsa65:
                    return CryptoUtils.GetSignatureLength(senderCertificate!);
                default:
                    return 0;
            }
        }

        /// <summary>
        /// Writes the asymmetric security header to the buffer.
        /// </summary>
        protected void WriteAsymmetricMessageHeader(
            BinaryEncoder encoder,
            uint messageType,
            uint secureChannelId,
            string securityPolicyUri,
            Certificate? senderCertificate,
            Certificate? receiverCertificate)
        {
            WriteAsymmetricMessageHeader(
                encoder,
                messageType,
                secureChannelId,
                securityPolicyUri,
                senderCertificate,
                null,
                receiverCertificate,
                out _);
        }

        /// <summary>
        /// Writes the asymmetric security header to the buffer.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected void WriteAsymmetricMessageHeader(
            BinaryEncoder encoder,
            uint messageType,
            uint secureChannelId,
            string securityPolicyUri,
            Certificate? senderCertificate,
            CertificateCollection? senderCertificateChain,
            Certificate? receiverCertificate,
            out int senderCertificateSize)
        {
            WriteAsymmetricMessageHeader(
                encoder,
                messageType,
                secureChannelId,
                securityPolicyUri,
                senderCertificate,
                senderCertificateChain,
                receiverCertificate,
                TcpMessageLimits.MinBodySize,
                out senderCertificateSize);
        }

        /// <summary>
        /// Writes the asymmetric security header to the buffer, appending as
        /// much of the sender certificate chain as fits into a single chunk next
        /// to a message body of the specified size.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void WriteAsymmetricMessageHeader(
            BinaryEncoder encoder,
            uint messageType,
            uint secureChannelId,
            string securityPolicyUri,
            Certificate? senderCertificate,
            CertificateCollection? senderCertificateChain,
            Certificate? receiverCertificate,
            int messageBodySize,
            out int senderCertificateSize)
        {
            int start = encoder.Position;
            senderCertificateSize = 0;

            encoder.WriteUInt32(null, messageType);
            encoder.WriteUInt32(null, 0);
            encoder.WriteUInt32(null, secureChannelId);
            encoder.WriteString(null, securityPolicyUri);

            if (SecurityMode != MessageSecurityMode.None)
            {
                if (senderCertificateChain != null && senderCertificateChain.Count > 0)
                {
                    Certificate currentCertificate = senderCertificateChain[0];
                    int maxSenderCertificateSize = GetMaxSenderCertificateSize(
                        currentCertificate,
                        securityPolicyUri,
                        receiverCertificate,
                        messageBodySize);
                    var senderCertificateList = new List<byte>(currentCertificate.RawData);
                    senderCertificateSize = currentCertificate.RawData.Length;

                    for (int i = 1; i < senderCertificateChain.Count; i++)
                    {
                        currentCertificate = senderCertificateChain[i];
                        senderCertificateSize += currentCertificate.RawData.Length;

                        if (senderCertificateSize <= maxSenderCertificateSize)
                        {
                            senderCertificateList.AddRange(currentCertificate.RawData);
                        }
                        else
                        {
                            senderCertificateSize -= currentCertificate.RawData.Length;
                            break;
                        }
                    }

                    encoder.WriteByteString(null, senderCertificateList.ToByteString());
                }
                else
                {
                    encoder.WriteByteString(null, senderCertificate?.RawData.ToByteString() ?? default);
                }

                encoder.WriteByteString(null, GetThumbprintBytes(receiverCertificate?.Thumbprint));
            }
            else
            {
                encoder.WriteByteString(null, (byte[]?)null);
                encoder.WriteByteString(null, (byte[]?)null);
            }

            if (encoder.Position - start > AsymmetricSendBufferSize)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadInternalError,
                    "AsymmetricSecurityHeader is {0} bytes which is too large for the send buffer size of {1} bytes.",
                    encoder.Position - start,
                    AsymmetricSendBufferSize);
            }
        }

        /// <summary>
        /// Returns the space the sender certificate chain may take in an
        /// OpenSecureChannel chunk this channel sends.
        /// </summary>
        /// <remarks>
        /// OPC 10000-6 §6.7.2.3 derives MaxSenderCertificateSize from the
        /// MessageChunkSize minus the fixed security header, sequence header,
        /// padding and signature. An OpenSecureChannel message is always a
        /// single final chunk (§6.7.2.2), so the space the encrypted body takes
        /// is reserved as well.
        /// </remarks>
        private int GetMaxSenderCertificateSize(
            Certificate senderCertificate,
            string securityPolicyUri,
            Certificate? receiverCertificate,
            int messageBodySize)
        {
            int occupiedSize =
                TcpMessageLimits.BaseHeaderSize //base header size
                + TcpMessageLimits.StringLengthSize; //security policy uri length

            if (securityPolicyUri != null)
            {
                occupiedSize += Encoding.UTF8.GetByteCount(securityPolicyUri); //security policy uri size
            }

            occupiedSize += TcpMessageLimits.StringLengthSize; //SenderCertificateLength
            occupiedSize += TcpMessageLimits.StringLengthSize; //ReceiverCertificateThumbprintLength

            occupiedSize += TcpMessageLimits.CertificateThumbprintSize; //ReceiverCertificateThumbprint

            // sequence header, body, padding and signature, as encrypted.
            int plainTextSize =
                TcpMessageLimits.SequenceHeaderSize +
                Math.Max(messageBodySize, TcpMessageLimits.MinBodySize) +
                GetAsymmetricPaddingOverhead(receiverCertificate) +
                GetAsymmetricSignatureSize(senderCertificate);
            int plainTextBlockSize = GetPlainTextBlockSize(receiverCertificate);
            int cipherTextBlockSize = GetCipherTextBlockSize(receiverCertificate);
            occupiedSize +=
                (plainTextSize + plainTextBlockSize - 1) / plainTextBlockSize * cipherTextBlockSize;

            return AsymmetricSendBufferSize - occupiedSize;
        }

        /// <summary>
        /// Returns the largest sender certificate chain accepted in an
        /// OpenSecureChannel chunk this channel receives.
        /// </summary>
        /// <remarks>
        /// OPC 10000-6 §6.7.2.3: the chain may fill the chunk up to
        /// MaxSenderCertificateSize, which is derived from the MessageChunkSize.
        /// The padding and the signature are not known before the header is
        /// parsed, so only the fixed part of the formula is subtracted; the
        /// chain has to lie within the received chunk in any case.
        /// </remarks>
        private int GetMaxReceivedSenderCertificateSize(string securityPolicyUri)
        {
            int occupiedSize =
                TcpMessageLimits.BaseHeaderSize +
                TcpMessageLimits.StringLengthSize +
                Encoding.UTF8.GetByteCount(securityPolicyUri) +
                TcpMessageLimits.StringLengthSize +
                TcpMessageLimits.StringLengthSize +
                TcpMessageLimits.CertificateThumbprintSize +
                TcpMessageLimits.SequenceHeaderSize +
                1 + // PaddingSize
                1; // ExtraPaddingSize

            return Math.Max(
                TcpMessageLimits.MaxCertificateSize,
                AsymmetricReceiveBufferSize - occupiedSize);
        }

        /// <summary>
        /// Returns the number of padding size bytes (PaddingSize and, for keys
        /// larger than 2048 bits, ExtraPaddingSize) an asymmetrically encrypted
        /// chunk carries for the receiver certificate.
        /// </summary>
        private int GetAsymmetricPaddingOverhead(Certificate? receiverCertificate)
        {
            if (SecurityMode == MessageSecurityMode.None ||
                receiverCertificate == null ||
                SecurityPolicy is not { EphemeralKeyAlgorithm: CertificateKeyAlgorithm.None })
            {
                return 0;
            }

            using (System.Security.Cryptography.RSA? rsa = receiverCertificate.GetRSAPublicKey())
            {
                if (rsa == null)
                {
                    return 0;
                }
            }

            return X509Utils.GetRSAPublicKeySize(receiverCertificate) <=
                TcpMessageLimits.KeySizeExtraPadding
                ? 1
                : 2;
        }

        /// <summary>
        /// Sends a OpenSecureChannel request.
        /// </summary>
        /// <param name="messageType">The UA TCP message type (for example, Open or OpenFinal).</param>
        /// <param name="requestId">The request identifier used in the sequence header.</param>
        /// <param name="senderCertificate">The certificate used to sign the asymmetric message.</param>
        /// <param name="senderCertificateChain">The optional sender certificate chain to include in the message header.</param>
        /// <param name="receiverCertificate">The receiver certificate used for asymmetric encryption.</param>
        /// <param name="messageBody">The encoded message body to send.</param>
        /// <param name="oscRequestSignature">The signature from the OpenSecureChannel request.</param>
        /// <param name="signature">Returns the signature generated for the message being written.</param>
        /// <exception cref="InvalidDataException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <remarks>
        /// Not part of the surface a channel outside this assembly can use:
        /// <see cref="WriteAsymmetricMessageAsync"/> is, and it does not occupy a
        /// thread while a private key served over a network signs the message.
        /// This remains only for the fault and reconnect paths inside this
        /// assembly, which are reached from call sites that cannot await.
        /// </remarks>
        private protected BufferCollection WriteAsymmetricMessage(
            uint messageType,
            uint requestId,
            Certificate? senderCertificate,
            CertificateCollection? senderCertificateChain,
            Certificate? receiverCertificate,
            ArraySegment<byte> messageBody,
            byte[]? oscRequestSignature,
            out byte[] signature)
        {
            signature = null!;

            bool success = false;
            var chunksToSend = new BufferCollection();

            byte[] buffer = BufferManager.TakeBuffer(AsymmetricSendBufferSize, "WriteAsymmetricMessage");
            BinaryEncoder? encoder = null;

            try
            {
                encoder = new BinaryEncoder(buffer, 0, AsymmetricSendBufferSize, Quotas.MessageContext);

                int headerSize = 0;
                if (senderCertificateChain != null && senderCertificateChain.Count > 0)
                {
                    WriteAsymmetricMessageHeader(
                        encoder,
                        messageType | TcpMessageType.Intermediate,
                        ChannelId,
                        SecurityPolicyUri,
                        senderCertificate,
                        senderCertificateChain,
                        receiverCertificate,
                        messageBody.Count,
                        out int senderCertificateSize);

                    headerSize = GetAsymmetricHeaderSize(
                        SecurityPolicyUri,
                        senderCertificate,
                        senderCertificateSize);
                }
                else
                {
                    WriteAsymmetricMessageHeader(
                        encoder,
                        messageType | TcpMessageType.Intermediate,
                        ChannelId,
                        SecurityPolicyUri,
                        senderCertificate,
                        receiverCertificate);

                    headerSize = GetAsymmetricHeaderSize(SecurityPolicyUri, senderCertificate);
                }

                int signatureSize = GetAsymmetricSignatureSize(senderCertificate);

                // save the header.
                var header = new ArraySegment<byte>(buffer, 0, headerSize);

                // calculate the space available.
                int plainTextBlockSize = GetPlainTextBlockSize(receiverCertificate);
                int cipherTextBlockSize = GetCipherTextBlockSize(receiverCertificate);
                int maxCipherTextSize = AsymmetricSendBufferSize - headerSize;
                int maxCipherBlocks = maxCipherTextSize / cipherTextBlockSize;
                int maxPlainTextSize = maxCipherBlocks * plainTextBlockSize;
                int maxPayloadSize = maxPlainTextSize -
                    signatureSize -
                    GetAsymmetricPaddingOverhead(receiverCertificate) -
                    TcpMessageLimits.SequenceHeaderSize;

                // OPC 10000-6 §6.7.2.2: an OpenSecureChannel message is always
                // sent as a single final chunk.
                if (messageBody.Count > maxPayloadSize)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "The {0} byte asymmetric message body does not fit into a single chunk of {1} bytes.",
                        messageBody.Count,
                        AsymmetricSendBufferSize);
                }

                int bytesToWrite = messageBody.Count;
                int startOfBytes = messageBody.Offset;

                while (bytesToWrite > 0)
                {
                    encoder.WriteUInt32(null, GetNewSequenceNumber());
                    encoder.WriteUInt32(null, requestId);

                    int payloadSize = bytesToWrite;

                    if (payloadSize > maxPayloadSize)
                    {
                        payloadSize = maxPayloadSize;
                    }
                    else
                    {
                        UpdateMessageType(buffer, 0, messageType | TcpMessageType.Final);
                    }

                    // write the message body.
                    encoder.WriteRawBytes(
                        messageBody.GetArray(),
                        messageBody.Offset + startOfBytes,
                        payloadSize);

                    // calculate the amount of plain text to encrypt.
                    int plainTextSize = encoder.Position - headerSize + signatureSize;

                    // calculate the padding.
                    int padding = 0;

                    if (SecurityMode != MessageSecurityMode.None)
                    {
                        if (SecurityPolicy!.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None &&
                            receiverCertificate!.GetRSAPublicKey() != null)
                        {
                            if (X509Utils.GetRSAPublicKeySize(receiverCertificate!) <=
                                TcpMessageLimits.KeySizeExtraPadding)
                            {
                                // need to reserve one byte for the padding.
                                plainTextSize++;

                                if (plainTextSize % plainTextBlockSize != 0)
                                {
                                    padding = plainTextBlockSize -
                                        (plainTextSize % plainTextBlockSize);
                                }

                                encoder.WriteByte(null, (byte)padding);
                                for (int ii = 0; ii < padding; ii++)
                                {
                                    encoder.WriteByte(null, (byte)padding);
                                }
                            }
                            else
                            {
                                // need to reserve one byte for the padding.
                                plainTextSize++;
                                // need to reserve one byte for the extrapadding.
                                plainTextSize++;

                                if (plainTextSize % plainTextBlockSize != 0)
                                {
                                    padding = plainTextBlockSize -
                                        (plainTextSize % plainTextBlockSize);
                                }

                                byte paddingSize = (byte)(padding & 0xff);
                                byte extraPaddingByte = (byte)((padding >> 8) & 0xff);

                                encoder.WriteByte(null, paddingSize);
                                for (int ii = 0; ii < padding; ii++)
                                {
                                    encoder.WriteByte(null, paddingSize);
                                }
                                encoder.WriteByte(null, extraPaddingByte);
                            }
                        }

                        // update the plaintext size with the padding size.
                        plainTextSize += padding;
                    }

                    // calculate the number of block to encrypt.
                    int encryptedBlocks = plainTextSize / plainTextBlockSize;

                    // calculate the size of the encrypted data.
                    int cipherTextSize = encryptedBlocks * cipherTextBlockSize;

                    // put the message size after encryption into the header.
                    UpdateMessageSize(buffer, 0, cipherTextSize + headerSize);

                    ArraySegment<byte> dataToSign;

                    if (oscRequestSignature != null && SecurityPolicy!.SecureChannelEnhancements)
                    {
                        // copy OpenSecureChannel request signature if provided before verifying.
                        dataToSign = new ArraySegment<byte>(
                            buffer,
                            0,
                            encoder.Position + oscRequestSignature.Length);

                        Array.Copy(
                            oscRequestSignature,
                            0,
                            buffer,
                            encoder.Position,
                            oscRequestSignature.Length);
                    }
                    else
                    {
                        dataToSign = new ArraySegment<byte>(buffer, 0, encoder.Position);
                    }

                    // write the signature.
                    signature = Sign(dataToSign, senderCertificate!);
                    TraceOpenSecureChannelSignature(
                        false, senderCertificate, receiverCertificate, dataToSign, headerSize,
                        dataToSign.Count - encoder.Position, signature);

                    if (signature != null)
                    {
                        encoder.WriteRawBytes(signature, 0, signature.Length);
                    }

                    int messageSize = encoder.Close();

                    // encrypt the data.
                    ArraySegment<byte> encryptedBuffer = Encrypt(
                        new ArraySegment<byte>(buffer, headerSize, messageSize - headerSize),
                        header,
                        receiverCertificate!);

                    // check for math errors due to code bugs.
                    if (encryptedBuffer.Count != cipherTextSize + headerSize)
                    {
                        throw new InvalidDataException(
                            "Actual message size is not the same as the predicted message size.");
                    }

                    // save chunk.
                    chunksToSend.Add(encryptedBuffer);

                    bytesToWrite -= payloadSize;
                    startOfBytes += payloadSize;

                    // reset the encoder to write the plaintext for the next chunk into the same buffer.
                    if (bytesToWrite > 0)
                    {
                        encoder.Dispose();
                        // ostrm is disposed by the encoder.
                        var ostrm = new MemoryStream(buffer, 0, AsymmetricSendBufferSize);
                        ostrm.Seek(header.Count, SeekOrigin.Current);
                        encoder = new BinaryEncoder(ostrm, Quotas.MessageContext, false);
                    }
                }

                // ensure the buffers don't get clean up on exit.
                success = true;

                return chunksToSend;
            }
            catch (Exception ex)
            {
                throw new ServiceResultException("Could not write async message", ex);
            }
            finally
            {
                encoder?.Dispose();

                BufferManager.ReturnBuffer(buffer, "WriteAsymmetricMessage");

                if (!success)
                {
                    chunksToSend.Release(BufferManager, "WriteAsymmetricMessage");
                }
            }
        }

        /// <summary>
        /// Sends an OpenSecureChannel message, without occupying the calling
        /// thread when the private key is served over a network.
        /// </summary>
        /// <param name="messageType">The UA TCP message type (for example, Open or OpenFinal).</param>
        /// <param name="requestId">The request identifier used in the sequence header.</param>
        /// <param name="senderCertificate">The certificate used to sign the asymmetric message.</param>
        /// <param name="senderCertificateChain">The optional sender certificate chain to include in the message header.</param>
        /// <param name="receiverCertificate">The receiver certificate used for asymmetric encryption.</param>
        /// <param name="messageBody">The encoded message body to send.</param>
        /// <param name="oscRequestSignature">The signature from the OpenSecureChannel request.</param>
        /// <param name="ct">Cancels the operation.</param>
        /// <returns>The chunks to send and the signature that was generated.</returns>
        /// <exception cref="InvalidDataException"></exception>
        /// <exception cref="ServiceResultException"></exception>
        /// <remarks>
        /// Only the signature is awaited, and only when the private key declares
        /// <see cref="IAsyncRsaKey"/> or <see cref="IAsyncEcdsaKey"/>. The
        /// encryption uses the receiver's public key, which is always local.
        /// </remarks>
        protected async ValueTask<AsymmetricWriteResult> WriteAsymmetricMessageAsync(
            uint messageType,
            uint requestId,
            Certificate? senderCertificate,
            CertificateCollection? senderCertificateChain,
            Certificate? receiverCertificate,
            ArraySegment<byte> messageBody,
            byte[]? oscRequestSignature,
            CancellationToken ct)
        {
            byte[] signature = null!;

            bool success = false;
            var chunksToSend = new BufferCollection();

            byte[] buffer = BufferManager.TakeBuffer(AsymmetricSendBufferSize, "WriteAsymmetricMessage", ct);
            BinaryEncoder? encoder = null;

            try
            {
                encoder = new BinaryEncoder(buffer, 0, AsymmetricSendBufferSize, Quotas.MessageContext);

                int headerSize = 0;
                if (senderCertificateChain != null && senderCertificateChain.Count > 0)
                {
                    WriteAsymmetricMessageHeader(
                        encoder,
                        messageType | TcpMessageType.Intermediate,
                        ChannelId,
                        SecurityPolicyUri,
                        senderCertificate,
                        senderCertificateChain,
                        receiverCertificate,
                        messageBody.Count,
                        out int senderCertificateSize);

                    headerSize = GetAsymmetricHeaderSize(
                        SecurityPolicyUri,
                        senderCertificate,
                        senderCertificateSize);
                }
                else
                {
                    WriteAsymmetricMessageHeader(
                        encoder,
                        messageType | TcpMessageType.Intermediate,
                        ChannelId,
                        SecurityPolicyUri,
                        senderCertificate,
                        receiverCertificate);

                    headerSize = GetAsymmetricHeaderSize(SecurityPolicyUri, senderCertificate);
                }

                int signatureSize = GetAsymmetricSignatureSize(senderCertificate);

                // save the header.
                var header = new ArraySegment<byte>(buffer, 0, headerSize);

                // calculate the space available.
                int plainTextBlockSize = GetPlainTextBlockSize(receiverCertificate);
                int cipherTextBlockSize = GetCipherTextBlockSize(receiverCertificate);
                int maxCipherTextSize = AsymmetricSendBufferSize - headerSize;
                int maxCipherBlocks = maxCipherTextSize / cipherTextBlockSize;
                int maxPlainTextSize = maxCipherBlocks * plainTextBlockSize;
                int maxPayloadSize = maxPlainTextSize -
                    signatureSize -
                    GetAsymmetricPaddingOverhead(receiverCertificate) -
                    TcpMessageLimits.SequenceHeaderSize;

                // OPC 10000-6 §6.7.2.2: an OpenSecureChannel message is always
                // sent as a single final chunk.
                if (messageBody.Count > maxPayloadSize)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "The {0} byte asymmetric message body does not fit into a single chunk of {1} bytes.",
                        messageBody.Count,
                        AsymmetricSendBufferSize);
                }

                int bytesToWrite = messageBody.Count;
                int startOfBytes = messageBody.Offset;

                while (bytesToWrite > 0)
                {
                    encoder.WriteUInt32(null, GetNewSequenceNumber());
                    encoder.WriteUInt32(null, requestId);

                    int payloadSize = bytesToWrite;

                    if (payloadSize > maxPayloadSize)
                    {
                        payloadSize = maxPayloadSize;
                    }
                    else
                    {
                        UpdateMessageType(buffer, 0, messageType | TcpMessageType.Final);
                    }

                    // write the message body.
                    encoder.WriteRawBytes(
                        messageBody.GetArray(),
                        messageBody.Offset + startOfBytes,
                        payloadSize);

                    // calculate the amount of plain text to encrypt.
                    int plainTextSize = encoder.Position - headerSize + signatureSize;

                    // calculate the padding.
                    int padding = 0;

                    if (SecurityMode != MessageSecurityMode.None)
                    {
                        if (SecurityPolicy!.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None &&
                            receiverCertificate!.GetRSAPublicKey() != null)
                        {
                            if (X509Utils.GetRSAPublicKeySize(receiverCertificate!) <=
                                TcpMessageLimits.KeySizeExtraPadding)
                            {
                                // need to reserve one byte for the padding.
                                plainTextSize++;

                                if (plainTextSize % plainTextBlockSize != 0)
                                {
                                    padding = plainTextBlockSize -
                                        (plainTextSize % plainTextBlockSize);
                                }

                                encoder.WriteByte(null, (byte)padding);
                                for (int ii = 0; ii < padding; ii++)
                                {
                                    encoder.WriteByte(null, (byte)padding);
                                }
                            }
                            else
                            {
                                // need to reserve one byte for the padding.
                                plainTextSize++;
                                // need to reserve one byte for the extrapadding.
                                plainTextSize++;

                                if (plainTextSize % plainTextBlockSize != 0)
                                {
                                    padding = plainTextBlockSize -
                                        (plainTextSize % plainTextBlockSize);
                                }

                                byte paddingSize = (byte)(padding & 0xff);
                                byte extraPaddingByte = (byte)((padding >> 8) & 0xff);

                                encoder.WriteByte(null, paddingSize);
                                for (int ii = 0; ii < padding; ii++)
                                {
                                    encoder.WriteByte(null, paddingSize);
                                }
                                encoder.WriteByte(null, extraPaddingByte);
                            }
                        }

                        // update the plaintext size with the padding size.
                        plainTextSize += padding;
                    }

                    // calculate the number of block to encrypt.
                    int encryptedBlocks = plainTextSize / plainTextBlockSize;

                    // calculate the size of the encrypted data.
                    int cipherTextSize = encryptedBlocks * cipherTextBlockSize;

                    // put the message size after encryption into the header.
                    UpdateMessageSize(buffer, 0, cipherTextSize + headerSize);

                    ArraySegment<byte> dataToSign;

                    if (oscRequestSignature != null && SecurityPolicy!.SecureChannelEnhancements)
                    {
                        // copy OpenSecureChannel request signature if provided before verifying.
                        dataToSign = new ArraySegment<byte>(
                            buffer,
                            0,
                            encoder.Position + oscRequestSignature.Length);

                        Array.Copy(
                            oscRequestSignature,
                            0,
                            buffer,
                            encoder.Position,
                            oscRequestSignature.Length);
                    }
                    else
                    {
                        dataToSign = new ArraySegment<byte>(buffer, 0, encoder.Position);
                    }

                    // write the signature.
                    signature = await SignAsync(dataToSign, senderCertificate!, ct).ConfigureAwait(false);
                    TraceOpenSecureChannelSignature(
                        false, senderCertificate, receiverCertificate, dataToSign, headerSize,
                        dataToSign.Count - encoder.Position, signature);

                    if (signature != null)
                    {
                        encoder.WriteRawBytes(signature, 0, signature.Length);
                    }

                    int messageSize = encoder.Close();

                    // encrypt the data.
                    ArraySegment<byte> encryptedBuffer = Encrypt(
                        new ArraySegment<byte>(buffer, headerSize, messageSize - headerSize),
                        header,
                        receiverCertificate!);

                    // check for math errors due to code bugs.
                    if (encryptedBuffer.Count != cipherTextSize + headerSize)
                    {
                        throw new InvalidDataException(
                            "Actual message size is not the same as the predicted message size.");
                    }

                    // save chunk.
                    chunksToSend.Add(encryptedBuffer);

                    bytesToWrite -= payloadSize;
                    startOfBytes += payloadSize;

                    // reset the encoder to write the plaintext for the next chunk into the same buffer.
                    if (bytesToWrite > 0)
                    {
                        encoder.Dispose();
                        // ostrm is disposed by the encoder.
                        var ostrm = new MemoryStream(buffer, 0, AsymmetricSendBufferSize);
                        ostrm.Seek(header.Count, SeekOrigin.Current);
                        encoder = new BinaryEncoder(ostrm, Quotas.MessageContext, false);
                    }
                }

                // ensure the buffers don't get clean up on exit.
                success = true;

                return new AsymmetricWriteResult(chunksToSend, signature!);
            }
            catch (Exception ex)
            {
                throw new ServiceResultException("Could not write async message", ex);
            }
            finally
            {
                encoder?.Dispose();

                BufferManager.ReturnBuffer(buffer, "WriteAsymmetricMessage");

                if (!success)
                {
                    chunksToSend.Release(BufferManager, "WriteAsymmetricMessage");
                }
            }
        }

        /// <summary>
        /// Test-only hook invoked with the sender certificate chain the moment
        /// <see cref="ReadAsymmetricMessageHeader"/> parsed it, before any
        /// validation that can reject the header. It lets the leak regression
        /// tests observe the disposal of the exact handles the parser allocated
        /// - the chain is never handed back through the out parameter when the
        /// method throws - instead of sampling the process-wide
        /// <see cref="Certificate.InstancesCreated"/> counters, which every
        /// certificate allocated by a concurrently running test also moves.
        /// Visible to friend test assemblies via <c>InternalsVisibleTo</c>.
        /// </summary>
        internal Action<CertificateCollection>? SenderCertificateChainParsedForTest { get; set; }

        /// <summary>
        /// Reads the asymmetric security header to the buffer.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected void ReadAsymmetricMessageHeader(
            BinaryDecoder decoder,
            ref Certificate? receiverCertificate,
            out uint secureChannelId,
            out CertificateCollection? senderCertificateChain,
            out string securityPolicyUri)
        {
            senderCertificateChain = null;

            _ = decoder.ReadUInt32(null);
            _ = decoder.ReadUInt32(null);

            // decode security header.
            ByteString certificateData;
            ByteString thumbprintData;
            try
            {
                secureChannelId = decoder.ReadUInt32(null);
                securityPolicyUri = decoder.ReadString(
                    null,
                    TcpMessageLimits.MaxSecurityPolicyUriSize) ??
                    SecurityPolicies.None;
                certificateData = decoder.ReadByteString(
                    GetMaxReceivedSenderCertificateSize(securityPolicyUri));
                thumbprintData = decoder.ReadByteString(
                    TcpMessageLimits.CertificateThumbprintSize);
            }
            catch (Exception e)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    e,
                    "The asymmetric security header could not be parsed.");
            }

            // OPC 10000-6 §6.7.2.3: the SenderCertificate and the
            // ReceiverCertificateThumbprint are null when the message is not
            // signed. A certificate sent anyway was never proven to belong to
            // the peer, so it is discarded rather than parsed and exposed as
            // the channel's peer certificate.
            if (securityPolicyUri == SecurityPolicies.None)
            {
                return;
            }

            // Once the sender chain is parsed below it owns freshly allocated
            // certificate handles. Every remaining validation can throw, and an
            // out parameter is not handed back to the caller's using-block when
            // the method throws - so dispose the chain here on any failure
            // instead of abandoning its certificate handles.
            try
            {
                // verify sender certificate chain.
                if (certificateData.Length > 0)
                {
                    senderCertificateChain = Utils.ParseCertificateChainBlob(
                        certificateData,
                        Telemetry);
                    SenderCertificateChainParsedForTest?.Invoke(senderCertificateChain);

                    try
                    {
                        _ = senderCertificateChain[0].Thumbprint
                            ?? throw ServiceResultException.Create(
                                StatusCodes.BadCertificateInvalid,
                                "Invalid certificate thumbprint.");
                    }
                    catch (Exception e)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadCertificateInvalid,
                            e,
                            "The sender's certificate could not be parsed.");
                    }
                }
                else if (securityPolicyUri != SecurityPolicies.None)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadCertificateInvalid,
                        "The sender's certificate was not specified.");
                }

                // verify receiver thumbprint.
                if (thumbprintData.Length > 0)
                {
                    // TODO: client should use the provider too!
                    if (m_serverCertificates != null)
                    {
                        // A renewal cannot change the security policy. Checked
                        // here as well as when the endpoint is selected, so a
                        // renewal naming another policy never replaces the
                        // certificate of the channel.
                        if (!m_uninitialized && securityPolicyUri != SecurityPolicyUri)
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadSecurityPolicyRejected,
                                "Cannot change the security policy after creating the channnel.");
                        }

                        // Replace the channel-owned instance certificate (and its
                        // issuer chain) with independent handles on the registry's
                        // current entry, once it is known to be the one the
                        // sender encrypted for.
                        using (CertificateEntry? receiverEntry =
                            m_serverCertificates.AcquireApplicationCertificateBySecurityPolicy(securityPolicyUri))
                        {
                            VerifyReceiverThumbprint(receiverEntry?.Certificate, thumbprintData);

                            ServerCertificate?.Dispose();
                            ServerCertificate = receiverEntry!.Certificate.AddRef();
                            ServerCertificateChain?.Dispose();
                            ServerCertificateChain = BuildServerCertificateChain(receiverEntry);
                        }
                        receiverCertificate = ServerCertificate;
                    }
                    else
                    {
                        VerifyReceiverThumbprint(receiverCertificate, thumbprintData);
                    }
                }
                else if (securityPolicyUri != SecurityPolicies.None)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadCertificateInvalid,
                        "The receiver's certificate thumbprint was not specified.");
                }
            }
            catch
            {
                senderCertificateChain?.Dispose();
                senderCertificateChain = null;
                throw;
            }
        }

        /// <summary>
        /// Verifies that the receiver certificate is the one the sender named
        /// by its thumbprint.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private static void VerifyReceiverThumbprint(
            [NotNull] Certificate? receiverCertificate,
            ByteString thumbprintData)
        {
            if (receiverCertificate == null)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadCertificateInvalid,
                    "The receiver has no matching certificate for the selected profile.");
            }

            if (!receiverCertificate.Thumbprint.Equals(
                    GetThumbprintString(thumbprintData),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadCertificateInvalid,
                    "The receiver's certificate thumbprint is not valid.");
            }
        }

        /// <summary>
        /// Checks if it is possible to revise the security mode.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected void ReviseSecurityMode(bool firstCall, MessageSecurityMode requestedMode)
        {
            bool supported = false;

            // server may support multiple security modes - check if the one the client used is supported.
            if (firstCall && !DiscoveryOnly)
            {
                foreach (EndpointDescription endpoint in m_endpoints)
                {
                    if (endpoint.SecurityMode == requestedMode)
                    {
                        if (requestedMode == MessageSecurityMode.None ||
                            endpoint.SecurityPolicyUri == SecurityPolicyUri)
                        {
                            SecurityMode = endpoint.SecurityMode;
                            Volatile.Write(ref m_selectedEndpoint, endpoint);
                            using (CertificateEntry? instanceEntry =
                                m_serverCertificates!
                                    .AcquireApplicationCertificateBySecurityPolicy(SecurityPolicyUri))
                            {
                                ServerCertificate?.Dispose();
                                ServerCertificate = instanceEntry?.Certificate.AddRef();
                                ServerCertificateChain?.Dispose();
                                ServerCertificateChain = instanceEntry == null
                                    ? null
                                    : BuildServerCertificateChain(instanceEntry);
                            }
                            supported = true;
                            break;
                        }
                    }
                }
            }

            if (!supported)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityModeRejected,
                    "Security mode is not acceptable to the server.");
            }
        }

        /// <summary>
        /// Sets to endpoint according to the endpoint url.
        /// </summary>
        protected virtual bool SetEndpointUrl(string endpointUrl)
        {
            Uri? url = Utils.ParseUri(endpointUrl);

            if (url == null)
            {
                return false;
            }

            foreach (EndpointDescription endpoint in m_endpoints)
            {
                Uri? expectedUrl = Utils.ParseUri(endpoint.EndpointUrl);

                if (expectedUrl == null)
                {
                    continue;
                }

                if (expectedUrl.Scheme != url.Scheme)
                {
                    continue;
                }

                SecurityMode = endpoint.SecurityMode;
                SecurityPolicyUri = endpoint.SecurityPolicyUri!;
                using (CertificateEntry? instanceEntry =
                    m_serverCertificates!.AcquireApplicationCertificateBySecurityPolicy(
                        SecurityPolicyUri!))
                {
                    ServerCertificate?.Dispose();
                    ServerCertificate = instanceEntry?.Certificate.AddRef();
                    ServerCertificateChain?.Dispose();
                    ServerCertificateChain = instanceEntry == null
                        ? null
                        : BuildServerCertificateChain(instanceEntry);
                }
                Volatile.Write(ref m_selectedEndpoint, endpoint);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Processes an OpenSecureChannel request message.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        protected ArraySegment<byte> ReadAsymmetricMessage(
            ArraySegment<byte> buffer,
            Certificate? receiverCertificate,
            out uint channelId,
            out Certificate? senderCertificate,
            out uint requestId,
            out uint sequenceNumber,
            byte[]? oscRequestSignature,
            out byte[] signature)
        {
            int headerSize;
            using (var decoder = new BinaryDecoder(buffer, Quotas.MessageContext))
            {
                CertificateCollection? senderCertificateChain = ReadAsymmetricMessageSender(
                    decoder,
                    ref receiverCertificate,
                    out channelId,
                    out senderCertificate,
                    out string securityPolicyUri);

                using (senderCertificateChain)
                {
                    VerifySenderCertificatePolicy(securityPolicyUri, senderCertificateChain);

                    // validate the sender certificate.
                    if (senderCertificate != null &&
                        Quotas.CertificateValidator != null &&
                        securityPolicyUri != SecurityPolicies.None)
                    {
#pragma warning disable CA2025 // Do not pass 'IDisposable' instances into unawaited tasks
                        CertificateValidationResult validationResult = Quotas.CertificateValidator
                            .ValidateAsync(senderCertificateChain!, ct: default)
                            .GetAwaiter()
                            .GetResult();
#pragma warning restore CA2025 // Do not pass 'IDisposable' instances into unawaited tasks
                        // keep the nested validation errors: the server channel decides
                        // from all of them which status the client may see.
                        validationResult.ThrowIfInvalid();
                    }
                }

                SelectEndpointForAsymmetricMessage(securityPolicyUri);

                headerSize = decoder.Position;
            }

            // decrypt the body.
            ArraySegment<byte> plainText = Decrypt(
                new ArraySegment<byte>(
                    buffer.GetArray(),
                    buffer.Offset + headerSize,
                    buffer.Count - headerSize),
                new ArraySegment<byte>(buffer.GetArray(), buffer.Offset, headerSize),
                receiverCertificate!);

            try
            {
                return FinishReadAsymmetricMessage(
                    plainText,
                    headerSize,
                    receiverCertificate,
                    senderCertificate,
                    oscRequestSignature,
                    out requestId,
                    out sequenceNumber,
                    out signature);
            }
            catch
            {
                // Decrypt took a buffer of its own; only the returned body keeps
                // it alive. A signature, padding or short body failure is
                // reachable before authentication, so leaking it here lets a
                // peer drain the pool with malformed OPN messages.
                ReturnDecryptedBuffer(plainText);
                throw;
            }
        }

        /// <summary>
        /// Returns the buffer <see cref="Decrypt"/> allocated for the plain text
        /// when nothing downstream took ownership of it.
        /// </summary>
        /// <remarks>
        /// The body an asymmetric read hands back is a segment of a buffer of its
        /// own, distinct from the chunk it was decrypted from. Only the chunk
        /// collection built further down returns it, so any path that fails
        /// between the read and that collection has to return it here.
        /// </remarks>
        protected void ReturnDecryptedBuffer(ArraySegment<byte> plainText)
        {
            // Returned under the name Decrypt rented it with, so the buffer
            // manager's own owner tracking lines the two up.
            ReturnBuffer(plainText, "Decrypt");
        }

        /// <summary>
        /// Processes an OpenSecureChannel request message, without occupying the
        /// calling thread when the private key is served over a network.
        /// </summary>
        /// <param name="buffer">The message chunk.</param>
        /// <param name="receiverCertificate">
        /// The certificate whose key decrypts the message.
        /// </param>
        /// <param name="oscRequestSignature">
        /// The signature from the OpenSecureChannel request, when the security
        /// policy binds it.
        /// </param>
        /// <param name="onSenderCertificateParsed">
        /// Invoked with the sender's certificate as soon as it has been parsed,
        /// before anything that can reject the message. Ownership transfers to
        /// the callback, which must dispose it.
        /// </param>
        /// <param name="ct">Cancels the operation.</param>
        /// <returns>The message body and everything parsed alongside it.</returns>
        /// <exception cref="ServiceResultException"></exception>
        /// <remarks>
        /// This performs the same steps as
        /// <see cref="ReadAsymmetricMessage"/> and shares its header and body
        /// handling; only the certificate validation and the decryption are
        /// awaited. With a software key neither suspends.
        /// <para>
        /// The callback exists because this returns its results rather than
        /// writing them to <c>out</c> parameters, which an asynchronous method
        /// cannot have. An <c>out</c> parameter reaches the caller even when the
        /// method goes on to throw; a return value does not. Without it the
        /// certificate of a *rejected* sender would never reach the caller — so
        /// it would neither be disposed nor reported to the audit, which is
        /// exactly the case the audit exists for.
        /// </para>
        /// </remarks>
        protected async ValueTask<AsymmetricMessage> ReadAsymmetricMessageAsync(
            ArraySegment<byte> buffer,
            Certificate? receiverCertificate,
            byte[]? oscRequestSignature,
            Action<Certificate?>? onSenderCertificateParsed,
            CancellationToken ct)
        {
            int headerSize;
            uint channelId;
            Certificate? senderCertificate;
            ByteString senderChainBlob = default;

            using (var decoder = new BinaryDecoder(buffer, Quotas.MessageContext))
            {
                CertificateCollection? senderCertificateChain = ReadAsymmetricMessageSender(
                    decoder,
                    ref receiverCertificate,
                    out channelId,
                    out senderCertificate,
                    out string securityPolicyUri);

                onSenderCertificateParsed?.Invoke(senderCertificate);

                using (senderCertificateChain)
                {
                    VerifySenderCertificatePolicy(securityPolicyUri, senderCertificateChain);

                    // validate the sender certificate.
                    if (senderCertificate != null &&
                        Quotas.CertificateValidator != null &&
                        securityPolicyUri != SecurityPolicies.None)
                    {
                        CertificateValidationResult validationResult = await Quotas
                            .CertificateValidator
                            .ValidateAsync(senderCertificateChain!, ct: ct)
                            .ConfigureAwait(false);

                        // keep the nested validation errors: the server channel decides
                        // from all of them which status the client may see.
                        validationResult.ThrowIfInvalid();
                    }
                    senderChainBlob = new ByteString(Utils.CreateCertificateChainBlob(senderCertificateChain));
                }

                SelectEndpointForAsymmetricMessage(securityPolicyUri);

                headerSize = decoder.Position;
            }

            // decrypt the body.
            ArraySegment<byte> plainText = await DecryptAsync(
                new ArraySegment<byte>(
                    buffer.GetArray(),
                    buffer.Offset + headerSize,
                    buffer.Count - headerSize),
                new ArraySegment<byte>(buffer.GetArray(), buffer.Offset, headerSize),
                receiverCertificate!,
                ct).ConfigureAwait(false);

            try
            {
                ArraySegment<byte> body = FinishReadAsymmetricMessage(
                    plainText,
                    headerSize,
                    receiverCertificate,
                    senderCertificate,
                    oscRequestSignature,
                    out uint requestId,
                    out uint sequenceNumber,
                    out byte[] signature);

                return new AsymmetricMessage(
                    body, channelId, senderCertificate, requestId, sequenceNumber, signature)
                {
                    SenderCertificateChain = senderChainBlob
                };
            }
            catch
            {
                ReturnDecryptedBuffer(plainText);
                throw;
            }
        }

        /// <summary>
        /// Verifies that the sender's certificates have the key the security
        /// policy of the message requires.
        /// </summary>
        /// <remarks>
        /// OPC 10000-4 §6.1.3 (Security Policy Check) and OPC 10000-6 §6.1:
        /// MinAsymmetricKeyLength and MaxAsymmetricKeyLength apply to every
        /// certificate of the chain, and every certificate of the chain, the
        /// issuers included, has to carry a key the policy allows. A curve
        /// policy also accepts the larger curve of the same family (a P-384
        /// certificate on ECC_nistP256), and a ML-DSA policy a stronger
        /// parameter set, which the spec allows. Only the certificates the
        /// peer sent are seen here; the certificate validator applies the
        /// same rule to the issuers it finds in the stores. The failure is
        /// Bad_CertificatePolicyCheckFailed, reported to the peer as
        /// Bad_SecurityChecksFailed.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        private void VerifySenderCertificatePolicy(
            string securityPolicyUri,
            CertificateCollection? senderCertificateChain)
        {
            if (senderCertificateChain == null ||
                senderCertificateChain.Count == 0 ||
                securityPolicyUri == SecurityPolicies.None)
            {
                return;
            }

            SecurityPolicyInfo? policy = SecurityPolicyRegistry.GetInfo(securityPolicyUri);
            if (policy == null)
            {
                // an unknown policy is rejected when the endpoint is selected.
                return;
            }

            for (int ii = 0; ii < senderCertificateChain.Count; ii++)
            {
                Certificate certificate = senderCertificateChain[ii];
                CertificateKeyAlgorithm algorithm = CryptoUtils.GetCertificateKeyAlgorithm(certificate);
                bool leaf = ii == 0;

                switch (policy.CertificateKeyFamily)
                {
                    case CertificateKeyFamily.RSA:
                        if (algorithm != CertificateKeyAlgorithm.RSA)
                        {
                            // an issuer of another algorithm is not allowed either: the
                            // policy names one signature algorithm for the whole chain.
                            throw ServiceResultException.Create(
                                StatusCodes.BadCertificatePolicyCheckFailed,
                                "The {0} certificate '{1}' has no RSA key as security policy {2} requires.",
                                leaf ? "sender" : "issuer",
                                certificate.Subject,
                                policy.Name);
                        }

                        int keySize = CryptoUtils.GetRsaPublicKeySize(certificate);
                        if (!IsRsaKeySizeAllowed(policy, keySize))
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadCertificatePolicyCheckFailed,
                                "The {0} certificate '{1}' has a {2} bit key, security policy {3} allows {4} to {5} bits.",
                                leaf ? "sender" : "issuer",
                                certificate.Subject,
                                keySize,
                                policy.Name,
                                policy.MinAsymmetricKeyLength,
                                policy.MaxAsymmetricKeyLength);
                        }
                        break;
                    case CertificateKeyFamily.ECC:
                        // the issuers too: the curve of the policy or the larger
                        // curve of the same family.
                        if (!IsCurveAllowed(policy.CertificateKeyAlgorithm, algorithm))
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadCertificatePolicyCheckFailed,
                                "The key ({0}) of the {1} certificate '{2}' is not allowed by security policy {3}.",
                                algorithm,
                                leaf ? "sender" : "issuer",
                                certificate.Subject,
                                policy.Name);
                        }
                        break;
                    case CertificateKeyFamily.MLDSA:
                        // the certificate type does not name the parameter set of the key:
                        // it has to be the one of the policy or a stronger one.
                        // The issuers too: a certificate issued by an RSA or ECDSA
                        // CA, or by a weaker ML-DSA CA, is not authenticated with
                        // the algorithm of the policy.
                        if (!CryptoUtils.IsMLDsaKeyAllowed(policy.CertificateKeyAlgorithm, algorithm))
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadCertificatePolicyCheckFailed,
                                "The key ({0}) of the {1} certificate '{2}' is not allowed by security policy {3}, " +
                                "which requires at least {4}.",
                                algorithm,
                                leaf ? "sender" : "issuer",
                                certificate.Subject,
                                policy.Name,
                                policy.CertificateKeyAlgorithm);
                        }
                        break;
                }
            }
        }

        /// <summary>
        /// Whether an RSA key of <paramref name="keySize"/> bits is inside the key length
        /// window of the policy. A non-positive minimum or maximum means no bound, as for the
        /// certificate selection in ServerBase.
        /// </summary>
        internal static bool IsRsaKeySizeAllowed(SecurityPolicyInfo policy, int keySize)
        {
            return (policy.MinAsymmetricKeyLength <= 0 || keySize >= policy.MinAsymmetricKeyLength) &&
                (policy.MaxAsymmetricKeyLength <= 0 || keySize <= policy.MaxAsymmetricKeyLength);
        }

        /// <summary>
        /// Whether a certificate with a key on <paramref name="certificateKey"/>
        /// may be used with a curve policy for <paramref name="policyKey"/>.
        /// </summary>
        private static bool IsCurveAllowed(
            CertificateKeyAlgorithm policyKey,
            CertificateKeyAlgorithm certificateKey)
        {
            return policyKey switch
            {
                CertificateKeyAlgorithm.NistP256 =>
                    certificateKey is CertificateKeyAlgorithm.NistP256 or CertificateKeyAlgorithm.NistP384,
                CertificateKeyAlgorithm.NistP384 =>
                    certificateKey is CertificateKeyAlgorithm.NistP384,
                CertificateKeyAlgorithm.BrainpoolP256r1 =>
                    certificateKey is CertificateKeyAlgorithm.BrainpoolP256r1 or
                        CertificateKeyAlgorithm.BrainpoolP384r1,
                CertificateKeyAlgorithm.BrainpoolP384r1 =>
                    certificateKey is CertificateKeyAlgorithm.BrainpoolP384r1,
                // Edwards curve keys are not classified; only an RSA key is
                // certainly wrong for them.
                _ => certificateKey is not CertificateKeyAlgorithm.RSA
            };
        }

        /// <summary>
        /// Reads the header of an asymmetric message and resolves the sender.
        /// </summary>
        /// <returns>
        /// The sender's certificate chain, which the caller owns and must
        /// dispose.
        /// </returns>
        private CertificateCollection? ReadAsymmetricMessageSender(
            BinaryDecoder decoder,
            ref Certificate? receiverCertificate,
            out uint channelId,
            out Certificate? senderCertificate,
            out string securityPolicyUri)
        {
            ReadAsymmetricMessageHeader(
                decoder,
                ref receiverCertificate,
                out channelId,
                out CertificateCollection? senderCertificateChain,
                out securityPolicyUri);

            senderCertificate = senderCertificateChain != null && senderCertificateChain.Count > 0
                ? senderCertificateChain[0].AddRef()
                : null;

            return senderCertificateChain;
        }

        /// <summary>
        /// Binds the channel to the security policy it was created with, so
        /// every asymmetric message it receives has to name that policy.
        /// </summary>
        /// <remarks>
        /// A client requested one policy and mode in its OpenSecureChannel
        /// request, and the response carries no mode of its own, so a
        /// response secured with any other policy cannot be a conforming one
        /// (OPC 10000-4 §5.6.2.1, OPC 10000-6 §6.7.2.3). Without this the
        /// first response falls through to the discovery-only None channel a
        /// server offers unknown peers, and an unsigned None response would
        /// downgrade a secured channel to cleartext.
        /// </remarks>
        private protected void RequireConfiguredSecurityPolicy()
        {
            m_uninitialized = false;
        }

        /// <summary>
        /// Binds the channel to an endpoint the first time a message arrives.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private void SelectEndpointForAsymmetricMessage(string securityPolicyUri)
        {
            // check if this is the first open secure channel request.
            if (!m_uninitialized)
            {
                if (securityPolicyUri != SecurityPolicyUri)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityPolicyRejected,
                        "Cannot change the security policy after creating the channnel.");
                }

                return;
            }

            // find a matching endpoint description.
            if (m_endpoints != null)
            {
                foreach (EndpointDescription endpoint in m_endpoints)
                {
                    // There may be multiple endpoints with the same securityPolicyUri.
                    // Just choose the first one that matches. This choice will be re-examined
                    // When the OpenSecureChannel request body is processed.
                    if (endpoint.SecurityPolicyUri == securityPolicyUri ||
                        (
                            securityPolicyUri == SecurityPolicies.None &&
                            endpoint.SecurityMode == MessageSecurityMode.None))
                    {
                        SecurityMode = endpoint.SecurityMode;
                        SecurityPolicyUri = securityPolicyUri;
                        DiscoveryOnly = false;
                        m_uninitialized = false;
                        Volatile.Write(ref m_selectedEndpoint, endpoint);

                        // recalculate the key sizes.
                        CalculateSymmetricKeySizes();
                        break;
                    }
                }
            }

            // allow a discovery only channel with no security if policy not suppported
            if (m_uninitialized)
            {
                if (securityPolicyUri != SecurityPolicies.None)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityPolicyRejected,
                        "The security policy is not supported.");
                }

                SecurityMode = MessageSecurityMode.None;
                SecurityPolicyUri = SecurityPolicies.None;
                DiscoveryOnly = true;
                m_uninitialized = false;
                Volatile.Write(ref m_selectedEndpoint, null);
            }
        }

        /// <summary>
        /// Verifies the signature and padding of a decrypted asymmetric message
        /// and returns its body.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        private ArraySegment<byte> FinishReadAsymmetricMessage(
            ArraySegment<byte> plainText,
            int headerSize,
            Certificate? receiverCertificate,
            Certificate? senderCertificate,
            byte[]? oscRequestSignature,
            out uint requestId,
            out uint sequenceNumber,
            out byte[] signature)
        {
            // extract signature.
            int signatureSize = GetAsymmetricSignatureSize(senderCertificate);

            // the plain text has to hold the sequence header and the signature.
            if (plainText.Count - headerSize - TcpMessageLimits.SequenceHeaderSize < signatureSize)
            {
                throw ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "The message is too short to hold the sequence header and the signature.");
            }

            signature = new byte[signatureSize];

            for (int ii = 0; ii < signatureSize; ii++)
            {
                signature[ii] = plainText.GetArray()[plainText.Offset + plainText.Count - signatureSize + ii];
            }

            ArraySegment<byte> dataToVerify;

            if (oscRequestSignature != null && SecurityPolicy!.SecureChannelEnhancements)
            {
                // append the OpenSecureChannel request signature to the signed bytes before verifying.
                // Build a separate buffer: the request signature can be longer than the response
                // signature it replaces, so it may not fit into the decrypted message buffer.
                int signedLength = plainText.Count - signatureSize;
                byte[] signedData = new byte[signedLength + oscRequestSignature.Length];

                Array.Copy(
                    plainText.GetArray(),
                    plainText.Offset,
                    signedData,
                    0,
                    signedLength);

                Array.Copy(
                    oscRequestSignature,
                    0,
                    signedData,
                    signedLength,
                    oscRequestSignature.Length);

                dataToVerify = new ArraySegment<byte>(signedData);
            }
            else
            {
                dataToVerify = new ArraySegment<byte>(
                    plainText.GetArray(),
                    plainText.Offset,
                    plainText.Count - signatureSize);
            }

            TraceOpenSecureChannelSignature(
                true, senderCertificate, receiverCertificate, dataToVerify, headerSize,
                dataToVerify.Count - (plainText.Count - signatureSize), signature);

            // verify the signature.
            if (!Verify(dataToVerify, signature, senderCertificate!))
            {
                m_logger.UaSCChannelLog0();

                ServiceResultException rejected = ServiceResultException.Create(
                    StatusCodes.BadSecurityChecksFailed,
                    "Could not verify the signature on the message.");
                CryptoTrace.OpenSecureChannelSignatureRejected(rejected);
                throw rejected;
            }

            // verify padding.
            int paddingCount = 0;

            if (SecurityMode != MessageSecurityMode.None &&
                SecurityPolicy!.EphemeralKeyAlgorithm == CertificateKeyAlgorithm.None &&
                receiverCertificate!.GetRSAPublicKey() != null)
            {
                // OPC 10000-6 §6.7.2.5.1 Table 61: [PaddingSize][Padding x N]
                // [ExtraPaddingSize, keys > 2048 bits only][Signature]; every
                // padding byte and the PaddingSize byte hold the low byte of N,
                // the ExtraPaddingSize byte its high byte.
                byte[] plainTextArray = plainText.GetArray();
                int paddingEnd = plainText.Offset + plainText.Count - signatureSize - 1;
                int paddingValueIndex;
                int paddingSizeFields;
                if (X509Utils.GetRSAPublicKeySize(receiverCertificate!) > TcpMessageLimits
                    .KeySizeExtraPadding)
                {
                    paddingValueIndex = paddingEnd - 1;
                    paddingCount = plainTextArray[paddingValueIndex] +
                        (plainTextArray[paddingEnd] * 256);
                    paddingSizeFields = 2;
                }
                else
                {
                    paddingValueIndex = paddingEnd;
                    paddingCount = plainTextArray[paddingValueIndex];
                    paddingSizeFields = 1;
                }

                // the padding, including the PaddingSize byte, has to lie after
                // the headers and the sequence header.
                int paddingStart = paddingValueIndex - paddingCount;
                if (paddingStart < plainText.Offset + headerSize + TcpMessageLimits.SequenceHeaderSize)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadSecurityChecksFailed,
                        "Could not verify the padding in the message.");
                }

                for (int ii = paddingStart; ii < paddingValueIndex; ii++)
                {
                    if (plainTextArray[ii] != plainTextArray[paddingValueIndex])
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadSecurityChecksFailed,
                            "Could not verify the padding in the message.");
                    }
                }

                paddingCount += paddingSizeFields;
            }

            // decode message.
            using (
                var decoder = new BinaryDecoder(
                    plainText.GetArray(),
                    plainText.Offset + headerSize,
                    plainText.Count - headerSize,
                    Quotas.MessageContext))
            {
                sequenceNumber = decoder.ReadUInt32(null);
                requestId = decoder.ReadUInt32(null);
                headerSize += decoder.Position;
            }

            m_logger.UaSCChannelLog1(SecurityPolicyUri);
            m_logger.UaSCChannelLog2(senderCertificate);

            // return the body.
            return new ArraySegment<byte>(
                plainText.GetArray(),
                plainText.Offset + headerSize,
                plainText.Count - headerSize - signatureSize - paddingCount);
        }

        /// <summary>
        /// Tells the interoperability trace whether the OpenSecureChannel message
        /// that is signed or verified next belongs to a token renewal. Without
        /// it the trace decides from the state of the channel, which a server
        /// has already changed to Open when it answers an Issue request.
        /// </summary>
        [Conditional(CryptoTrace.Symbol)]
        private protected void TraceOpenSecureChannelRenew(bool renew)
        {
#if OPCUA_CRYPTOTRACE
            m_traceRenew = renew;
#endif
        }

        /// <summary>
        /// Hands the data an OpenSecureChannel signature covers to the
        /// interoperability trace.
        /// </summary>
        [Conditional(CryptoTrace.Symbol)]
        private void TraceOpenSecureChannelSignature(
            bool verify,
            Certificate? senderCertificate,
            Certificate? receiverCertificate,
            ArraySegment<byte> signedData,
            int headerSize,
            int oscRequestSignatureLength,
            byte[]? signature)
        {
#if OPCUA_CRYPTOTRACE
            bool renew = m_traceRenew ?? State == TcpChannelState.Open;
            m_traceRenew = null;

            CryptoTrace.OpenSecureChannelSignature(
                verify,
                renew,
                NegotiatedSecurityPolicy,
                senderCertificate,
                receiverCertificate,
                signedData,
                headerSize,
                oscRequestSignatureLength,
                signature);
#endif
        }

#if OPCUA_CRYPTOTRACE
        private bool? m_traceRenew;
#endif

        /// <summary>
        /// Adds an asymmetric signature to the end of the buffer.
        /// </summary>
        /// <remarks>
        /// Start and count specify the block of data to be signed.
        /// The padding and signature must be written to the stream wrapped by the encoder.
        /// </remarks>
        protected byte[] Sign(ArraySegment<byte> dataToSign, Certificate senderCertificate)
        {
            return CryptoUtils.Sign(
                dataToSign,
                senderCertificate,
                NegotiatedSecurityPolicy.AsymmetricSignatureAlgorithm)!;
        }

        /// <summary>
        /// Adds an asymmetric signature to the end of the buffer, without
        /// occupying the calling thread when the private key is served over a
        /// network.
        /// </summary>
        /// <param name="dataToSign">The block of data to be signed.</param>
        /// <param name="senderCertificate">The certificate whose key signs.</param>
        /// <param name="ct">Cancels the operation.</param>
        /// <returns>The signature.</returns>
        /// <remarks>
        /// The returned task completes synchronously unless the private key
        /// declares <see cref="IAsyncRsaKey"/> or <see cref="IAsyncEcdsaKey"/>.
        /// </remarks>
        protected async ValueTask<byte[]> SignAsync(
            ArraySegment<byte> dataToSign,
            Certificate senderCertificate,
            CancellationToken ct)
        {
            return (await CryptoUtils
                .SignAsync(
                    dataToSign,
                    senderCertificate,
                    NegotiatedSecurityPolicy.AsymmetricSignatureAlgorithm,
                    ct)
                .ConfigureAwait(false))!;
        }

        /// <summary>
        /// Verifies an asymmetric signature at the end of the buffer.
        /// </summary>
        /// <remarks>
        /// Start and count specify the block of data including the signature and padding.
        /// The current security policy uri and sender certificate specify the size of the signature.
        /// This call also verifies that the padding is correct.
        /// </remarks>
        protected bool Verify(
            ArraySegment<byte> dataToVerify,
            byte[] signature,
            Certificate senderCertificate)
        {
            return CryptoUtils.Verify(
                dataToVerify,
                signature,
                senderCertificate,
                NegotiatedSecurityPolicy.AsymmetricSignatureAlgorithm);
        }

        /// <summary>
        /// Encrypts the buffer using asymmetric encryption.
        /// </summary>
        /// <remarks>
        /// Start and count specify the block of data to be encrypted.
        /// The caller must ensure that count is a multiple of the input block size for the current cipher.
        /// The header specifies unencrypted data that must be copied to the output.
        /// </remarks>
        protected ArraySegment<byte> Encrypt(
            ArraySegment<byte> dataToEncrypt,
            ArraySegment<byte> headerToCopy,
            Certificate receiverCertificate)
        {
            SecurityPolicyInfo policy = NegotiatedSecurityPolicy;
            if (policy.AsymmetricSignatureAlgorithm == AsymmetricSignatureAlgorithm.None ||
                policy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None)
            {
                byte[] encryptedBuffer = BufferManager.TakeBuffer(AsymmetricSendBufferSize, "Encrypt");

                Array.Copy(
                    headerToCopy.GetArray(),
                    headerToCopy.Offset,
                    encryptedBuffer,
                    0,
                    headerToCopy.Count);
                Array.Copy(
                    dataToEncrypt.GetArray(),
                    dataToEncrypt.Offset,
                    encryptedBuffer,
                    headerToCopy.Count,
                    dataToEncrypt.Count);

                return new ArraySegment<byte>(
                    encryptedBuffer,
                    0,
                    dataToEncrypt.Count + headerToCopy.Count);
            }

            return Rsa_Encrypt(
                dataToEncrypt,
                headerToCopy,
                receiverCertificate,
                GetAsymmetricPadding(policy));
        }

        /// <summary>
        /// Decrypts the buffer using asymmetric encryption.
        /// </summary>
        /// <remarks>
        /// Start and count specify the block of data to be decrypted.
        /// The header specifies unencrypted data that must be copied to the output.
        /// </remarks>
        protected ArraySegment<byte> Decrypt(
            ArraySegment<byte> dataToDecrypt,
            ArraySegment<byte> headerToCopy,
            Certificate receiverCertificate)
        {
            SecurityPolicyInfo policy = NegotiatedSecurityPolicy;
            if (policy.AsymmetricSignatureAlgorithm == AsymmetricSignatureAlgorithm.None ||
                policy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None)
            {
                byte[] decryptedBuffer = BufferManager.TakeBuffer(
                    headerToCopy.Count + dataToDecrypt.Count,
                    "Decrypt");
                try
                {
                    Array.Copy(
                        headerToCopy.GetArray(),
                        headerToCopy.Offset,
                        decryptedBuffer,
                        0,
                        headerToCopy.Count);
                    Array.Copy(
                        dataToDecrypt.GetArray(),
                        dataToDecrypt.Offset,
                        decryptedBuffer,
                        headerToCopy.Count,
                        dataToDecrypt.Count);

                    return new ArraySegment<byte>(
                        decryptedBuffer,
                        0,
                        dataToDecrypt.Count + headerToCopy.Count);
                }
                catch
                {
                    BufferManager.ReturnBuffer(decryptedBuffer, "Decrypt");
                    throw;
                }
            }

            return Rsa_Decrypt(
                dataToDecrypt,
                headerToCopy,
                receiverCertificate,
                GetAsymmetricPadding(policy));
        }

        /// <summary>
        /// Decrypts the buffer, without occupying the calling thread when the
        /// private key is served over a network.
        /// </summary>
        /// <param name="dataToDecrypt">The block of data to be decrypted.</param>
        /// <param name="headerToCopy">
        /// Unencrypted data that must be copied to the output.
        /// </param>
        /// <param name="receiverCertificate">
        /// The certificate whose key decrypts.
        /// </param>
        /// <param name="ct">Cancels the operation.</param>
        /// <returns>The plain text, preceded by the copied header.</returns>
        /// <remarks>
        /// The returned task completes synchronously unless the private key
        /// declares <see cref="IAsyncRsaKey"/>.
        /// </remarks>
        protected ValueTask<ArraySegment<byte>> DecryptAsync(
            ArraySegment<byte> dataToDecrypt,
            ArraySegment<byte> headerToCopy,
            Certificate receiverCertificate,
            CancellationToken ct)
        {
            SecurityPolicyInfo policy = NegotiatedSecurityPolicy;
            if (policy.AsymmetricSignatureAlgorithm == AsymmetricSignatureAlgorithm.None ||
                policy.EphemeralKeyAlgorithm != CertificateKeyAlgorithm.None)
            {
                // No asymmetric decryption is performed, so there is no key to
                // wait for and the existing path is taken unchanged.
                return new ValueTask<ArraySegment<byte>>(
                    Decrypt(dataToDecrypt, headerToCopy, receiverCertificate));
            }

            return Rsa_DecryptAsync(
                dataToDecrypt,
                headerToCopy,
                receiverCertificate,
                GetAsymmetricPadding(policy),
                ct);
        }

        /// <summary>
        /// Returns the RSA padding the policy declares for asymmetric
        /// encryption.
        /// </summary>
        /// <remarks>
        /// The padding follows the policy's declared algorithm rather than a
        /// fixed set of policy URIs, so a policy an application contributed
        /// through its own <see cref="ISecurityPolicyRegistry"/> decrypts with
        /// the padding its peer encrypted with.
        /// </remarks>
        /// <exception cref="ServiceResultException"></exception>
        private static RsaUtils.Padding GetAsymmetricPadding(SecurityPolicyInfo policy)
        {
            return policy.AsymmetricEncryptionAlgorithm switch
            {
                AsymmetricEncryptionAlgorithm.RsaPkcs15Sha1 => RsaUtils.Padding.Pkcs1,
                AsymmetricEncryptionAlgorithm.RsaOaepSha1 => RsaUtils.Padding.OaepSHA1,
                AsymmetricEncryptionAlgorithm.RsaOaepSha256 => RsaUtils.Padding.OaepSHA256,
                _ => throw ServiceResultException.Create(
                    StatusCodes.BadSecurityPolicyRejected,
                    "Unsupported asymmetric encryption algorithm: {0}.",
                    policy.AsymmetricEncryptionAlgorithm)
            };
        }

        private readonly List<EndpointDescription> m_endpoints;
        private EndpointDescription? m_selectedEndpoint;
        private readonly ICertificateRegistry? m_serverCertificates;
        private bool m_uninitialized;
        private readonly Lock m_nonceLock = new();
        private bool m_noncesDisposed;
        private Nonce? m_localNonce;
        private Nonce? m_remoteNonce;
        private Tuple<Certificate, byte[]>? m_clientCertificateRawData;
        private Tuple<Certificate, byte[]>? m_serverCertificateRawData;

        /// <summary>
        /// Returns the cached DER copy of a certificate, refreshing it when the
        /// certificate instance changes (renewal, reassignment).
        /// </summary>
        private static byte[]? GetCachedRawData(Certificate? certificate, ref Tuple<Certificate, byte[]>? cache)
        {
            if (certificate == null)
            {
                return null;
            }
            Tuple<Certificate, byte[]>? cached = Volatile.Read(ref cache);
            if (cached == null || !ReferenceEquals(cached.Item1, certificate))
            {
                cached = Tuple.Create(certificate, certificate.RawData);
                Volatile.Write(ref cache, cached);
            }
            return cached.Item2;
        }
    }
}
