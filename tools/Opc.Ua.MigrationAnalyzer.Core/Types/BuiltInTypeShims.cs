// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Xml;

namespace Opc.Ua
{
    /// <summary>
    /// Migration shims for the <see cref="NodeId"/> and
    /// <see cref="ExpandedNodeId"/> members removed in 2.1.
    /// </summary>
    public static class NodeIdShims
    {
        extension(NodeId nodeId)
        {
            /// <summary>
            /// The identifier as a boxed object.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use TryGetValue<T> to get strongly typed identifier values or " +
                "consider using IdentifierAsString if you want to stringify the identifier." +
                MigrationShim.Guide)]
            public object Identifier => GetIdentifier(nodeId);

            /// <summary>
            /// Returns a copy of the node id with a new namespace index.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "NodeId is a readonly struct You must store the returned value. " +
                "Use WithNamespaceIndex to use clearer semantics." + MigrationShim.Guide)]
            public NodeId SetNamespaceIndex(ushort value)
            {
                return nodeId.WithNamespaceIndex(value);
            }
        }

        extension(NodeId)
        {
            /// <summary>
            /// Converts an identifier and a namespace URI to a local node id.
            /// </summary>
            /// <exception cref="ServiceResultException">The namespace
            /// cannot be found or the identifier type is not supported.</exception>
            [Obsolete(MigrationShim.Removed + "Use typed NodeId.Create() method instead." +
                MigrationShim.Guide)]
            public static NodeId Create(
                object identifier,
                string namespaceUri,
                NamespaceTable namespaceTable)
            {
                return identifier switch
                {
                    uint numeric => NodeId.Create(numeric, namespaceUri, namespaceTable),
                    string text => NodeId.Create(text, namespaceUri, namespaceTable),
                    Guid guid => NodeId.Create(guid, namespaceUri, namespaceTable),
                    Uuid uuid => NodeId.Create((Guid)uuid, namespaceUri, namespaceTable),
                    ByteString opaque => NodeId.Create(opaque, namespaceUri, namespaceTable),
                    byte[] bytes => NodeId.Create(
                        ByteString.From(bytes), namespaceUri, namespaceTable),
                    _ => throw ServiceResultException.Create(
                        StatusCodes.BadNodeIdInvalid,
                        "Identifier type {0} is not supported.",
                        identifier?.GetType().Name ?? "null")
                };
            }
        }

        extension(ExpandedNodeId nodeId)
        {
            /// <summary>
            /// The identifier as a boxed object.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use TryGetValue<T> to get strongly typed identifier values or " +
                "consider using IdentifierAsString if you want to stringify the identifier." +
                MigrationShim.Guide)]
            public object? Identifier =>
                nodeId.InnerNodeId.IsNull ? null : GetIdentifier(nodeId.InnerNodeId);
        }

        private static object GetIdentifier(NodeId nodeId)
        {
            if (nodeId.TryGetValue(out uint numeric))
            {
                return numeric;
            }
            if (nodeId.TryGetValue(out string text))
            {
                return text;
            }
            if (nodeId.TryGetValue(out Guid guid))
            {
                return guid;
            }
            if (nodeId.TryGetValue(out ByteString opaque))
            {
                return opaque;
            }
            throw ServiceResultException.Unexpected(
                $"Unexpected IdType value {nodeId.IdType}.");
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="Variant"/> and
    /// <see cref="TypeInfo"/> members removed in 2.1.
    /// </summary>
    public static class VariantShims
    {
        extension(Variant variant)
        {
            /// <summary>
            /// The value as a boxed object, boxed the way 2.0 did.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use TryGet pattern to access values or AsBoxedObject." + MigrationShim.Guide)]
            public object? Value => variant.AsBoxedObject(Variant.BoxingBehavior.Legacy);
        }

        extension(TypeInfo)
        {
            /// <summary>
            /// Returns the type information of a variant.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use TypeInfo property on Variant value directly" + MigrationShim.Guide)]
            public static TypeInfo Construct(Variant value)
            {
                return value.TypeInfo;
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="DataValue"/> members removed in 2.1.
    /// </summary>
    public static class DataValueShims
    {
        extension(DataValue dataValue)
        {
            /// <summary>
            /// The value as a boxed object, boxed the way 2.0 did.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use WrappedValue to access The value." +
                MigrationShim.Guide)]
            public object? Value =>
                dataValue.WrappedValue.AsBoxedObject(Variant.BoxingBehavior.Legacy);

            /// <summary>
            /// Gets the value, or the default for a bad status.
            /// </summary>
            /// <exception cref="ServiceResultException">The value is not of
            /// type <typeparamref name="T"/>.</exception>
            /// <typeparam name="T">The expected value type.</typeparam>
            [Obsolete(MigrationShim.Removed + "Use WrappedValue and Variant API" +
                MigrationShim.Guide)]
            public T? GetValueOrDefault<T>()
            {
                // return default for a DataValue with bad status code.
                if (StatusCode.IsBad(dataValue.StatusCode))
                {
                    return default;
                }

                Variant wrapped = dataValue.WrappedValue;
                if (!wrapped.IsNull)
                {
                    if (wrapped.TryGetValue(out ExtensionObject extension) &&
                        extension.TryGetValue(out IEncodeable? encodeable) &&
                        encodeable is T typedBody)
                    {
                        return typedBody;
                    }
                    else if (wrapped.TryCastTo(out T typed))
                    {
                        return typed;
                    }

                    throw ServiceResultException.Create(
                        StatusCodes.BadTypeMismatch,
                        "DataValue is not of type {0}.",
                        typeof(T).Name);
                }

                // a null value for a value type should throw
                if (typeof(T).IsValueType)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadTypeMismatch,
                        "DataValue is null and not of value type {0}.",
                        typeof(T).Name);
                }

                return default;
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="ExtensionObject"/> members removed
    /// in 2.1.
    /// </summary>
    public static class ExtensionObjectShims
    {
        extension(ExtensionObject extensionObject)
        {
            /// <summary>
            /// The body: an <see cref="IEncodeable"/>, an XML element, a JSON
            /// string or the binary encoding, or <see langword="null"/>.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use TryGetAsXXX API for type safe access to body." + MigrationShim.Guide)]
            public object? Body
            {
                get
                {
                    if (extensionObject.TryGetValue(out IEncodeable? encodeable))
                    {
                        return encodeable;
                    }
                    if (extensionObject.TryGetAsBinary(out ByteString binary))
                    {
                        return binary;
                    }
                    if (extensionObject.TryGetAsXml(out XmlElement xml))
                    {
                        return xml;
                    }
                    if (extensionObject.TryGetAsJson(out string? json))
                    {
                        return json;
                    }
                    return null;
                }
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="StatusCode"/> members removed in 2.1.
    /// </summary>
    public static class StatusCodeShims
    {
        extension(StatusCode)
        {
            /// <summary>
            /// Returns the symbolic name of a well-known status code.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use SymbolicId property directly." +
                MigrationShim.Guide)]
            public static string? LookupSymbolicId(uint code)
            {
                return StatusCode.TryGetInternedStatusCode(code, out StatusCode s) ?
                    s.SymbolicId :
                    null;
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="ServiceResult"/> members removed in 2.1.
    /// </summary>
    public static class ServiceResultShims
    {
        extension(ServiceResult)
        {
            /// <summary>
            /// Returns the symbolic name of a well-known status code.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use Status code type with symbolic id directly." +
                MigrationShim.Guide)]
            public static string? LookupSymbolicId(uint code)
            {
                return StatusCode.LookupSymbolicId(code);
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="ServiceMessageContext"/> members
    /// removed in 2.1.
    /// </summary>
    public static class ServiceMessageContextShims
    {
        private static readonly Lazy<ServiceMessageContext> s_globalContext =
            new(() => ServiceMessageContext.Create(MigrationShim.Telemetry), true);

        extension(ServiceMessageContext)
        {
            /// <summary>
            /// A process-wide message context with the default encodeable
            /// factory, created on first use with
            /// <see cref="MigrationShim.Telemetry"/>.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use CreateEmpty() to create an empty context or a copy of an existing one for a scope." +
                MigrationShim.Guide)]
            public static ServiceMessageContext GlobalContext => s_globalContext.Value;

            /// <summary>
            /// The same context as <c>GlobalContext</c>; setting it has no effect,
            /// as in 2.0.
            /// </summary>
            [Obsolete(MigrationShim.Removed +
                "Use CreateEmpty() to create an empty context or a copy of an existing one for a scope." +
                MigrationShim.Guide)]
            public static ServiceMessageContext ThreadContext
            {
                get => s_globalContext.Value;
                set
                {
                }
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="Attributes"/> helpers removed in 2.1.
    /// </summary>
    public static class AttributesShims
    {
        extension(Attributes)
        {
            /// <summary>
            /// Returns the browse names of all attributes.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use BrowseNames property instead." +
                MigrationShim.Guide)]
            public static string[] GetBrowseNames()
            {
                return [.. Attributes.BrowseNames];
            }

            /// <summary>
            /// Returns the ids of all attributes.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use Identifiers property instead." +
                MigrationShim.Guide)]
            public static System.Collections.Generic.IEnumerable<uint> GetIdentifiers()
            {
                return [.. Attributes.Identifiers];
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="DataTypes"/> helpers removed in 2.1.
    /// </summary>
    public static class DataTypesShims
    {
        extension(DataTypes)
        {
            /// <summary>
            /// Returns the browse names of the well-known data types.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use BrowseNames property instead." +
                MigrationShim.Guide)]
            public static string[] GetBrowseNames()
            {
                return [.. DataTypes.BrowseNames];
            }
        }
    }

    /// <summary>
    /// Migration shims for the <see cref="ReferenceTypes"/> helpers removed in 2.1.
    /// </summary>
    public static class ReferenceTypesShims
    {
        extension(ReferenceTypes)
        {
            /// <summary>
            /// Returns the browse names of the well-known reference types.
            /// </summary>
            [Obsolete(MigrationShim.Removed + "Use BrowseNames property instead." +
                MigrationShim.Guide)]
            public static string[] GetBrowseNames()
            {
                return [.. ReferenceTypes.BrowseNames];
            }
        }
    }
}
