// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// A versioned, exact encoding of typed Proxy binding and standalone Group records for a policy that owns
    /// the manifest. Format 1 holds Proxy bindings only; format 2 adds Group records ahead of them.
    /// The encoding is a record set, not a manifest: a policy embeds it in its own manifest framing.
    /// </summary>
    public static class XRegistryProxyBindingCodec
    {
        /// <summary>
        /// Encodes the binding records. Every NodeId must round-trip exactly through its portable text form.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// A binding belongs to another Registry, a Proxy key is repeated, or a NodeId is not exactly portable.
        /// </exception>
        public static ByteString Encode(XRegistryEntityKey registry, ArrayOf<XRegistryProxyBinding> bindings)
        {
            return Write(registry, groups: null, bindings);
        }

        /// <summary>
        /// Encodes the typed standalone Group records followed by the Proxy binding records.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// A record belongs to another Registry, a key is repeated, or a NodeId is not exactly portable.
        /// </exception>
        public static ByteString Encode(
            XRegistryEntityKey registry,
            ArrayOf<XRegistryGroupBinding> groups,
            ArrayOf<XRegistryProxyBinding> bindings)
        {
            return Write(registry, groups, bindings);
        }

        /// <summary>
        /// Decodes exactly the standalone Group records of a record set produced by either encoder. A record set
        /// without Group records yields an empty set.
        /// </summary>
        /// <exception cref="InvalidDataException">The record set is malformed, truncated or contradictory.</exception>
        public static ArrayOf<XRegistryGroupBinding> DecodeGroups(XRegistryEntityKey registry, ByteString data)
        {
            return Read(registry, data).Groups;
        }

        /// <summary>
        /// Returns the records with <paramref name="group"/> replacing any record for the same Group key.
        /// </summary>
        public static ArrayOf<XRegistryGroupBinding> WithGroup(
            ArrayOf<XRegistryGroupBinding> groups,
            XRegistryGroupBinding group)
        {
            if (group is null)
            {
                throw new ArgumentNullException(nameof(group));
            }
            var updated = new List<XRegistryGroupBinding>(groups.Count + 1);
            foreach (XRegistryGroupBinding existing in groups)
            {
                if (existing.Group != group.Group)
                {
                    updated.Add(existing);
                }
            }
            updated.Add(group);
            return [.. updated];
        }

        private static ByteString Write(
            XRegistryEntityKey registry,
            ArrayOf<XRegistryGroupBinding>? groups,
            ArrayOf<XRegistryProxyBinding> bindings)
        {
            if (registry is null)
            {
                throw new ArgumentNullException(nameof(registry));
            }
            using var body = new MemoryStream();
            using (var writer = new BinaryWriter(body, s_utf8, leaveOpen: true))
            {
                writer.Write(kMagic);
                writer.Write(groups is null ? kFormat : kGroupFormat);
                if (groups is { } records)
                {
                    writer.Write(records.Count);
                    var groupKeys = new HashSet<XRegistryEntityKey>();
                    foreach (XRegistryGroupBinding group in records)
                    {
                        if (group is null || group.Group.Registry != registry || !groupKeys.Add(group.Group))
                        {
                            throw new ArgumentException(
                                "Each Group record must belong to the Registry and have a distinct key.",
                                nameof(groups));
                        }
                        writer.Write(group.Group.OwningCollection!.Name);
                        writer.Write(group.Group.Identifier);
                        writer.Write(group.AuthorityKey);
                    }
                }
                writer.Write(bindings.Count);
                var seen = new HashSet<XRegistryEntityKey>();
                foreach (XRegistryProxyBinding binding in bindings)
                {
                    if (binding is null || binding.Proxy.Registry != registry || !seen.Add(binding.Proxy))
                    {
                        throw new ArgumentException(
                            "Each binding must belong to the Registry and have a distinct Proxy key.",
                            nameof(bindings));
                    }
                    XRegistryEntityKey group = binding.Proxy.Parent!;
                    writer.Write(group.OwningCollection!.Name);
                    writer.Write(group.Identifier);
                    writer.Write(binding.Proxy.OwningCollection!.Name);
                    writer.Write(binding.Proxy.Identifier);
                    XRegistryFederationTarget target = binding.Target;
                    OriginDataType origin = target.OriginRegistry;
                    writer.Write(origin.OriginUri ?? string.Empty);
                    writer.Write(origin.ServerUri ?? string.Empty);
                    WriteNodeId(writer, origin.RegistryNodeId);
                    writer.Write(target.ServerUri);
                    WriteNodeId(writer, target.ResourceNodeId);
                    writer.Write(target.ResourceXid);
                    writer.Write(binding.EndpointUrl);
                    writer.Write(binding.Format);
                    writer.Write(binding.AuthorityKey);
                }
            }
            return ByteString.From(body.ToArray());
        }

        /// <summary>
        /// Decodes exactly the Proxy bindings of a record set produced by either encoder, revalidating every target.
        /// </summary>
        /// <exception cref="InvalidDataException">The record set is malformed, truncated or contradictory.</exception>
        public static ArrayOf<XRegistryProxyBinding> Decode(XRegistryEntityKey registry, ByteString data)
        {
            return Read(registry, data).Proxies;
        }

        private static (ArrayOf<XRegistryGroupBinding> Groups, ArrayOf<XRegistryProxyBinding> Proxies) Read(
            XRegistryEntityKey registry,
            ByteString data)
        {
            if (registry is null)
            {
                throw new ArgumentNullException(nameof(registry));
            }
            if (data.IsNull)
            {
                throw new InvalidDataException("The Proxy binding records are absent.");
            }
            try
            {
                using var reader = new BinaryReader(new MemoryStream(data.Span.ToArray()), s_utf8);
                int format = reader.ReadInt32() == kMagic ? reader.ReadInt32() : -1;
                if (format is not kFormat and not kGroupFormat)
                {
                    throw new InvalidDataException("Unsupported Proxy binding record format.");
                }
                var groups = new List<XRegistryGroupBinding>();
                if (format == kGroupFormat)
                {
                    int groupCount = reader.ReadInt32();
                    if (groupCount < 0 || groupCount > reader.BaseStream.Length - reader.BaseStream.Position)
                    {
                        throw new InvalidDataException("Invalid Group record count.");
                    }
                    var groupKeys = new HashSet<XRegistryEntityKey>();
                    for (int index = 0; index < groupCount; index++)
                    {
                        var key = XRegistryEntityKey.CreateGroup(
                            XRegistryCollectionKey.ForGroups(registry, reader.ReadString()), reader.ReadString());
                        if (!groupKeys.Add(key))
                        {
                            throw new InvalidDataException("A Group key is recorded twice.");
                        }
                        groups.Add(new XRegistryGroupBinding(key, reader.ReadString()));
                    }
                }
                int count = reader.ReadInt32();
                if (count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position)
                {
                    throw new InvalidDataException("Invalid Proxy binding count.");
                }
                var bindings = new XRegistryProxyBinding[count];
                var seen = new HashSet<XRegistryEntityKey>();
                for (int index = 0; index < count; index++)
                {
                    var group = XRegistryEntityKey.CreateGroup(
                        XRegistryCollectionKey.ForGroups(registry, reader.ReadString()), reader.ReadString());
                    var proxy = XRegistryEntityKey.CreateResource(
                        XRegistryCollectionKey.ForResources(group, reader.ReadString()), reader.ReadString());
                    var origin = new OriginDataType
                    {
                        OriginUri = reader.ReadString(),
                        ServerUri = reader.ReadString(),
                        RegistryNodeId = ReadNodeId(reader)
                    };
                    var target = new XRegistryFederationTarget(
                        origin, reader.ReadString(), ReadNodeId(reader), reader.ReadString());
                    bindings[index] = new XRegistryProxyBinding(
                        proxy, target, reader.ReadString(), reader.ReadString(), reader.ReadString());
                    if (!seen.Add(proxy))
                    {
                        throw new InvalidDataException("A Proxy key is recorded twice.");
                    }
                }
                if (reader.BaseStream.Position != reader.BaseStream.Length)
                {
                    throw new InvalidDataException("Unexpected data after the Proxy binding records.");
                }
                return ([.. groups], bindings);
            }
            catch (Exception e) when (e is EndOfStreamException or ArgumentException or FormatException or
                ServiceResultException)
            {
                throw new InvalidDataException("The Proxy binding records are invalid.", e);
            }
        }

        /// <summary>
        /// Returns the records with <paramref name="binding"/> replacing any record for the same Proxy key.
        /// </summary>
        public static ArrayOf<XRegistryProxyBinding> With(
            ArrayOf<XRegistryProxyBinding> bindings,
            XRegistryProxyBinding binding)
        {
            if (binding is null)
            {
                throw new ArgumentNullException(nameof(binding));
            }
            var updated = new List<XRegistryProxyBinding>(bindings.Count + 1);
            foreach (XRegistryProxyBinding existing in bindings)
            {
                if (existing.Proxy != binding.Proxy)
                {
                    updated.Add(existing);
                }
            }
            updated.Add(binding);
            return [.. updated];
        }

        private static void WriteNodeId(BinaryWriter writer, ExpandedNodeId nodeId)
        {
            if (nodeId.IsNull)
            {
                writer.Write(string.Empty);
                return;
            }
            string text = nodeId.ToString();
            if (text.Length == 0 ||
                nodeId.ServerIndex != 0 ||
                nodeId.NamespaceIndex != 0 ||
                ExpandedNodeId.Parse(text) != nodeId)
            {
                throw new ArgumentException("A NodeId does not round-trip exactly in portable form.", nameof(nodeId));
            }
            writer.Write(text);
        }

        private static ExpandedNodeId ReadNodeId(BinaryReader reader)
        {
            string text = reader.ReadString();
            return text.Length == 0 ? ExpandedNodeId.Null : ExpandedNodeId.Parse(text);
        }

        private const int kMagic = 0x42505258;
        private const int kFormat = 1;
        private const int kGroupFormat = 2;
        private static readonly UTF8Encoding s_utf8 = new(false, true);
    }
}
