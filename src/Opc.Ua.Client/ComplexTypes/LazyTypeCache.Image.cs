// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Opc.Ua.Client.ComplexTypes;

namespace Opc.Ua.Client
{
    internal sealed partial class LazyTypeCache
    {
        private async Task<(Image Image, int RequestedCount)> DiscoverAsync(
            Image initial,
            ISession session,
            ArrayOf<ExpandedNodeId> ids,
            EncodingType encoding,
            bool speculative,
            CancellationToken ct)
        {
            EncodeableFactory candidate = initial.Registry.Fork();
            using var nodes = new NodeCache(
                new NodeCacheContext(session) { CheckDataTypeDefinitionStatus = true }, m_source.Telemetry)
            {
                ValueFetchLifetime = ct
            };
            using var resolver = new NodeCacheResolver(session, nodes, m_source.Telemetry, candidate.Builder)
            {
                MaxDictionaryTypes = m_options.MaxTypesPerLoad
            };
            ArrayOf<ExpandedNodeId> owners = ids;
            if (encoding != EncodingType.Json)
            {
                owners = await resolver.ResolveEncodingIdsAsync(ids, allowDataTypeIds: encoding == EncodingType.Xml, ct)
                    .ConfigureAwait(false);
                ExpandedNodeId[]? resolved = null;
                for (int i = 0; i < owners.Count; i++)
                {
                    if (owners[i].IsNull)
                    {
                        resolved ??= owners.Span.ToArray();
                        resolved[i] = ids[i];
                    }
                }
                if (resolved != null)
                {
                    owners = resolved;
                }
            }

            using var system = new ComplexTypeSystem(resolver, m_options.TypeBuilderFactory(), m_source.Telemetry);
            var discovery = new ComplexTypeSystem.DiscoveryBudget(m_options.MaxTypesPerLoad);
            await system.LoadOnDemandAsync(owners, m_options.MaxTypesPerLoad,
                allowDictionaryFallback: !speculative, ct, discovery).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            var aliases = new Dictionary<ExpandedNodeId, Registration>(initial.Aliases);
            int count = initial.Count;
            foreach (ExpandedNodeId id in system.GetDefinedDataTypeIds())
            {
                if (!candidate.TryGetType(id, out IType? type) ||
                    initial.Registry.TryGetType(type.XmlName, out _) ||
                    !candidate.TryGetType(type.XmlName, out IType? named) ||
                    !ReferenceEquals(type, named))
                {
                    throw InvalidAlias();
                }

                ExpandedNodeId binary = default;
                ExpandedNodeId xml = default;
                if (type is IEncodeableType structure)
                {
                    IEncodeable value = structure.CreateInstance();
                    if (value.TypeId != id)
                    {
                        throw InvalidAlias();
                    }
                    binary = value.BinaryEncodingId;
                    xml = value.XmlEncodingId;
                }
                var registration = new Registration(id, type, binary, xml,
                    Dependencies(system, id, type, session.NamespaceUris),
                    discovery.GetClassificationDependencies(
                        ComplexTypeSystem.GetLocalTypeId(id, session.NamespaceUris)));
                foreach (ExpandedNodeId alias in registration.Ids())
                {
                    if (initial.Factory.ContainsType(alias) ||
                        !aliases.TryAdd(alias, registration) ||
                        !candidate.TryGetType(alias, out IType? registered) ||
                        !ReferenceEquals(type, registered))
                    {
                        throw InvalidAlias();
                    }
                }
                count++;
            }

            // A server can advertise more than one DefaultBinary/DefaultXml target. Do not
            // publish any extra mappings the loader staged, including replacements of pinned ids.
            foreach (ExpandedNodeId id in candidate.KnownTypeIds)
            {
                if (!candidate.TryGetType(id, out IType? proposed) ||
                    !ReferenceEquals(proposed, aliases.TryGetValue(id, out Registration? alias)
                        ? alias.Type
                        : m_baseline.TryGetType(id, out IType? pinned) ? pinned : null))
                {
                    throw InvalidAlias();
                }
            }

            // An inverse edge alone is not proof: the owner's forward encoding and the actual
            // registration must both name the requested wire id, in the requested representation.
            for (int i = 0; i < ids.Count; i++)
            {
                if (!speculative &&
                    (!aliases.TryGetValue(ids[i], out Registration? registration) ||
                        registration.Id != owners[i] ||
                        !registration.Matches(new Key(ids[i], encoding))))
                {
                    throw InvalidAlias();
                }
            }
            var image = new Image(m_source, candidate, aliases, count);
            var requested = new Dictionary<ExpandedNodeId, Registration>();
            foreach (ExpandedNodeId id in ids)
            {
                Collect(image, id, requested);
            }
            // A warm field can hide a subtree that was not visited by the schema loader.
            // Union it with cold classification-only ancestors, which have no registration.
            foreach (Registration registration in requested.Values)
            {
                discovery.Charge(ComplexTypeSystem.GetLocalTypeId(registration.Id, session.NamespaceUris));
                foreach (NodeId dependency in registration.ClassificationDependencies)
                {
                    discovery.Charge(dependency);
                }
            }
            return (image, requested.Count);
        }

        private static ArrayOf<ExpandedNodeId> Dependencies(
            ComplexTypeSystem system, ExpandedNodeId id, IType type, NamespaceTable namespaces)
        {
            // The definition's field ids include dependencies already present in the starting
            // image, which a delta of factory keys or a walk of just the new definitions misses.
            DataTypeDefinition definition = type is IDataTypeDefinitionSource source
                ? source.GetDataTypeDefinition(namespaces)
                : system.GetDataTypeDefinitionsForDataType(id)[ExpandedNodeId.ToNodeId(id, namespaces)];
            if (definition is not StructureDefinition structure)
            {
                return [];
            }
            var edges = new HashSet<ExpandedNodeId>();
            foreach (StructureField field in structure.Fields)
            {
                if (field.DataType.NamespaceIndex != 0 || TypeInfo.GetBuiltInType(field.DataType) == BuiltInType.Null)
                {
                    edges.Add(Normalize(field.DataType, namespaces));
                }
            }
            return [.. edges];
        }

        private static ExpandedNodeId Normalize(ExpandedNodeId id, NamespaceTable namespaces)
        {
            NodeId local = ComplexTypeSystem.GetLocalTypeId(id, namespaces);
            return NodeId.ToExpandedNodeId(local, namespaces);
        }

        private static ServiceResultException InvalidAlias()
        {
            return new ServiceResultException(StatusCodes.BadDecodingError,
                "The type or its forward encoding conflicts with the requested wire id or an existing registration.");
        }

        private bool TablesGrew(IServiceMessageContext context)
        {
            return context.NamespaceUris.Count != m_source.NamespaceUris.Count ||
                context.ServerUris.Count != m_source.ServerUris.Count;
        }

        private void RefreshTables()
        {
            if (TablesGrew(m_image))
            {
                m_image = new Image(m_source, m_image.Registry, m_image.Aliases, m_image.Count);
            }
        }

        private bool TryUse(Key key)
        {
            if (!m_image.Aliases.TryGetValue(key.Id, out Registration? registration))
            {
                return m_image.Factory.ContainsEncodeableType(key.Id);
            }
            if (!registration.Matches(key))
            {
                throw InvalidAlias();
            }
            Touch(registration.Id, m_clock.GetTimestamp());
            return true;
        }

        private Image Combine(Image initial, Outcome[] completed, ArrayOf<ExpandedNodeId> ids, EncodingType encoding)
        {
            Image latest = completed[completed.Length - 1].Image!;
            bool complete = true;
            foreach (ExpandedNodeId id in ids)
            {
                if (!latest.Factory.ContainsEncodeableType(id))
                {
                    complete = false;
                    break;
                }
            }
            if (complete)
            {
                return latest;
            }

            // An earlier flight or a warm root can expire while the rest of this request
            // waits. Merge its held closure into a temporary image, not back into the LRU.
            var selected = new Dictionary<ExpandedNodeId, Registration>();
            foreach (ExpandedNodeId id in ids)
            {
                var key = new Key(Normalize(id, latest.NamespaceUris), encoding);
                if (!initial.Aliases.ContainsKey(key.Id) && initial.Factory.ContainsEncodeableType(key.Id))
                {
                    continue;
                }
                Image source = initial;
                foreach (Outcome outcome in completed)
                {
                    if (outcome.Image!.Aliases.ContainsKey(key.Id))
                    {
                        source = outcome.Image;
                        break;
                    }
                }
                if (!source.Aliases.TryGetValue(key.Id, out Registration? root) || !root.Matches(key))
                {
                    throw InvalidAlias();
                }
                Collect(source, root.Id, selected);
            }
            return Rebuild(selected);
        }

        private static void Collect(
            Image image, ExpandedNodeId id, Dictionary<ExpandedNodeId, Registration> selected)
        {
            var remaining = new Stack<ExpandedNodeId>();
            remaining.Push(id);
            while (remaining.Count != 0)
            {
                ExpandedNodeId next = remaining.Pop();
                if (image.Aliases.TryGetValue(next, out Registration? entry) && selected.TryAdd(entry.Id, entry))
                {
                    foreach (ExpandedNodeId dependency in entry.Dependencies)
                    {
                        remaining.Push(dependency);
                    }
                }
            }
        }

        private Image Rebuild(Dictionary<ExpandedNodeId, Registration> selected)
        {
            if (selected.Count == 0 && !TablesGrew(m_empty))
            {
                return m_empty;
            }
            EncodeableFactory registry = m_baseline.Fork();
            IEncodeableFactoryBuilder builder = registry.Builder;
            var aliases = new Dictionary<ExpandedNodeId, Registration>();
            foreach (Registration registration in selected.Values)
            {
                foreach (ExpandedNodeId id in registration.Ids())
                {
                    aliases.Add(id, registration);
                    if (registration.Type is IEncodeableType structure)
                    {
                        builder.AddEncodeableType(id, structure);
                    }
                    else
                    {
                        builder.AddEnumeratedType(id, (IEnumeratedType)registration.Type);
                    }
                }
            }
            builder.Commit();
            return new Image(m_source, registry, aliases, selected.Count);
        }

        private sealed record Registration(
            ExpandedNodeId Id,
            IType Type,
            ExpandedNodeId Binary,
            ExpandedNodeId Xml,
            ArrayOf<ExpandedNodeId> Dependencies,
            ArrayOf<NodeId> ClassificationDependencies)
        {
            public bool Matches(Key key)
            {
                return Type is IEncodeableType &&
                    key.Encoding switch
                        {
                            EncodingType.Binary => key.Id == Binary,
                            EncodingType.Xml => key.Id == Id || key.Id == Xml,
                            EncodingType.Json => key.Id == Id,
                            _ => false
                        };
            }

            public IEnumerable<ExpandedNodeId> Ids()
            {
                yield return Id;
                if (!Binary.IsNull)
                {
                    yield return Binary;
                }
                if (!Xml.IsNull)
                {
                    yield return Xml;
                }
            }
        }

        /// <summary>
        /// The private registry is never exposed to a decoder as a mutable factory. An outstanding
        /// reader keeps exactly this image and these namespace mappings through later publications.
        /// </summary>
        private sealed class Image : IServiceMessageContext, IEncodeableFactory
        {
            public Image(IServiceMessageContext source, EncodeableFactory registry,
                Dictionary<ExpandedNodeId, Registration> aliases, int count)
            {
                Registry = registry;
                Aliases = aliases;
                Count = count;
                NamespaceUris = new NamespaceTable(source.NamespaceUris);
                ServerUris = new StringTable(source.ServerUris);
                MaxStringLength = source.MaxStringLength;
                MaxByteStringLength = source.MaxByteStringLength;
                MaxArrayLength = source.MaxArrayLength;
                MaxMessageSize = source.MaxMessageSize;
                MaxEncodingNestingLevels = source.MaxEncodingNestingLevels;
                MaxDecoderRecoveries = source.MaxDecoderRecoveries;
                Telemetry = source.Telemetry;
            }

            public EncodeableFactory Registry { get; }
            public Dictionary<ExpandedNodeId, Registration> Aliases { get; }
            public int Count { get; }
            public NamespaceTable NamespaceUris { get; }
            public StringTable ServerUris { get; }
            public int MaxStringLength { get; }
            public int MaxByteStringLength { get; }
            public int MaxArrayLength { get; }
            public int MaxMessageSize { get; }
            public int MaxEncodingNestingLevels { get; }
            public int MaxDecoderRecoveries { get; }
            public ITelemetryContext Telemetry { get; }
            public IEncodeableFactory Factory => this;
            public IEnumerable<ExpandedNodeId> KnownTypeIds => Registry.KnownTypeIds;
            public IEncodeableFactoryBuilder Builder => throw new NotSupportedException("Read-only type image.");

            public bool TryGetEncodeableType(ExpandedNodeId typeId, [NotNullWhen(true)] out IEncodeableType? type)
            {
                return Registry.TryGetEncodeableType(typeId, out type) ||
                    Registry.TryGetEncodeableType(Alternate(typeId), out type);
            }

            public bool TryGetEnumeratedType(ExpandedNodeId typeId, [NotNullWhen(true)] out IEnumeratedType? type)
            {
                return Registry.TryGetEnumeratedType(typeId, out type) ||
                    Registry.TryGetEnumeratedType(Alternate(typeId), out type);
            }

            public bool TryGetType(XmlQualifiedName xmlName, [NotNullWhen(true)] out IType? type)
            {
                return Registry.TryGetType(xmlName, out type);
            }

            private ExpandedNodeId Alternate(ExpandedNodeId id)
            {
                if (id.ServerIndex != 0)
                {
                    return default;
                }
                return id.IsAbsolute
                    ? ExpandedNodeId.ToNodeId(id, NamespaceUris)
                    : NodeId.ToExpandedNodeId(id.InnerNodeId, NamespaceUris);
            }
        }
    }
}
