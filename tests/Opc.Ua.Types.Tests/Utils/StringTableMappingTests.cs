// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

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
    }
}
