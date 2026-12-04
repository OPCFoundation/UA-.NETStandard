// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Wot.Exporter.Tests
{
    /// <summary>
    /// Tests exact staged payloads and cleanup after cancellation.
    /// </summary>
    [TestFixture]
    public sealed class ExportStagingTests
    {
        /// <summary>
        /// Preserves the original JSON bytes, root, order, and support-file names after source disposal.
        /// </summary>
        [Test]
        public async Task StagedDocumentsRetainExactBytesAndOwnershipAsync()
        {
            const string root =
                /*lang=json,strict*/ "{ \"title\": \"Root\", \"uav:nodes\": {\"literal\": \"source\"} }\n";
            const string child = /*lang=json,strict*/ "{\"title\":\"Support\", \"number\":1.000}\n";
            var original = new WotDocumentSet("root.TM.json",
            [
                new WotDocumentSetEntry("support", WotDocument.Parse(Encoding.UTF8.GetBytes(child))),
                new WotDocumentSetEntry("root.TM.json", WotDocument.Parse(Encoding.UTF8.GetBytes(root)))
            ]);
            using var staging = new ExportStaging();
            using (original)
            {
                await staging.AddAsync("source", original, CancellationToken.None).ConfigureAwait(false);
            }

            using WotDocumentSet restored = await staging.ReadAsync(
                "source", new WotNodeSetConverterOptions(), CancellationToken.None).ConfigureAwait(false);

            Assert.That(restored.RootHref, Is.EqualTo("root.TM.json"));
            Assert.That(restored.Entries[0].Href, Is.EqualTo("support"));
            Assert.That(restored.Entries[0].Document.Utf8Json.ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes(child)));
            Assert.That(restored.Entries[1].Document.Utf8Json.ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes(root)));
        }

        /// <summary>
        /// Does not register a canceled write and removes its temporary files during disposal.
        /// </summary>
        [Test]
        public async Task CanceledStagingCanRetryAndCleansUpAsync()
        {
            string directory;
            using (var staging = new ExportStaging())
            {
                directory = staging.DirectoryPath;
                using var original = new WotDocumentSet("root",
                [
                    new WotDocumentSetEntry("root", WotDocument.Parse(Encoding.UTF8.GetBytes("{}")))
                ]);
                using var cancellation = new CancellationTokenSource();
                await cancellation.CancelAsync().ConfigureAwait(false);

                await Assert.ThrowsAsync<OperationCanceledException>(
                    () => staging.AddAsync("source", original, cancellation.Token)).ConfigureAwait(false);
                Assert.That(staging.Contains("source"), Is.False);
                await staging.AddAsync("source", original, CancellationToken.None).ConfigureAwait(false);
                Assert.That(staging.Contains("source"), Is.True);
                await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                {
                    using WotDocumentSet ignored = await staging.ReadAsync(
                        "source", new WotNodeSetConverterOptions(), cancellation.Token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            }
            Assert.That(Directory.Exists(directory), Is.False);
        }
    }
}
