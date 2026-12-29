// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Text;

namespace Opc.Ua.Bindings
{
    /// <summary>
    /// Defines constants for the UA TCP message identifiers.
    /// </summary>
    public static class TcpMessageType
    {
        /// <summary>
        /// A final chunk for a message.
        /// </summary>
        public const uint Final = 0x46000000;

        /// <summary>
        /// An intermediate chunk for a message.
        /// </summary>
        public const uint Intermediate = 0x43000000;

        /// <summary>
        /// A final chunk for a message which indicates that the message has been aborted by the sender.
        /// </summary>
        public const uint Abort = 0x41000000;

        /// <summary>
        /// A mask used to select the message type portion of the message id.
        /// </summary>
        public const uint MessageTypeMask = 0x00FFFFFF;

        /// <summary>
        /// A mask used to select the chunk type portion of the message id.
        /// </summary>
        public const uint ChunkTypeMask = 0xFF000000;

        /// <summary>
        /// A chunk for a generic message.
        /// </summary>
        public const uint MessageIntermediate = Message | Intermediate;

        /// <summary>
        /// A chunk for a generic message.
        /// </summary>
        public const uint MessageFinal = Message | Final;

        /// <summary>
        /// A chunk for a generic message.
        /// </summary>
        public const uint Message = 0x0047534D;

        /// <summary>
        /// A chunk for an OpenSecureChannel message.
        /// </summary>
        public const uint Open = 0x004E504F;

        /// <summary>
        /// A chunk for a CloseSecureChannel message.
        /// </summary>
        public const uint Close = 0x004F4C43;

        /// <summary>
        /// A hello message.
        /// </summary>
        public const uint Hello = 0x464C4548;

        /// <summary>
        /// A reverse hello message.
        /// </summary>
        public const uint ReverseHello = 0x46454852;

        /// <summary>
        /// An acknowledge message.
        /// </summary>
        public const uint Acknowledge = 0x464B4341;

        /// <summary>
        /// An error message.
        /// </summary>
        public const uint Error = 0x46525245;

        /// <summary>
        /// A hello2 message (HE2F): the Hello of a connection that negotiates
        /// separate chunk sizes for OpenSecureChannel messages and for all
        /// other messages (OPC 10000-6, Hello2 Message).
        /// </summary>
        public const uint Hello2 = 0x46324548;

        /// <summary>
        /// An acknowledge2 message (AK2F), the answer to a hello2 message.
        /// </summary>
        public const uint Acknowledge2 = 0x46324B41;

        /// <summary>
        /// Returns true if the message type is equal to the expected type.
        /// </summary>
        public static bool IsType(uint actualType, uint expectedType)
        {
            return (actualType & MessageTypeMask) == expectedType;
        }

        /// <summary>
        /// Returns true if the message type indicates it is a final chunk.
        /// </summary>
        public static bool IsFinal(uint messageType)
        {
            return (messageType & ChunkTypeMask) == Final;
        }

        /// <summary>
        /// Returns true if the message type indicates it is a abort chunk.
        /// </summary>
        public static bool IsAbort(uint messageType)
        {
            return (messageType & ChunkTypeMask) == Abort;
        }

        /// <summary>
        /// Returns true if the message type is recognized.
        /// </summary>
        public static bool IsValid(uint messageType)
        {
            switch (messageType)
            {
                case Hello:
                case ReverseHello:
                case Acknowledge:
                case Error:
                case Hello2:
                case Acknowledge2:
                    return true;
                default:
                    uint chunkTypeMask = messageType & ChunkTypeMask;
                    if (chunkTypeMask is not Final and not Intermediate and not Abort)
                    {
                        return false;
                    }
                    switch (messageType & MessageTypeMask)
                    {
                        case Message:
                        case Open:
                        case Close:
                            return true;
                        default:
                            return false;
                    }

            }
        }

        internal static string GetTypeAndSize(ArraySegment<byte> chunk)
        {
            var sb = new StringBuilder();

            for (int ii = 0; ii < 1; ii++)
            {
                uint size = BitConverter.ToUInt32(chunk.Array ?? [], 4);
                sb.Append(Encoding.ASCII.GetString(chunk.Array ?? [], 0, 4))
                    .Append("=>")
                    .Append(BitConverter.ToUInt32(chunk.Array ?? [], 4))
                    .Append(size != chunk.Count ? " X " : " O ")
                    .Append(chunk.Count);
            }

            return sb.ToString();
        }
    }

    /// <summary>
    /// The bits of the SenderCapabilities field of the Hello2 and Acknowledge2
    /// messages (OPC 10000-6, Hello2/Acknowledge2 Message SenderCapabilities).
    /// The bits are numbered from 0.
    /// </summary>
    public static class TcpSenderCapabilities
    {
        /// <summary>
        /// The sender has no capabilities to announce.
        /// </summary>
        public const uint None = 0;

        /// <summary>
        /// Bit 0: the sender accepts PubSub messages.
        /// </summary>
        public const uint IsSubscriber = 1 << 0;

        /// <summary>
        /// Bit 1: the sender is a server that accepts CreateSession messages.
        /// </summary>
        public const uint SupportsSession = 1 << 1;

        /// <summary>
        /// Bit 2: the sender is a server that accepts session-less service requests.
        /// </summary>
        public const uint SupportsSessionless = 1 << 2;
    }

    /// <summary>
    /// Defines constants for the UA TCP message identifiers.
    /// </summary>
    public static class TcpMessageLimits
    {
        /// <summary>
        /// The size of the message type and size prefix in each message.
        /// </summary>
        public const int MessageTypeAndSize = 8;

        /// <summary>
        /// The minimum send or receive buffer size for an ECC security profile.
        /// </summary>
        public const int ECCMinBufferSize = 1024;

        /// <summary>
        /// The minimum send or receive buffer size.
        /// </summary>
        public const int MinBufferSize = 8192;

        /// <summary>
        /// The smallest chunk size for messages other than OpenSecureChannel
        /// messages a Hello2 message may request (MinDataChunkSize).
        /// </summary>
        public const int MinDataChunkSize = 1024;

        /// <summary>
        /// Returns the size of the largest buffer an application needs for a
        /// set of SecurityPolicies: its configured buffer size, raised to the
        /// largest MinimumChunkSize of the policies, which is the smallest
        /// chunk size for their OpenSecureChannel messages (OPC 10000-6,
        /// SecurityPolicy and Hello2 Message).
        /// </summary>
        /// <param name="maxBufferSize">The configured buffer size.</param>
        /// <param name="securityPolicyUris">The SecurityPolicies in use.</param>
        /// <param name="securityPolicies">The registry of the policies; the default registry if null.</param>
        public static int GetMaxBufferSize(
            int maxBufferSize,
            System.Collections.Generic.IEnumerable<string?> securityPolicyUris,
            ISecurityPolicyRegistry? securityPolicies = null)
        {
            securityPolicies ??= SecurityPolicies.Default;
            int result = maxBufferSize;
            if (securityPolicyUris != null)
            {
                foreach (string? securityPolicyUri in securityPolicyUris)
                {
                    if (string.IsNullOrEmpty(securityPolicyUri) || securityPolicyUri == SecurityPolicies.None)
                    {
                        continue;
                    }
                    SecurityPolicyInfo? policy = securityPolicies.GetInfo(securityPolicyUri!);
                    if (policy != null)
                    {
                        result = Math.Max(result, Math.Min(policy.MinimumChunkSize, MaxBufferSize));
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Minimum message body size
        /// </summary>
        public const int MinBodySize = 1;

        /// <summary>
        /// The maximum send or receive buffer size.
        /// </summary>
        public const int MaxBufferSize = 8192 * 18;

        /// <summary>
        /// The maximum length for the reason in an error message.
        /// </summary>
        public const int MaxErrorReasonLength = 4096;

        /// <summary>
        /// The maximum length for the endpoint url in the hello message.
        /// </summary>
        public const int MaxEndpointUrlLength = 4096;

        /// <summary>
        /// The maximum length for an x509 certificate.
        /// </summary>
        public const int MaxCertificateSize = 7500;

        /// <summary>
        /// The maximum length for an x509 certificate with a ML-DSA (FIPS 204) key.
        /// </summary>
        /// <remarks>
        /// A certificate with a ML-DSA-87 key that a ML-DSA-87 key signed has a
        /// 2592 byte public key and a 4627 byte signature, which is more than
        /// <see cref="MaxCertificateSize"/> on its own. The value is provisional
        /// until OPC UA defines the limit for such certificates.
        /// </remarks>
        public const int MaxMLDsaCertificateSize = 12000;

        /// <summary>
        /// Returns the maximum length for an application certificate, which
        /// depends on the algorithm of its key.
        /// </summary>
        /// <param name="certificate">The application certificate.</param>
        internal static int GetMaxCertificateSize(Opc.Ua.Security.Certificates.Certificate certificate)
        {
            return Opc.Ua.Security.Certificates.MLDsaUtils.IsMLDsaPublicKey(certificate)
                ? MaxMLDsaCertificateSize
                : MaxCertificateSize;
        }

        /// <summary>
        /// The maximum length, in bytes, of a security policy uri
        /// (OPC 10000-6 §6.7.2.3 SecurityPolicyUriLength).
        /// </summary>
        public const int MaxSecurityPolicyUriSize = 255;

        /// <summary>
        /// The length of the base message header.
        /// </summary>
        public const int BaseHeaderSize = 12;

        /// <summary>
        /// The length of the message header use with symmetric cryptography.
        /// </summary>
        public const int SymmetricHeaderSize = 16;

        /// <summary>
        /// The length of the sequence message header.
        /// </summary>
        public const int SequenceHeaderSize = 8;

        /// <summary>
        /// The length a X509 certificate thumbprint.
        /// </summary>
        public const int CertificateThumbprintSize = 20;

        /// <summary>
        /// The number of bytes required to specify the length of an encoding string or bytestring.
        /// </summary>
        public const int StringLengthSize = 4;

        /// <summary>
        /// Sequence numbers may only rollover if they are larger than this value.
        /// </summary>
        public const uint MinSequenceNumber = uint.MaxValue - 1024;

        /// <summary>
        /// The first sequence number after a rollover must be less than this value.
        /// </summary>
        public const uint MaxRolloverSequenceNumber = 1024;

        /// <summary>
        /// The default buffer size to use for communication.
        /// </summary>
        public const int DefaultMaxBufferSize = ushort.MaxValue;

        /// <summary>
        /// The default maximum chunk count for Request and Response messages.
        /// </summary>
        public const int DefaultMaxChunkCount = DefaultMaxMessageSize / MinBufferSize;

        /// <summary>
        /// The default maximum message size.
        /// </summary>
        /// <remarks>
        /// The default is 2MB. Ensure to set this to a value aligned to <see cref="MinBufferSize"/>.
        /// This default is for the Tcp transport. <see cref="DefaultEncodingLimits.MaxMessageSize"/> for the generic default.
        /// </remarks>
        public const int DefaultMaxMessageSize = MinBufferSize * 256;

        /// <summary>
        /// The default maximum message size for the discovery channel.
        /// </summary>
        public const int DefaultDiscoveryMaxMessageSize = DefaultMaxBufferSize;

        /// <summary>
        /// How long processing of a service call can take before it goes into a faulted state.
        /// </summary>
        public const int DefaultOperationTimeout = 120000;

        /// <summary>
        /// How long a secure channel will remain in the server after it goes into a faulted state.
        /// </summary>
        public const int DefaultChannelLifetime = 30000;

        /// <summary>
        /// How long a security token lasts before it needs to be renewed.
        /// </summary>
        public const int DefaultSecurityTokenLifeTime = 3600000;

        /// <summary>
        /// The minimum lifetime for a security token lasts before it needs to be renewed.
        /// </summary>
        public const int MinSecurityTokenLifeTime = 60000;

        /// <summary>
        /// The minimum time interval between reconnect attempts.
        /// </summary>
        public const int MinTimeBetweenReconnects = 0;

        /// <summary>
        /// The maximum time interval between reconnect attempts.
        /// </summary>
        public const int MaxTimeBetweenReconnects = 120000;

        /// <summary>
        /// The fraction of the lifetime to wait before renewing a token.
        /// </summary>
        public const double TokenRenewalPeriod = 0.75;

        /// <summary>
        /// The fraction of the lifetime to jitter renewing a token.
        /// </summary>
        public const double TokenRenewalJitterPeriod = 0.05;

        /// <summary>
        /// The fraction of the lifetime to wait before forcing the activation of the renewed token.
        /// </summary>
        public const double TokenActivationPeriod = 0.95;

        /// <summary>
        /// The fraction of the lifetime a client keeps accepting messages secured with an expired
        /// token (OPC 10000-4 5.6.2.1), so a response the server secured just before the token
        /// expired is not rejected because of network delay or clock drift.
        /// </summary>
        public const double TokenExpiryGracePeriod = 0.25;

        /// <summary>
        /// The certificates that have the key size larger than KeySizeExtraPadding need an extra padding byte in the transport message
        /// </summary>
        public const int KeySizeExtraPadding = 2048;

        /// <summary>
        /// Aligns the max message size to the nearest min buffer size.
        /// </summary>
        /// <remarks>
        /// Align user configured maximum message size to avoid rounding errors in other UA implementations.
        /// </remarks>
        public static int AlignRoundMaxMessageSize(int value)
        {
            const int alignmentMask = MinBufferSize - 1;
            return (value + alignmentMask) & ~alignmentMask;
        }
    }
}
