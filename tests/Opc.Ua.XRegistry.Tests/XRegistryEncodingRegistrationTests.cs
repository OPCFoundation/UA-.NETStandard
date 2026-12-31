// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Linq;
using NUnit.Framework;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Verifies registration with fresh and partially populated session factories.
    /// </summary>
    [TestFixture]
    public sealed class XRegistryEncodingRegistrationTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void EnsureXRegistryTypesCompletesTheModelWithoutReplacingAnExistingRegistration(bool partial)
        {
            IEncodeableFactory generated = EncodeableFactory.Create();
            generated.Builder.AddOpcUaXRegistry().Commit();
            ExpandedNodeId[] ids = generated.KnownTypeIds
                .Where(static id => id.NamespaceUri == XRegistryWellKnown.XRegistryNamespaceUri)
                .ToArray();
            ExpandedNodeId structureId = ids.First(id => generated.ContainsEncodeableType(id));
            IEncodeableFactory session = EncodeableFactory.Create();
            IEncodeableType? existingType = null;
            if (partial)
            {
                Assert.That(session.TryGetEncodeableType(Opc.Ua.DataTypeIds.Argument, out existingType), Is.True);
                session.Builder.AddEncodeableType(structureId, existingType!).Commit();
            }

            session.EnsureXRegistryTypes();
            session.EnsureXRegistryTypes();

            Assert.That(ids.Where(id => !session.TryGetType(id, out _)), Is.Empty);
            Assert.That(session.TryGetEncodeableType(structureId, out IEncodeableType? registeredType), Is.True);
            if (partial)
            {
                Assert.That(registeredType, Is.SameAs(existingType));
            }
            else
            {
                Assert.That(generated.TryGetEncodeableType(structureId, out IEncodeableType? generatedType), Is.True);
                Assert.That(registeredType, Is.SameAs(generatedType));
            }
        }
    }
}
