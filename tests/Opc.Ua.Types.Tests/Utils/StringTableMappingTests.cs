// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Types.Tests.Utils
{
    /// <summary>
    /// Tests the mapping of the indexes of a list of URIs to those of a <see cref="StringTable"/>.
    /// </summary>
    [TestFixture]
    [Category("Utils")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class StringTableMappingTests
    {
        private const int kLong = 200;
        private static readonly string?[] s_uris = ["c", "b", null, "c", string.Empty, "a", "d"];
        private static readonly string[] s_table = [string.Empty, "a", "b", "a"];
        private static readonly string[] s_appendedTable = [string.Empty, "a", "b", "a", "c", "d"];

        [Test]
        public void MissingUrisAreAppendedOnceAndInTheirOrder()
        {
            var table = new StringTable(s_table);
            long version = table.Version;

            ushort[] mapping = table.CreateIndexMapping(s_uris, append: true);

            Assert.That(
                mapping,
                Is.EqualTo(new ushort[] { 0, 4, 2, ushort.MaxValue, 4, ushort.MaxValue, 1, 5 }));
            Assert.That(table.ToArray(), Is.EqualTo(s_appendedTable));
            Assert.That(table.Version, Is.EqualTo(version + 2));

            // there is nothing to append any more
            Assert.That(table.CreateIndexMapping(s_uris, append: true), Is.EqualTo(mapping));
            Assert.That(table.Version, Is.EqualTo(version + 2));
        }

        [Test]
        public void MissingUrisAreUnknownIfTheyAreNotAppended()
        {
            var table = new StringTable(s_table);
            long version = table.Version;

            ushort[] mapping = table.CreateIndexMapping(s_uris);

            Assert.That(
                mapping,
                Is.EqualTo(new ushort[]
                {
                    0, ushort.MaxValue, 2, ushort.MaxValue, ushort.MaxValue, ushort.MaxValue, 1, ushort.MaxValue
                }));
            Assert.That(table.ToArray(), Is.EqualTo(s_table));
            Assert.That(table.Version, Is.EqualTo(version));
        }

        /// <summary>
        /// A long table does not look at all its strings to find one. It still finds what every
        /// kind of change leaves, and the first of equal strings.
        /// </summary>
        [Test]
        public void ALongTableFindsItsStringsAfterEveryChange()
        {
            var table = new StringTable();
            for (int ii = 0; ii < kLong; ii++)
            {
                Assert.That(table.GetIndexOrAppend("urn:" + ii), Is.EqualTo(ii));
            }
            Assert.That(table.GetIndex("urn:" + (kLong - 1)), Is.EqualTo(kLong - 1));
            Assert.That(table.GetIndex("urn:none"), Is.EqualTo(-1));
            Assert.That(table.GetIndex(string.Empty), Is.EqualTo(-1));

            Assert.That(table.Append("urn:7"), Is.EqualTo(kLong));
            Assert.That(table.GetIndex("urn:7"), Is.EqualTo(7));
            Assert.That(table.GetIndexOrAppend("urn:7"), Is.EqualTo(7));

            Assert.That(table.CreateIndexMapping(["a"], append: true)[1], Is.EqualTo(kLong + 1));
            Assert.That(table.GetIndex("a"), Is.EqualTo(kLong + 1));

            StringTable additions = table.CaptureSnapshot();
            additions.Append("b");
            using (StringTable.Publication publication = table.BeginPublication(additions, table.Version))
            {
                Assert.That(table.GetIndex("b"), Is.EqualTo(-1));
                publication.Complete();
            }
            Assert.That(table.GetIndex("b"), Is.EqualTo(kLong + 2));

            // as many strings as before
            table.Update(Enumerable.Range(1, table.Count).Select(ii => "urn:" + ii));
            Assert.That(table.GetIndex("urn:1"), Is.Zero);
            Assert.That(table.GetIndex("urn:0"), Is.EqualTo(-1));
            Assert.That(table.GetIndex("b"), Is.EqualTo(-1));
        }

        /// <summary>
        /// Tables that share their strings also find those another one appends, until they are
        /// separated.
        /// </summary>
        [Test]
        public void LongTablesThatShareTheirStringsFindThem()
        {
            var table = new StringTable(Enumerable.Range(0, kLong).Select(ii => "urn:" + ii));
            var bound = new StringTable(Enumerable.Range(1, kLong).Select(ii => "urn:" + ii));
            Assert.That(bound.GetIndex("urn:1"), Is.Zero);

            bound.BindTo(table);
            Assert.That(bound.GetIndex("urn:1"), Is.EqualTo(1));
            table.Append("a");
            Assert.That(bound.GetIndex("a"), Is.EqualTo(kLong));

            bound.Detach();
            table.Append("b");
            Assert.That(bound.GetIndex("a"), Is.EqualTo(kLong));
            Assert.That(bound.GetIndex("b"), Is.EqualTo(-1));
        }

        /// <summary>
        /// Index 0 is the local server, so a remote one with its URI has a later index.
        /// </summary>
        [Test]
        public void ALongTableDoesNotFindTheLocalServer()
        {
            var table = new StringTable(Enumerable.Range(0, kLong).Select(ii => "urn:" + ii));
            var source = new StringTable(["urn:local", "urn:0", "urn:5"]);

            Assert.That(
                table.CreateMapping(source, updateTable: false, preserveLocalServerIndex: true),
                Is.EqualTo(new ushort[] { 0, ushort.MaxValue, 5 }));
            table.Append("urn:0");
            Assert.That(
                table.CreateMapping(source, updateTable: false, preserveLocalServerIndex: true),
                Is.EqualTo(new ushort[] { 0, kLong, 5 }));
        }

        /// <summary>
        /// A derived class can change the list itself.
        /// </summary>
        [Test]
        public void ALongDerivedTableFindsWhatItsClassChanged()
        {
            var table = new DerivedTable(Enumerable.Range(0, kLong).Select(ii => "urn:" + ii));
            Assert.That(table.GetIndex("urn:3"), Is.EqualTo(3));

            table.Replace(3, "a");

            Assert.That(table.GetIndex("a"), Is.EqualTo(3));
            Assert.That(table.GetIndex("urn:3"), Is.EqualTo(-1));
        }

        /// <summary>
        /// What a derived class changes is also found by the tables that share its strings, whichever
        /// of them the strings come from.
        /// </summary>
        [Test]
        public void ALongTableFindsWhatADerivedTableWithTheSameStringsChanged([Values] bool isDerivedBound)
        {
            var derived = new DerivedTable(Enumerable.Range(0, kLong).Select(ii => "urn:" + ii));
            var table = new StringTable(Enumerable.Range(0, kLong).Select(ii => "urn:" + ii));
            var third = new StringTable();
            Assert.That(table.GetIndex("urn:3"), Is.EqualTo(3));
            if (isDerivedBound)
            {
                derived.BindTo(table);
            }
            else
            {
                table.BindTo(derived);
            }
            third.BindTo(table);
            Assert.That(third.GetIndex("urn:3"), Is.EqualTo(3));

            derived.Replace(3, "a");

            foreach (StringTable shared in new[] { table, third })
            {
                Assert.That(shared.GetIndex("a"), Is.EqualTo(3));
                Assert.That(shared.GetIndexOrAppend("a"), Is.EqualTo(3));
                Assert.That(shared.GetIndex("urn:3"), Is.EqualTo(-1));
            }
            Assert.That(table.Count, Is.EqualTo(kLong));

            third.Detach();
            derived.Replace(3, "b");
            Assert.That(third.GetIndex("a"), Is.EqualTo(3));
            Assert.That(table.GetIndex("b"), Is.EqualTo(3));
        }

        /// <summary>
        /// The table is not changed if not all of the URIs fit into it.
        /// </summary>
        [Test]
        public void TooManyUrisAreNotAppended()
        {
            var table = new StringTable(Enumerable.Range(0, ushort.MaxValue - 2).Select(ii => "urn:" + ii));

            ServiceResultException exception = Assert.Throws<ServiceResultException>(
                () => table.CreateIndexMapping(["a", "b", "c"], append: true))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCodes.BadEncodingLimitsExceeded));
            Assert.That(table.Count, Is.EqualTo(ushort.MaxValue - 2));

            Assert.That(
                table.CreateIndexMapping(["a", "b"], append: true),
                Is.EqualTo(new ushort[] { 0, ushort.MaxValue - 2, ushort.MaxValue - 1 }));
            Assert.That(() => table.CreateIndexMapping(["a", "b"], append: true), Throws.Nothing);
        }

        /// <summary>
        /// Every URI is appended once, also if calls append the same ones at the same time.
        /// </summary>
        [Test]
        public async Task ConcurrentCallsAppendEveryUriOnceAsync()
        {
            var table = new StringTable();
            string?[] uris = [.. Enumerable.Range(0, 5000).Select(ii => "urn:" + ii)];
            string?[] reversed = [.. uris.Reverse()];

            ushort[][] mappings = await Task.WhenAll(Enumerable.Range(0, 8).Select(ii => Task.Run(
                () => table.CreateIndexMapping(ii % 2 == 0 ? uris : reversed, append: true))))
                .ConfigureAwait(false);

            Assert.That(table.Count, Is.EqualTo(uris.Length));
            for (int ii = 0; ii < mappings.Length; ii++)
            {
                string?[] listed = ii % 2 == 0 ? uris : reversed;
                Assert.That(
                    mappings[ii].Skip(1).Select(index => table.GetString(index)),
                    Is.EqualTo(listed));
            }
        }

        private sealed class DerivedTable(IEnumerable<string> strings) : StringTable(strings)
        {
            public void Replace(int index, string value)
            {
                m_strings[index] = value;
            }
        }
    }
}
