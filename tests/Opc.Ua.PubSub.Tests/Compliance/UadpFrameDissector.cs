// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace Opc.Ua.PubSub.Tests.Compliance
{
    /// <summary>
    /// A UADP NetworkMessage taken apart byte by byte, the way the CTT
    /// <c>UADPMessageDissector.js</c> does it. The dissector is written
    /// from the layout tables of OPC 10000-14 §7.2.4.4 and Annex A.2.4 and
    /// does not use the library decoder, so the compliance tests check the
    /// wire format and not the encoder against itself.
    /// </summary>
    internal sealed class UadpDissectedMessage
    {
        public required byte[] Raw { get; init; }

        /// <summary>
        /// NetworkMessage header (Table 154).
        /// </summary>
        public byte UadpVersionFlags { get; init; }
        public int UadpVersion => UadpVersionFlags & 0x0F;
        public bool PublisherIdFlag => (UadpVersionFlags & 0x10) != 0;
        public bool GroupHeaderFlag => (UadpVersionFlags & 0x20) != 0;
        public bool PayloadHeaderFlag => (UadpVersionFlags & 0x40) != 0;
        public bool ExtendedFlags1Flag => (UadpVersionFlags & 0x80) != 0;

        public byte ExtendedFlags1 { get; init; }
        public int PublisherIdType => ExtendedFlags1 & 0x07;
        public bool DataSetClassIdFlag => (ExtendedFlags1 & 0x08) != 0;
        public bool SecurityFlag => (ExtendedFlags1 & 0x10) != 0;
        public bool TimestampFlag => (ExtendedFlags1 & 0x20) != 0;
        public bool PicoSecondsFlag => (ExtendedFlags1 & 0x40) != 0;
        public bool ExtendedFlags2Flag => (ExtendedFlags1 & 0x80) != 0;

        public byte ExtendedFlags2 { get; init; }
        public bool ChunkMessage => (ExtendedFlags2 & 0x01) != 0;
        public int NetworkMessageType => (ExtendedFlags2 >> 2) & 0x07;

        public ulong? PublisherId { get; init; }
        public int NetworkMessageHeaderSize { get; init; }

        /// <summary>
        /// GroupHeader.
        /// </summary>
        public byte GroupFlags { get; init; }
        public ushort? WriterGroupId { get; init; }
        public uint? GroupVersion { get; init; }
        public ushort? NetworkMessageNumber { get; init; }
        public ushort? SequenceNumber { get; init; }
        public int GroupHeaderSize { get; init; }

        /// <summary>
        /// PayloadHeader.
        /// </summary>
        public ushort? ChunkDataSetWriterId { get; init; }
        public IReadOnlyList<ushort> PayloadHeaderWriterIds { get; init; } = [];

        /// <summary>
        /// SecurityHeader.
        /// </summary>
        public byte SecurityFlags { get; init; }
        public bool Signed => (SecurityFlags & 0x01) != 0;
        public bool Encrypted => (SecurityFlags & 0x02) != 0;
        public bool SecurityFooterFlag => (SecurityFlags & 0x04) != 0;
        public bool ForceKeyReset => (SecurityFlags & 0x08) != 0;
        public uint SecurityTokenId { get; init; }
        public byte NonceLength { get; init; }
        public byte[] MessageNonce { get; init; } = [];

        /// <summary>Offset of the first payload byte (end of all headers).</summary>
        public int PayloadOffset { get; init; }

        /// <summary>Length of the signature at the end of a signed message.</summary>
        public int SignatureLength { get; init; }

        /// <summary>
        /// Chunk payload (Table 159).
        /// </summary>
        public ushort ChunkMessageSequenceNumber { get; init; }
        public uint ChunkOffset { get; init; }
        public uint ChunkTotalSize { get; init; }
        public byte[] ChunkData { get; init; } = [];

        public ReadOnlySpan<byte> Payload => Raw.AsSpan(PayloadOffset, Raw.Length - PayloadOffset - SignatureLength);
    }

    /// <summary>A DataSetMessage of a UADP payload (Table 162).</summary>
    internal sealed class UadpDissectedDataSetMessage
    {
        public int Offset { get; init; }
        public byte DataSetFlags1 { get; init; }
        public bool Valid => (DataSetFlags1 & 0x01) != 0;
        public int FieldEncoding => (DataSetFlags1 >> 1) & 0x03;
        public bool SequenceNumberFlag => (DataSetFlags1 & 0x08) != 0;
        public bool StatusFlag => (DataSetFlags1 & 0x10) != 0;
        public bool MajorVersionFlag => (DataSetFlags1 & 0x20) != 0;
        public bool MinorVersionFlag => (DataSetFlags1 & 0x40) != 0;
        public bool DataSetFlags2Flag => (DataSetFlags1 & 0x80) != 0;
        public ushort? SequenceNumber { get; init; }
        public ushort? Status { get; init; }
        public int HeaderSize { get; init; }
        public required byte[] Data { get; init; }
        public int FrameSize => HeaderSize + Data.Length;
    }

    internal static class UadpFrameDissector
    {
        /// <summary>Length of the HMAC-SHA256 signature of the PubSub-Aes*-CTR policies.</summary>
        public const int SignatureLength = 32;

        /// <summary>
        /// True for NetworkMessages with a DataSetMessage payload (type 000),
        /// chunked or not; false for discovery messages.
        /// </summary>
        public static bool IsDataSetNetworkMessage(byte[] frame)
        {
            if (frame.Length < 2 || (frame[0] & 0x80) == 0 || (frame[1] & 0x80) == 0)
            {
                return frame.Length > 0;
            }
            int position = 2;
            return ((frame[position] >> 2) & 0x07) == 0;
        }

        public static UadpDissectedMessage Dissect(byte[] raw)
        {
            int p = 0;
            byte flags = raw[p++];
            byte ext1 = (flags & 0x80) != 0 ? raw[p++] : (byte)0;
            byte ext2 = (ext1 & 0x80) != 0 ? raw[p++] : (byte)0;
            ulong? publisherId = null;
            if ((flags & 0x10) != 0)
            {
                switch (ext1 & 0x07)
                {
                    case 0:
                        publisherId = raw[p++];
                        break;
                    case 1:
                        publisherId = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p));
                        p += 2;
                        break;
                    case 2:
                        publisherId = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p));
                        p += 4;
                        break;
                    case 3:
                        publisherId = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(p));
                        p += 8;
                        break;
                    default:
                        throw new NotSupportedException("String PublisherId is not used by the CTT CUs.");
                }
            }
            if ((ext1 & 0x08) != 0)
            {
                p += 16;
            }
            int networkMessageHeaderSize = p;

            byte groupFlags = 0;
            ushort? writerGroupId = null;
            uint? groupVersion = null;
            ushort? networkMessageNumber = null;
            ushort? sequenceNumber = null;
            int groupStart = p;
            if ((flags & 0x20) != 0)
            {
                groupFlags = raw[p++];
                if ((groupFlags & 0x01) != 0)
                {
                    writerGroupId = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p));
                    p += 2;
                }
                if ((groupFlags & 0x02) != 0)
                {
                    groupVersion = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p));
                    p += 4;
                }
                if ((groupFlags & 0x04) != 0)
                {
                    networkMessageNumber = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p));
                    p += 2;
                }
                if ((groupFlags & 0x08) != 0)
                {
                    sequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p));
                    p += 2;
                }
            }
            int groupHeaderSize = p - groupStart;

            bool chunk = (ext2 & 0x01) != 0;
            ushort? chunkWriterId = null;
            var writerIds = new List<ushort>();
            if ((flags & 0x40) != 0)
            {
                if (chunk)
                {
                    chunkWriterId = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p));
                    p += 2;
                }
                else
                {
                    int count = raw[p++];
                    for (int i = 0; i < count; i++)
                    {
                        writerIds.Add(BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p)));
                        p += 2;
                    }
                }
            }

            // Extended NetworkMessage header.
            if ((ext1 & 0x20) != 0)
            {
                p += 8;
            }
            if ((ext1 & 0x40) != 0)
            {
                p += 2;
            }
            if ((ext2 & 0x02) != 0)
            {
                int promotedSize = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(p));
                p += 2 + promotedSize;
            }

            byte securityFlags = 0;
            uint tokenId = 0;
            byte nonceLength = 0;
            byte[] nonce = [];
            if ((ext1 & 0x10) != 0)
            {
                securityFlags = raw[p++];
                tokenId = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(p));
                p += 4;
                nonceLength = raw[p++];
                nonce = raw.AsSpan(p, nonceLength).ToArray();
                p += nonceLength;
                if ((securityFlags & 0x04) != 0)
                {
                    p += 2;
                }
            }
            int signatureLength = (securityFlags & 0x01) != 0 ? SignatureLength : 0;

            var message = new UadpDissectedMessage
            {
                Raw = raw,
                UadpVersionFlags = flags,
                ExtendedFlags1 = ext1,
                ExtendedFlags2 = ext2,
                PublisherId = publisherId,
                NetworkMessageHeaderSize = networkMessageHeaderSize,
                GroupFlags = groupFlags,
                WriterGroupId = writerGroupId,
                GroupVersion = groupVersion,
                NetworkMessageNumber = networkMessageNumber,
                SequenceNumber = sequenceNumber,
                GroupHeaderSize = groupHeaderSize,
                ChunkDataSetWriterId = chunkWriterId,
                PayloadHeaderWriterIds = writerIds,
                SecurityFlags = securityFlags,
                SecurityTokenId = tokenId,
                NonceLength = nonceLength,
                MessageNonce = nonce,
                PayloadOffset = p,
                SignatureLength = signatureLength
            };
            if (!chunk || ((securityFlags & 0x02) != 0))
            {
                return message;
            }
            return WithChunkPayload(message, raw.AsSpan(p, raw.Length - p - signatureLength));
        }

        /// <summary>Parses the chunk payload fields of a decrypted chunk payload.</summary>
        public static UadpDissectedMessage WithChunkPayload(UadpDissectedMessage message, ReadOnlySpan<byte> payload)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(payload[10..]);
            return new UadpDissectedMessage
            {
                Raw = message.Raw,
                UadpVersionFlags = message.UadpVersionFlags,
                ExtendedFlags1 = message.ExtendedFlags1,
                ExtendedFlags2 = message.ExtendedFlags2,
                PublisherId = message.PublisherId,
                NetworkMessageHeaderSize = message.NetworkMessageHeaderSize,
                GroupFlags = message.GroupFlags,
                WriterGroupId = message.WriterGroupId,
                GroupVersion = message.GroupVersion,
                NetworkMessageNumber = message.NetworkMessageNumber,
                SequenceNumber = message.SequenceNumber,
                GroupHeaderSize = message.GroupHeaderSize,
                ChunkDataSetWriterId = message.ChunkDataSetWriterId,
                PayloadHeaderWriterIds = message.PayloadHeaderWriterIds,
                SecurityFlags = message.SecurityFlags,
                SecurityTokenId = message.SecurityTokenId,
                NonceLength = message.NonceLength,
                MessageNonce = message.MessageNonce,
                PayloadOffset = message.PayloadOffset,
                SignatureLength = message.SignatureLength,
                ChunkMessageSequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(payload),
                ChunkOffset = BinaryPrimitives.ReadUInt32LittleEndian(payload[2..]),
                ChunkTotalSize = BinaryPrimitives.ReadUInt32LittleEndian(payload[6..]),
                ChunkData = payload.Slice(14, length).ToArray()
            };
        }

        /// <summary>
        /// Splits a cleartext periodic-fixed payload (no PayloadHeader, so no
        /// Sizes array) into DataSetMessages, using the RawData sizes the
        /// subscriber knows from the DataSetMetaData, the way a fixed-layout
        /// subscriber does.
        /// </summary>
        public static List<UadpDissectedDataSetMessage> SplitFixedPayload(
            ReadOnlySpan<byte> payload,
            int payloadOffset,
            IReadOnlyList<int> rawSizes)
        {
            var messages = new List<UadpDissectedDataSetMessage>();
            int p = 0;
            foreach (int rawSize in rawSizes)
            {
                if (p >= payload.Length)
                {
                    break;
                }
                int start = p;
                byte flags1 = payload[p++];
                if ((flags1 & 0x80) != 0)
                {
                    p++;
                }
                ushort? sequenceNumber = null;
                if ((flags1 & 0x08) != 0)
                {
                    sequenceNumber = BinaryPrimitives.ReadUInt16LittleEndian(payload[p..]);
                    p += 2;
                }
                ushort? status = null;
                if ((flags1 & 0x10) != 0)
                {
                    status = BinaryPrimitives.ReadUInt16LittleEndian(payload[p..]);
                    p += 2;
                }
                if ((flags1 & 0x20) != 0)
                {
                    p += 4;
                }
                if ((flags1 & 0x40) != 0)
                {
                    p += 4;
                }
                int headerSize = p - start;
                byte[] data = payload.Slice(p, rawSize).ToArray();
                p += rawSize;
                messages.Add(new UadpDissectedDataSetMessage
                {
                    Offset = payloadOffset + start,
                    DataSetFlags1 = flags1,
                    SequenceNumber = sequenceNumber,
                    Status = status,
                    HeaderSize = headerSize,
                    Data = data
                });
            }
            if (p != payload.Length)
            {
                throw new FormatException(
                    $"Payload has {payload.Length - p} bytes after the last expected DataSetMessage.");
            }
            return messages;
        }
    }
}
