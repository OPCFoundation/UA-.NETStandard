// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;
using RecordFlags = Opc.Ua.NodeStateTable.RecordFlags;
using RecordKind = Opc.Ua.NodeStateTable.RecordKind;
using RecordWriter = Opc.Ua.SourceGeneration.NodeStateTableWriter.RecordWriter;
using ValueKind = Opc.Ua.NodeStateTable.ValueKind;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Tests the format that <see cref="NodeStateTableWriter"/> writes and
    /// <see cref="NodeStateTable"/> reads. <see cref="NodeStateFormatTests"/>
    /// covers the content of the tables.
    /// </summary>
    [TestFixture]
    [Category("SourceGeneration")]
    public sealed class NodeStateTableTests
    {
        [Test]
        public void UnsignedNumbersRoundTrip()
        {
            ulong[] values = [0, 1, 0x3F, 0x40, 0xFFF, 0x1000, uint.MaxValue, ulong.MaxValue];
            var writer = new RecordWriter();
            foreach (ulong value in values)
            {
                writer.Write(value);
            }
            byte[] data = writer.ToArray();

            Assert.That(data, Is.All.LessThan(0x80), "A number must be valid UTF-8.");
            var reader = new NodeStateTable.Reader(data, 0);
            foreach (ulong value in values)
            {
                Assert.That(reader.ReadUInt64(), Is.EqualTo(value));
            }
            Assert.That(reader.Position, Is.EqualTo(data.Length));
        }

        [Test]
        public void SignedNumbersRoundTrip()
        {
            long[] values = [0, -1, 1, -3, int.MinValue, int.MaxValue, long.MinValue, long.MaxValue];
            var writer = new RecordWriter();
            foreach (long value in values)
            {
                writer.WriteSigned(value);
            }
            byte[] data = writer.ToArray();

            Assert.That(data, Is.All.LessThan(0x80), "A number must be valid UTF-8.");
            var reader = new NodeStateTable.Reader(data, 0);
            foreach (long value in values)
            {
                Assert.That(reader.ReadSigned64(), Is.EqualTo(value));
            }
        }

        [Test]
        public void OffsetsRoundTripAndRejectTooLargeModels()
        {
            var writer = new RecordWriter();
            writer.WriteOffset(0);
            writer.WriteOffset((1 << 28) - 1);
            byte[] data = writer.ToArray();

            Assert.That(NodeStateTable.Reader.ReadOffset(data, 0, 0), Is.Zero);
            Assert.That(NodeStateTable.Reader.ReadOffset(data, 0, 1), Is.EqualTo((1 << 28) - 1));
            Assert.That(
                () => writer.WriteOffset(1 << 28),
                Throws.InvalidOperationException.With.Message.Contains("Code"));
        }

        [TestCase("Name")]
        [TestCase("Größe 測定 \U0001F321 \"quoted\" \\ \r\n\t\0")]
        public void NodeIsCreatedFromItsRecord(string name)
        {
            var table = new TestTable(CreateTable(name));
            var nodes = new NodeStateCollection();

            table.AddNodes(nodes, CreateContext());

            Assert.That(nodes, Has.Count.EqualTo(1));
            Assert.That(nodes[0], Is.TypeOf<BaseDataVariableTypeState>());
            Assert.Multiple(() =>
            {
                Assert.That(nodes[0].NodeId, Is.EqualTo(new NodeId(1234u)));
                Assert.That(nodes[0].SymbolicName, Is.EqualTo(name));
                Assert.That(nodes[0].BrowseName, Is.EqualTo(new QualifiedName(name)));
                Assert.That(nodes[0].DisplayName.Text, Is.EqualTo(name));
                Assert.That(
                    ((BaseDataVariableTypeState)nodes[0]).WrappedValue,
                    Is.EqualTo(Variant.From(-5)));
            });
        }

        /// <summary>
        /// Several servers of a process share the instance of a table.
        /// </summary>
        [Test]
        public void TableCanBeReadConcurrently()
        {
            var table = new TestTable(CreateTable("Name"));
            ISystemContext context = CreateContext();
            var names = new string?[64];

            Parallel.For(
                0,
                names.Length,
                ii => names[ii] = table.Create(context, 0, null, false).SymbolicName);

            Assert.That(names, Is.All.EqualTo("Name"));
        }

        [Test]
        public void TableOfAnotherVersionIsRejected()
        {
            byte[] data = CreateTable("Name");
            data[0]++;

            Assert.That(
                () => new TestTable(data).AddNodes([], CreateContext()),
                Throws.TypeOf<InvalidDataException>()
                    .With.Message.Contains($"format version {NodeStateTable.FormatVersion + 1}")
                    .And.Message.Contains($"reads version {NodeStateTable.FormatVersion}"));
        }

        [Test]
        public void EmptyTableIsRejected()
        {
            Assert.That(
                () => new TestTable([]).AddNodes([], CreateContext()),
                Throws.TypeOf<InvalidDataException>());
        }

        [Test]
        public void ArgumentsAreValidated()
        {
            var table = new TestTable(CreateTable("Name"));

            Assert.Multiple(() =>
            {
                Assert.That(
                    () => table.AddNodes(null!, CreateContext()),
                    Throws.ArgumentNullException);
                Assert.That(() => table.AddNodes([], null!), Throws.ArgumentNullException);
                Assert.That(
                    () => table.Create(null!, 0, null, false),
                    Throws.ArgumentNullException);
            });
        }

        [Test]
        public void EqualStringsAndExpressionsAreStoredOnce()
        {
            var writer = new NodeStateTableWriter(0);

            Assert.Multiple(() =>
            {
                Assert.That(writer.GetStringIndex(null), Is.Zero);
                Assert.That(writer.GetStringIndex(string.Empty), Is.Zero);
                Assert.That(writer.GetStringIndex("a"), Is.EqualTo(1));
                Assert.That(writer.GetStringIndex("A"), Is.EqualTo(2));
                Assert.That(writer.GetStringIndex("a"), Is.EqualTo(1));
                Assert.That(writer.GetClassIndex("new X"), Is.Zero);
                Assert.That(writer.GetClassIndex("new X"), Is.Zero);
                Assert.That(writer.GetValueIndex("v"), Is.Zero);
                Assert.That(writer.GetValueIndex("w"), Is.EqualTo(1));
                Assert.That(writer.Classes, Is.EqualTo(s_classes));
                Assert.That(writer.Values.ToArray(), Has.Length.EqualTo(2));
            });
        }

        /// <summary>
        /// Creates a table with one variable type.
        /// </summary>
        private static byte[] CreateTable(string name)
        {
            var writer = new NodeStateTableWriter(1);
            var record = new RecordWriter();
            record.Write((int)RecordKind.VariableType);
            record.Write((ulong)RecordFlags.None);
            record.Write(0); // no parent
            record.Write(writer.GetStringIndex(name));
            record.Write(1234 << 1); // NodeId
            record.Write(0); // namespace of the browse name
            record.Write(63 << 1); // supertype
            record.Write(6 << 1); // data type
            record.Write((int)ValueKind.Int32);
            record.WriteSigned(-5);
            writer.SetRecord(0, record);
            writer.AddRoot(0, forInstance: false);
            return Encoding.UTF8.GetBytes(writer.ToText());
        }

        private static SystemContext CreateContext()
        {
            return new SystemContext(NUnitTelemetryContext.Create())
            {
                NamespaceUris = new NamespaceTable()
            };
        }

        private sealed class TestTable : NodeStateTable
        {
            public TestTable(byte[] data)
            {
                m_data = data;
            }

            protected override ReadOnlySpan<byte> Data => m_data;

            protected override NodeState CreateState(int index, NodeState? parent)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            protected override Variant CreateValue(int index, ISystemContext context)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            private readonly byte[] m_data;
        }

        private static readonly string[] s_classes = ["new X"];
    }
}
