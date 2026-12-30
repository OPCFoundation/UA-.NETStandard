// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

#if OPCUA_CRYPTOTRACE && !DEBUG
#error OPCUA_CRYPTOTRACE prints secret key material and must never be defined in a Release build.
#endif

using System;
using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Opc.Ua.Bindings;
using Opc.Ua.Security.Certificates;
#if OPCUA_CRYPTOTRACE
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
#endif

namespace Opc.Ua
{
    /// <summary>
    /// Prints the intermediate values of the secure channel key negotiation, the
    /// signature of every OpenSecureChannel message and the first messages
    /// secured with each token, so that two implementations
    /// can be compared value by value during interoperability testing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠️ The output contains secret key material. Every method is
    /// <see cref="ConditionalAttribute"/> on <c>OPCUA_CRYPTOTRACE</c>, so in a
    /// normal build the compiler removes the calls together with the evaluation
    /// of their arguments, and the method bodies are empty. The symbol is defined
    /// by building with <c>-p:OpcUaCryptoTrace=true</c>, which the build rejects
    /// outside the Debug configuration and when packing.
    /// </para>
    /// <para>
    /// The labels are the names used by OPC 10000-6 and are the same on the client
    /// and on the server (<c>ClientSalt</c>, <c>ServerEncryptingKey</c>, never
    /// local/remote), so both sides print the same lines for the same channel and
    /// token. A value longer than 16 bytes is shortened to its first and last four
    /// bytes followed by the first four bytes of its SHA-256 hash, which changes
    /// when any byte of the value changes.
    /// </para>
    /// <para>
    /// Environment variables read once at start: <c>OPCUA_CRYPTOTRACE=0</c>
    /// starts with the trace paused, <c>OPCUA_CRYPTOTRACE_MESSAGES</c> sets how
    /// many messages are printed per token and direction (default 2; a message
    /// that fails to decrypt or verify is always printed),
    /// <c>OPCUA_CRYPTOTRACE_FULL=1</c> prints every value in full and
    /// <c>OPCUA_CRYPTOTRACE_FILE</c> names a file that receives a copy of the
    /// console output.
    /// </para>
    /// </remarks>
    internal static class CryptoTrace
    {
        /// <summary>
        /// The compilation symbol that turns the trace on.
        /// </summary>
        public const string Symbol = "OPCUA_CRYPTOTRACE";

        /// <summary>
        /// Whether the trace is compiled into this build.
        /// </summary>
#if OPCUA_CRYPTOTRACE
        public const bool IsCompiledIn = true;
#else
        public const bool IsCompiledIn = false;
#endif

        /// <summary>
        /// Starts a block of values. A block is written in one piece when it is
        /// finished, so other console output cannot land in the middle of it.
        /// </summary>
        [Conditional(Symbol)]
        public static void Begin(string title)
        {
#if OPCUA_CRYPTOTRACE
            if (!Enabled)
            {
                return;
            }

            FlushIncompleteBlock();
            t_block = new StringBuilder();
            t_title = title;
            t_color = ConsoleColor.Yellow;
            AppendHeader(t_block, title);
#endif
        }

        /// <summary>
        /// Adds a value to the block started on this thread. Ignored when no block
        /// is open, which keeps the helpers that are shared with other features
        /// (identity token secrets, for example) quiet outside a channel trace.
        /// </summary>
        [Conditional(Symbol)]
        public static void Value(string label, ReadOnlySpan<byte> value)
        {
#if OPCUA_CRYPTOTRACE
            if (t_block != null)
            {
                AppendValue(t_block, label, value);
            }
#endif
        }

        /// <summary>
        /// Adds a line of text to the block started on this thread.
        /// </summary>
        [Conditional(Symbol)]
        public static void Note(string text)
        {
#if OPCUA_CRYPTOTRACE
            t_block?.Append("  ").AppendLine(text);
#endif
        }

        /// <summary>
        /// Finishes the block started on this thread and writes it.
        /// </summary>
        [Conditional(Symbol)]
        public static void End()
        {
#if OPCUA_CRYPTOTRACE
            StringBuilder? block = t_block;
            if (block == null)
            {
                return;
            }

            AppendFooter(block, t_title!);
            t_block = null;
            t_title = null;
            Write(t_color, block.ToString());
#endif
        }

        /// <summary>
        /// Finishes the block started on this thread with the error that stopped
        /// the operation it describes, and writes it.
        /// </summary>
        [Conditional(Symbol)]
        public static void Fail(Exception exception)
        {
#if OPCUA_CRYPTOTRACE
            if (!Enabled)
            {
                return;
            }

            StringBuilder block = t_block ?? new StringBuilder();
            block.Append("!!!!!!!!!!!! ")
                .Append(t_title ?? "Operation")
                .Append(" FAILED: ")
                .Append(exception.GetType().Name)
                .Append(": ")
                .Append(exception.Message)
                .AppendLine(" !!!!!!!!!!!!");
            t_block = null;
            t_title = null;
            Write(ConsoleColor.Red, block.ToString());
#endif
        }

        /// <summary>
        /// Traces the ECDHPolicyUri a request header carries in its additional
        /// parameters (OPC 10000-6 6.8.2), on the side that sends it and on the
        /// side that receives it.
        /// </summary>
        [Conditional(Symbol)]
        public static void EcdhPolicyUri(string? policyUri)
        {
#if OPCUA_CRYPTOTRACE
            Begin("RequestHeader ECDHPolicyUri");
            Note(policyUri ?? "(null)");
            End();
#endif
        }

        /// <summary>
        /// Traces the ECDHKey a response header carries in its additional
        /// parameters (OPC 10000-6 6.8.2), on the side that sends it and on the
        /// side that receives it.
        /// </summary>
        [Conditional(Symbol)]
        public static void EcdhKey(EphemeralKeyType? key)
        {
#if OPCUA_CRYPTOTRACE
            Begin("ResponseHeader ECDHKey");
            if (key == null)
            {
                Note("(null)");
            }
            else
            {
                Value("PublicKey", key.PublicKey.Span);
                Value("Signature", key.Signature.Span);
            }
            End();
#endif
        }

        /// <summary>
        /// Traces the status code a response header carries in place of an
        /// ECDHKey when the requested policy was rejected.
        /// </summary>
        [Conditional(Symbol)]
        public static void EcdhKeyRejected(StatusCode statusCode)
        {
#if OPCUA_CRYPTOTRACE
            Begin("ResponseHeader ECDHKey");
            Note("StatusCode=" + statusCode);
            End();
#endif
        }

        /// <summary>
        /// Traces a symmetric message after it was secured.
        /// </summary>
        /// <param name="channelId">The secure channel id.</param>
        /// <param name="token">The token the message was secured with.</param>
        /// <param name="useClientKeys">Whether the client keys were used (a request).</param>
        /// <param name="securityMode">The security mode of the channel.</param>
        /// <param name="lastSequenceNumber">The sequence number that masks the AEAD IV.</param>
        /// <param name="body">The part of the chunk that was handed to the cipher.</param>
        /// <param name="secured">The whole chunk after it was secured.</param>
        [Conditional(Symbol)]
        public static void SymmetricSent(
            uint channelId,
            ChannelToken token,
            bool useClientKeys,
            MessageSecurityMode securityMode,
            uint lastSequenceNumber,
            ArraySegment<byte> body,
            ArraySegment<byte> secured)
        {
#if OPCUA_CRYPTOTRACE
            if (!Enabled || body.Array == null || !TakeMessage(channelId, token.TokenId, true))
            {
                return;
            }

            FlushIncompleteBlock();
            string text = FormatMessage(
                "Encrypt",
                channelId,
                token,
                useClientKeys,
                securityMode,
                lastSequenceNumber,
                body.Array,
                body.Offset,
                secured.Offset + secured.Count);
            Write(ConsoleColor.Cyan, text);
#endif
        }

        /// <summary>
        /// Traces a symmetric message before it is decrypted and verified. The
        /// values are taken now because decrypting overwrites the chunk; when the
        /// message is not among the first of its token they are held back and only
        /// written by <see cref="SymmetricFailed"/>.
        /// </summary>
        /// <param name="channelId">The secure channel id.</param>
        /// <param name="token">The token the message is secured with.</param>
        /// <param name="useClientKeys">Whether the client keys are used (a request).</param>
        /// <param name="securityMode">The security mode of the channel.</param>
        /// <param name="lastSequenceNumber">The sequence number that masks the AEAD IV.</param>
        /// <param name="body">The part of the chunk that is handed to the cipher.</param>
        [Conditional(Symbol)]
        public static void SymmetricReceived(
            uint channelId,
            ChannelToken token,
            bool useClientKeys,
            MessageSecurityMode securityMode,
            uint lastSequenceNumber,
            ArraySegment<byte> body)
        {
#if OPCUA_CRYPTOTRACE
            t_pending = null;

            if (!Enabled || body.Array == null)
            {
                return;
            }

            FlushIncompleteBlock();
            string text = FormatMessage(
                "Decrypt",
                channelId,
                token,
                useClientKeys,
                securityMode,
                lastSequenceNumber,
                body.Array,
                body.Offset,
                body.Offset + body.Count);

            if (TakeMessage(channelId, token.TokenId, false))
            {
                Write(ConsoleColor.Green, text);
            }
            else
            {
                t_pending = text;
            }
#endif
        }

        /// <summary>
        /// Reports that the message traced by <see cref="SymmetricReceived"/> on
        /// this thread was decrypted and verified.
        /// </summary>
        [Conditional(Symbol)]
        public static void SymmetricVerified()
        {
#if OPCUA_CRYPTOTRACE
            t_pending = null;
#endif
        }

        /// <summary>
        /// Reports that the message traced by <see cref="SymmetricReceived"/> on
        /// this thread could not be decrypted or verified.
        /// </summary>
        [Conditional(Symbol)]
        public static void SymmetricFailed(Exception exception)
        {
#if OPCUA_CRYPTOTRACE
            string? pending = t_pending;
            t_pending = null;

            if (!Enabled)
            {
                return;
            }

            var text = new StringBuilder(pending);
            text.Append("!!!!!!!!!!!! Decrypt FAILED: ")
                .Append(exception.GetType().Name)
                .Append(": ")
                .Append(exception.Message)
                .AppendLine(" !!!!!!!!!!!!");
            Write(ConsoleColor.Red, text.ToString());
#endif
        }

        /// <summary>
        /// Traces the asymmetric signature of an OpenSecureChannel message, on
        /// the side that creates it and on the side that verifies it.
        /// </summary>
        /// <remarks>
        /// The signature is not calculated on the message as it is sent. The
        /// MessageSize in the header is the size after encryption, and with
        /// SecureChannelEnhancements the response to an Issue request is signed
        /// together with the signature of the request, which is appended to the
        /// signed data but is not part of the message (OPC 10000-6 6.7.2.4). The
        /// block shows each part and the whole of what was signed.
        /// </remarks>
        /// <param name="verify">Whether the signature is being verified.</param>
        /// <param name="renew">Whether the channel is already open, so the token is renewed.</param>
        /// <param name="policy">The security policy of the channel.</param>
        /// <param name="senderCertificate">The certificate whose key signs.</param>
        /// <param name="receiverCertificate">The certificate the header names as receiver.</param>
        /// <param name="signedData">Everything handed to the signature algorithm.</param>
        /// <param name="headerSize">The size of the message header and the security header.</param>
        /// <param name="oscRequestSignatureLength">
        /// The length of the request signature at the end of <paramref name="signedData"/>.
        /// </param>
        /// <param name="signature">The signature.</param>
        [Conditional(Symbol)]
        public static void OpenSecureChannelSignature(
            bool verify,
            bool renew,
            SecurityPolicyInfo policy,
            Certificate? senderCertificate,
            Certificate? receiverCertificate,
            ArraySegment<byte> signedData,
            int headerSize,
            int oscRequestSignatureLength,
            byte[]? signature)
        {
#if OPCUA_CRYPTOTRACE
            if (!Enabled ||
                signedData.Array == null ||
                policy.AsymmetricSignatureAlgorithm == AsymmetricSignatureAlgorithm.None)
            {
                return;
            }

            FlushIncompleteBlock();
            Write(
                verify ? ConsoleColor.Green : ConsoleColor.Cyan,
                FormatOpenSecureChannelSignature(
                    verify,
                    renew,
                    policy,
                    senderCertificate,
                    receiverCertificate,
                    signedData.AsSpan(),
                    headerSize,
                    oscRequestSignatureLength,
                    signature));
#endif
        }

        /// <summary>
        /// Reports that the signature traced by
        /// <see cref="OpenSecureChannelSignature"/> was rejected.
        /// </summary>
        [Conditional(Symbol)]
        public static void OpenSecureChannelSignatureRejected(Exception exception)
        {
#if OPCUA_CRYPTOTRACE
            if (!Enabled)
            {
                return;
            }

            Write(
                ConsoleColor.Red,
                "!!!!!!!!!!!! OpenSecureChannel Verify FAILED: " +
                exception.GetType().Name + ": " + exception.Message + " !!!!!!!!!!!!" +
                Environment.NewLine);
#endif
        }

        /// <summary>
        /// Traces the outcome of the check a side of the OPC UA TLS tunnel
        /// makes on its TLS connection before any UA-CP message is exchanged:
        /// what the handshake negotiated, the certificates, and the error when
        /// the handshake failed or does not comply with the transport profile.
        /// </summary>
        /// <param name="server">Whether the side that checked is the TLS server.</param>
        /// <param name="authenticated">Whether the TLS handshake completed, so
        /// that the certificates are known.</param>
        /// <param name="remoteEndpoint">The address of the peer.</param>
        /// <param name="transportProfileUri">The profile the connection is checked against.</param>
        /// <param name="negotiated">What the handshake negotiated, or <c>null</c>
        /// when that could not be determined.</param>
        /// <param name="localCertificate">The certificate this side presented.</param>
        /// <param name="remoteCertificate">The certificate the peer presented.</param>
        /// <param name="error">The error the connection is closed with, or
        /// <c>null</c> when it was accepted.</param>
        [Conditional(Symbol)]
        public static void TlsTunnelVerified(
            bool server,
            bool authenticated,
            string? remoteEndpoint,
            string transportProfileUri,
            string? negotiated,
            X509Certificate? localCertificate,
            X509Certificate? remoteCertificate,
            Exception? error)
        {
#if OPCUA_CRYPTOTRACE
            if (!Enabled)
            {
                return;
            }

            FlushIncompleteBlock();
            string title = string.Format(
                CultureInfo.InvariantCulture,
                "TLS Tunnel {0} Verify {1}",
                server ? "Server" : "Client",
                remoteEndpoint ?? "(unknown peer)");

            var text = new StringBuilder();
            AppendHeader(text, title);
            text.Append("  TransportProfileUri=").AppendLine(transportProfileUri);
            text.Append("  Negotiated=").AppendLine(negotiated ?? "(not determined)");
            if (authenticated)
            {
                AppendTlsCertificate(text, "LocalCertificate", localCertificate);
                AppendTlsCertificate(text, "RemoteCertificate", remoteCertificate);
            }
            else
            {
                text.AppendLine("  The TLS handshake did not complete; the certificates are not available.");
            }

            if (error == null)
            {
                AppendFooter(text, title);
                Write(ConsoleColor.Green, text.ToString());
                return;
            }

            text.Append("!!!!!!!!!!!! ")
                .Append(title)
                .Append(" FAILED: ")
                .Append(error.GetType().Name)
                .Append(": ")
                .Append(error.Message)
                .AppendLine(" !!!!!!!!!!!!");
            Write(ConsoleColor.Red, text.ToString());
#endif
        }

#if OPCUA_CRYPTOTRACE
        private static void AppendTlsCertificate(StringBuilder text, string label, X509Certificate? certificate)
        {
            if (certificate == null)
            {
                text.Append("  ").Append(label).AppendLine("=(none)");
                return;
            }

            // the trace must never be the reason a connection fails.
            try
            {
                text.Append("  ").Append(label).Append(" Subject=").AppendLine(certificate.Subject);
                text.Append("  ").Append(label).Append(" Thumbprint=").AppendLine(certificate.GetCertHashString());
                text.Append("  ").Append(label).Append(" PublicKeyAlgorithm=").AppendLine(certificate.GetKeyAlgorithm());
            }
            catch (Exception e) when (e is CryptographicException or ObjectDisposedException)
            {
                text.Append("  ").Append(label).Append(" (unreadable: ").Append(e.Message).AppendLine(")");
            }
        }

        /// <summary>
        /// Pauses and resumes the trace.
        /// </summary>
        public static bool Enabled { get; set; } = !IsOff("OPCUA_CRYPTOTRACE");

        /// <summary>
        /// Prints every value in full instead of the shortened form.
        /// </summary>
        public static bool FullValues { get; set; } = IsOn("OPCUA_CRYPTOTRACE_FULL");

        /// <summary>
        /// How many messages are printed per token and direction. A message that
        /// fails to decrypt or verify is printed regardless.
        /// </summary>
        public static int MessagesPerToken { get; set; } = ReadInt("OPCUA_CRYPTOTRACE_MESSAGES", 2);

        /// <summary>
        /// Whether the blocks are written to the console.
        /// </summary>
        public static bool WriteToConsole { get; set; } = true;

        /// <summary>
        /// A writer that receives a copy of every block, or <c>null</c>.
        /// </summary>
        public static TextWriter? Writer { get; set; } = OpenFile("OPCUA_CRYPTOTRACE_FILE");

        /// <summary>
        /// Forgets which messages were already printed.
        /// </summary>
        public static void Reset()
        {
            lock (s_lock)
            {
                s_messageCounts.Clear();
            }

            t_block = null;
            t_title = null;
            t_pending = null;
        }

        /// <summary>
        /// Formats a value the way the trace prints it.
        /// </summary>
        public static string Format(ReadOnlySpan<byte> value)
        {
            var text = new StringBuilder();
            AppendBytes(text, value);
            return text.ToString();
        }

        private static string FormatMessage(
            string operation,
            uint channelId,
            ChannelToken token,
            bool useClientKeys,
            MessageSecurityMode securityMode,
            uint lastSequenceNumber,
            byte[] chunk,
            int bodyStart,
            int securedEnd)
        {
            SecurityPolicyInfo? policy = token.SecurityPolicy;
            string side = useClientKeys ? "Client" : "Server";
            string title = string.Format(
                CultureInfo.InvariantCulture,
                "Channel {0} Token {1} {2} {3} LastSequenceNumber={4}",
                channelId,
                token.TokenId,
                operation,
                useClientKeys ? "Request" : "Response",
                lastSequenceNumber);

            var text = new StringBuilder();
            AppendHeader(text, title);

            bool signOnly = securityMode == MessageSecurityMode.Sign;
            byte[]? encryptingKey = useClientKeys ? token.ClientEncryptingKey : token.ServerEncryptingKey;
            byte[]? iv = useClientKeys ? token.ClientInitializationVector : token.ServerInitializationVector;
            byte[]? signingKey = useClientKeys ? token.ClientSigningKey : token.ServerSigningKey;

            // the trace must never be the reason a message fails.
            if (policy == null || bodyStart < 0 || bodyStart > securedEnd || securedEnd > chunk.Length)
            {
                text.Append("  (no security policy or unexpected chunk layout: start=")
                    .Append(bodyStart)
                    .Append(" end=")
                    .Append(securedEnd)
                    .AppendLine(")");
                AppendFooter(text, title);
                return text.ToString();
            }

            int tagLength = policy.SymmetricSignatureLength;
            bool aead = policy.SymmetricEncryptionAlgorithm is
                SymmetricEncryptionAlgorithm.Aes128Gcm or
                SymmetricEncryptionAlgorithm.Aes256Gcm or
                SymmetricEncryptionAlgorithm.ChaCha20Poly1305;

            if (aead && securedEnd - bodyStart >= tagLength)
            {
                // OPC 10000-6 6.7.2.6: the IV is masked with the token id and the
                // last sequence number; the bytes before the body are the AAD. A
                // Sign only message is all AAD with an empty ciphertext.
                int tagStart = securedEnd - tagLength;
                int aadEnd = signOnly ? tagStart : bodyStart;

                AppendValue(text, side + "EncryptingKey", encryptingKey);
                AppendValue(text, side + "InitializationVector", iv);
                AppendValue(text, "MaskedIV", MaskIv(iv, token.TokenId, lastSequenceNumber));
                AppendValue(text, "AdditionalData", chunk.AsSpan(0, aadEnd));
                AppendValue(text, "Ciphertext", chunk.AsSpan(aadEnd, tagStart - aadEnd));
                AppendValue(text, "Tag", chunk.AsSpan(tagStart, tagLength));
            }
            else if (signOnly && securedEnd >= tagLength)
            {
                int signatureStart = securedEnd - tagLength;
                AppendValue(text, side + "SigningKey", signingKey);
                AppendValue(text, "SignedData", chunk.AsSpan(0, signatureStart));
                AppendValue(text, "Signature", chunk.AsSpan(signatureStart, tagLength));
            }
            else
            {
                // the signature is inside the ciphertext.
                AppendValue(text, side + "SigningKey", signingKey);
                AppendValue(text, side + "EncryptingKey", encryptingKey);
                AppendValue(text, side + "InitializationVector", iv);
                AppendValue(text, "PlainHeader", chunk.AsSpan(0, bodyStart));
                AppendValue(text, "Ciphertext", chunk.AsSpan(bodyStart, securedEnd - bodyStart));
            }

            AppendFooter(text, title);
            return text.ToString();
        }

        private static string FormatOpenSecureChannelSignature(
            bool verify,
            bool renew,
            SecurityPolicyInfo policy,
            Certificate? senderCertificate,
            Certificate? receiverCertificate,
            ReadOnlySpan<byte> signedData,
            int headerSize,
            int oscRequestSignatureLength,
            byte[]? signature)
        {
            const int sequenceHeaderSize = 8;
            int messageEnd = signedData.Length - oscRequestSignatureLength;
            int bodyStart = headerSize + sequenceHeaderSize;
            bool layoutKnown = headerSize >= 12 && oscRequestSignatureLength >= 0 && bodyStart <= messageEnd;

            // the message header is MessageType, MessageSize and SecureChannelId.
            uint channelId = layoutKnown ? ReadUInt32(signedData, 8) : 0;
            string kind = layoutKnown ? GetMessageKind(signedData[bodyStart..messageEnd]) : "Message";
            string title = string.Format(
                CultureInfo.InvariantCulture,
                "Channel {0} OpenSecureChannel {1} {2} {3}",
                channelId,
                renew ? "Renew" : "Issue",
                kind,
                verify ? "Verify" : "Sign");

            var text = new StringBuilder();
            AppendHeader(text, title);
            text.Append("  SecurityPolicyUri=").AppendLine(policy.Uri);
            text.Append("  AsymmetricSignatureAlgorithm=")
                .AppendLine(policy.AsymmetricSignatureAlgorithm.ToString());
            AppendCertificate(text, "SenderCertificate", senderCertificate);
            AppendCertificate(text, "ReceiverCertificate", receiverCertificate);

            if (layoutKnown)
            {
                // the size that is signed is the size of the chunk after encryption.
                text.Append("  MessageSize=")
                    .Append(ReadUInt32(signedData, 4).ToString(CultureInfo.InvariantCulture))
                    .AppendLine(" (as signed: the size of the chunk on the wire)");
                AppendValue(text, "MessageHeader", signedData[..12]);
                AppendValue(text, "SecurityHeader", signedData[12..headerSize]);
                AppendValue(text, "SequenceHeader", signedData[headerSize..bodyStart]);
                AppendValue(text, "Body+Padding", signedData[bodyStart..messageEnd]);

                if (oscRequestSignatureLength > 0)
                {
                    text.AppendLine("  The signature of the request is appended to the signed data; it is not sent.");
                    AppendValue(text, "OscRequestSignature", signedData[messageEnd..]);
                }
                else if (policy.SecureChannelEnhancements && kind == "Response")
                {
                    text.AppendLine(renew
                        ? "  OscRequestSignature is not appended to a Renew response."
                        : "  OscRequestSignature was not appended.");
                }
            }
            else
            {
                text.Append("  (unexpected layout: headerSize=")
                    .Append(headerSize)
                    .Append(" length=")
                    .Append(signedData.Length)
                    .AppendLine(")");
            }

            AppendValue(text, "DataToSign", signedData);
            AppendValue(text, "Signature", signature);

            if (!renew && kind == "Response")
            {
                text.AppendLine("  This signature is the ChannelThumbprint of the channel.");
            }

            AppendFooter(text, title);
            return text.ToString();
        }

        private static void AppendCertificate(StringBuilder text, string label, Certificate? certificate)
        {
            if (certificate == null)
            {
                text.Append("  ").Append(label).AppendLine("=(null)");
                return;
            }

            // the trace must never be the reason a message fails.
            try
            {
                text.Append("  ").Append(label).Append(" Subject=").AppendLine(certificate.Subject);
                text.Append("  ").Append(label).Append(" Thumbprint=").AppendLine(certificate.Thumbprint);
            }
            catch (Exception e) when (e is CryptographicException or ObjectDisposedException)
            {
                text.Append("  ").Append(label).Append(" (unreadable: ").Append(e.Message).AppendLine(")");
            }
        }

        /// <summary>
        /// Names the message from the type id its body starts with.
        /// </summary>
        private static string GetMessageKind(ReadOnlySpan<byte> body)
        {
            // a four byte NodeId: encoding 1, namespace 0, UInt16 identifier.
            if (body.Length < 4 || body[0] != 1 || body[1] != 0)
            {
                return "Message";
            }

            return (body[2] | (body[3] << 8)) switch
            {
                446 => "Request",
                449 => "Response",
                397 => "ServiceFault",
                _ => "Message"
            };
        }

        private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset)
        {
            return data[offset] |
                ((uint)data[offset + 1] << 8) |
                ((uint)data[offset + 2] << 16) |
                ((uint)data[offset + 3] << 24);
        }

        private static byte[]? MaskIv(byte[]? iv, uint tokenId, uint lastSequenceNumber)
        {
            if (iv == null || iv.Length < 8)
            {
                return iv;
            }

            byte[] masked = (byte[])iv.Clone();
            for (int ii = 0; ii < 4; ii++)
            {
                masked[ii] ^= (byte)(tokenId >> (8 * ii));
                masked[ii + 4] ^= (byte)(lastSequenceNumber >> (8 * ii));
            }

            return masked;
        }

        private static bool TakeMessage(uint channelId, uint tokenId, bool sent)
        {
            lock (s_lock)
            {
                (uint, uint, bool) key = (channelId, tokenId, sent);
                s_messageCounts.TryGetValue(key, out int count);

                if (count >= MessagesPerToken)
                {
                    return false;
                }

                // a long running process opens many channels; the counts only
                // matter for the channels that are being looked at now.
                if (s_messageCounts.Count > kMaxTrackedTokens)
                {
                    s_messageCounts.Clear();
                }

                s_messageCounts[key] = count + 1;
                return true;
            }
        }

        private static void FlushIncompleteBlock()
        {
            StringBuilder? block = t_block;
            if (block == null)
            {
                return;
            }

            // the code between Begin and End threw.
            block.Append("============ ").Append(t_title).AppendLine(" INCOMPLETE ============");
            t_block = null;
            t_title = null;
            Write(ConsoleColor.Red, block.ToString());
        }

        private static void AppendHeader(StringBuilder text, string title)
        {
            text.Append("============ ").Append(title).AppendLine(" ============");
        }

        private static void AppendFooter(StringBuilder text, string title)
        {
            text.Append("============ ").Append(title).AppendLine(" Finished ============");
        }

        private static void AppendValue(StringBuilder text, string label, ReadOnlySpan<byte> value)
        {
            text.Append("  ").Append(label);
            text.Append(' ', Math.Max(1, kLabelWidth - label.Length));
            AppendBytes(text, value);
            text.AppendLine();
        }

        private static void AppendBytes(StringBuilder text, ReadOnlySpan<byte> value)
        {
            text.Append("Len=").Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':');

            if (value.IsEmpty)
            {
                text.Append("---");
                return;
            }

            if (FullValues || value.Length <= kShortLength)
            {
                AppendHex(text, value, "X2");
            }
            else
            {
                AppendHex(text, value[..kEdgeLength], "X2");
                text.Append("...");
                AppendHex(text, value[^kEdgeLength..], "X2");
            }

#if NET6_0_OR_GREATER
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(value, hash);
#else
            using var sha256 = SHA256.Create();
            ReadOnlySpan<byte> hash = sha256.ComputeHash(value.ToArray());
#endif
            text.Append(" #");
            AppendHex(text, hash[..kEdgeLength], "x2");
        }

        private static void AppendHex(StringBuilder text, ReadOnlySpan<byte> value, string format)
        {
            foreach (byte item in value)
            {
                text.Append(item.ToString(format, CultureInfo.InvariantCulture));
            }
        }

        private static void Write(ConsoleColor color, string text)
        {
            lock (s_lock)
            {
                if (WriteToConsole)
                {
                    Console.ForegroundColor = color;
                    Console.Out.Write(text);
                    Console.ResetColor();
                }

                TextWriter? writer = Writer;
                if (writer != null)
                {
                    writer.Write(text);
                    writer.Flush();
                }
            }
        }

        private static bool IsOn(string variable)
        {
            string? value = Environment.GetEnvironmentVariable(variable);
            return value is "1" ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsOff(string variable)
        {
            string? value = Environment.GetEnvironmentVariable(variable);
            return value is "0" ||
                string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
        }

        private static int ReadInt(string variable, int defaultValue)
        {
            return int.TryParse(
                Environment.GetEnvironmentVariable(variable),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int value) && value >= 0
                ? value
                : defaultValue;
        }

        private static StreamWriter? OpenFile(string variable)
        {
            string? path = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            try
            {
                return new StreamWriter(
                    new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                Console.Error.WriteLine("CryptoTrace: cannot open '" + path + "': " + e.Message);
                return null;
            }
        }

        private const int kLabelWidth = 28;
        private const int kShortLength = 16;
        private const int kEdgeLength = 4;
        private const int kMaxTrackedTokens = 4096;

        private static readonly object s_lock = new();
        private static readonly Dictionary<(uint ChannelId, uint TokenId, bool Sent), int> s_messageCounts = [];

        [ThreadStatic]
        private static StringBuilder? t_block;

        [ThreadStatic]
        private static string? t_title;

        [ThreadStatic]
        private static ConsoleColor t_color;

        [ThreadStatic]
        private static string? t_pending;
#endif
    }
}
