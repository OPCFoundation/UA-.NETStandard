// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using NUnit.Framework;

namespace Opc.Ua.WotCon.Bindings.Tests
{
    [TestFixture]
    public sealed class WotBindingValueMapperTests
    {
        [TestCase("EventId", 0)]
        [TestCase("nsu=http://opcfoundation.org/UA/;EventId", 0)]
        [TestCase("{http://opcfoundation.org/UA/}EventId", 0)]
        [TestCase("nsu=http://example.org/model/;EventId", 2)]
        [TestCase("{http://example.org/model/}EventId", 2)]
        public void ResolvesSelectedFieldNamesWithoutLosingTheirNamespace(string element, int expectedIndex)
        {
            var namespaces = new NamespaceTable();
            namespaces.Append("urn:unrelated");
            namespaces.Append("http://example.org/model/");

            QualifiedName name = WotBindingValueMapper.ResolveBrowseName(element, namespaces);

            Assert.That(name.Name, Is.EqualTo("EventId"));
            Assert.That(name.NamespaceIndex, Is.EqualTo(expectedIndex));
            Assert.That(namespaces.Count, Is.EqualTo(3));
        }

        [TestCase("nsu=urn:unknown;EventId")]
        [TestCase("{urn:unknown}EventId")]
        [TestCase("nsu=urn:unknown")]
        [TestCase("{urn:unknown}")]
        public void UnknownOrMalformedSelectedNamespacesFailWithoutExtendingTheTable(string element)
        {
            var namespaces = new NamespaceTable();

            ServiceResultException? failure = Assert.Throws<ServiceResultException>(
                () => WotBindingValueMapper.ResolveBrowseName(element, namespaces));

            Assert.That(failure!.StatusCode, Is.EqualTo(StatusCodes.BadBrowseNameInvalid));
            Assert.That(namespaces.Count, Is.EqualTo(1));
        }

        [Test]
        public void MapsNestedDataValuesAndMatricesWithoutLosingDimensionsOrStatus()
        {
            ServiceMessageContext source = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            ushort from = source.NamespaceUris.GetIndexOrAppend("urn:shared");
            ServiceMessageContext target = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            target.NamespaceUris.Append("urn:unrelated");
            ushort to = target.NamespaceUris.GetIndexOrAppend("urn:shared");
            var matrix = new NodeId[,] { { new("one", from), new("two", from) } };
            var timestamp = new DateTimeUtc(2026, 8, 1, 0, 0, 0);
            var input = new Variant(new DataValue(
                new Variant(matrix.ToMatrixOf()), StatusCodes.Uncertain, timestamp, timestamp));

            Variant mapped = WotBindingValueMapper.Translate(input, source, target);

            Assert.That(mapped.TryGetValue(out DataValue data), Is.True);
            Assert.That(data.StatusCode, Is.EqualTo(StatusCodes.Uncertain));
            Assert.That(data.SourceTimestamp, Is.EqualTo(timestamp));
            Assert.That(data.ServerTimestamp, Is.EqualTo(timestamp));
            Assert.That(data.WrappedValue.TryGetValue(out MatrixOf<NodeId> result), Is.True);
            ArrayOf<NodeId> values = result.ToArrayOf(out int[] dimensions);
            Assert.That(dimensions, Is.EqualTo(s_dimensions));
            Assert.That(values, Is.EqualTo(new[] { new NodeId("one", to), new NodeId("two", to) }));
            Assert.That(matrix[0, 0].NamespaceIndex, Is.EqualTo(from));
        }

        [Test]
        public void UnknownSourceIndexIsNotReinterpretedInTheTargetTable()
        {
            ServiceMessageContext source = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            ServiceMessageContext target = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            target.NamespaceUris.Append("urn:must-not-be-used");
            var value = new Variant(new QualifiedName("Wrong", 1));

            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => WotBindingValueMapper.Translate(value, source, target));

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
            Assert.That(target.NamespaceUris.Count, Is.EqualTo(2));
        }

        [Test]
        public void AbsoluteExpandedNodeIdsRemainPortableWithoutExtendingTheRemoteTable()
        {
            ServiceMessageContext source = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            ServiceMessageContext target = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            var identity = new ExpandedNodeId("foreign", "urn:external");

            Variant mapped = WotBindingValueMapper.Translate(new Variant(identity), source, target);

            Assert.That(mapped.TryGetValue(out ExpandedNodeId result), Is.True);
            Assert.That(result, Is.EqualTo(identity));
            Assert.That(target.NamespaceUris.Count, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies that a structure is not translated if the target does not know the namespace of
        /// its type or of one of its fields, and that the target is not extended with it.
        /// </summary>
        [TestCase("TypeByUri")]
        [TestCase("TypeByIndex")]
        [TestCase("Field")]
        public void StructuresWithUnknownNamespacesAreNotTranslated(string use)
        {
            ServiceMessageContext source = ServiceMessageContext.Create(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            ushort index = source.NamespaceUris.GetIndexOrAppend("urn:device");
            ServiceMessageContext target = ServiceMessageContext.Create(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            ExtensionObject structure = use switch
            {
                "TypeByUri" => new ExtensionObject(new ExpandedNodeId(5u, "urn:device")),
                "TypeByIndex" => new ExtensionObject(new ExpandedNodeId(5u, index)),
                _ => new ExtensionObject(new Argument { Name = "Field", DataType = new NodeId(5u, index) })
            };
            var value = new Variant(structure);

            bool translated = WotBindingValueMapper.TryTranslate(value, source, target, out Variant mapped);
            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => WotBindingValueMapper.Translate(value, source, target));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(translated, Is.False);
                Assert.That(mapped.IsNull, Is.True);
                Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
                Assert.That(target.NamespaceUris.GetIndex("urn:device"), Is.LessThan(0));
            }
        }

        /// <summary>
        /// Verifies that the obsolete overload does not extend the target either.
        /// </summary>
        [Test]
        public void ObsoleteTranslateDoesNotExtendTheTarget()
        {
            ServiceMessageContext source = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            ushort index = source.NamespaceUris.GetIndexOrAppend("urn:device");
            ServiceMessageContext target = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());

#pragma warning disable CS0618 // the overload is tested on purpose
            ServiceResultException? error = Assert.Throws<ServiceResultException>(
                () => WotBindingValueMapper.Translate(
                    new Variant(new NodeId("Node", index)), source, target, allowNamespaceGrowth: true));
#pragma warning restore CS0618

            Assert.That(error!.StatusCode, Is.EqualTo(StatusCodes.BadNodeIdInvalid));
            Assert.That(target.NamespaceUris.Count, Is.EqualTo(1));
        }

        /// <summary>
        /// Verifies that both forms of the OPC UA namespace are the same value, but not a string with
        /// that content, and that a value with a URI the context does not have is another one.
        /// </summary>
        [Test]
        public void PortableValuesAreComparedIndependentOfTheirForm()
        {
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            ServiceMessageContext other = ServiceMessageContext.CreateEmpty(
                TelemetryExtensions.InternalOnly__TelemetryHook());
            ushort index = other.NamespaceUris.GetIndexOrAppend("urn:device");
            string byIndex = Text(new Variant(new ExpandedNodeId("Node", 0)), context);
            string byUri = Text(new Variant(new ExpandedNodeId("Node", Ua.Namespaces.OpcUa)), context);
            string stringByIndex = Text(new Variant("s=Node"), context);
            string stringByUri = Text(new Variant("nsu=" + Ua.Namespaces.OpcUa + ";s=Node"), context);
            string unknown = Text(new Variant(new NodeId("Node", index)), other);
            string known = Text(new Variant(new NodeId("Node", 0)), context);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(byIndex, Is.Not.EqualTo(byUri));
                Assert.That(WotBindingValueMapper.IsSamePortableValue(byIndex, byUri, context), Is.True);
                Assert.That(WotBindingValueMapper.IsSamePortableValue(stringByIndex, stringByUri, context), Is.False);
                Assert.That(WotBindingValueMapper.IsSamePortableValue(unknown, known, context), Is.False);
            }

            static string Text(Variant value, ServiceMessageContext source)
            {
                return WotBindingValueMapper.GetPortableText(value, source);
            }
        }

        private static readonly int[] s_dimensions = [1, 2];
    }
}
