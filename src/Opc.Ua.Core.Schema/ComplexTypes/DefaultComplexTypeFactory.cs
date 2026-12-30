// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Xml;

namespace Opc.Ua
{
    /// <summary>
    /// Default complex type factory
    /// </summary>
    public sealed class DefaultComplexTypeFactory : IDiscardableTypeFactory
    {
        /// <inheritdoc/>
        public DefaultComplexTypeFactory()
        {
        }

        /// <inheritdoc/>
        public IComplexTypeBuilder Create(
            string targetNamespace,
            int targetNamespaceIndex,
            string? moduleName = null)
        {
            return new DefaultComplexTypeBuilder(
                this,
                targetNamespace,
                targetNamespaceIndex);
        }

        /// <inheritdoc/>
        public IReadOnlyList<IType> GetTypes()
        {
            return [.. m_types.Values];
        }

        /// <inheritdoc/>
        void IDiscardableTypeFactory.CommitType(QualifiedName name, IEncodeableType type)
        {
            m_pending.Remove(name);
        }

        /// <inheritdoc/>
        void IDiscardableTypeFactory.DiscardType(QualifiedName name, IEncodeableType? type)
        {
            if (m_pending.TryGetValue(name, out (IType Type, IType? Previous) pending) &&
                (type == null || ReferenceEquals(pending.Type, type)))
            {
                m_pending.Remove(name);
                if (pending.Previous == null)
                {
                    m_types.Remove(pending.Type.XmlName);
                }
                else
                {
                    m_types[pending.Type.XmlName] = pending.Previous;
                }
            }
        }

        /// <summary>
        /// Called when a new type was created during complex type system
        /// loading
        /// </summary>
        internal void OnTypeCreated(QualifiedName name, IType type)
        {
            if (type is IEncodeableType)
            {
                // A recursive structure can publish a placeholder before the final type.
                IType? previous = m_pending.TryGetValue(name, out (IType Type, IType? Previous) pending)
                    ? pending.Previous
                    : m_types.TryGetValue(type.XmlName, out IType? current) ? current : null;
                m_pending[name] = (type, previous);
            }
            m_types[type.XmlName] = type;
        }

        private readonly Dictionary<XmlQualifiedName, IType> m_types = [];
        private readonly Dictionary<QualifiedName, (IType Type, IType? Previous)> m_pending = [];
    }
}
