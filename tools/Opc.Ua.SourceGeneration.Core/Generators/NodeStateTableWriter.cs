// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;

namespace Opc.Ua.SourceGeneration
{
    /// <summary>
    /// Writes the table that <see cref="NodeStateTable"/> reads.
    /// </summary>
    internal sealed class NodeStateTableWriter
    {
        /// <summary>
        /// The expressions that construct the state classes, by class index.
        /// </summary>
        public IReadOnlyList<string> Classes => m_classes.Values;

        /// <summary>
        /// The expressions that create the values the table does not store, by
        /// value index.
        /// </summary>
        public IReadOnlyList<string> Values => m_values.Values;

        /// <summary>
        /// The statements that store a child which the parent does not find by
        /// its browse name, by setter index.
        /// </summary>
        public IReadOnlyList<string> ChildSetters => m_childSetters.Values;

        /// <summary>
        /// Creates the writer.
        /// </summary>
        /// <param name="recordCount">The number of records.</param>
        public NodeStateTableWriter(int recordCount)
        {
            m_records = new byte[recordCount][];
            // the loader reads index 0 as the empty string.
            m_strings.GetIndex(string.Empty);
        }

        public int GetStringIndex(string? value)
        {
            return m_strings.GetIndex(value ?? string.Empty);
        }

        public int GetClassIndex(string expression)
        {
            return m_classes.GetIndex(expression);
        }

        public int GetValueIndex(string expression)
        {
            return m_values.GetIndex(expression);
        }

        public int GetChildSetterIndex(string statement)
        {
            return m_childSetters.GetIndex(statement);
        }

        public void AddRoot(int record, bool forInstance)
        {
            m_roots.Add((record << 1) | (forInstance ? 1 : 0));
        }

        public void SetRecord(int index, RecordWriter record)
        {
            m_records[index] = record.ToArray();
        }

        /// <summary>
        /// Gets the table as the text whose UTF-8 encoding it is.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The model is too large for the offsets of the table.
        /// </exception>
        public string ToText()
        {
            byte[][] strings = new byte[m_strings.Values.Count][];
            for (int ii = 0; ii < strings.Length; ii++)
            {
                byte[] text = Encoding.UTF8.GetBytes(m_strings.Values[ii]);
                var entry = new RecordWriter();
                entry.Write(text.Length);
                entry.Write(text);
                strings[ii] = entry.ToArray();
            }
            var roots = new RecordWriter();
            roots.Write(m_roots.Count);
            foreach (int root in m_roots)
            {
                roots.Write(root);
            }

            int stringOffsets = 6 * NodeStateTable.Reader.OffsetSize;
            int recordOffsets = stringOffsets + (strings.Length * NodeStateTable.Reader.OffsetSize);
            int rootOffset = recordOffsets + (m_records.Length * NodeStateTable.Reader.OffsetSize);
            byte[] rootData = roots.ToArray();
            int offset = rootOffset + rootData.Length;

            var table = new RecordWriter();
            table.WriteOffset(NodeStateTable.FormatVersion);
            table.WriteOffset(strings.Length);
            table.WriteOffset(stringOffsets);
            table.WriteOffset(m_records.Length);
            table.WriteOffset(recordOffsets);
            table.WriteOffset(rootOffset);
            WriteOffsets(strings);
            WriteOffsets(m_records);
            table.Write(rootData);
            WriteEntries(strings);
            WriteEntries(m_records);
            return Encoding.UTF8.GetString(table.ToArray());

            void WriteOffsets(byte[][] entries)
            {
                foreach (byte[] entry in entries)
                {
                    table.WriteOffset(offset);
                    offset += entry.Length;
                }
            }

            void WriteEntries(byte[][] entries)
            {
                foreach (byte[] entry in entries)
                {
                    table.Write(entry);
                }
            }
        }

        /// <summary>
        /// Writes the numbers of one record, see
        /// <see cref="NodeStateTable.Reader"/>.
        /// </summary>
        internal sealed class RecordWriter
        {
            public void Write(bool value)
            {
                Write(value ? 1ul : 0ul);
            }

            public void Write(int value)
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                Write((ulong)value);
            }

            public void Write(ulong value)
            {
                while (value > 0x3F)
                {
                    m_data.Add((byte)((value & 0x3F) | 0x40));
                    value >>= 6;
                }
                m_data.Add((byte)value);
            }

            public void WriteSigned(long value)
            {
                Write((ulong)((value << 1) ^ (value >> 63)));
            }

            public void Write(byte[] data)
            {
                m_data.AddRange(data);
            }

            public void Write(RecordWriter data)
            {
                m_data.AddRange(data.m_data);
            }

            public void WriteOffset(int value)
            {
                if (value is < 0 or >= 1 << 28)
                {
                    throw new InvalidOperationException(
                        "The model is too large for a node table. Set the node state format to Code.");
                }
                for (int ii = 0; ii < NodeStateTable.Reader.OffsetSize; ii++)
                {
                    m_data.Add((byte)((value >> (ii * 7)) & 0x7F));
                }
            }

            public byte[] ToArray()
            {
                return [.. m_data];
            }

            private readonly List<byte> m_data = [];
        }

        /// <summary>
        /// A list of distinct strings.
        /// </summary>
        private sealed class IndexedList
        {
            public List<string> Values { get; } = [];

            public int GetIndex(string value)
            {
                if (!m_indexes.TryGetValue(value, out int index))
                {
                    index = Values.Count;
                    m_indexes.Add(value, index);
                    Values.Add(value);
                }
                return index;
            }

            private readonly Dictionary<string, int> m_indexes = new(StringComparer.Ordinal);
        }

        private readonly IndexedList m_strings = new();
        private readonly IndexedList m_classes = new();
        private readonly IndexedList m_values = new();
        private readonly IndexedList m_childSetters = new();
        private readonly List<int> m_roots = [];
        private readonly byte[][] m_records;
    }
}
