// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;

namespace Opc.Ua
{
    /// <content>
    /// The binary format of the table. The writer in the source generator
    /// shares these definitions.
    /// </content>
    public abstract partial class NodeStateTable
    {
        /// <summary>
        /// The kind of node a record describes.
        /// </summary>
        internal enum RecordKind
        {
            ObjectType,
            VariableType,
            ReferenceType,
            DataType,
            View,
            Object,
            Variable,
            Method
        }

        /// <summary>
        /// The parts a record contains, and its Boolean attributes. The most
        /// frequent flags come first: they need the fewest bytes.
        /// </summary>
        [Flags]
        internal enum RecordFlags : ulong
        {
            None = 0,
            ModellingRule = 1UL << 0,
            Children = 1UL << 1,
            Description = 1UL << 2,
            References = 1UL << 3,
            Specification = 1UL << 4,
            Categories = 1UL << 5,
            ArrayDimensions = 1UL << 6,
            ValueRank = 1UL << 7,
            Executable = 1UL << 8,
            UserExecutable = 1UL << 9,
            MethodDeclaration = 1UL << 10,
            OptionalChildren = 1UL << 11,
            IsAbstract = 1UL << 12,
            DataTypeDefinition = 1UL << 13,

            /// <summary>The path is stored instead of the parent.</summary>
            Path = 1UL << 14,

            /// <summary>The browse name is not the symbolic name.</summary>
            BrowseName = 1UL << 15,

            /// <summary>
            /// The display name is stored. Otherwise it is the symbolic name
            /// with a key that follows from the path.
            /// </summary>
            DisplayName = 1UL << 16,

            /// <summary>The numeric id is not the one of the NodeId.</summary>
            NumericId = 1UL << 17,

            /// <summary>The factory of a type instance.</summary>
            Instance = 1UL << 18,
            NodeIdOverrides = 1UL << 19,
            ModellingRuleAlways = 1UL << 20,
            WriteMasks = 1UL << 21,
            ReleaseStatus = 1UL << 22,
            AccessRestrictions = 1UL << 23,
            RolePermissions = 1UL << 24,
            AccessLevels = 1UL << 25,
            MinimumSamplingInterval = 1UL << 26,
            Historizing = 1UL << 27,
            SubscribeToEvents = 1UL << 28,
            ContainsNoLoops = 1UL << 29,
            Symmetric = 1UL << 30,
            InverseName = 1UL << 31,
            InputArguments = 1UL << 32,
            OutputArguments = 1UL << 33,

            /// <summary>The arguments come before the references.</summary>
            ArgumentsFirst = 1UL << 34
        }

        /// <summary>
        /// Flags of a reference.
        /// </summary>
        [Flags]
        internal enum ReferenceFlags
        {
            None = 0,
            IsInverse = 1,

            /// <summary>The reference is not added to an instance.</summary>
            DeclarationOnly = 2
        }

        /// <summary>
        /// Flags of a child.
        /// </summary>
        [Flags]
        internal enum ChildFlags
        {
            None = 0,

            /// <summary>The child fills a typed property of the parent.</summary>
            Slot = 1,

            /// <summary>The child is always created for an instance.</summary>
            ForInstance = 2,

            /// <summary>The child is omitted from the declaration.</summary>
            InstanceOnly = 4,

            /// <summary>
            /// Well-known instances of the type have records of their own.
            /// </summary>
            WellKnownInstances = 8,

            /// <summary>
            /// The browse name of the slot is not the one of the child.
            /// </summary>
            SlotName = 16,

            /// <summary>
            /// The parent finds another child by the browse name of the slot, so
            /// generated code stores the child.
            /// </summary>
            Setter = 32
        }

        /// <summary>
        /// Flags of a method argument or structure field.
        /// </summary>
        [Flags]
        internal enum FieldFlags
        {
            None = 0,
            ArrayDimensions = 1,
            IsOptional = 2
        }

        /// <summary>
        /// The kind of a data type definition.
        /// </summary>
        internal enum DefinitionKind
        {
            Structure,
            Enumeration,
            OptionSet
        }

        /// <summary>
        /// How a localized text is stored.
        /// </summary>
        internal enum TextKind
        {
            Null,
            TextOnly,
            Key,

            /// <summary>The key is the path of the node and a suffix.</summary>
            KeyFromPath
        }

        /// <summary>
        /// How a value is stored.
        /// </summary>
        internal enum ValueKind
        {
            Null,

            /// <summary>Generated code creates the value.</summary>
            Generated,
            False,
            True,
            SByte,
            Byte,
            Int16,
            UInt16,
            Int32,
            UInt32,
            Int64,
            UInt64,
            Arguments,
            LocalizedTexts,
            EnumValues
        }

        /// <summary>
        /// Reads the numbers of the table.
        /// </summary>
        /// <remarks>
        /// Every byte that is not part of a string is below 0x80. The table is
        /// therefore valid UTF-8, which lets the generator write it as a
        /// <c>u8</c> literal. The compiler stores such a literal in the
        /// assembly, from where it is read without a copy. A number uses 6
        /// bits of a byte, and the next bit tells whether another byte
        /// follows.
        /// </remarks>
        internal ref struct Reader
        {
            public Reader(ReadOnlySpan<byte> data, int position)
            {
                m_data = data;
                Position = position;
            }

            public int Position { get; private set; }

            public int ReadInt32()
            {
                return (int)ReadUInt64();
            }

            public uint ReadUInt32()
            {
                return (uint)ReadUInt64();
            }

            public int ReadSigned()
            {
                return (int)ReadSigned64();
            }

            public long ReadSigned64()
            {
                ulong value = ReadUInt64();
                return (long)(value >> 1) ^ -(long)(value & 1);
            }

            public ulong ReadUInt64()
            {
                ulong value = 0;
                int shift = 0;
                byte next;
                do
                {
                    next = m_data[Position++];
                    value |= (ulong)(next & 0x3F) << shift;
                    shift += 6;
                }
                while ((next & 0x40) != 0);
                return value;
            }

            /// <summary>
            /// Reads an entry of a list of offsets, which have a fixed size.
            /// </summary>
            public static int ReadOffset(ReadOnlySpan<byte> data, int list, int index)
            {
                ReadOnlySpan<byte> entry = data.Slice(
                    list + (index * OffsetSize),
                    OffsetSize);
                return entry[0] | (entry[1] << 7) | (entry[2] << 14) | (entry[3] << 21);
            }

            /// <summary>
            /// The size of an offset: 4 bytes with 7 bits each.
            /// </summary>
            public const int OffsetSize = 4;

            private readonly ReadOnlySpan<byte> m_data;
        }

        /// <summary>
        /// The start of the table: the version and the place of the lists.
        /// </summary>
        private sealed class Header
        {
            public Header(ReadOnlySpan<byte> data, Type type)
            {
                int version = data.Length < Reader.OffsetSize * 6
                    ? 0
                    : Reader.ReadOffset(data, 0, 0);
                if (version != FormatVersion)
                {
                    throw new InvalidDataException(CoreUtils.Format(
                        "The node table {0} has the format version {1}, but this version of " +
                        "Opc.Ua.Types reads version {2}. Update the OPC UA packages, or build " +
                        "the model again with the source generator of the same version.",
                        type.FullName,
                        version,
                        FormatVersion));
                }
                StringCount = Reader.ReadOffset(data, 0, 1);
                Strings = Reader.ReadOffset(data, 0, 2);
                RecordCount = Reader.ReadOffset(data, 0, 3);
                Records = Reader.ReadOffset(data, 0, 4);
                Roots = Reader.ReadOffset(data, 0, 5);
            }

            public int StringCount { get; }
            public int Strings { get; }
            public int RecordCount { get; }
            public int Records { get; }
            public int Roots { get; }
        }

        /// <summary>
        /// The parent (index + 1, or 0 for none) and the name of a record,
        /// from which its path follows. A negative parent is the complement of
        /// the index of the stored path.
        /// </summary>
        private struct RecordPath
        {
            public RecordPath(int record, ref Reader reader, RecordFlags flags)
            {
                Record = record;
                int parent = reader.ReadInt32();
                Parent = (flags & RecordFlags.Path) != 0 ? ~parent : parent;
                Name = reader.ReadInt32();
                Path = null;
            }

            public readonly int Record;
            public readonly int Parent;
            public readonly int Name;
            public string? Path;
        }

        /// <summary>
        /// The path of the record that creates the siblings of a node. It
        /// makes the lookup of the parent unnecessary for all but the first.
        /// </summary>
        private struct PathCache
        {
            public PathCache(int record)
            {
                Record = record + 1;
                Path = null;
            }

            public readonly int Record;
            public string? Path;
        }
    }
}
