// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server;
using Opc.Ua.XRegistry.Server;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Verifies the resource lifecycle the model declares on <c>GroupType</c>: a resource version
    /// is created and optionally opened for writing, the document is transferred through the
    /// <c>FileType</c> Methods <c>ResourceType</c> inherits, and closing the write handle commits
    /// the document to the resource store and publishes the Opaque content-id fast path.
    /// </summary>
    [TestFixture]
    [Category("XRegistry")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class XRegistryResourceLifecycleTests
    {
        [Test]
        public async Task CreateResourceMaterializesAResourceFromTheModelAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult result = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", string.Empty, false, CancellationToken.None)
                .ConfigureAwait(false);

            var resource = (ResourceState?)nm.Find(result.ResourceNodeId);
            var groupState = (GroupState)nm.Find(group)!;
            var registry = (RegistryState)nm.Find(
                new NodeId(XRegistryWellKnown.RegistryObject, NamespaceIndex(nm)))!;
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(result.ServiceResult), Is.True);
                Assert.That(result.AssignedVersionId, Is.EqualTo("1"),
                    "An empty VersionId lets the server assign the next one.");
                Assert.That(result.FileHandle, Is.Zero, "No handle unless RequestFileOpen is set.");
                Assert.That(resource, Is.Not.Null);
                Assert.That(resource, Is.InstanceOf<FileState>(),
                    "ResourceType is a FileType, so the document transfers over the file Methods.");
                Assert.That(resource!.BrowseName, Is.EqualTo(new QualifiedName("1", NamespaceIndex(nm))));
                Assert.That(resource.VersionId, Is.Null);
                Assert.That(resource.Parent, Is.TypeOf<ResourceVersionsState>());
                var versions = (ResourceVersionsState)resource.Parent!;
                var logical = (ResourceState)versions.Parent!;
                Assert.That(logical.BrowseName, Is.EqualTo(new QualifiedName("urn:doc", NamespaceIndex(nm))));
                Assert.That(logical.VersionId!.Value, Is.EqualTo("1"));
                Assert.That(logical.Parent, Is.TypeOf<ResourceCollectionState>());
                Assert.That(((ResourceCollectionState)logical.Parent!).Parent, Is.SameAs(groupState));
                Assert.That(registry.Xid!.Value, Is.EqualTo("/"));
                Assert.That(groupState.Xid!.Value, Is.EqualTo("/groups/schemas"));
                Assert.That(
                    resource.Xid!.Value,
                    Is.EqualTo("/groups/schemas/resources/urn:doc/versions/1"));
            });
        }

        [Test]
        public async Task CreateResourceReturnsAWriteHandleWhenRequestedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult result = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", string.Empty, true, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(result.FileHandle, Is.Not.Zero);
        }

        [Test]
        public async Task CreateResourceRejectsADuplicateVersionAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult first = await CreateResourceAsync(nm, group, "urn:doc", "7")
                .ConfigureAwait(false);
            CreateResourceMethodStateResult second = await CreateResourceAsync(nm, group, "urn:doc", "7")
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(first.ServiceResult), Is.True);
                Assert.That(second.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadNodeIdExists));
            });
        }

        [Test]
        public async Task CreateResourceRejectsAnUnknownGroupAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);

            CreateResourceMethodStateResult result = await CreateResourceAsync(
                nm, new NodeId(999999u, 1), "urn:doc", "1").ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task CreateResourceRejectsAnEmptyResourceIdAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult result = await CreateResourceAsync(
                nm, group, string.Empty, "1").ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidArgument));
        }

        [Test]
        public async Task GetOrCreateResourceIsIdempotentAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            GetOrCreateResourceMethodStateResult created = await nm.OnGetOrCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", false, CancellationToken.None)
                .ConfigureAwait(false);
            GetOrCreateResourceMethodStateResult fetched = await nm.OnGetOrCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", false, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(created.Created, Is.True);
                Assert.That(fetched.Created, Is.False);
                Assert.That(fetched.ResourceNodeId, Is.EqualTo(created.ResourceNodeId));
            });
        }

        /// <summary>
        /// The full upload path: the write handle from CreateResource carries the document through
        /// the inherited FileType Write, and Close commits it and bootstraps the content-addressed
        /// fast path.
        /// </summary>
        [Test]
        public async Task ClosingAWriteHandleCommitsTheDocumentAndPublishesTheFastPathAsync()
        {
            (XRegistryRegistrationNodeManager nodeManager, IXRegistryResourceStore store) =
                await CreateAddressSpaceWithStoreAsync().ConfigureAwait(false);
            using XRegistryRegistrationNodeManager nm = nodeManager;
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            byte[] document = [0x10, 0x20, 0x30];

            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", string.Empty, true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;

            WriteMethodStateResult written = await resource.Write!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Write, created.ResourceNodeId, created.FileHandle,
                ByteString.From(document)).ConfigureAwait(false);
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, created.ResourceNodeId, created.FileHandle).ConfigureAwait(false);

            // The fake provider makes the content id the document itself.
            var fastPathNodeId = new NodeId(ByteString.From(document), NamespaceIndex(nm));
            var fastPath = (BaseDataVariableState?)nm.Find(fastPathNodeId);
            ByteString stored = await store
                .ReadAsync(created.ResourceNodeId.ToString()!, 0, int.MaxValue)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(written.ServiceResult), Is.True);
                Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
                Assert.That(stored.IsNull, Is.False, "The document is committed to the store.");
                Assert.That(stored.Span.ToArray(), Is.EqualTo(document));
                Assert.That(fastPath, Is.Not.Null, "Close bootstraps the Opaque content-id node.");
                Assert.That(resource.Epoch!.Value, Is.EqualTo(2u), "Close bumps the epoch.");
            });
        }

        [Test]
        public async Task WriteBeyondTheResourceByteLimitIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                o => o.MaxResourceBytes = 4).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", string.Empty, true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;

            WriteMethodStateResult ok = await WriteAsync(nm, resource, created, new byte[4])
                .ConfigureAwait(false);
            WriteMethodStateResult tooLarge = await WriteAsync(nm, resource, created, new byte[1])
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(ok.ServiceResult), Is.True);
                Assert.That(tooLarge.ServiceResult.StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadRequestTooLarge));
            });
        }

        [Test]
        public async Task RejectedOversizedWriteLeavesTheVersionUnchangedAsync()
        {
            var store = new CountingResourceStore();
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                options =>
                {
                    options.MaxResourceBytes = 4;
                    options.ResourceStore = store;
                }).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext,
                null!,
                group,
                "urn:doc",
                "1",
                true,
                CancellationToken.None).ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;
            uint epoch = resource.Epoch!.Value;
            DateTimeUtc modifiedAt = resource.ModifiedAt!.Value;

            WriteMethodStateResult rejected = await WriteAsync(
                nm,
                resource,
                created,
                new byte[5]).ConfigureAwait(false);
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext),
                resource.Close,
                resource.NodeId,
                created.FileHandle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(
                    rejected.ServiceResult.StatusCode,
                    Is.EqualTo(StatusCodes.BadRequestTooLarge));
                Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
                Assert.That(resource.Epoch.Value, Is.EqualTo(epoch));
                Assert.That(resource.ModifiedAt.Value, Is.EqualTo(modifiedAt));
                Assert.That(store.WriteCount, Is.Zero);
                Assert.That(store.DeleteCount, Is.Zero);
            });
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task EraseExistingStagesAnEmptyDocumentEvenWithoutNonemptyWritesAsync(bool emptyWrite)
        {
            var store = new InMemoryResourceStore();
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                options => options.ResourceStore = store).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            ResourceState resource = await RegisterVersionAsync(
                nm,
                group,
                "urn:doc",
                "1",
                s_document).ConfigureAwait(false);
            uint epoch = resource.Epoch!.Value;
            DateTimeUtc modifiedAt = resource.ModifiedAt!.Value;
            string storeKey = resource.NodeId.ToString()!;

            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(nm.SystemContext),
                resource.Open,
                resource.NodeId,
                kWriteMode | kEraseExistingMode).ConfigureAwait(false);
            Assert.That(opened.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            if (emptyWrite)
            {
                WriteMethodStateResult empty = await resource.Write!.OnCall!(
                    new NodeCallbackContext(nm.SystemContext),
                    resource.Write,
                    resource.NodeId,
                    opened.FileHandle,
                    ByteString.Empty).ConfigureAwait(false);
                Assert.That(empty.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            }
            Assert.That(resource.Epoch.Value, Is.EqualTo(epoch));
            Assert.That(resource.ModifiedAt.Value, Is.EqualTo(modifiedAt));
            Assert.That(await store.ReadAsync(storeKey, 0, int.MaxValue).ConfigureAwait(false),
                Is.EqualTo(ByteString.From(s_document)));
            DateTimeUtc start = DateTimeUtc.Now;
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext),
                resource.Close,
                resource.NodeId,
                opened.FileHandle).ConfigureAwait(false);

            DateTimeUtc end = DateTimeUtc.Now;
            ByteString stored = await store.ReadAsync(storeKey, 0, int.MaxValue).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
                Assert.That(resource.Epoch.Value, Is.EqualTo(epoch + 1));
                Assert.That(resource.ModifiedAt.Value, Is.InRange(start, end));
                Assert.That(stored.IsNull, Is.False);
                Assert.That(stored.IsEmpty, Is.True);
                Assert.That(resource.Size!.Value, Is.Zero);
                Assert.That(nm.Find(new NodeId(ByteString.From(s_document), NamespaceIndex(nm))), Is.Null);
            });
        }

        [Test]
        public async Task ByteIdenticalCloseAdvancesEpochWithoutReplacingOffsetStoreBytesAsync()
        {
            var store = new CountingResourceStore();
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                options => options.ResourceStore = store).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            ResourceState resource = await RegisterVersionAsync(
                nm,
                group,
                "urn:doc",
                "1",
                s_document).ConfigureAwait(false);
            uint epoch = resource.Epoch!.Value;
            store.ResetCounts();

            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(nm.SystemContext),
                resource.Open,
                resource.NodeId,
                kWriteMode).ConfigureAwait(false);
            Assert.That(opened.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            WriteMethodStateResult written = await resource.Write!.OnCall!(
                new NodeCallbackContext(nm.SystemContext),
                resource.Write,
                resource.NodeId,
                opened.FileHandle,
                ByteString.From(s_document)).ConfigureAwait(false);
            Assert.That(written.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            WriteMethodStateResult empty = await resource.Write.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Write, resource.NodeId, opened.FileHandle, default)
                .ConfigureAwait(false);
            Assert.That(empty.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.Good));
            DateTimeUtc start = DateTimeUtc.Now;
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext),
                resource.Close,
                resource.NodeId,
                opened.FileHandle).ConfigureAwait(false);

            DateTimeUtc end = DateTimeUtc.Now;
            ByteString stored = await store.ReadAsync(resource.NodeId.ToString()!, 0, int.MaxValue)
                .ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True);
                Assert.That(resource.Epoch.Value, Is.EqualTo(epoch + 1));
                Assert.That(resource.ModifiedAt!.Value, Is.InRange(start, end));
                Assert.That(stored, Is.EqualTo(ByteString.From(s_document)));
                Assert.That(store.WriteCount, Is.Zero);
                Assert.That(store.DeleteCount, Is.Zero);
            });
        }

        [Test]
        public async Task WriteOnAnUnknownHandleIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            CreateResourceMethodStateResult created = await CreateResourceAsync(nm, group, "urn:doc", "1")
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;

            WriteMethodStateResult result = await resource.Write!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Write, created.ResourceNodeId, 4242u,
                ByteString.From([1])).ConfigureAwait(false);

            Assert.That(result.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task ReadStreamsTheCommittedDocumentAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            byte[] document = [1, 2, 3, 4, 5];

            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", string.Empty, true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;
            await WriteAsync(nm, resource, created, document).ConfigureAwait(false);
            await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, created.ResourceNodeId, created.FileHandle).ConfigureAwait(false);

            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Open, created.ResourceNodeId, 1).ConfigureAwait(false);
            ReadMethodStateResult first = await resource.Read!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Read, created.ResourceNodeId, opened.FileHandle, 3).ConfigureAwait(false);
            ReadMethodStateResult second = await resource.Read!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Read, created.ResourceNodeId, opened.FileHandle, 3).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(opened.FileHandle, Is.Not.Zero);
                Assert.That(first.Data.Span.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3 }));
                Assert.That(second.Data.Span.ToArray(), Is.EqualTo(new byte[] { 4, 5 }),
                    "The cursor advances and the final read is short.");
            });
        }

        [Test]
        public async Task CloseWithoutAContentIdProviderIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                o => o.ContentIdProvider = null).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", string.Empty, true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;

            // Stage a document on the registration handle to reach the fingerprinting step.
            await WriteAsync(nm, resource, created, [1, 2]).ConfigureAwait(false);
            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, created.ResourceNodeId, created.FileHandle).ConfigureAwait(false);

            Assert.That(closed.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadNotSupported));
        }

        [Test]
        public async Task RegisteringBeyondTheResourceLimitIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                o => o.MaxRegisteredResources = 1).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult first = await CreateResourceAsync(nm, group, "a", "1")
                .ConfigureAwait(false);
            CreateResourceMethodStateResult second = await CreateResourceAsync(nm, group, "b", "1")
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(first.ServiceResult), Is.True);
                Assert.That(second.ServiceResult.StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadTooManyOperations));
            });
        }

        [Test]
        public async Task OpeningBeyondTheConcurrentUploadLimitIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                o => o.MaxConcurrentUploads = 1).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            // The first create takes the only upload slot by asking for an open write handle.
            CreateResourceMethodStateResult first = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "a", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            CreateResourceMethodStateResult second = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "b", "1", true, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(first.ServiceResult), Is.True);
                Assert.That(second.ServiceResult.StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadTooManyOperations),
                    "A second concurrent upload exceeds MaxConcurrentUploads.");
            });
        }

        [Test]
        public async Task OpenBeyondTheConcurrentUploadLimitIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                o => o.MaxConcurrentUploads = 1).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "a", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;

            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Open, created.ResourceNodeId, kWriteMode).ConfigureAwait(false);

            Assert.That(opened.ServiceResult.StatusCode.Code,
                Is.EqualTo(StatusCodes.BadNotWritable));
        }

        [Test]
        public async Task ReadWithAnUnknownHandleIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            (ResourceState resource, CreateResourceMethodStateResult created) =
                await CreateOpenResourceAsync(nm).ConfigureAwait(false);

            ReadMethodStateResult read = await resource.Read!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Read, created.ResourceNodeId, created.FileHandle + 999, 16).ConfigureAwait(false);

            Assert.That(read.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task ReadOnAWriteHandleIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            (ResourceState resource, CreateResourceMethodStateResult created) =
                await CreateOpenResourceAsync(nm).ConfigureAwait(false);

            ReadMethodStateResult read = await resource.Read!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Read, created.ResourceNodeId, created.FileHandle, 16).ConfigureAwait(false);

            Assert.That(read.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState),
                "A handle opened for writing cannot be read from.");
        }

        [Test]
        public async Task ReadPastTheEndOfTheDocumentReturnsAnEmptyChunkAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            (ResourceState resource, uint handle) =
                await WriteAndReopenForReadAsync(nm, s_document).ConfigureAwait(false);

            ReadMethodStateResult all = await ReadAsync(nm, resource, handle, s_document.Length)
                .ConfigureAwait(false);
            ReadMethodStateResult past = await ReadAsync(nm, resource, handle, 16)
                .ConfigureAwait(false);
            ReadMethodStateResult zero = await ReadAsync(nm, resource, handle, 0)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(all.Data.Span.ToArray(), Is.EqualTo(s_document));
                Assert.That(ServiceResult.IsGood(past.ServiceResult), Is.True);
                Assert.That(past.Data.Span.Length, Is.Zero, "Reading at EOF yields an empty chunk.");
                Assert.That(zero.Data.Span.Length, Is.Zero, "A zero-length read yields nothing.");
            });
        }

        [Test]
        public async Task CloseWithAnUnknownHandleIsRejectedAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            (ResourceState resource, CreateResourceMethodStateResult created) =
                await CreateOpenResourceAsync(nm).ConfigureAwait(false);

            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, created.ResourceNodeId, created.FileHandle + 999).ConfigureAwait(false);

            Assert.That(closed.ServiceResult.StatusCode.Code, Is.EqualTo(StatusCodes.BadInvalidState));
        }

        [Test]
        public async Task ClosingAReadHandleDoesNotRepublishTheDocumentAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            (ResourceState resource, uint handle) =
                await WriteAndReopenForReadAsync(nm, s_document).ConfigureAwait(false);

            CloseMethodStateResult closed = await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, resource.NodeId, handle)
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(closed.ServiceResult), Is.True,
                "Closing a read handle just releases it; only a write handle commits.");
        }

        [Test]
        public async Task IdenticalDocumentsReuseTheSameFastPathNodeAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            NodeId firstFastPath = await RegisterAsync(nm, group, "a", s_document).ConfigureAwait(false);
            NodeId secondFastPath = await RegisterAsync(nm, group, "b", s_document).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(firstFastPath.IsNull, Is.False);
                Assert.That(secondFastPath, Is.EqualTo(firstFastPath),
                    "Identity is derived from the bytes, so identical documents share one node.");
                Assert.That(nm.Find(firstFastPath), Is.Not.Null);
            });
        }

        private static async Task<NodeId> RegisterAsync(
            XRegistryRegistrationNodeManager nm,
            NodeId group,
            string resourceId,
            byte[] document)
        {
            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, resourceId, "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;
            await WriteAsync(nm, resource, created, document).ConfigureAwait(false);
            await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, created.ResourceNodeId, created.FileHandle).ConfigureAwait(false);
            return new NodeId(
                new XRegistryServerTestHarness.FakeContentIdProvider()
                    .ComputeContentId("application/octet-stream", document),
                NamespaceIndex(nm));
        }

        private static ValueTask<ReadMethodStateResult> ReadAsync(
            XRegistryRegistrationNodeManager nm,
            ResourceState resource,
            uint handle,
            int length)
        {
            return resource.Read!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Read, resource.NodeId, handle, length);
        }

        /// <summary>
        /// Creates a resource, streams <paramref name="document"/> into it, commits it and reopens
        /// it for reading, returning the read handle.
        /// </summary>
        private static async Task<(ResourceState Resource, uint Handle)> WriteAndReopenForReadAsync(
            XRegistryRegistrationNodeManager nm,
            byte[] document)
        {
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);

            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;
            await WriteAsync(nm, resource, created, document).ConfigureAwait(false);
            await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, created.ResourceNodeId, created.FileHandle).ConfigureAwait(false);

            OpenMethodStateResult opened = await resource.Open!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Open, created.ResourceNodeId, kReadMode).ConfigureAwait(false);
            return (resource, opened.FileHandle);
        }

        private static async Task<(ResourceState, CreateResourceMethodStateResult)>
            CreateOpenResourceAsync(XRegistryRegistrationNodeManager nm)
        {
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            return ((ResourceState)nm.Find(created.ResourceNodeId)!, created);
        }

        [Test]
        public async Task RewritingWithAShorterDocumentTruncatesTheStoredBytesAsync()
        {
            (XRegistryRegistrationNodeManager nodeManager, IXRegistryResourceStore store) =
                await CreateAddressSpaceWithStoreAsync().ConfigureAwait(false);
            using XRegistryRegistrationNodeManager nm = nodeManager;
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);
            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;

            byte[] longDocument = [1, 2, 3, 4, 5, 6, 7, 8];
            await WriteAsync(nm, resource, created, longDocument).ConfigureAwait(false);
            await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, resource.NodeId, created.FileHandle).ConfigureAwait(false);

            byte[] shortDocument = [9, 9];
            OpenMethodStateResult reopened = await resource.Open!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Open, resource.NodeId,
                kWriteMode | kEraseExistingMode)
                .ConfigureAwait(false);
            await resource.Write!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Write, resource.NodeId, reopened.FileHandle,
                ByteString.From(shortDocument)).ConfigureAwait(false);
            await resource.Close.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, resource.NodeId, reopened.FileHandle).ConfigureAwait(false);

            string storeKey = created.ResourceNodeId.ToString()!;
            ByteString stored = await store.ReadAsync(storeKey, 0, int.MaxValue).ConfigureAwait(false);

            Assert.Multiple(async () =>
            {
                Assert.That(stored.Span.ToArray(), Is.EqualTo(shortDocument),
                    "A shorter replacement must not leave the tail of the previous version behind.");
                Assert.That(await store.GetLengthAsync(storeKey).ConfigureAwait(false),
                    Is.EqualTo(shortDocument.Length));
            });
        }

        [Test]
        public async Task GetOrCreateResourceHonoursTheConcurrentUploadLimitOnAnExistingResourceAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                o => o.MaxConcurrentUploads = 1).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            // Creates the resource and takes the only upload slot.
            GetOrCreateResourceMethodStateResult first = await nm.OnGetOrCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            // Re-registers the *existing* resource, which also hands out a write handle.
            GetOrCreateResourceMethodStateResult second = await nm.OnGetOrCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(first.ServiceResult), Is.True);
                Assert.That(first.Created, Is.True);
                Assert.That(second.ServiceResult.StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadNotWritable),
                    "A Version permits only one open writer.");
            });
        }

        [Test]
        public async Task ClosingTheHandleFromAnExistingResourceFreesTheUploadSlotAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                o => o.MaxConcurrentUploads = 1).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            GetOrCreateResourceMethodStateResult first = await nm.OnGetOrCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(first.ResourceNodeId)!;
            await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, resource.NodeId, first.FileHandle).ConfigureAwait(false);

            GetOrCreateResourceMethodStateResult second = await nm.OnGetOrCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(second.ServiceResult), Is.True,
                    "Releasing the handle returns the slot, so an idempotent re-registration " +
                    "does not exhaust the budget over time.");
                Assert.That(second.Created, Is.False);
            });
        }

        [Test]
        public async Task GetOrCreateResourceThenCloseKeepsTheExistingDocumentAsync()
        {
            (XRegistryRegistrationNodeManager nodeManager, IXRegistryResourceStore store) =
                await CreateAddressSpaceWithStoreAsync().ConfigureAwait(false);
            using XRegistryRegistrationNodeManager nm = nodeManager;
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            // Register a document.
            GetOrCreateResourceMethodStateResult first = await nm.OnGetOrCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(first.ResourceNodeId)!;
            byte[] document = [1, 2, 3, 4];
            await resource.Write!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Write, resource.NodeId, first.FileHandle,
                ByteString.From(document)).ConfigureAwait(false);
            await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, resource.NodeId, first.FileHandle).ConfigureAwait(false);

            string xidAfterRegister = resource.Xid!.Value;
            NodeId fastPath = new(ByteString.From(document), NamespaceIndex(nm));
            Assert.That(nm.Find(fastPath), Is.Not.Null, "Precondition: the fast path exists.");

            // Re-register idempotently. The server hands out a write handle even though the version
            // already existed, and the client releases it without writing.
            GetOrCreateResourceMethodStateResult second = await nm.OnGetOrCreateResourceAsync(
                nm.SystemContext, null!, group, "urn:doc", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            await resource.Close.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Close, resource.NodeId, second.FileHandle).ConfigureAwait(false);

            string storeKey = first.ResourceNodeId.ToString()!;
            ByteString stored = await store.ReadAsync(storeKey, 0, int.MaxValue).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(second.Created, Is.False);
                Assert.That(stored.Span.ToArray(), Is.EqualTo(document),
                    "Releasing a handle nothing was written through must not erase the document.");
                Assert.That(resource.Xid!.Value, Is.EqualTo(xidAfterRegister),
                    "…nor re-fingerprint the resource as empty.");
                Assert.That(nm.Find(fastPath), Is.Not.Null,
                    "…nor drop the fast-path node the content id resolves to.");
            });
        }

        [Test]
        public async Task AHandleCannotBeUsedThroughADifferentResourceAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync()
                .ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult a = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "a", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            CreateResourceMethodStateResult b = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "b", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            var resourceB = (ResourceState)nm.Find(b.ResourceNodeId)!;

            // Drive resource A's handle through resource B's Methods.
            WriteMethodStateResult written = await resourceB.Write!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resourceB.Write, resourceB.NodeId, a.FileHandle,
                ByteString.From([9, 9])).ConfigureAwait(false);
            CloseMethodStateResult closed = await resourceB.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resourceB.Close, resourceB.NodeId, a.FileHandle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(written.ServiceResult.StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadInvalidState),
                    "A handle is only valid on the resource it was opened on.");
                Assert.That(closed.ServiceResult.StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadInvalidState));
            });
        }

        [Test]
        public async Task DeletingAResourceReleasesItsOpenHandlesAsync()
        {
            using XRegistryRegistrationNodeManager nm = await CreateAddressSpaceAsync(
                o => o.MaxConcurrentUploads = 1).ConfigureAwait(false);
            NodeId group = await CreateGroupAsync(nm).ConfigureAwait(false);

            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "a", "1", true, CancellationToken.None)
                .ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;

            // Delete without closing; the handle must not keep holding the upload budget.
            await nm.OnDeleteResourceAsync(resource, resource.Epoch!.Value).ConfigureAwait(false);

            CreateResourceMethodStateResult next = await nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, "b", "1", true, CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(next.ServiceResult), Is.True,
                "An unclosed handle on a deleted resource must not exhaust the budget.");
        }

        private static ValueTask<WriteMethodStateResult> WriteAsync(
            XRegistryRegistrationNodeManager nm,
            ResourceState resource,
            CreateResourceMethodStateResult created,
            byte[] data)
        {
            return resource.Write!.OnCall!(
                new NodeCallbackContext(nm.SystemContext), resource.Write, created.ResourceNodeId, created.FileHandle,
                ByteString.From(data));
        }

        private static async Task<ResourceState> RegisterVersionAsync(
            XRegistryRegistrationNodeManager nm,
            NodeId group,
            string resourceId,
            string versionId,
            byte[] data)
        {
            CreateResourceMethodStateResult created = await nm.OnCreateResourceAsync(
                nm.SystemContext,
                null!,
                group,
                resourceId,
                versionId,
                true,
                CancellationToken.None).ConfigureAwait(false);
            var resource = (ResourceState)nm.Find(created.ResourceNodeId)!;
            await WriteAsync(nm, resource, created, data).ConfigureAwait(false);
            await resource.Close!.OnCall!(
                new NodeCallbackContext(nm.SystemContext),
                resource.Close,
                resource.NodeId,
                created.FileHandle).ConfigureAwait(false);
            return resource;
        }

        private static ValueTask<CreateResourceMethodStateResult> CreateResourceAsync(
            XRegistryRegistrationNodeManager nm,
            NodeId group,
            string resourceId,
            string versionId)
        {
            return nm.OnCreateResourceAsync(
                nm.SystemContext, null!, group, resourceId, versionId, false, CancellationToken.None);
        }

        private static async Task<NodeId> CreateGroupAsync(XRegistryRegistrationNodeManager nm)
        {
            CreateGroupMethodStateResult result = await nm.OnCreateGroupAsync(
                nm.SystemContext, null!, new NodeId(XRegistryWellKnown.RegistryObject, NamespaceIndex(nm)),
                "schemas", CancellationToken.None)
                .ConfigureAwait(false);
            return result.GroupNodeId;
        }

        private static ushort NamespaceIndex(XRegistryRegistrationNodeManager nm)
        {
            return (ushort)nm.SystemContext.NamespaceUris.GetIndex(
                XRegistryWellKnown.XRegistryNamespaceUri);
        }

        private static async Task<XRegistryRegistrationNodeManager> CreateAddressSpaceAsync(
            System.Action<XRegistryServerOptions>? configure = null)
        {
            var options = new XRegistryServerOptions
            {
                ContentIdProvider = new XRegistryServerTestHarness.FakeContentIdProvider()
            };
            configure?.Invoke(options);

            Mock<IServerInternal> server =
                XRegistryServerTestHarness.CreateServer(options.RegistryNamespaceUri);
            var nm = new RegistrationTestOwner(server.Object.AsNodeProviderContext(), null!, options);
            await nm.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>(),
                CancellationToken.None).ConfigureAwait(false);
            return nm;
        }

        private static async Task<(
            XRegistryRegistrationNodeManager Manager,
            IXRegistryResourceStore Store)> CreateAddressSpaceWithStoreAsync()
        {
            var options = new XRegistryServerOptions
            {
                ContentIdProvider = new XRegistryServerTestHarness.FakeContentIdProvider()
            };
            Mock<IServerInternal> server =
                XRegistryServerTestHarness.CreateServer(options.RegistryNamespaceUri);
            var nm = new RegistrationTestOwner(server.Object.AsNodeProviderContext(), null!, options);
            await nm.CreateAddressSpaceAsync(
                new Dictionary<NodeId, IList<IReference>>(),
                CancellationToken.None).ConfigureAwait(false);
            return (nm, options.ResourceStore);
        }

        private sealed class CountingResourceStore : IXRegistryResourceStore
        {
            public int WriteCount { get; private set; }
            public int DeleteCount { get; private set; }

            public void ResetCounts()
            {
                WriteCount = 0;
                DeleteCount = 0;
            }

            public ValueTask<ByteString> ReadAsync(
                string resourceKey,
                long offset,
                int count,
                CancellationToken ct = default)
            {
                return m_inner.ReadAsync(resourceKey, offset, count, ct);
            }

            public ValueTask WriteAsync(
                string resourceKey,
                long offset,
                ByteString data,
                CancellationToken ct = default)
            {
                WriteCount++;
                return m_inner.WriteAsync(resourceKey, offset, data, ct);
            }

            public ValueTask<long> GetLengthAsync(
                string resourceKey,
                CancellationToken ct = default)
            {
                return m_inner.GetLengthAsync(resourceKey, ct);
            }

            public ValueTask<bool> DeleteAsync(
                string resourceKey,
                CancellationToken ct = default)
            {
                DeleteCount++;
                return m_inner.DeleteAsync(resourceKey, ct);
            }

            private readonly InMemoryResourceStore m_inner = new();
        }

        private const byte kWriteMode = 2;
        private const byte kEraseExistingMode = 4;
        private const byte kReadMode = 1;
        private static readonly byte[] s_document = [0x01, 0x02, 0x03, 0x04];
    }
}
