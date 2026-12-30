// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;
using TestData;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests the values that the TestData sample publishes.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    public class TestDataSystemTests
    {
        /// <summary>
        /// A structure in a Variant must have a type that the server knows. A client
        /// rejects the whole value if it cannot find the type of a nested structure.
        /// </summary>
        [Test]
        public void RandomVariantsContainOnlyKnownStructures()
        {
            var namespaceUris = new NamespaceTable();
            namespaceUris.Append(TestData.Namespaces.TestData);
            var system = new TestDataSystem(
                Mock.Of<ITestDataSystemCallback>(),
                namespaceUris,
                new StringTable(),
                NUnitTelemetryContext.Create());

            // About one scalar in 40 is a structure. All elements of an array have the same type.
            var variants = new List<Variant>();
            for (int i = 0; i < 1000; i++)
            {
                variants.Add(system.GetRandomScalarStructureDataType().VariantValue);
            }
            int scalarStructures = CountStructures(variants);
            variants.Clear();
            for (int i = 0; i < 1000; i++)
            {
                foreach (Variant element in system.GetRandomArrayValueDataType().VariantValue)
                {
                    variants.Add(element);
                }
            }
            int arrayStructures = CountStructures(variants);

            Assert.That(scalarStructures, Is.GreaterThan(0));
            Assert.That(arrayStructures, Is.GreaterThan(0));
        }

        private static int CountStructures(List<Variant> variants)
        {
            int count = 0;
            foreach (Variant variant in variants)
            {
                // An array element can also hold the structure inside a DataValue.
                Variant value = variant.TryGetValue(out DataValue dataValue) ? dataValue.WrappedValue : variant;
                if (value.TryGetValue(out ExtensionObject body))
                {
                    Assert.That(body.TryGetValue(out IEncodeable? _), Is.True, $"Unknown type {body.TypeId}.");
                    count++;
                }
            }
            return count;
        }
    }
}
