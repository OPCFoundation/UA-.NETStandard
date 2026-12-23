// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.FileSystem;
using Opc.Ua.Server.Tests.NodeManager;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.FileSystem
{
    /// <summary>
    /// Verifies the file size, total size and entry count limits of writable file-system mounts.
    /// </summary>
    [TestFixture]
    [Category("FileSystem")]
    public sealed class FileStorageQuotaTests
    {
        [SetUp]
        public void SetUp()
        {
            m_root = Path.Combine(AppContext.BaseDirectory, "fs-quota-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(m_root, "a"));
            File.WriteAllBytes(Path.Combine(m_root, "a", "x.bin"), new byte[1000]);
            m_time = new FakeTimeProvider();
            m_physical = new PhysicalFileSystemProvider(m_root, "Quota");
            m_provider = new Mock<IFileSystemReadWriteProvider>(MockBehavior.Strict);
            ForwardToPhysicalProvider();
            Mock<IServerInternal> server = DeterministicServerMock.Create(out m_queues, m_time);
            server.SetupGet(s => s.Telemetry).Returns(NUnitTelemetryContext.Create());
            m_manager = new FileSystemNodeManager(
                server.Object.AsNodeProviderContext(), new ApplicationConfiguration(), m_provider.Object);
            m_manager.SystemContext.SessionId = new NodeId(100, 1);
        }

        [TearDown]
        public async Task TearDownAsync()
        {
            await m_manager.DisposeAsync().ConfigureAwait(false);
            m_queues.Dispose();
            Directory.Delete(m_root, recursive: true);
        }

        /// <summary>
        /// The limits are finite unless the application changes them, and the factory passes them on.
        /// </summary>
        [Test]
        public async Task LimitsAreFiniteByDefaultAndConfigurableOnTheFactoryAsync()
        {
            var options = new FileDirectoryBindingOptions();
            Assert.Multiple(() =>
            {
                Assert.That(m_manager.MaxFileSize, Is.EqualTo(256L * 1024 * 1024));
                Assert.That(m_manager.MaxTotalBytes, Is.EqualTo(1024L * 1024 * 1024));
                Assert.That(m_manager.MaxTotalEntries, Is.EqualTo(10_000));
                Assert.That(options.MaxFileSize, Is.EqualTo(m_manager.MaxFileSize));
                Assert.That(options.MaxTotalBytes, Is.EqualTo(m_manager.MaxTotalBytes));
                Assert.That(options.MaxTotalEntries, Is.EqualTo(m_manager.MaxTotalEntries));
            });

            var factory = new FileSystemNodeManagerFactory(m_provider.Object)
            {
                MaxFileSize = 1,
                MaxTotalBytes = 2,
                MaxTotalEntries = 3
            };
            await using var created = (FileSystemNodeManager)await factory
                .CreateAsync(m_manager.Context, new ApplicationConfiguration()).ConfigureAwait(false);
            Assert.Multiple(() =>
            {
                Assert.That(created.MaxFileSize, Is.EqualTo(1));
                Assert.That(created.MaxTotalBytes, Is.EqualTo(2));
                Assert.That(created.MaxTotalEntries, Is.EqualTo(3));
            });
        }

        /// <summary>
        /// Negative limits are rejected by the node manager and by the directory binder.
        /// </summary>
        [Test]
        public void NegativeLimitsAreRejected()
        {
            Assert.Multiple(() =>
            {
                Assert.That(() => m_manager.MaxFileSize = -1, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => m_manager.MaxTotalBytes = -1, Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => m_manager.MaxTotalEntries = -1, Throws.TypeOf<ArgumentOutOfRangeException>());
                foreach (FileDirectoryBindingOptions options in new FileDirectoryBindingOptions[]
                {
                    new() { MaxFileSize = -1 },
                    new() { MaxTotalBytes = -1 },
                    new() { MaxTotalEntries = -1 }
                })
                {
                    Assert.That(async () => await BindAsync(CreateBoundRoot(), options).ConfigureAwait(false),
                        Throws.InstanceOf<ArgumentOutOfRangeException>());
                }
            });
        }

        /// <summary>
        /// Repeatedly copying a directory and moving the copy into its source cannot grow the
        /// mount beyond the total size limit.
        /// </summary>
        [Test]
        public async Task RepeatedCopyAndMoveStaysWithinTheTotalSizeAsync()
        {
            m_manager.MaxTotalBytes = 10_000;
            ServiceResult result = ServiceResult.Good;
            for (int ii = 0; ii < 8 && ServiceResult.IsGood(result); ii++)
            {
                result = await MoveOrCopyAsync(string.Empty, DirId("a"), DirId(string.Empty), true, "b")
                    .ConfigureAwait(false);
                if (ServiceResult.IsGood(result))
                {
                    result = await MoveOrCopyAsync(string.Empty, DirId("b"), DirId("a"), false, "c" + ii)
                        .ConfigureAwait(false);
                }
            }

            Assert.Multiple(() =>
            {
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(StoredBytes(), Is.EqualTo(8000));
                Assert.That(Directory.Exists(Path.Combine(m_root, "b")), Is.False);
            });
        }

        /// <summary>
        /// The same copy and move sequence cannot create entries without limit when files are empty.
        /// </summary>
        [Test]
        public async Task CopyAndCreateStayWithinTheEntryCountAsync()
        {
            // "a" and "a/x.bin" exist.
            m_manager.MaxTotalEntries = 5;

            ServiceResult copy = await MoveOrCopyAsync(string.Empty, DirId("a"), DirId(string.Empty), true, "b")
                .ConfigureAwait(false);
            ServiceResult secondCopy = await MoveOrCopyAsync(
                string.Empty, DirId("a"), DirId(string.Empty), true, "c").ConfigureAwait(false);
            ServiceResult file = await CreateFileAsync("one.bin").ConfigureAwait(false);
            ServiceResult refusedFile = await CreateFileAsync("two.bin").ConfigureAwait(false);
            ServiceResult refusedDirectory = await CreateDirectoryAsync("two").ConfigureAwait(false);
            ServiceResult deleted = await DeleteAsync(FileId("one.bin")).ConfigureAwait(false);
            ServiceResult directory = await CreateDirectoryAsync("two").ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(copy.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(secondCopy.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(Directory.Exists(Path.Combine(m_root, "c")), Is.False);
                Assert.That(file.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(refusedFile.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(refusedDirectory.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(deleted.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(directory.StatusCode, Is.EqualTo(StatusCodes.Good));
            });
        }

        /// <summary>
        /// A write that would exceed the file size writes nothing; a write that fits still succeeds.
        /// </summary>
        [Test]
        public async Task WriteStaysWithinTheFileSizeAsync()
        {
            m_manager.MaxFileSize = 1500;
            FileObjectState file = CreateFile("a/x.bin");
            uint handle = await OpenAsync(file, 0x0A).ConfigureAwait(false);

            ServiceResult refused = await WriteAsync(file, handle, 501).ConfigureAwait(false);
            ServiceResult accepted = await WriteAsync(file, handle, 500).ConfigureAwait(false);
            ServiceResult full = await WriteAsync(file, handle, 1).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(accepted.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(full.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(StoredBytes(), Is.EqualTo(1500));
            });
        }

        /// <summary>
        /// Files written by different sessions share the total size, and bytes that are still
        /// buffered in an open stream count.
        /// </summary>
        [Test]
        public async Task ConcurrentSessionsShareTheTotalSizeAsync()
        {
            m_manager.MaxTotalBytes = 1000 + (20 * 100);
            var files = new FileObjectState[4];
            var handles = new uint[files.Length];
            for (int ii = 0; ii < files.Length; ii++)
            {
                await CreateFileAsync("f" + ii).ConfigureAwait(false);
                files[ii] = CreateFile("f" + ii);
                handles[ii] = await OpenAsync(files[ii], 0x02).ConfigureAwait(false);
            }

            int written = 0;
            var writers = new List<Task>();
            for (int ii = 0; ii < files.Length; ii++)
            {
                FileObjectState file = files[ii];
                uint handle = handles[ii];
                writers.Add(Task.Run(async () =>
                {
                    for (int jj = 0; jj < 10; jj++)
                    {
                        if (ServiceResult.IsGood(await WriteAsync(file, handle, 100).ConfigureAwait(false)))
                        {
                            Interlocked.Increment(ref written);
                        }
                    }
                }));
            }
            await Task.WhenAll(writers).ConfigureAwait(false);
            for (int ii = 0; ii < files.Length; ii++)
            {
                await CloseAsync(files[ii], handles[ii]).ConfigureAwait(false);
            }

            Assert.That(written, Is.EqualTo(20));
            Assert.That(StoredBytes(), Is.EqualTo(3000));
        }

        /// <summary>
        /// Overwriting existing content adds no bytes; erasing and deleting a file release its bytes.
        /// </summary>
        [Test]
        public async Task OverwriteEraseAndDeleteReleaseBytesAsync()
        {
            m_manager.MaxTotalBytes = 1000;
            FileObjectState file = CreateFile("a/x.bin");

            uint handle = await OpenAsync(file, 0x02).ConfigureAwait(false);
            ServiceResult overwrite = await WriteAsync(file, handle, 1000).ConfigureAwait(false);
            ServiceResult extend = await WriteAsync(file, handle, 1).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            handle = await OpenAsync(file, 0x06).ConfigureAwait(false);
            ServiceResult afterErase = await WriteAsync(file, handle, 1000).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            ServiceResult delete = await DeleteAsync(DirId("a")).ConfigureAwait(false);
            await CreateFileAsync("y.bin").ConfigureAwait(false);
            FileObjectState other = CreateFile("y.bin");
            handle = await OpenAsync(other, 0x02).ConfigureAwait(false);
            ServiceResult afterDelete = await WriteAsync(other, handle, 1000).ConfigureAwait(false);
            await CloseAsync(other, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(overwrite.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(extend.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(afterErase.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(delete.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(afterDelete.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(StoredBytes(), Is.EqualTo(1000));
            });
        }

        /// <summary>
        /// A failed copy releases what it reserved but keeps counting what it left behind.
        /// </summary>
        [Test]
        public async Task FailedCopyOnlyCountsWhatItLeftBehindAsync()
        {
            m_manager.MaxTotalBytes = 3000;
            m_provider.Setup(p => p.CopyAsync("a", "partial", It.IsAny<CancellationToken>()))
                .Returns<string, string, CancellationToken>((_, target, _) =>
                {
                    Directory.CreateDirectory(Path.Combine(m_root, target));
                    File.WriteAllBytes(Path.Combine(m_root, target, "x.bin"), new byte[400]);
                    throw new IOException("Simulated failure.");
                });
            FileObjectState file = CreateFile("a/x.bin");

            ServiceResult failed = await MoveOrCopyAsync(
                string.Empty, DirId("a"), DirId(string.Empty), true, "partial").ConfigureAwait(false);
            uint handle = await OpenAsync(file, 0x0A).ConfigureAwait(false);
            ServiceResult tooMuch = await WriteAsync(file, handle, 1601).ConfigureAwait(false);
            ServiceResult remaining = await WriteAsync(file, handle, 1600).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsBad(failed), Is.True);
                Assert.That(tooMuch.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(remaining.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(StoredBytes(), Is.EqualTo(3000));
            });
        }

        /// <summary>
        /// A write the provider fails does not consume the quota.
        /// </summary>
        [Test]
        public async Task FailedWriteReleasesItsBytesAsync()
        {
            m_manager.MaxTotalBytes = 2000;
            var stream = new FailingStream { Fail = true };
            m_provider.Setup(p => p.OpenWriteAsync(
                    "a/x.bin", FileWriteMode.Truncate, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Stream>(stream));
            FileObjectState file = CreateFile("a/x.bin");
            uint handle = await OpenAsync(file, 0x06).ConfigureAwait(false);

            Assert.That(() => WriteAsync(file, handle, 1500),
                Throws.InstanceOf<IOException>());
            stream.Fail = false;
            ServiceResult retried = await WriteAsync(file, handle, 1500).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.That(retried.StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        /// <summary>
        /// The mount is measured once, not on every write or create.
        /// </summary>
        [Test]
        public async Task WritesDoNotEnumerateTheMountAgainAsync()
        {
            FileObjectState file = CreateFile("a/x.bin");
            uint handle = await OpenAsync(file, 0x0A).ConfigureAwait(false);
            await WriteAsync(file, handle, 10).ConfigureAwait(false);
            m_provider.Verify(
                p => p.EnumerateAsync(string.Empty, It.IsAny<CancellationToken>()), Times.Once);
            m_provider.Invocations.Clear();

            for (int ii = 0; ii < 20; ii++)
            {
                ServiceResult written = await WriteAsync(file, handle, 10).ConfigureAwait(false);
                Assert.That(ServiceResult.IsGood(written), Is.True);
            }
            await CloseAsync(file, handle).ConfigureAwait(false);
            await CreateFileAsync("new.bin").ConfigureAwait(false);

            m_provider.Verify(
                p => p.EnumerateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Files removed outside the server are noticed before a call is refused, but repeated
        /// refusals do not enumerate the mount each time.
        /// </summary>
        [Test]
        public async Task ExternalChangesAreNoticedBeforeRefusingWithBoundedRescansAsync()
        {
            m_manager.MaxTotalBytes = 1000;
            await CreateFileAsync("y.bin").ConfigureAwait(false);
            FileObjectState file = CreateFile("y.bin");
            uint handle = await OpenAsync(file, 0x02).ConfigureAwait(false);
            File.Delete(Path.Combine(m_root, "a", "x.bin"));

            ServiceResult early = await WriteAsync(file, handle, 1000).ConfigureAwait(false);
            m_time.Advance(TimeSpan.FromSeconds(10));
            ServiceResult accepted = await WriteAsync(file, handle, 1000).ConfigureAwait(false);
            m_provider.Invocations.Clear();
            for (int ii = 0; ii < 5; ii++)
            {
                ServiceResult refused = await WriteAsync(file, handle, 1).ConfigureAwait(false);
                Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            }
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.That(early.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(accepted.StatusCode, Is.EqualTo(StatusCodes.Good));
            m_provider.Verify(
                p => p.EnumerateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Zero disables every limit and the accounting behind it.
        /// </summary>
        [Test]
        public async Task ZeroMeansNoLimitAsync()
        {
            m_manager.MaxFileSize = 0;
            m_manager.MaxTotalBytes = 0;
            m_manager.MaxTotalEntries = 0;
            FileObjectState file = CreateFile("a/x.bin");

            uint handle = await OpenAsync(file, 0x0A).ConfigureAwait(false);
            ServiceResult written = await WriteAsync(file, handle, 5000).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);
            ServiceResult copied = await MoveOrCopyAsync(
                string.Empty, DirId("a"), DirId(string.Empty), true, "b").ConfigureAwait(false);
            m_manager.MaxTotalBytes = 12_001;
            handle = await OpenAsync(file, 0x0A).ConfigureAwait(false);
            ServiceResult last = await WriteAsync(file, handle, 1).ConfigureAwait(false);
            ServiceResult refused = await WriteAsync(file, handle, 1).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(written.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(copied.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(last.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            });
        }

        /// <summary>
        /// A mount that already exceeds the limits stays readable and can be cleaned up, but not grown.
        /// </summary>
        [Test]
        public async Task MountOverTheLimitsCanBeReducedAsync()
        {
            m_manager.MaxTotalBytes = 500;
            m_manager.MaxTotalEntries = 1;
            FileObjectState file = CreateFile("a/x.bin");

            ServiceResult copy = await MoveOrCopyAsync("a", FileId("a/x.bin"), DirId("a"), true, "y.bin")
                .ConfigureAwait(false);
            ServiceResult move = await MoveOrCopyAsync("a", FileId("a/x.bin"), DirId("a"), false, "y.bin")
                .ConfigureAwait(false);
            ServiceResult moveBack = await MoveOrCopyAsync("a", FileId("a/y.bin"), DirId("a"), false, "x.bin")
                .ConfigureAwait(false);
            uint reader = await OpenAsync(file, 0x01).ConfigureAwait(false);
            await CloseAsync(file, reader).ConfigureAwait(false);
            uint handle = await OpenAsync(file, 0x06).ConfigureAwait(false);
            ServiceResult reduced = await WriteAsync(file, handle, 500).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(copy.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(move.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(moveBack.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(reduced.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(StoredBytes(), Is.EqualTo(500));
            });
        }

        /// <summary>
        /// A file larger than the file size limit cannot be duplicated by a copy.
        /// </summary>
        [Test]
        public async Task CopyRefusesFilesOverTheFileSizeAsync()
        {
            m_manager.MaxFileSize = 999;

            ServiceResult copy = await MoveOrCopyAsync(string.Empty, DirId("a"), DirId(string.Empty), true, "b")
                .ConfigureAwait(false);

            Assert.That(copy.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(StoredBytes(), Is.EqualTo(1000));
        }

        /// <summary>
        /// A materialized directory binding enforces the same limits.
        /// </summary>
        [Test]
        public async Task BoundDirectoryEnforcesTheLimitsAsync()
        {
            FileDirectoryState root = CreateBoundRoot();
            await using IFileDirectoryBinding binding = await BindAsync(root, new FileDirectoryBindingOptions
            {
                MaxFileSize = 1200,
                MaxTotalBytes = 2100,
                MaxTotalEntries = 5
            }).ConfigureAwait(false);
            var host = (IFileSystemHost)binding;
            ISystemContext context = m_manager.SystemContext;

            (ServiceResult copy, _) = await FileReadRegressionTests.CallAsync(root.MoveOrCopy!, context, root.NodeId,
                [host.BuildDirectoryNodeId("a"), root.NodeId, true, "b"]).ConfigureAwait(false);
            (ServiceResult refusedCopy, _) = await FileReadRegressionTests.CallAsync(
                root.MoveOrCopy!, context, root.NodeId,
                [host.BuildDirectoryNodeId("a"), root.NodeId, true, "c"]).ConfigureAwait(false);
            (ServiceResult created, List<Variant> output) = await FileReadRegressionTests.CallAsync(
                root.CreateFile!, context, root.NodeId, ["new.bin", true]).ConfigureAwait(false);
            (ServiceResult refusedFile, _) = await FileReadRegressionTests.CallAsync(
                root.CreateFile!, context, root.NodeId, ["other.bin", false]).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(created), Is.True, created.ToString());
            Assert.That(output[1].TryGetValue(out uint handle), Is.True);
            var file = (FileObjectState)root.FindChild(
                context, new QualifiedName("new.bin", root.NodeId.NamespaceIndex))!;
            ServiceResult written = await WriteAsync(file, handle, 100).ConfigureAwait(false);
            ServiceResult refusedWrite = await WriteAsync(file, handle, 1).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(copy.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(refusedCopy.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(refusedFile.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(written.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(refusedWrite.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(StoredBytes(), Is.EqualTo(2100));
            });
        }

        /// <summary>
        /// A file the provider created before its open failed still occupies its entry.
        /// </summary>
        [Test]
        public async Task FailedOpenKeepsCountingTheFileItCreatedAsync()
        {
            m_manager.MaxTotalEntries = 3;
            m_provider.Setup(p => p.OpenWriteAsync(
                    "new.bin", It.IsAny<FileWriteMode>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    File.WriteAllBytes(Path.Combine(m_root, "new.bin"), []);
                    throw new IOException("Simulated failure.");
                });
            FileObjectState file = CreateFile("new.bin");

            (ServiceResult failed, _) = await FileReadRegressionTests.CallAsync(
                file.Open!, m_manager.SystemContext, file.NodeId, [(byte)0x02]).ConfigureAwait(false);
            ServiceResult refused = await CreateFileAsync("other.bin").ConfigureAwait(false);

            Assert.That(ServiceResult.IsBad(failed), Is.True);
            Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
        }

        /// <summary>
        /// Measuring the mount again does not give away the entry of a file whose creation by a
        /// provider open is still pending.
        /// </summary>
        [Test]
        public async Task MeasuringKeepsTheEntryOfAPendingOpenAsync()
        {
            m_manager.MaxTotalEntries = 3;
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            m_provider.Setup(p => p.OpenWriteAsync(
                    "new.bin", It.IsAny<FileWriteMode>(), It.IsAny<CancellationToken>()))
                .Returns<string, FileWriteMode, CancellationToken>(async (path, mode, ct) =>
                {
                    entered.TrySetResult(true);
                    await release.Task.ConfigureAwait(false);
                    return await m_physical.OpenWriteAsync(path, mode, ct).ConfigureAwait(false);
                });
            FileObjectState file = CreateFile("new.bin");

            Task<uint> open = OpenAsync(file, 0x02);
            await entered.Task.ConfigureAwait(false);
            m_time.Advance(TimeSpan.FromSeconds(10));
            Task<ServiceResult> create = CreateFileAsync("other.bin");
            release.TrySetResult(true);
            uint handle = await open.ConfigureAwait(false);
            ServiceResult refused = await create.ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            Assert.That(File.Exists(Path.Combine(m_root, "other.bin")), Is.False);
        }

        /// <summary>
        /// A file that is open for writing does not grow while it is copied; the write continues
        /// after the copy and counts on top of it.
        /// </summary>
        [Test]
        public async Task SourceDoesNotGrowWhileItIsCopiedAsync()
        {
            m_manager.MaxTotalBytes = 3000;
            using var stream = new MemoryStream();
            stream.Write(new byte[1000], 0, 1000);
            m_provider.Setup(p => p.OpenWriteAsync(
                    "a/x.bin", FileWriteMode.Append, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Stream>(stream));
            FileObjectState file = CreateFile("a/x.bin");
            uint handle = await OpenAsync(file, 0x0A).ConfigureAwait(false);
            Task<ServiceResult>? write = null;
            long copied = 0;
            m_provider.Setup(p => p.CopyAsync("a", "b", It.IsAny<CancellationToken>()))
                .Returns<string, string, CancellationToken>((_, target, _) =>
                {
                    write = WriteAsync(file, handle, 600);
                    copied = stream.Length;
                    Directory.CreateDirectory(Path.Combine(m_root, target));
                    File.WriteAllBytes(Path.Combine(m_root, target, "x.bin"), new byte[copied]);
                    return default;
                });

            ServiceResult copy = await MoveOrCopyAsync(string.Empty, DirId("a"), DirId(string.Empty), true, "b")
                .ConfigureAwait(false);
            ServiceResult written = await write!.ConfigureAwait(false);
            ServiceResult refused = await WriteAsync(file, handle, 401).ConfigureAwait(false);
            ServiceResult last = await WriteAsync(file, handle, 400).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(copy.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(copied, Is.EqualTo(1000));
                Assert.That(written.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(last.StatusCode, Is.EqualTo(StatusCodes.Good));
            });
        }

        /// <summary>
        /// Creating an entry in a directory that was deleted does not create the directory again.
        /// </summary>
        [Test]
        public async Task CreateDoesNotRestoreADeletedParentAsync()
        {
            DirectoryObjectState parent = CreateDirectory("gone/deeper");

            (ServiceResult directory, _) = await FileReadRegressionTests.CallAsync(
                parent.CreateDirectory!, m_manager.SystemContext, parent.NodeId, ["new"]).ConfigureAwait(false);
            ServiceResult copy = await MoveOrCopyAsync(
                string.Empty, DirId("a"), DirId("gone/deeper"), true, "b").ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(directory.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
                Assert.That(copy.StatusCode, Is.EqualTo(StatusCodes.BadNotFound));
                Assert.That(Directory.Exists(Path.Combine(m_root, "gone")), Is.False);
            });
        }

        /// <summary>
        /// Erasing a file releases its bytes when the provider's stream cannot report its length.
        /// </summary>
        [Test]
        public async Task EraseReleasesBytesOfAStreamThatCannotSeekAsync()
        {
            m_manager.MaxFileSize = 1000;
            m_manager.MaxTotalBytes = 1000;
            using var stream = new ForwardOnlyStream();
            m_provider.Setup(p => p.OpenWriteAsync(
                    "a/x.bin", FileWriteMode.Truncate, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Stream>(stream));
            FileObjectState file = CreateFile("a/x.bin");

            uint handle = await OpenAsync(file, 0x06).ConfigureAwait(false);
            ServiceResult written = await WriteAsync(file, handle, 1000).ConfigureAwait(false);
            ServiceResult refused = await WriteAsync(file, handle, 1).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.That(written.StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
        }

        /// <summary>
        /// Overwriting existing content adds no bytes when the provider's stream cannot seek; only
        /// what is written beyond the end of the file counts.
        /// </summary>
        [Test]
        public async Task OverwriteOfAStreamThatCannotSeekAddsNoBytesAsync()
        {
            m_manager.MaxFileSize = 1000;
            m_manager.MaxTotalBytes = 1000;
            using var stream = new ForwardOnlyStream();
            m_provider.Setup(p => p.OpenWriteAsync(
                    "a/x.bin", FileWriteMode.OpenOrCreate, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Stream>(stream));
            FileObjectState file = CreateFile("a/x.bin");

            uint handle = await OpenAsync(file, 0x02).ConfigureAwait(false);
            ServiceResult first = await WriteAsync(file, handle, 400).ConfigureAwait(false);
            ServiceResult tooMuch = await WriteAsync(file, handle, 601).ConfigureAwait(false);
            ServiceResult second = await WriteAsync(file, handle, 600).ConfigureAwait(false);
            ServiceResult beyond = await WriteAsync(file, handle, 1).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(tooMuch.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(second.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(beyond.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            });
        }

        /// <summary>
        /// Appending counts on top of the existing content when the provider's stream cannot seek.
        /// </summary>
        [Test]
        public async Task AppendToAStreamThatCannotSeekCountsFromTheEndAsync()
        {
            m_manager.MaxFileSize = 1200;
            using var stream = new ForwardOnlyStream();
            m_provider.Setup(p => p.OpenWriteAsync(
                    "a/x.bin", FileWriteMode.Append, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Stream>(stream));
            FileObjectState file = CreateFile("a/x.bin");

            uint handle = await OpenAsync(file, 0x0A).ConfigureAwait(false);
            ServiceResult tooMuch = await WriteAsync(file, handle, 201).ConfigureAwait(false);
            ServiceResult first = await WriteAsync(file, handle, 100).ConfigureAwait(false);
            ServiceResult second = await WriteAsync(file, handle, 100).ConfigureAwait(false);
            ServiceResult beyond = await WriteAsync(file, handle, 1).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(tooMuch.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(first.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(second.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(beyond.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
            });
        }

        /// <summary>
        /// A copy counts the content a provider still stores while an erased file is open.
        /// </summary>
        [Test]
        public async Task CopyCountsContentThatIsNotReplacedYetAsync()
        {
            m_manager.MaxTotalBytes = 1500;
            using var stream = new MemoryStream();
            m_provider.Setup(p => p.OpenWriteAsync(
                    "a/x.bin", FileWriteMode.Truncate, It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Stream>(stream));
            FileObjectState file = CreateFile("a/x.bin");

            uint handle = await OpenAsync(file, 0x06).ConfigureAwait(false);
            ServiceResult copy = await MoveOrCopyAsync(string.Empty, DirId("a"), DirId(string.Empty), true, "b")
                .ConfigureAwait(false);
            ServiceResult refused = await WriteAsync(file, handle, 501).ConfigureAwait(false);
            ServiceResult accepted = await WriteAsync(file, handle, 500).ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(copy.StatusCode, Is.EqualTo(StatusCodes.Good));
                Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
                Assert.That(accepted.StatusCode, Is.EqualTo(StatusCodes.Good));
            });
        }

        /// <summary>
        /// Measuring the mount again keeps the entry of an open file that the provider stores only
        /// when it is closed.
        /// </summary>
        [Test]
        public async Task MeasuringKeepsTheEntryOfAnOpenFileThatIsNotStoredYetAsync()
        {
            m_manager.MaxTotalEntries = 3;
            using var stream = new MemoryStream();
            m_provider.Setup(p => p.OpenWriteAsync(
                    "new.bin", It.IsAny<FileWriteMode>(), It.IsAny<CancellationToken>()))
                .Returns(() => new ValueTask<Stream>(stream));
            FileObjectState file = CreateFile("new.bin");

            uint handle = await OpenAsync(file, 0x02).ConfigureAwait(false);
            m_time.Advance(TimeSpan.FromSeconds(10));
            ServiceResult refused = await CreateFileAsync("other.bin").ConfigureAwait(false);
            await CloseAsync(file, handle).ConfigureAwait(false);

            Assert.That(refused.StatusCode, Is.EqualTo(StatusCodes.BadResourceUnavailable));
        }

        private void ForwardToPhysicalProvider()
        {
            m_provider.SetupGet(p => p.MountName).Returns("Quota");
            m_provider.SetupGet(p => p.IsWritable).Returns(true);
            m_provider.Setup(p => p.GetEntryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((path, ct) => m_physical.GetEntryAsync(path, ct));
            m_provider.Setup(p => p.EnumerateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((path, ct) => m_physical.EnumerateAsync(path, ct));
            m_provider.Setup(p => p.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((path, ct) => m_physical.OpenReadAsync(path, ct));
            m_provider.Setup(p => p.OpenWriteAsync(
                    It.IsAny<string>(), It.IsAny<FileWriteMode>(), It.IsAny<CancellationToken>()))
                .Returns<string, FileWriteMode, CancellationToken>(
                    (path, mode, ct) => m_physical.OpenWriteAsync(path, mode, ct));
            m_provider.Setup(p => p.CreateFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((path, ct) => m_physical.CreateFileAsync(path, ct));
            m_provider.Setup(p => p.CreateDirectoryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((path, ct) => m_physical.CreateDirectoryAsync(path, ct));
            m_provider.Setup(p => p.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, CancellationToken>((path, ct) => m_physical.DeleteAsync(path, ct));
            m_provider.Setup(p => p.MoveAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, CancellationToken>(
                    (source, target, ct) => m_physical.MoveAsync(source, target, ct));
            m_provider.Setup(p => p.CopyAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, CancellationToken>(
                    (source, target, ct) => m_physical.CopyAsync(source, target, ct));
        }

        private FileDirectoryState CreateBoundRoot()
        {
            return new FileDirectoryState(null)
            {
                NodeId = new NodeId("bound", 2),
                BrowseName = new QualifiedName("Bound", 2)
            };
        }

        private ValueTask<IFileDirectoryBinding> BindAsync(
            FileDirectoryState root, FileDirectoryBindingOptions options)
        {
            return new FileDirectoryBinder().BindAsync(root, m_provider.Object, m_manager.SystemContext, options);
        }

        private long StoredBytes()
        {
            long total = 0;
            foreach (string path in Directory.EnumerateFiles(m_root, "*", SearchOption.AllDirectories))
            {
                total += new FileInfo(path).Length;
            }
            return total;
        }

        private NodeId FileId(string providerPath)
        {
            return FileSystemNodeId.BuildFile(providerPath, m_manager.NamespaceIndex);
        }

        private NodeId DirId(string providerPath)
        {
            return ((IFileSystemHost)m_manager).BuildDirectoryNodeId(providerPath);
        }

        private FileObjectState CreateFile(string providerPath)
        {
            return new FileObjectState(
                m_manager.SystemContext, FileId(providerPath), providerPath, Path.GetFileName(providerPath));
        }

        private DirectoryObjectState CreateDirectory(string providerPath)
        {
            return new DirectoryObjectState(
                m_manager.SystemContext, DirId(providerPath), providerPath, "Directory", providerPath.Length == 0);
        }

        private async Task<ServiceResult> MoveOrCopyAsync(
            string directory, NodeId source, NodeId target, bool copy, string newName)
        {
            DirectoryObjectState node = CreateDirectory(directory);
            (ServiceResult result, _) = await FileReadRegressionTests.CallAsync(
                node.MoveOrCopy!, m_manager.SystemContext, node.NodeId, [source, target, copy, newName])
                .ConfigureAwait(false);
            return result;
        }

        private async Task<ServiceResult> CreateFileAsync(string name)
        {
            DirectoryObjectState root = CreateDirectory(string.Empty);
            (ServiceResult result, _) = await FileReadRegressionTests.CallAsync(
                root.CreateFile!, m_manager.SystemContext, root.NodeId, [name, false]).ConfigureAwait(false);
            return result;
        }

        private async Task<ServiceResult> CreateDirectoryAsync(string name)
        {
            DirectoryObjectState root = CreateDirectory(string.Empty);
            (ServiceResult result, _) = await FileReadRegressionTests.CallAsync(
                root.CreateDirectory!, m_manager.SystemContext, root.NodeId, [name]).ConfigureAwait(false);
            return result;
        }

        private async Task<ServiceResult> DeleteAsync(NodeId nodeId)
        {
            DirectoryObjectState root = CreateDirectory(string.Empty);
            (ServiceResult result, _) = await FileReadRegressionTests.CallAsync(
                root.DeleteFileSystemObject!, m_manager.SystemContext, root.NodeId, [nodeId]).ConfigureAwait(false);
            return result;
        }

        private Task<uint> OpenAsync(FileObjectState file, byte mode)
        {
            return FileReadRegressionTests.OpenAsync(file, m_manager.SystemContext, mode).AsTask();
        }

        private async Task<ServiceResult> WriteAsync(FileObjectState file, uint handle, int count)
        {
            WriteMethodStateResult result = await file.Write!.OnCall!(
                new NodeCallbackContext(m_manager.SystemContext),
                file.Write, file.NodeId, handle, ByteString.From(new byte[count])).ConfigureAwait(false);
            return result.ServiceResult;
        }

        private async Task CloseAsync(FileObjectState file, uint handle)
        {
            (ServiceResult closed, _) = await FileReadRegressionTests.CallAsync(
                file.Close!, m_manager.SystemContext, file.NodeId, [handle]).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(closed), Is.True, closed.ToString());
        }

        /// <summary>
        /// A memory stream whose writes can fail before they change the stream.
        /// </summary>
        private sealed class FailingStream : MemoryStream
        {
            public bool Fail { get; set; }

            public override void Write(byte[] buffer, int offset, int count)
            {
                ThrowIfFailing();
                base.Write(buffer, offset, count);
            }

            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ThrowIfFailing();
                return base.WriteAsync(buffer, offset, count, cancellationToken);
            }

#if NET5_0_OR_GREATER
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
            {
                ThrowIfFailing();
                return base.WriteAsync(buffer, cancellationToken);
            }
#endif

            private void ThrowIfFailing()
            {
                if (Fail)
                {
                    throw new IOException("Simulated failure.");
                }
            }
        }

        /// <summary>
        /// A write stream that cannot seek and does not reveal its length.
        /// </summary>
        private sealed class ForwardOnlyStream : MemoryStream
        {
            public override bool CanSeek => false;
        }

        private string m_root = null!;
        private FakeTimeProvider m_time = null!;
        private PhysicalFileSystemProvider m_physical = null!;
        private Mock<IFileSystemReadWriteProvider> m_provider = null!;
        private MonitoredItemQueueFactory m_queues = null!;
        private FileSystemNodeManager m_manager = null!;
    }
}
