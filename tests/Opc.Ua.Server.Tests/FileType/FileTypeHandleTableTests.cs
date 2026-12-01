// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.FileType
{
    /// <summary>
    /// Unit tests of <see cref="FileTypeHandleTable{TState}"/>: the handle
    /// limit, reservations, ownership, allocation and both activity scopes.
    /// </summary>
    [TestFixture]
    [Category("FileType")]
    [Parallelizable]
    public sealed class FileTypeHandleTableTests
    {
        private static readonly NodeId s_first = new(1001, 1);
        private static readonly NodeId s_second = new(1002, 1);

        [Test]
        public void HandleLimitRejectsFurtherOpensWithTooManyOperations()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync, new FileTypeHandleTableOptions { MaxHandles = 2 });
            lock (sync)
            {
                Assert.That(ServiceResult.IsGood(table.TryOpenNoLock(s_first, false, new object(), null, out _)), Is.True);
                Assert.That(ServiceResult.IsGood(table.TryReserveNoLock(s_second, false, out _)), Is.True);

                // A reservation counts against the limit.
                ServiceResult third = table.TryOpenNoLock(s_first, false, new object(), null, out _);
                Assert.That(third.StatusCode.Code, Is.EqualTo(StatusCodes.BadTooManyOperations));
                Assert.That(table.CountNoLock, Is.EqualTo(2));
                Assert.That(table.OpenCountNoLock, Is.EqualTo(1));
            }
        }

        [Test]
        public void HandleLimitAboveUInt16IsRejected()
        {
            Assert.That(
                () => new FileTypeHandleTable<object>(new Lock(), new FileTypeHandleTableOptions { MaxHandles = 70000 }),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void ReservedHandleIsInvisibleUntilPublished()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                table.TryReserveNoLock(s_first, true, out FileTypeHandle<object>? reserved);
                Assert.That(
                    table.LookupNoLock(s_first, reserved!.Id, out _).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadInvalidArgument));

                // The reservation already blocks a conflicting open.
                Assert.That(
                    table.CheckOpenNoLock(false).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadNotReadable));

                Assert.That(table.PublishNoLock(reserved, new object(), null), Is.True);
                Assert.That(ServiceResult.IsGood(table.LookupNoLock(s_first, reserved.Id, out _)), Is.True);
            }
        }

        [Test]
        public void PublishFailsAfterTheSessionClosed()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                table.TryReserveNoLock(s_first, false, out FileTypeHandle<object>? reserved);
                List<FileTypeHandle<object>> removed = table.RemoveSessionNoLock(s_first);
                Assert.That(removed, Has.Count.EqualTo(1));
                Assert.That(table.PublishNoLock(reserved!, new object(), null), Is.False);
                Assert.That(table.CountNoLock, Is.Zero);
            }
        }

        [Test]
        public void ServerInternalCallerSkipsTheOwnershipCheck()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), null, out FileTypeHandle<object>? handle);
                Assert.That(
                    table.LookupNoLock(s_second, handle!.Id, out _).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(ServiceResult.IsGood(table.LookupNoLock(null, handle.Id, out _)), Is.True);
            }
        }

        [Test]
        public void SequentialAllocationSkipsHandlesInUse()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), null, out FileTypeHandle<object>? first);
                table.TryOpenNoLock(s_first, false, new object(), null, out FileTypeHandle<object>? second);
                Assert.That(first!.Id, Is.EqualTo(1u));
                Assert.That(second!.Id, Is.EqualTo(2u));
            }
        }

        [Test]
        public void PerHandleTimeoutClosesOnlyTheIdleHandle()
        {
            var sync = new Lock();
            var time = new FakeTimeProvider();
            var expired = new List<uint>();
            var table = new FileTypeHandleTable<object>(
                sync,
                new FileTypeHandleTableOptions
                {
                    ActivityScope = FileTypeActivityScope.PerHandle,
                    ActivityTimeout = () => 1000
                })
            {
                Expired = handles =>
                {
                    foreach (FileTypeHandle<object> handle in handles)
                    {
                        expired.Add(handle.Id);
                    }
                }
            };
            FileTypeHandle<object>? idle;
            FileTypeHandle<object>? busy;
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), time, out idle);
                table.TryOpenNoLock(s_second, false, new object(), time, out busy);
            }

            time.Advance(TimeSpan.FromMilliseconds(600));
            lock (sync)
            {
                table.TouchNoLock(busy!, time);
            }
            time.Advance(TimeSpan.FromMilliseconds(600));

            Assert.That(expired, Is.EqualTo(new[] { idle!.Id }));
            lock (sync)
            {
                Assert.That(table.ContainsNoLock(busy!), Is.True);
                Assert.That(table.ContainsNoLock(idle), Is.False);
            }
        }

        [Test]
        public void PerFileTimeoutClosesEveryHandleUnlessVetoed()
        {
            var sync = new Lock();
            var time = new FakeTimeProvider();
            bool veto = true;
            int expiries = 0;
            var table = new FileTypeHandleTable<object>(
                sync,
                new FileTypeHandleTableOptions
                {
                    ActivityScope = FileTypeActivityScope.PerFile,
                    ActivityTimeout = () => 1000
                })
            {
                CanExpireNoLock = () => !veto,
                Expired = handles => expiries += handles.Count
            };
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), time, out _);
                table.TryOpenNoLock(s_second, false, new object(), time, out _);
            }

            time.Advance(TimeSpan.FromMilliseconds(1100));
            Assert.That(expiries, Is.Zero, "the veto keeps the handles");

            veto = false;
            lock (sync)
            {
                table.TouchFileNoLock(time);
            }
            time.Advance(TimeSpan.FromMilliseconds(1100));
            Assert.That(expiries, Is.EqualTo(2));
            lock (sync)
            {
                Assert.That(table.CountNoLock, Is.Zero);
            }
        }

        [Test]
        public void StaleTimerCallbackDoesNotCloseARefreshedHandle()
        {
            var sync = new Lock();
            var time = new FakeTimeProvider();
            int expiries = 0;
            var table = new FileTypeHandleTable<object>(
                sync,
                new FileTypeHandleTableOptions
                {
                    ActivityScope = FileTypeActivityScope.PerHandle,
                    ActivityTimeout = () => 1000
                })
            {
                Expired = handles => expiries += handles.Count
            };
            FileTypeHandle<object>? handle;
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), time, out handle);
                table.SuspendNoLock(handle);
            }

            time.Advance(TimeSpan.FromMilliseconds(5000));
            Assert.That(expiries, Is.Zero, "a suspended handle never expires");
            table.ExpireForInactivity(handle);
            Assert.That(expiries, Is.EqualTo(1));
        }

        [Test]
        public void WriterBlocksEveryFurtherOpen()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                table.TryOpenNoLock(s_first, true, new object(), null, out FileTypeHandle<object>? writer);
                Assert.That(table.HasWriterNoLock, Is.True);
                Assert.That(
                    table.TryOpenNoLock(s_second, true, new object(), null, out _).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadNotWritable));
                Assert.That(
                    table.TryOpenNoLock(s_second, false, new object(), null, out _).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadNotReadable));

                Assert.That(table.RemoveNoLock(writer!), Is.True);
                Assert.That(table.RemoveNoLock(writer!), Is.False, "a removed handle is gone");
                Assert.That(table.HasWriterNoLock, Is.False);

                table.TryOpenNoLock(s_first, false, new object(), null, out _);
                Assert.That(
                    table.TryOpenNoLock(s_second, true, new object(), null, out _).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadNotWritable),
                    "an open reader blocks a writer");
                Assert.That(table.OpenCountValueNoLock, Is.EqualTo((ushort)1));
            }
        }

        [Test]
        public void ModeLookupRejectsTheWrongModeWithInvalidState()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), null, out FileTypeHandle<object>? reader);
                Assert.That(
                    table.LookupNoLock(s_first, reader!.Id, true, out FileTypeHandle<object>? wrong).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadInvalidState));
                Assert.That(wrong, Is.Null);
                Assert.That(ServiceResult.IsGood(table.LookupNoLock(s_first, reader.Id, false, out _)), Is.True);
                Assert.That(
                    table.LookupNoLock(s_first, 4242, false, out _).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadInvalidArgument));
                table.RemoveNoLock(reader);

                table.TryOpenNoLock(s_first, true, new object(), null, out FileTypeHandle<object>? writer);
                Assert.That(
                    table.LookupNoLock(s_first, writer!.Id, false, out _).StatusCode.Code,
                    Is.EqualTo(StatusCodes.BadInvalidState));
            }
        }

        [Test]
        public void ReservedHandleResolvesOnlyWhenRequested()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                Assert.That(
                    ServiceResult.IsGood(table.TryReserveNoLock(s_first, false, id => $"state {id}", out FileTypeHandle<object>? reserved)),
                    Is.True);
                Assert.That(reserved!.State, Is.EqualTo($"state {reserved.Id}"));
                Assert.That(table.FindNoLock(reserved.Id), Is.SameAs(reserved));
                Assert.That(table.FindNoLock(reserved.Id + 1), Is.Null);
                Assert.That(
                    ServiceResult.IsGood(table.LookupNoLock(s_first, reserved.Id, out _, includeReserved: true)),
                    Is.True);
                Assert.That(table.OpenCountNoLock, Is.Zero);

                // Reservation failures do not run the state factory.
                table.TryReserveNoLock(s_first, true, out _);
                bool factoryRan = false;
                Assert.That(
                    ServiceResult.IsBad(table.TryReserveNoLock(s_second, true, _ => { factoryRan = true; return new object(); }, out _)),
                    Is.True);
                Assert.That(factoryRan, Is.False);
            }
        }

        [Test]
        public void SessionAndAllRemovalCanKeepReservations()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), null, out _);
                table.TryReserveNoLock(s_first, false, out FileTypeHandle<object>? reserved);
                table.TryOpenNoLock(s_second, false, new object(), null, out _);

                Assert.That(table.RemoveSessionNoLock(s_first, includeReserved: false), Has.Count.EqualTo(1));
                Assert.That(table.ContainsNoLock(reserved!), Is.True);

                Assert.That(table.RemoveAllNoLock(includeReserved: false), Has.Count.EqualTo(1));
                Assert.That(table.CountNoLock, Is.EqualTo(1));
                Assert.That(table.HandlesNoLock, Is.EqualTo(new[] { reserved }));

                Assert.That(table.RemoveAllNoLock(), Has.Count.EqualTo(1));
                Assert.That(table.CountNoLock, Is.Zero);
            }
        }

        [Test]
        public void RandomAllocationReturnsDistinctNonzeroHandles()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(
                sync,
                new FileTypeHandleTableOptions { Allocation = FileTypeHandleAllocation.Random });
            var ids = new HashSet<uint>();
            lock (sync)
            {
                for (int ii = 0; ii < 32; ii++)
                {
                    table.TryOpenNoLock(s_first, false, new object(), null, out FileTypeHandle<object>? handle);
                    Assert.That(handle!.Id, Is.Not.Zero);
                    Assert.That(ids.Add(handle.Id), Is.True);
                }
            }
        }

        [Test]
        public void PerHandleVetoKeepsTheHandleAndNotifiesUnderTheLock()
        {
            var sync = new Lock();
            var time = new FakeTimeProvider();
            bool veto = true;
            int expiring = 0;
            int expired = 0;
            var table = new FileTypeHandleTable<object>(
                sync,
                new FileTypeHandleTableOptions
                {
                    ActivityScope = FileTypeActivityScope.PerHandle,
                    ActivityTimeout = () => 1000
                })
            {
                CanExpireNoLock = () => !veto,
                ExpiringNoLock = handles => expiring += handles.Count,
                Expired = handles => expired += handles.Count
            };
            FileTypeHandle<object>? handle;
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), time, out handle);
            }

            time.Advance(TimeSpan.FromMilliseconds(1100));
            Assert.That(expired, Is.Zero, "the veto keeps the handle");

            veto = false;
            table.ExpireForInactivity(handle);
            Assert.That(expiring, Is.EqualTo(1));
            Assert.That(expired, Is.EqualTo(1));

            // A removed or missing handle is ignored.
            table.ExpireForInactivity(handle);
            table.ExpireForInactivity(null);
            Assert.That(expired, Is.EqualTo(1));
        }

        [Test]
        public void PerFileExpiryRunsOnDemandAndNotWithoutOpenHandles()
        {
            var sync = new Lock();
            int expired = 0;
            var table = new FileTypeHandleTable<object>(
                sync,
                new FileTypeHandleTableOptions
                {
                    ActivityScope = FileTypeActivityScope.PerFile,
                    ActivityTimeout = () => 1000
                })
            {
                Expired = handles => expired += handles.Count
            };

            table.ExpireForInactivity(null);
            Assert.That(expired, Is.Zero, "nothing is open");

            FileTypeHandle<object>? handle;
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), new FakeTimeProvider(), out handle);
                table.SuspendNoLock(handle);
            }

            // Suspending advanced the generation, so the expiry still runs
            // against the current generation on demand.
            table.ExpireForInactivity(null);
            Assert.That(expired, Is.EqualTo(1));
        }

        [Test]
        public void DisabledTimeoutArmsNoTimer()
        {
            var sync = new Lock();
            var time = new FakeTimeProvider();
            int expired = 0;
            foreach (FileTypeActivityScope scope in new[] { FileTypeActivityScope.PerHandle, FileTypeActivityScope.PerFile })
            {
                var table = new FileTypeHandleTable<object>(
                    sync,
                    new FileTypeHandleTableOptions { ActivityScope = scope, ActivityTimeout = () => 0 })
                {
                    Expired = handles => expired += handles.Count
                };
                lock (sync)
                {
                    table.TryOpenNoLock(s_first, false, new object(), time, out FileTypeHandle<object>? handle);
                    table.TouchNoLock(handle!, time);
                    Assert.That(handle!.ActivityTimer, Is.Null);
                }
            }
            time.Advance(TimeSpan.FromHours(1));
            Assert.That(expired, Is.Zero);
        }

        [Test]
        public void NoActivityScopeIgnoresTouches()
        {
            var sync = new Lock();
            var table = new FileTypeHandleTable<object>(sync);
            lock (sync)
            {
                table.TryOpenNoLock(s_first, false, new object(), null, out FileTypeHandle<object>? handle);
                table.TouchFileNoLock(null);
                table.SuspendNoLock(null);
                Assert.That(table.ActivityTimeout, Is.Zero);
                Assert.That(handle!.ActivityTimer, Is.Null);
            }
        }
    }
}
