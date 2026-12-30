// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Opc.Ua.WotCon.Server.Assets;
using Opc.Ua.WotCon.Server.ThingDescriptions;

namespace Opc.Ua.WotCon.Tests
{
    /// <summary>
    /// Direct tests for <see cref="WotAssetFileManager"/> that exercise the
    /// Spec §6.3.10 file primitives without spinning up a full server. The
    /// generated <c>WoTAssetFileState</c> is created in isolation via the
    /// source-generated factory; method handlers are invoked directly.
    /// </summary>
    [TestFixture]
    [Category("WotCon")]
    [Parallelizable(ParallelScope.All)]
    public sealed class WotAssetFileManagerTests
    {
        private const byte ModeRead = 1;
        private const byte ModeWriteErase = 6;

        /// <summary>
        /// Verifies that open with unsupported mode returns bad not supported.
        /// </summary>
        [TestCase((byte)0)]
        [TestCase((byte)2)]   // Write only
        [TestCase((byte)3)]   // Read+Write
        [TestCase((byte)4)]   // EraseExisting only
        [TestCase((byte)5)]   // Read+EraseExisting
        [TestCase((byte)7)]   // Read+Write+EraseExisting
        [TestCase((byte)8)]   // Append only
        [TestCase((byte)10)]  // Write+Append
        [TestCase((byte)16)]  // unknown high bit
        public void OpenWithUnsupportedModeReturnsBadNotSupported(byte mode)
        {
            using var harness = new Harness();
            uint handle = 0;
            ServiceResult result = harness.Open(mode, ref handle);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadNotSupported));
            Assert.That(handle, Is.Zero, "No handle is allocated for a rejected mode.");
        }

        /// <summary>
        /// Verifies that a FileType handle can be opened for reading.
        /// </summary>
        [Test]
        public void OpenWithReadModeSucceeds()
        {
            using var harness = new Harness();
            uint handle = 0;
            ServiceResult result = harness.Open(ModeRead, ref handle);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(handle, Is.GreaterThan(0u));
            Assert.That(harness.File.OpenCount!.Value, Is.EqualTo((ushort)1));
        }

        /// <summary>
        /// Verifies that a FileType handle can be opened for writing with content erasure.
        /// </summary>
        [Test]
        public void OpenWithWriteEraseModeSucceeds()
        {
            using var harness = new Harness();
            uint handle = 0;
            ServiceResult result = harness.Open(ModeWriteErase, ref handle);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(handle, Is.GreaterThan(0u));
        }

        /// <summary>
        /// Verifies that open enforces reader writer exclusion.
        /// </summary>
        /// <param name="firstMode">The first mode used by this test case.</param>
        /// <param name="secondMode">The second mode used by this test case.</param>
        [TestCase(ModeWriteErase, ModeWriteErase)]
        [TestCase(ModeRead, ModeWriteErase)]
        [TestCase(ModeWriteErase, ModeRead)]
        public void OpenEnforcesReaderWriterExclusion(byte firstMode, byte secondMode)
        {
            using var harness = new Harness();
            uint first = 0;
            Assert.That(ServiceResult.IsGood(harness.Open(firstMode, ref first)), Is.True);
            uint second = 0;
            ServiceResult result = harness.Open(secondMode, ref second);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
            Assert.That(second, Is.Zero);
            Assert.That(harness.File.OpenCount!.Value, Is.EqualTo((ushort)1));
        }

        /// <summary>
        /// Verifies that close and update retains exclusive writer until callback completes.
        /// </summary>
        /// <param name="nextMode">The next mode used by this test case.</param>
        [TestCase(ModeRead)]
        [TestCase(ModeWriteErase)]
        public async Task CloseAndUpdateRetainsExclusiveWriterUntilCallbackCompletes(byte nextMode)
        {
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var harness = new Harness(materialise: async (_, _) =>
            {
                entered.SetResult(true);
                await release.Task.ConfigureAwait(false);
                return ServiceResult.Good;
            });
            uint handle = 0;
            Assert.That(ServiceResult.IsGood(harness.Open(ModeWriteErase, ref handle)), Is.True);
            harness.Write(handle, ByteString.From(Encoding.UTF8.GetBytes(/*lang=json,strict*/ """{"name":"pending"}""")));
            Task<ServiceResult> close = harness.CloseAndUpdateAsync(handle).AsTask();
            try
            {
                Task ready = await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromSeconds(10)))
                    .ConfigureAwait(false);
                Assert.That(ready, Is.SameAs(entered.Task));
                uint next = 0;
                ServiceResult opened = harness.Open(nextMode, ref next);

                Assert.That(opened.StatusCode, Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(next, Is.Zero);
            }
            finally
            {
                release.TrySetResult(true);
                await close.ConfigureAwait(false);
            }

            uint reopened = 0;
            Assert.That(ServiceResult.IsGood(harness.Open(nextMode, ref reopened)), Is.True);
            harness.Close(reopened);
        }

        /// <summary>
        /// Verifies that opening beyond the FileType handle bound returns BadTooManyOperations.
        /// </summary>
        [Test]
        public void OpenBeyondMaxHandlesReturnsBadTooManyOperations()
        {
            using var harness = new Harness(maxOpenHandles: 2);
            uint h1 = 0;
            uint h2 = 0;
            harness.Open(ModeRead, ref h1);
            harness.Open(ModeRead, ref h2);
            uint h3 = 0;
            ServiceResult result = harness.Open(ModeRead, ref h3);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadTooManyOperations));
        }

        /// <summary>
        /// Verifies that read rejects non positive lengths without closing the handle.
        /// </summary>
        [TestCase(0)]
        [TestCase(-1)]
        public void ReadRejectsNonPositiveLengthsWithoutClosingTheHandle(int length)
        {
            using var harness = new Harness();
            uint handle = 0;
            Assert.That(ServiceResult.IsGood(harness.Open(ModeRead, ref handle)), Is.True);
            ByteString data = default;

            ServiceResult result = harness.Read(handle, length, ref data);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(harness.File.OpenCount!.Value, Is.EqualTo((ushort)1));
        }

        /// <summary>
        /// Verifies that set position beyond the file clamps to its end.
        /// </summary>
        [TestCase(ModeRead, 4ul)]
        [TestCase(ModeRead, ulong.MaxValue)]
        [TestCase(ModeWriteErase, 4ul)]
        [TestCase(ModeWriteErase, ulong.MaxValue)]
        public void SetPositionBeyondTheFileClampsToItsEnd(byte mode, ulong requested)
        {
            using var harness = new Harness();
            harness.Upload([1, 2, 3]);
            uint handle = 0;
            Assert.That(ServiceResult.IsGood(harness.Open(mode, ref handle)), Is.True);
            if (mode == ModeWriteErase)
            {
                Assert.That(ServiceResult.IsGood(harness.Write(handle, ByteString.From([1, 2, 3]))), Is.True);
            }

            ServiceResult result = harness.SetPosition(handle, requested);
            ulong position = 0;
            harness.GetPosition(handle, ref position);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(position, Is.EqualTo(3ul));
        }

        /// <summary>
        /// Verifies that write then read round trips bytes.
        /// </summary>
        [Test]
        public void WriteThenReadRoundTripsBytes()
        {
            using var harness = new Harness();
            byte[] payload = Encoding.UTF8.GetBytes("hello world");

            harness.Upload(payload);
            byte[] downloaded = harness.Download();

            Assert.That(downloaded, Is.EqualTo(payload));
        }

        /// <summary>
        /// Verifies that reading an empty file returns no bytes.
        /// </summary>
        [Test]
        public void ReadOnEmptyFileReturnsEmpty()
        {
            using var harness = new Harness();
            uint handle = 0;
            harness.Open(ModeRead, ref handle);
            ByteString data = default;
            ServiceResult result = harness.Read(handle, 256, ref data);
            harness.Close(handle);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(data.IsNull || data.Span.Length == 0, Is.True);
        }

        /// <summary>
        /// Verifies that a read handle supports querying and changing its position.
        /// </summary>
        [Test]
        public void GetPositionAndSetPositionWorkOnReadHandle()
        {
            using var harness = new Harness();
            harness.Upload([1, 2, 3, 4, 5]);
            uint handle = 0;
            harness.Open(ModeRead, ref handle);
            try
            {
                ulong pos = 999;
                ServiceResult getResult = harness.GetPosition(handle, ref pos);
                Assert.That(ServiceResult.IsGood(getResult), Is.True);
                Assert.That(pos, Is.Zero);

                Assert.That(ServiceResult.IsGood(harness.SetPosition(handle, 3)), Is.True);

                pos = 0;
                harness.GetPosition(handle, ref pos);
                Assert.That(pos, Is.EqualTo(3ul));
            }
            finally
            {
                harness.Close(handle);
            }
        }

        /// <summary>
        /// Verifies that read after seeking beyond length returns eof.
        /// </summary>
        [Test]
        public void ReadAfterSeekingBeyondLengthReturnsEof()
        {
            using var harness = new Harness();
            harness.Upload([1, 2, 3]);
            uint handle = 0;
            harness.Open(ModeRead, ref handle);
            try
            {
                ServiceResult result = harness.SetPosition(handle, 100);
                Assert.That(ServiceResult.IsGood(result), Is.True);
                ByteString data = default;
                Assert.That(ServiceResult.IsGood(harness.Read(handle, 4, ref data)), Is.True);
                Assert.That(data.IsEmpty, Is.True);
            }
            finally
            {
                harness.Close(handle);
            }
        }

        /// <summary>
        /// Verifies that reading through a write-only handle returns BadInvalidState.
        /// </summary>
        [Test]
        public void ReadOnWriteHandleReturnsBadInvalidState()
        {
            using var harness = new Harness();
            uint handle = 0;
            harness.Open(ModeWriteErase, ref handle);
            try
            {
                ByteString data = default;
                ServiceResult result = harness.Read(handle, 16, ref data);
                Assert.That(result.StatusCode,
                    Is.EqualTo(StatusCodes.BadInvalidState));
            }
            finally
            {
                harness.Close(handle);
            }
        }

        /// <summary>
        /// Verifies that writing through a read-only handle returns BadInvalidState.
        /// </summary>
        [Test]
        public void WriteOnReadHandleReturnsBadInvalidState()
        {
            using var harness = new Harness();
            uint handle = 0;
            harness.Open(ModeRead, ref handle);
            try
            {
                ServiceResult result = harness.Write(handle, ByteString.From(new byte[] { 1, 2 }));
                Assert.That(result.StatusCode,
                    Is.EqualTo(StatusCodes.BadInvalidState));
            }
            finally
            {
                harness.Close(handle);
            }
        }

        /// <summary>
        /// Verifies that a write exceeding the file size bound returns BadOutOfMemory.
        /// </summary>
        [Test]
        public void WriteBeyondMaxSizeReturnsBadOutOfMemory()
        {
            using var harness = new Harness(maxThingDescriptionSize: 4);
            uint handle = 0;
            harness.Open(ModeWriteErase, ref handle);
            try
            {
                ServiceResult result = harness.Write(
                    handle, ByteString.From(new byte[] { 1, 2, 3, 4, 5 }));
                Assert.That(result.StatusCode,
                    Is.EqualTo(StatusCodes.BadOutOfMemory));
            }
            finally
            {
                harness.Close(handle);
            }
        }

        /// <summary>
        /// Verifies that operations on unknown FileType handles return BadInvalidArgument.
        /// </summary>
        [Test]
        public void OperationsOnUnknownHandleReturnBadInvalidArgument()
        {
            using var harness = new Harness();
            ByteString data = default;
            ServiceResult readResult = harness.Read(fileHandle: 9999, length: 1, data: ref data);
            ServiceResult closeResult = harness.Close(9999);
            ServiceResult writeResult = harness.Write(9999, ByteString.From(new byte[] { 1 }));

            Assert.That(readResult.StatusCode,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(closeResult.StatusCode,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(writeResult.StatusCode,
                Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        /// <summary>
        /// Verifies that close after write discards pending content.
        /// </summary>
        [Test]
        public void CloseAfterWriteDiscardsPendingContent()
        {
            using var harness = new Harness();
            uint handle = 0;
            harness.Open(ModeWriteErase, ref handle);
            harness.Write(handle, ByteString.From(Encoding.UTF8.GetBytes("draft")));
            harness.Close(handle);

            // Persistent content remains unchanged (was empty).
            Assert.That(harness.File.Size!.Value, Is.Zero);
            Assert.That(harness.MaterialiseCallCount, Is.Zero);
            Assert.That(harness.LastMaterialisedTd, Is.Null);
        }

        /// <summary>
        /// Verifies that close and update with valid td invokes materialise callback and persists content.
        /// </summary>
        [Test]
        public async Task CloseAndUpdateWithValidTdInvokesMaterialiseCallbackAndPersistsContent()
        {
            using var harness = new Harness();
            byte[] tdBytes = Encoding.UTF8.GetBytes(/*lang=json,strict*/ """
                {"name":"asset-001","base":"sim://example/asset/1"}
                """);

            uint handle = 0;
            harness.Open(ModeWriteErase, ref handle);
            harness.Write(handle, ByteString.From(tdBytes));
            ServiceResult result = await harness.CloseAndUpdateAsync(handle).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(harness.MaterialiseCallCount, Is.EqualTo(1));
            Assert.That(harness.LastMaterialisedTd!.Name, Is.EqualTo("asset-001"));
            Assert.That(harness.LastMaterialisedTd.Base,
                Is.EqualTo("sim://example/asset/1"));
            Assert.That(harness.File.Size!.Value, Is.EqualTo((ulong)tdBytes.Length));

            // Subsequent Read returns the persisted TD bytes.
            byte[] downloaded = harness.Download();
            Assert.That(downloaded, Is.EqualTo(tdBytes));
        }

        /// <summary>
        /// Verifies that close and update with malformed JSON returns bad decoding error.
        /// </summary>
        [Test]
        public async Task CloseAndUpdateWithMalformedJsonReturnsBadDecodingError()
        {
            using var harness = new Harness();
            uint handle = 0;
            harness.Open(ModeWriteErase, ref handle);
            harness.Write(handle, ByteString.From(Encoding.UTF8.GetBytes("{not json")));
            ServiceResult result = await harness.CloseAndUpdateAsync(handle).ConfigureAwait(false);

            Assert.That(result.StatusCode,
                Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(harness.MaterialiseCallCount, Is.Zero);
            // Bad TD must not become the new persisted content.
            Assert.That(harness.File.Size!.Value, Is.Zero);
        }

        /// <summary>
        /// Verifies that close and update rejects projection plans at the td only gate.
        /// </summary>
        [TestCase("\"uav:projection\"")]
        [TestCase("[\"Thing\",\"uav:projection\"]")]
        [TestCase("[\"tm:ThingModel\",\"uav:projection\"]")]
        public async Task CloseAndUpdateRejectsProjectionPlansAtTheTdOnlyGate(string types)
        {
            using var harness = new Harness();
            string payload = "{\"name\":\"projection\",\"title\":\"Projection plan\",\"@type\":" +
                types +
                ",\"uav:scenario\":\"urn:scenario:projection\"," +
                "\"uav:projects\":[{\"uav:sourceName\":\"source\",\"href\":\"urn:source\"," +
                "\"type\":\"application/td+json\",\"uav:selectAll\":true}]}";
            uint handle = 0;
            Assert.That(ServiceResult.IsGood(harness.Open(ModeWriteErase, ref handle)), Is.True);
            Assert.That(ServiceResult.IsGood(harness.Write(handle, ByteString.From(Encoding.UTF8.GetBytes(payload)))),
                Is.True);

            ServiceResult result = await harness.CloseAndUpdateAsync(handle).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(harness.MaterialiseCallCount, Is.Zero);
            Assert.That(harness.File.Size!.Value, Is.Zero);
            Assert.That(harness.File.OpenCount!.Value, Is.Zero);
        }

        /// <summary>
        /// Verifies that close and update with well formed JSON that is not a thing description materializes nothing.
        /// </summary>
        [Test]
        [TestCase("[1, 2, 3]", TestName = "CloseAndUpdateRejectsJsonThatIsNotAnObject")]
        [TestCase("{}", TestName = "CloseAndUpdateRejectsAnObjectWithoutATitle")]
        [TestCase(
            /*lang=json,strict*/ "{\"description\":\"no title here\"}",
            TestName = "CloseAndUpdateRejectsAnObjectWithOnlyOptionalMembers")]
        public async Task CloseAndUpdateWithWellFormedJsonThatIsNotAThingDescriptionMaterializesNothing(
            string payload)
        {
            // Wot-Con 1.02 requires an uploaded document to be format validated
            // before any node is materialized, and one that fails to materialize
            // nothing and return Bad_DecodingError. Deserializing into the Thing
            // Description shape alone would accept the object cases: every member
            // of that POCO is optional, so "{}" round-trips happily. W3C WoT TD
            // 1.1 section 5.3.1 makes title mandatory, which is what separates a
            // Thing Description from an arbitrary JSON object.
            using var harness = new Harness();
            uint handle = 0;
            harness.Open(ModeWriteErase, ref handle);
            harness.Write(handle, ByteString.From(Encoding.UTF8.GetBytes(payload)));
            ServiceResult result = await harness.CloseAndUpdateAsync(handle).ConfigureAwait(false);

            Assert.That(result.StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadDecodingError));
            Assert.That(harness.MaterialiseCallCount, Is.Zero);
            Assert.That(harness.File.Size!.Value, Is.Zero);
        }

        /// <summary>
        /// Verifies that close and update on read handle returns bad invalid state.
        /// </summary>
        [Test]
        public async Task CloseAndUpdateOnReadHandleReturnsBadInvalidState()
        {
            using var harness = new Harness();
            uint handle = 0;
            harness.Open(ModeRead, ref handle);
            ServiceResult result = await harness.CloseAndUpdateAsync(handle).ConfigureAwait(false);

            Assert.That(result.StatusCode,
                Is.EqualTo(StatusCodes.BadInvalidState));
        }

        /// <summary>
        /// Verifies that close and update propagates callback failure.
        /// </summary>
        [Test]
        public async Task CloseAndUpdatePropagatesCallbackFailure()
        {
            using var harness = new Harness(
                materialise: (_, _) => new ValueTask<ServiceResult>(
                    (ServiceResult)StatusCodes.BadConfigurationError));
            uint handle = 0;
            harness.Open(ModeWriteErase, ref handle);
            harness.Write(handle, ByteString.From(Encoding.UTF8.GetBytes(/*lang=json,strict*/ """{"name":"x"}""")));
            ServiceResult result = await harness.CloseAndUpdateAsync(handle).ConfigureAwait(false);

            Assert.That(result.StatusCode,
                Is.EqualTo(StatusCodes.BadConfigurationError));
            // When the callback fails, the new bytes must not become persistent content.
            Assert.That(harness.File.Size!.Value, Is.Zero);
        }

        /// <summary>
        /// Verifies that open count increases and decreases with handles.
        /// </summary>
        [Test]
        public void OpenCountIncreasesAndDecreasesWithHandles()
        {
            using var harness = new Harness();
            uint h1 = 0;
            uint h2 = 0;
            harness.Open(ModeRead, ref h1);
            Assert.That(harness.File.OpenCount!.Value, Is.EqualTo((ushort)1));
            harness.Open(ModeRead, ref h2);
            Assert.That(harness.File.OpenCount.Value, Is.EqualTo((ushort)2));
            harness.Close(h1);
            Assert.That(harness.File.OpenCount.Value, Is.EqualTo((ushort)1));
            harness.Close(h2);
            Assert.That(harness.File.OpenCount.Value, Is.Zero);
        }

        /// <summary>
        /// Verifies that CloseAndUpdate rejects the draft-only projection-kind marker at the TD-only upload gate.
        /// </summary>
        [Test]
        public async Task CloseAndUpdateRejectsDraftProjectionKindSyntaxAtTheTdOnlyGate()
        {
            using var harness = new Harness();
            byte[] payload = Encoding.UTF8.GetBytes(/*lang=json,strict*/ """
                {
                  "name": "projection",
                  "title": "Projection plan",
                  "@type": ["uav:projection"],
                  "uav:projectionKind": "ThingDescription",
                  "uav:scenario": "urn:scenario:projection",
                  "uav:projects": [{
                    "uav:sourceName": "source",
                    "href": "urn:source",
                    "type": "application/td+json",
                    "uav:selectAll": true
                  }]
                }
                """);
            uint handle = 0;
            Assert.That(ServiceResult.IsGood(harness.Open(ModeWriteErase, ref handle)), Is.True);
            Assert.That(ServiceResult.IsGood(harness.Write(handle, ByteString.From(payload))), Is.True);

            ServiceResult result = await harness.CloseAndUpdateAsync(handle).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadDecodingError));
            Assert.That(harness.MaterialiseCallCount, Is.Zero);
            Assert.That(harness.File.Size!.Value, Is.Zero);
            Assert.That(harness.File.OpenCount!.Value, Is.Zero);
        }

        private sealed class Harness : IDisposable
        {
            private readonly NodeId _objectId;
            private readonly List<ThingDescription> _materialisedTds = [];
            private readonly Func<ThingDescription, CancellationToken, ValueTask<ServiceResult>> _materialiseDelegate;

            public Harness(
                int maxOpenHandles = 4,
                int maxThingDescriptionSize = 1024 * 1024,
                Func<ThingDescription, CancellationToken, ValueTask<ServiceResult>>? materialise = null)
            {
                Context = new SystemContext(null!)
                {
                    NamespaceUris = new NamespaceTable(),
                    EncodeableFactory = EncodeableFactory.Create()
                };
                Context.NamespaceUris.GetIndexOrAppend(Namespaces.WotCon);
                Context.NamespaceUris.GetIndexOrAppend("urn:test");

                _materialiseDelegate = materialise ?? DefaultMaterialise;

                File = Context.CreateInstanceOfWoTAssetFileType(
                    parent: null!,
                    browseName: new QualifiedName("WoTFile", 1));

                // The manager is internal so InternalsVisibleTo gives us access.
                Manager = new WotAssetFileManager(
                    File,
                    maxOpenHandles,
                    maxThingDescriptionSize,
                    _materialiseDelegate,
                    NullLogger.Instance);

                _objectId = File.NodeId;
            }

            public SystemContext Context { get; }

            public WoTAssetFileState File { get; }

            public WotAssetFileManager Manager { get; }

            public int MaterialiseCallCount { get; private set; }

            public ThingDescription? LastMaterialisedTd
                => _materialisedTds.Count == 0 ? null : _materialisedTds[^1];

            public ServiceResult Open(byte mode, ref uint fileHandle)
            {
                OpenMethodStateResult result = Completed(File.Open!.OnCall!.Invoke(
                    new NodeCallbackContext(Context), File.Open, _objectId, mode));
                fileHandle = result.FileHandle;
                return result.ServiceResult ?? ServiceResult.Good;
            }

            public ServiceResult Close(uint fileHandle)
            {
                return Completed(File.Close!.OnCall!.Invoke(
                    new NodeCallbackContext(Context), File.Close, _objectId, fileHandle))
                    .ServiceResult ??
                    ServiceResult.Good;
            }

            public ServiceResult Read(uint fileHandle, int length, ref ByteString data)
            {
                ReadMethodStateResult result = Completed(File.Read!.OnCall!.Invoke(
                    new NodeCallbackContext(Context), File.Read, _objectId, fileHandle, length));
                data = result.Data;
                return result.ServiceResult ?? ServiceResult.Good;
            }

            public ServiceResult Write(uint fileHandle, ByteString data)
            {
                return Completed(File.Write!.OnCall!.Invoke(
                    new NodeCallbackContext(Context), File.Write, _objectId, fileHandle, data))
                    .ServiceResult ??
                    ServiceResult.Good;
            }

            public ServiceResult GetPosition(uint fileHandle, ref ulong position)
            {
                GetPositionMethodStateResult result = Completed(File.GetPosition!.OnCall!.Invoke(
                    new NodeCallbackContext(Context), File.GetPosition, _objectId, fileHandle));
                position = result.Position;
                return result.ServiceResult ?? ServiceResult.Good;
            }

            public ServiceResult SetPosition(uint fileHandle, ulong position)
            {
                return Completed(File.SetPosition!.OnCall!.Invoke(
                    new NodeCallbackContext(Context), File.SetPosition, _objectId, fileHandle, position))
                    .ServiceResult ??
                    ServiceResult.Good;
            }

            /// <summary>
            /// Returns the result of a file method handler that completes synchronously,
            /// as the Thing Description file handlers do.
            /// </summary>
            /// <typeparam name="T">The file handler's result type.</typeparam>
            private static T Completed<T>(ValueTask<T> pending)
            {
                Assert.That(pending.IsCompleted, Is.True, "The file method handler completes synchronously.");
                return pending.Result;
            }

            /// <summary>
            /// Calls the file CloseAndUpdate method for the file handle.
            /// </summary>
            /// <param name="fileHandle">The file handle.</param>
            /// <param name="cancellationToken">The cancellation token supplied by the caller.</param>
            public async ValueTask<ServiceResult> CloseAndUpdateAsync(
                uint fileHandle,
                CancellationToken cancellationToken = default)
            {
                CloseAndUpdateIWoTAssetTypeWoTFileMethodStateResult result =
                    await File.CloseAndUpdate!.OnCall!.Invoke(
                        new NodeCallbackContext(Context, cancellationToken),
                        File.CloseAndUpdate,
                        _objectId,
                        fileHandle).ConfigureAwait(false);
                return result.ServiceResult ?? ServiceResult.Good;
            }

            public void Upload(byte[] content)
            {
                uint handle = 0;
                Open(ModeWriteErase, ref handle);
                try
                {
                    if (content.Length > 0)
                    {
                        Assert.That(
                            ServiceResult.IsGood(Write(handle, ByteString.From(content))),
                            Is.True,
                            "Write inside Upload helper failed.");
                    }
                }
                finally
                {
                    Close(handle);
                }
                // Close discards pending writes, so seed persistent content explicitly.
                Manager.UpdatePersistedContent(content);
            }

            public byte[] Download()
            {
                uint handle = 0;
                Open(ModeRead, ref handle);
                try
                {
                    var buffer = new List<byte>();
                    while (true)
                    {
                        ByteString chunk = default;
                        Read(handle, 1024, ref chunk);
                        if (chunk.IsNull || chunk.Span.Length == 0)
                        {
                            break;
                        }
                        buffer.AddRange(chunk.Span.ToArray());
                        if (chunk.Span.Length < 1024)
                        {
                            break;
                        }
                    }
                    return [.. buffer];
                }
                finally
                {
                    Close(handle);
                }
            }

            public void Dispose()
            {
                Manager.Dispose();
            }

            private ValueTask<ServiceResult> DefaultMaterialise(
                ThingDescription td,
                CancellationToken ct)
            {
                MaterialiseCallCount++;
                _materialisedTds.Add(td);
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            }
        }
    }
}
