// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace Opc.Ua.PubSub.Tests.Compliance
{
    /// <summary>
    /// Independent reference implementations of the RawData field encoding
    /// (OPC 10000-14 §7.2.4.5.11) and of the PubSub-Aes256-CTR message
    /// security (§7.2.4.4.3), used to check what the publisher puts on the
    /// wire without going through the library.
    /// </summary>
    internal static class CttUadpWireFormat
    {
        /// <summary>
        /// RawData encoding of the current values of a test DataSet, what the
        /// CTT reads back with ReadMessageDataOfPublishedDataItems().
        /// </summary>
        public static byte[] EncodeRawData(CttTestDataSet dataSet, IReadOnlyList<Variant> values)
        {
            var bytes = new List<byte>();
            for (int i = 0; i < dataSet.Fields.Length; i++)
            {
                Variant value = values[i];
                byte[] buffer = new byte[8];
                switch (dataSet.Fields[i].Type)
                {
                    case BuiltInType.Byte:
                        bytes.Add((byte)value);
                        break;
                    case BuiltInType.Int16:
                        BinaryPrimitives.WriteInt16LittleEndian(buffer, (short)value);
                        bytes.AddRange(buffer.Take(2));
                        break;
                    case BuiltInType.UInt16:
                        BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)value);
                        bytes.AddRange(buffer.Take(2));
                        break;
                    case BuiltInType.Int32:
                        BinaryPrimitives.WriteInt32LittleEndian(buffer, (int)value);
                        bytes.AddRange(buffer.Take(4));
                        break;
                    case BuiltInType.UInt32:
                        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)value);
                        bytes.AddRange(buffer.Take(4));
                        break;
                    case BuiltInType.Int64:
                        BinaryPrimitives.WriteInt64LittleEndian(buffer, (long)value);
                        bytes.AddRange(buffer);
                        break;
                    case BuiltInType.UInt64:
                        BinaryPrimitives.WriteUInt64LittleEndian(buffer, (ulong)value);
                        bytes.AddRange(buffer);
                        break;
                    case BuiltInType.Float:
                        BinaryPrimitives.WriteInt32LittleEndian(
                            buffer, BitConverter.ToInt32(BitConverter.GetBytes((float)value), 0));
                        bytes.AddRange(buffer.Take(4));
                        break;
                    case BuiltInType.Double:
                        BinaryPrimitives.WriteInt64LittleEndian(
                            buffer, BitConverter.DoubleToInt64Bits((double)value));
                        bytes.AddRange(buffer);
                        break;
                    case BuiltInType.String:
                        // A String with MaxStringLength is a fixed block of the
                        // Int32 length and MaxStringLength bytes, padded with zeros.
                        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes((string)value!);
                        BinaryPrimitives.WriteInt32LittleEndian(buffer, utf8.Length);
                        bytes.AddRange(buffer.Take(4));
                        bytes.AddRange(utf8);
                        bytes.AddRange(new byte[CttUadpPublisherHarness.DefaultStringSize - utf8.Length]);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(dataSet));
                }
            }
            return [.. bytes];
        }

        /// <summary>
        /// Decodes RawData by the field types of the DataSetMetaData, like the
        /// CTT dissector fills MessageData.DataSetFields.
        /// </summary>
        public static List<(BuiltInType Type, Variant Value)> DecodeRawData(
            DataSetMetaDataType metaData,
            ReadOnlySpan<byte> data)
        {
            var fields = new List<(BuiltInType, Variant)>();
            int p = 0;
            foreach (FieldMetaData field in metaData.Fields)
            {
                var type = (BuiltInType)field.BuiltInType;
                ReadOnlySpan<byte> s = data[p..];
                Variant value = type switch
                {
                    BuiltInType.Byte => new Variant(s[0]),
                    BuiltInType.Int16 => new Variant(BinaryPrimitives.ReadInt16LittleEndian(s)),
                    BuiltInType.UInt16 => new Variant(BinaryPrimitives.ReadUInt16LittleEndian(s)),
                    BuiltInType.Int32 => new Variant(BinaryPrimitives.ReadInt32LittleEndian(s)),
                    BuiltInType.UInt32 => new Variant(BinaryPrimitives.ReadUInt32LittleEndian(s)),
                    BuiltInType.Int64 => new Variant(BinaryPrimitives.ReadInt64LittleEndian(s)),
                    BuiltInType.UInt64 => new Variant(BinaryPrimitives.ReadUInt64LittleEndian(s)),
                    BuiltInType.Float => new Variant(BitConverter.ToSingle(s[..4].ToArray(), 0)),
                    BuiltInType.Double => new Variant(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(s))),
                    BuiltInType.String => new Variant(System.Text.Encoding.UTF8.GetString(
                        s.Slice(4, BinaryPrimitives.ReadInt32LittleEndian(s)).ToArray())),
                    _ => throw new ArgumentOutOfRangeException(nameof(metaData))
                };
                fields.Add((type, value));
                p += CttTestDataSet.RawFieldSize(type);
            }
            if (p != data.Length)
            {
                throw new FormatException($"RawData has {data.Length} bytes, the metadata describes {p}.");
            }
            return fields;
        }

        /// <summary>Verifies the HMAC-SHA256 signature at the end of a signed NetworkMessage.</summary>
        public static bool VerifySignature(byte[] frame, byte[] signingKey)
        {
            int signedLength = frame.Length - UadpFrameDissector.SignatureLength;
            using var hmac = new HMACSHA256(signingKey);
            byte[] expected = hmac.ComputeHash(frame, 0, signedLength);
            return expected.AsSpan().SequenceEqual(frame.AsSpan(signedLength));
        }

        /// <summary>
        /// Decrypts the payload of an encrypted NetworkMessage with AES-CTR:
        /// counter block = KeyNonce (4) | MessageNonce (8) | BlockCounter
        /// (UInt32 big-endian, starting with 1).
        /// </summary>
        public static byte[] DecryptPayload(UadpDissectedMessage message, byte[] encryptingKey, byte[] keyNonce)
        {
            ReadOnlySpan<byte> cipher = message.Payload;
            byte[] plain = new byte[cipher.Length];
            byte[] counter = new byte[16];
            keyNonce.CopyTo(counter, 0);
            message.MessageNonce.CopyTo(counter, 4);
            using var aes = Aes.Create();
            aes.Key = encryptingKey;
            aes.Padding = PaddingMode.None;
#pragma warning disable CA5358 // ECB only encrypts the unique counter blocks of CTR.
            aes.Mode = CipherMode.ECB;
#pragma warning restore CA5358
            using ICryptoTransform encryptor = aes.CreateEncryptor();
            byte[] keyStream = new byte[16];
            uint block = 1;
            for (int offset = 0; offset < cipher.Length; offset += 16)
            {
                BinaryPrimitives.WriteUInt32BigEndian(counter.AsSpan(12), block++);
                encryptor.TransformBlock(counter, 0, 16, keyStream, 0);
                int count = Math.Min(16, cipher.Length - offset);
                for (int i = 0; i < count; i++)
                {
                    plain[offset + i] = (byte)(cipher[offset + i] ^ keyStream[i]);
                }
            }
            return plain;
        }
    }
}
