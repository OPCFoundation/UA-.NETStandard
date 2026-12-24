// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Encodes the authoritative checkpoint independently of OPC UA wire types and generated models.
    /// </summary>
    internal static class XRegistryCheckpointCodec
    {
        /// <summary>
        /// Maximum encoded checkpoint size supported by the local journal.
        /// </summary>
        internal const int MaxCheckpointBytes = 16 * 1024 * 1024;

        /// <summary>
        /// Writes one entry with exact keys and owned byte values.
        /// </summary>
        internal static byte[] Encode(
            XRegistryStateCheckpoint checkpoint,
            string payloadOwner,
            int payloadIndex = -1,
            ByteString payloadBytes = default)
        {
            using var body = new MemoryStream();
            using var writer = new BinaryWriter(body, s_utf8, leaveOpen: true);
            writer.Write(payloadBytes.IsNull ? 1 : 2);
            writer.Write(checkpoint.Revision.Registry.Identifier);
            writer.Write(payloadOwner);
            writer.Write(checkpoint.Revision.Number);
            writer.Write(checkpoint.Revision.DecisionId.ToByteArray());
            writer.Write(checkpoint.Manifest.Length);
            writer.Write(checkpoint.Manifest.Span.ToArray());

            ArrayOf<XRegistryCollectionAssignments> collections = checkpoint.AllocationCollections;
            writer.Write(collections.Count);
            foreach (XRegistryCollectionAssignments collection in collections)
            {
                bool isResource = collection.Collection.Owner.Role == XRegistryEntityRole.Group;
                writer.Write(isResource ? (byte)1 : (byte)0);
                if (isResource)
                {
                    WriteGroup(writer, collection.Collection.Owner);
                }
                writer.Write(collection.Collection.Name);
                ArrayOf<XRegistrySourceAssignment> assignments = collection.Assignments;
                writer.Write(assignments.Count);
                foreach (XRegistrySourceAssignment assignment in assignments)
                {
                    writer.Write(assignment.AuthorityKey);
                    writer.Write(assignment.Identifier);
                }
            }
            writer.Write(checkpoint.Payloads.Count);
            foreach (XRegistryPayloadReference payload in checkpoint.Payloads)
            {
                XRegistryEntityKey resource = payload.Version.Parent!;
                WriteGroup(writer, resource.Parent!);
                writer.Write(resource.OwningCollection!.Name);
                writer.Write(resource.Identifier);
                writer.Write(payload.Version.Identifier);
                writer.Write(payload.ResourceStoreKey);
                writer.Write(payload.Length);
                writer.Write(payload.Sha256.Span.ToArray());
            }
            if (body.Length + (payloadBytes.IsNull ? 0L : sizeof(int) + (long)payloadBytes.Length) >
                MaxCheckpointBytes)
            {
                throw new InvalidDataException("The encoded xRegistry checkpoint exceeds the journal limit.");
            }
            if (!payloadBytes.IsNull)
            {
                writer.Write(payloadIndex);
                writer.Write(payloadBytes.Span.ToArray());
            }
            return body.ToArray();
        }

        /// <summary>
        /// Decodes a validated frame, rejecting foreign roots, payload owners and malformed evidence.
        /// </summary>
        internal static XRegistryStateCheckpoint Decode(
            byte[] bytes,
            XRegistryEntityKey registry,
            string payloadOwner,
            out int payloadIndex,
            out int payloadOffset)
        {
            payloadIndex = -1;
            payloadOffset = -1;
            try
            {
                using var body = new MemoryStream(bytes, writable: false);
                using var reader = new BinaryReader(body, s_utf8, leaveOpen: false);
                int format = reader.ReadInt32();
                if (format is not (1 or 2) ||
                    !string.Equals(reader.ReadString(), registry.Identifier, StringComparison.Ordinal) ||
                    !string.Equals(reader.ReadString(), payloadOwner, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Checkpoint format, Registry or payload owner does not match.");
                }
                var revision = new XRegistryStateRevision(
                    registry, reader.ReadUInt64(), new Guid(ReadBytes(reader, 16)));
                var manifest = ByteString.From(ReadBytes(reader, ReadCount(reader)));
                var collections = new XRegistryCollectionAssignments[ReadCount(reader)];
                for (int i = 0; i < collections.Length; i++)
                {
                    XRegistryCollectionKey collection = reader.ReadByte() switch
                    {
                        0 => XRegistryCollectionKey.ForGroups(registry, reader.ReadString()),
                        1 => XRegistryCollectionKey.ForResources(ReadGroup(reader, registry), reader.ReadString()),
                        _ => throw new InvalidDataException("Invalid checkpoint collection owner role.")
                    };
                    var rows = new XRegistrySourceAssignment[ReadCount(reader)];
                    for (int row = 0; row < rows.Length; row++)
                    {
                        rows[row] = new XRegistrySourceAssignment(reader.ReadString(), reader.ReadString());
                    }
                    collections[i] = new XRegistryCollectionAssignments(
                        collection, new ArrayOf<XRegistrySourceAssignment>(rows));
                }
                var payloads = new XRegistryPayloadReference[ReadCount(reader)];
                for (int i = 0; i < payloads.Length; i++)
                {
                    var collection = XRegistryCollectionKey.ForResources(
                        ReadGroup(reader, registry), reader.ReadString());
                    var resource = XRegistryEntityKey.CreateResource(collection, reader.ReadString());
                    var version = XRegistryEntityKey.CreateVersion(resource, reader.ReadString());
                    payloads[i] = new XRegistryPayloadReference(
                        version, reader.ReadString(), reader.ReadInt64(), ByteString.From(ReadBytes(reader, 32)));
                }
                if (format == 2)
                {
                    payloadIndex = reader.ReadInt32();
                    payloadOffset = checked((int)body.Position);
                    if (payloadIndex < 0 || payloadIndex >= payloads.Length)
                    {
                        throw new InvalidDataException("The staged payload does not identify a checkpoint reference.");
                    }
                    XRegistryPayloadReference payload = payloads[payloadIndex];
                    if (payload.Length != body.Length - payloadOffset ||
                        !payload.Sha256.Span.SequenceEqual(Hash(bytes.AsSpan(payloadOffset))))
                    {
                        throw new InvalidDataException("The staged payload length or checksum does not match.");
                    }
                    body.Position = body.Length;
                }
                if (body.Position != body.Length)
                {
                    throw new InvalidDataException("Unexpected trailing checkpoint data.");
                }
                return new XRegistryStateCheckpoint(
                    revision,
                    manifest,
                    new ArrayOf<XRegistryPayloadReference>(payloads),
                    new ArrayOf<XRegistryCollectionAssignments>(collections));
            }
            catch (Exception e) when (e is ArgumentException or EndOfStreamException or FormatException)
            {
                throw new InvalidDataException("Invalid or incomplete xRegistry checkpoint evidence.", e);
            }
        }

        /// <summary>
        /// Computes the journal frame checksum.
        /// </summary>
        internal static byte[] Hash(ReadOnlySpan<byte> bytes)
        {
#if NET5_0_OR_GREATER
            return SHA256.HashData(bytes);
#else
            using var sha = SHA256.Create();
            return sha.ComputeHash(bytes.ToArray());
#endif
        }

        private static void WriteGroup(BinaryWriter writer, XRegistryEntityKey group)
        {
            writer.Write(group.OwningCollection!.Name);
            writer.Write(group.Identifier);
        }

        private static XRegistryEntityKey ReadGroup(BinaryReader reader, XRegistryEntityKey registry)
        {
            var collection = XRegistryCollectionKey.ForGroups(registry, reader.ReadString());
            return XRegistryEntityKey.CreateGroup(collection, reader.ReadString());
        }

        private static int ReadCount(BinaryReader reader)
        {
            int count = reader.ReadInt32();
            if (count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position)
            {
                throw new InvalidDataException("Invalid checkpoint count.");
            }
            return count;
        }

        private static byte[] ReadBytes(BinaryReader reader, int length)
        {
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
            {
                throw new EndOfStreamException();
            }
            return bytes;
        }

        private static readonly UTF8Encoding s_utf8 = new(false, true);
    }
}
