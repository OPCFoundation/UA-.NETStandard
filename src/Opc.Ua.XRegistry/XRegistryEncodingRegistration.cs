// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;

namespace Opc.Ua.XRegistry
{
    /// <summary>
    /// Registers the encodings of the compiled xRegistry model.
    /// </summary>
    public static class XRegistryEncodingRegistration
    {
        /// <summary>
        /// Ensures a factory knows the generated xRegistry types without requiring a type
        /// identifier that may differ between model editions.
        /// </summary>
        /// <param name="factory">The factory to populate.</param>
        /// <exception cref="ArgumentNullException"><paramref name="factory"/> is null.</exception>
        public static void EnsureXRegistryTypes(this IEncodeableFactory factory)
        {
            if (factory == null)
            {
                throw new ArgumentNullException(nameof(factory));
            }
            foreach (ExpandedNodeId id in s_generatedIds)
            {
                if (factory.TryGetType(id, out _))
                {
                    continue;
                }
                IEncodeableFactoryBuilder builder = factory.Builder.AddOpcUaXRegistry();
                if (builder is IAdditiveEncodeableFactoryBuilder additive)
                {
                    additive.CommitIfAbsent();
                }
                else
                {
                    builder.Commit();
                }
                return;
            }
        }

        private static ArrayOf<ExpandedNodeId> GetGeneratedIds()
        {
            IEncodeableFactory factory = EncodeableFactory.Create();
            factory.Builder.AddOpcUaXRegistry().Commit();
            return factory.KnownTypeIds
                .Where(static id => id.NamespaceUri == XRegistryWellKnown.XRegistryNamespaceUri)
                .ToArrayOf();
        }

        private static readonly ArrayOf<ExpandedNodeId> s_generatedIds = GetGeneratedIds();
    }
}
