// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Types.Tests.Nodes
{
    /// <summary>
    /// Contains tests for type table.
    /// </summary>
    public partial class TypeTableTests
    {
        /// <summary>
        /// Verifies that a collected snapshot no longer forces the serving graph to be copied.
        /// </summary>
        [Test]
        public void SharedRegistrationGraphIsReleasedAfterSnapshotCollection()
        {
            WeakReference snapshot = CaptureAndReleaseSnapshot(m_typeTable);

            for (int attempt = 0; snapshot.IsAlive && attempt < 3; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.That(snapshot.IsAlive, Is.False);
            Assert.That(m_typeTable.HasSharedRegistrationGraph, Is.False);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference CaptureAndReleaseSnapshot(TypeTable source)
        {
            TypeTable snapshot = source.CaptureSnapshot(out _, out _);
            return new WeakReference(snapshot);
        }

        /// <summary>
        /// Verifies that the unchanged-capture shortcut still produces independently owned hierarchy storage.
        /// </summary>
        [Test]
        public void UnchangedAdditiveMergeOwnsItsHierarchy()
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision);
            merged.Remove(s_grandchildTypeId);

            Assert.That(proposed.IsKnown(s_grandchildTypeId), Is.True);
            Assert.That(m_typeTable.IsKnown(s_grandchildTypeId), Is.True);
        }

        /// <summary>
        /// Verifies that a type added for its subtypes leaves the table with the last of them, also after a merge.
        /// </summary>
        [Test]
        public void BorrowedTypesLeaveWithTheirLastSubtype([Values] bool merge)
        {
            NodeId upper = new(6000);
            NodeId lower = new(6001);
            NodeId first = new(6002);
            NodeId second = new(6003);
            QualifiedName name = new("Upper");
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            TypeTable table = merge ? proposed : m_typeTable;
            Assert.That(
                table.TryBorrow(s_refTypeId, [(upper, name), (lower, s_refBrowseName)], out IDisposable? borrowed),
                Is.True);
            table.AddReferenceSubtype(first, lower, new QualifiedName("First"));
            table.AddReferenceSubtype(second, lower, new QualifiedName("Second"));
            borrowed!.Dispose();
            if (merge)
            {
                table = m_typeTable.PrepareAdditiveMerge(proposed, source, revision);
            }

            Assert.That(table.IsTypeOf(first, s_refTypeId), Is.True);
            Assert.That(table.FindReferenceType(name), Is.EqualTo(upper));
            // the name of another type stays with that one.
            Assert.That(table.FindReferenceType(s_refBrowseName), Is.EqualTo(s_refTypeId));
            table.Remove(first);
            Assert.That(table.IsTypeOf(second, upper), Is.True);

            table.Remove(second);
            Assert.That(table.IsKnown(lower), Is.False);
            Assert.That(table.IsKnown(upper), Is.False);
            Assert.That(table.FindReferenceType(name).IsNull, Is.True);
            Assert.That(table.IsKnown(s_refTypeId), Is.True);
        }

        /// <summary>
        /// Verifies that a borrowed type stays while a type that derives from it through a removed one is left, also
        /// after a merge.
        /// </summary>
        [Test]
        public void BorrowedTypesStayForSubtypesOfARemovedType([Values] bool merge, [Values] bool copy)
        {
            NodeId borrowedTypeId = new(6000);
            NodeId middle = new(6001);
            NodeId lower = new(6002);
            NodeId lowest = new(6003);
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            TypeTable table = merge ? proposed : m_typeTable;
            Borrow(table, borrowedTypeId).Dispose();
            Assert.That(table.IsKnown(borrowedTypeId), Is.False);
            using (Borrow(table, borrowedTypeId))
            {
                table.AddSubtype(middle, borrowedTypeId);
            }
            table.AddSubtype(lower, middle);
            table.AddSubtype(lowest, lower);
            if (merge)
            {
                table = m_typeTable.PrepareAdditiveMerge(proposed, source, revision);
            }

            table.Remove(middle);
            if (copy)
            {
                table = table.CaptureSnapshot(out _, out _);
            }
            Assert.That(table.IsTypeOf(lower, borrowedTypeId), Is.True);
            Assert.That(table.IsTypeOf(lowest, borrowedTypeId), Is.True);
            table.Remove(lower);
            Assert.That(table.IsTypeOf(lowest, borrowedTypeId), Is.True);
            Assert.That(table.IsKnown(borrowedTypeId), Is.True);

            table.Remove(lowest);
            Assert.That(table.IsKnown(borrowedTypeId), Is.False);
            Assert.That(table.IsKnown(s_rootTypeId), Is.True);
        }

        /// <summary>
        /// Verifies that the table tells which answers depend on the supertype of a borrowed type, which its
        /// owner can have changed.
        /// </summary>
        [Test]
        public void SupertypeOfABorrowedTypeIsNotCertain()
        {
            var borrowedTypeId = new NodeId(7100);
            var ownTypeId = new NodeId(7101);
            using (Borrow(m_typeTable, borrowedTypeId))
            {
                m_typeTable.AddSubtype(ownTypeId, borrowedTypeId);
                Assert.That(m_typeTable.IsBorrowed(borrowedTypeId), Is.True);
                Assert.That(m_typeTable.IsBorrowed(ownTypeId), Is.False);

                // what the owner of the type registered itself.
                Assert.That(m_typeTable.IsOwnTypeOf(ownTypeId, ownTypeId), Is.True);
                Assert.That(m_typeTable.IsOwnTypeOf(ownTypeId, borrowedTypeId), Is.True);
                Assert.That(m_typeTable.IsOwnTypeOf(s_childTypeId, s_rootTypeId), Is.True);
                Assert.That(m_typeTable.IsOwnTypeOf(s_rootTypeId, s_childTypeId), Is.False);
                Assert.That(m_typeTable.IsOwnTypeOf(s_rootTypeId, borrowedTypeId), Is.False);

                // what depends on the owner of the borrowed one.
                Assert.That(m_typeTable.IsTypeOf(ownTypeId, s_rootTypeId), Is.True);
                Assert.That(m_typeTable.IsOwnTypeOf(ownTypeId, s_rootTypeId), Is.Null);
                Assert.That(m_typeTable.IsOwnTypeOf(ownTypeId, s_childTypeId), Is.Null);
                Assert.That(m_typeTable.IsOwnTypeOf(borrowedTypeId, s_rootTypeId), Is.Null);
            }
            Assert.That(m_typeTable.IsOwnTypeOf(new NodeId(7102), s_rootTypeId), Is.Null);
            Assert.That(m_typeTable.IsBorrowed(new NodeId(7102)), Is.False);
            Assert.That(m_typeTable.IsOwnTypeOf(NodeId.Null, s_rootTypeId), Is.False);
            Assert.That(m_typeTable.IsBorrowed(NodeId.Null), Is.False);
        }

        /// <summary>
        /// Verifies that a borrowed type stays until the registration it was borrowed for is over, whatever else
        /// changes meanwhile.
        /// </summary>
        [Test]
        public void BorrowedTypeStaysUntilItIsReleased()
        {
            NodeId borrowedTypeId = new(6000);
            NodeId other = new(6001);
            using (Borrow(m_typeTable, borrowedTypeId))
            {
                m_typeTable.AddSubtype(other, borrowedTypeId);
            }
            // the table knows the type now, but only for the other one.
            IDisposable first = Borrow(m_typeTable, borrowedTypeId);
            Assert.That(m_typeTable.TryBorrow(borrowedTypeId, [], out IDisposable? second), Is.True);
            m_typeTable.Remove(other);
            Assert.That(m_typeTable.IsKnown(borrowedTypeId), Is.True);
            first.Dispose();
            first.Dispose();
            Assert.That(m_typeTable.IsKnown(borrowedTypeId), Is.True);
            second!.Dispose();
            Assert.That(m_typeTable.IsKnown(borrowedTypeId), Is.False);

            Assert.That(m_typeTable.TryBorrow(borrowedTypeId, [], out second), Is.False);
            Assert.That(second, Is.Null);
            Assert.That(m_typeTable.TryBorrow(NodeId.Null, [(other, default)], out second), Is.False);
            Assert.That(m_typeTable.IsKnown(other), Is.False);
            Assert.That(m_typeTable.TryBorrow(s_rootTypeId, [], out second), Is.True);
            Assert.That(second, Is.Null);
        }

        /// <summary>
        /// Verifies that the name of a borrowed type stays with the type that was registered with it since then.
        /// </summary>
        [Test]
        public void NameOfABorrowedTypeStaysWithTheTypeThatTookItOver([Values] bool renamed)
        {
            NodeId borrowedTypeId = new(6000);
            NodeId owner = new(6001);
            QualifiedName name = new("Shared");
            Assert.That(
                m_typeTable.TryBorrow(s_refTypeId, [(borrowedTypeId, name)], out IDisposable? borrowed), Is.True);
            Assert.That(m_typeTable.FindReferenceType(name), Is.EqualTo(borrowedTypeId));

            m_typeTable.AddReferenceSubtype(owner, s_refTypeId, name);
            if (renamed)
            {
                // the type gets another name instead of leaving the table.
                m_typeTable.Add(new ReferenceTypeNode
                {
                    NodeId = borrowedTypeId,
                    NodeClass = NodeClass.ReferenceType,
                    BrowseName = new QualifiedName("Renamed")
                });
            }
            borrowed!.Dispose();

            Assert.That(m_typeTable.IsKnown(borrowedTypeId), Is.EqualTo(renamed));
            Assert.That(m_typeTable.FindReferenceType(name), Is.EqualTo(owner));
        }

        /// <summary>
        /// Verifies that a type released while a publication reserves the table leaves it when the reservation ends,
        /// unless the publication added a type that derives from it.
        /// </summary>
        [Test]
        public void TypesReleasedDuringAPublicationLeaveWhenItEnds([Values] bool complete)
        {
            NodeId unused = new(6000);
            NodeId used = new(6001);
            NodeId added = new(6002);
            IDisposable first = Borrow(m_typeTable, unused);
            IDisposable second = Borrow(m_typeTable, used);
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            proposed.AddSubtype(added, used);
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision);
            using (TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision))
            {
                first.Dispose();
                second.Dispose();
                Assert.That(m_typeTable.IsKnown(unused), Is.True);
                Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
                if (complete)
                {
                    publication.Complete(merged);
                }
            }

            Assert.That(m_typeTable.IsKnown(unused), Is.False);
            Assert.That(m_typeTable.IsKnown(used), Is.EqualTo(complete));
            m_typeTable.Remove(added);
            Assert.That(m_typeTable.IsKnown(used), Is.False);
        }

        /// <summary>
        /// Verifies that a borrowed type leaves the table when a publication links the types that needed it to a
        /// supertype that was removed and registered again elsewhere.
        /// </summary>
        [Test]
        public void BorrowedTypeLeavesWhenAPublicationLinksItsSubtypesElsewhere([Values] bool complete)
        {
            NodeId borrowed = new(6000);
            NodeId superType = new(6001);
            NodeId subType = new(6002);
            using (Borrow(m_typeTable, borrowed))
            {
                m_typeTable.AddSubtype(superType, borrowed);
            }
            m_typeTable.AddSubtype(subType, superType);
            m_typeTable.Remove(superType);
            m_typeTable.AddSubtype(superType, s_rootTypeId);
            Assert.That(m_typeTable.IsTypeOf(subType, borrowed), Is.True);

            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            proposed.AddSubtype(new NodeId(6003), s_rootTypeId);
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision);
            using (TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision))
            {
                if (complete)
                {
                    publication.Complete(merged);
                }
            }

            Assert.That(m_typeTable.IsKnown(borrowed), Is.EqualTo(!complete));
            Assert.That(m_typeTable.IsTypeOf(subType, borrowed), Is.EqualTo(!complete));
            Assert.That(m_typeTable.FindSuperType(subType), Is.EqualTo(superType));
        }

        /// <summary>
        /// Verifies with random changes that exactly the borrowed types some type derives from are in the table, also
        /// through types that were removed, registered again or published.
        /// </summary>
        [Test]
        public void BorrowedTypesAreKnownExactlyWhileTypesDeriveFromThem([Range(1, 8)] int seed)
        {
            const int kBorrowed = 6;
            const int kRegistered = 14;
            const uint kFirstBorrowed = 7000;
            const uint kFirstRegistered = 7100;
#pragma warning disable CA5394 // the test repeats the same changes.
            var random = new Random(seed);
            var model = new Dictionary<NodeId, ModelType>();
            for (int step = 0; step < 500; step++)
            {
                int index = random.Next(kRegistered);
                NodeId typeId = new(kFirstRegistered + (uint)index);
                // a type derives from one with a smaller number, so there are no circles.
                int parent = random.Next(kBorrowed + index);
                if (parent < kBorrowed)
                {
                    // every other borrowed type derives from the one before it.
                    NodeId superTypeId = new(kFirstBorrowed + (uint)parent);
                    (NodeId, QualifiedName)[] types = (parent & 1) == 1
                        ? [(new NodeId(kFirstBorrowed + (uint)parent - 1), default), (superTypeId, default)]
                        : [(superTypeId, default)];
                    ModelType? superType = null;
                    foreach ((NodeId borrowedTypeId, _) in types)
                    {
                        superType = GetOrAdd(borrowedTypeId, superType);
                    }
                    Assert.That(m_typeTable.TryBorrow(s_rootTypeId, types, out IDisposable? borrowed), Is.True);
                    GetOrAdd(typeId, null).SuperType = superType;
                    if (random.Next(4) == 0)
                    {
                        Publish(typeId, superTypeId, borrowed!);
                    }
                    else
                    {
                        m_typeTable.AddSubtype(typeId, superTypeId);
                        borrowed!.Dispose();
                    }
                }
                else if (random.Next(2) == 0)
                {
                    m_typeTable.Remove(typeId);
                    model.Remove(typeId);
                }
                else
                {
                    NodeId superTypeId = new(kFirstRegistered + (uint)(parent - kBorrowed));
                    if (model.TryGetValue(superTypeId, out ModelType? superType))
                    {
                        m_typeTable.AddSubtype(typeId, superTypeId);
                        GetOrAdd(typeId, null).SuperType = superType;
                    }
                }
                AssertSame(step);
            }
#pragma warning restore CA5394

            ModelType GetOrAdd(NodeId typeId, ModelType? superType)
            {
                if (!model.TryGetValue(typeId, out ModelType? type))
                {
                    type = new ModelType { TypeId = typeId, SuperType = superType };
                    model.Add(typeId, type);
                }
                return type;
            }

            void Publish(NodeId typeId, NodeId superTypeId, IDisposable borrowed)
            {
                if (m_typeTable.IsKnown(typeId))
                {
                    m_typeTable.AddSubtype(typeId, superTypeId);
                    borrowed.Dispose();
                    return;
                }
                TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
                proposed.AddSubtype(typeId, superTypeId);
                TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision);
                using TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision);
                publication.Complete(merged);
                borrowed.Dispose();
                // a publication links the types to the current registration of their supertype.
                foreach (ModelType type in model.Values)
                {
                    if (type.SuperType != null && model.TryGetValue(type.SuperType.TypeId, out ModelType? current))
                    {
                        type.SuperType = current;
                    }
                }
            }

            void AssertSame(int step)
            {
                List<ModelType> registered = [.. model.Where(type => IsRegistered(type.Key)).Select(type => type.Value)];
                for (int ii = 0; ii < kBorrowed; ii++)
                {
                    NodeId typeId = new(kFirstBorrowed + (uint)ii);
                    bool isUsed = model.TryGetValue(typeId, out ModelType? type) &&
                        registered.Exists(candidate => candidate.DerivesFrom(type));
                    if (!isUsed)
                    {
                        model.Remove(typeId);
                    }
                    Assert.That(m_typeTable.IsKnown(typeId), Is.EqualTo(isUsed), $"{typeId} after step {step}");
                }
                foreach (KeyValuePair<NodeId, ModelType> type in model)
                {
                    Assert.That(m_typeTable.IsKnown(type.Key), Is.True, $"{type.Key} after step {step}");
                }
            }

            static bool IsRegistered(NodeId typeId)
            {
                return typeId.TryGetValue(out uint number) && number >= kFirstRegistered;
            }
        }

        /// <summary>
        /// A type as the table should see it. It keeps its supertype when that one is removed.
        /// </summary>
        private sealed class ModelType
        {
            public NodeId TypeId { get; init; }

            public ModelType? SuperType { get; set; }

            public bool DerivesFrom(ModelType superType)
            {
                for (ModelType? type = SuperType; type != null; type = type.SuperType)
                {
                    if (ReferenceEquals(type, superType))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        private static IDisposable Borrow(TypeTable table, NodeId typeId)
        {
            Assert.That(table.TryBorrow(s_rootTypeId, [(typeId, default)], out IDisposable? borrowed), Is.True);
            Assert.That(table.IsKnown(typeId), Is.True);
            return borrowed!;
        }

        /// <summary>
        /// Verifies that a type its owner registers after it was borrowed stays, and that one without subtypes
        /// leaves the table when it is released.
        /// </summary>
        [Test]
        public void RegisteredTypeIsNotBorrowedAnyMore()
        {
            NodeId registered = new(6000);
            NodeId moved = new(6001);
            NodeId subtype = new(6002);
            IDisposable borrowed = Borrow(m_typeTable, registered);
            IDisposable borrowedMoved = Borrow(m_typeTable, moved);
            m_typeTable.AddSubtype(subtype, registered);
            m_typeTable.AddSubtype(registered, s_rootTypeId);

            // the subtype gets another supertype.
            m_typeTable.AddSubtype(subtype, moved);
            borrowedMoved.Dispose();
            Assert.That(m_typeTable.IsKnown(registered), Is.True);
            m_typeTable.AddSubtype(subtype, s_rootTypeId);
            Assert.That(m_typeTable.IsKnown(moved), Is.False);

            Borrow(m_typeTable, moved).Dispose();
            borrowed.Dispose();
            Assert.That(m_typeTable.IsKnown(moved), Is.False);
            Assert.That(m_typeTable.IsKnown(registered), Is.True);
        }

        /// <summary>
        /// Verifies that existing deleted ancestors remain usable without resurrecting their registrations.
        /// </summary>
        [Test]
        public void AdditiveMergePreservesExistingDeletedAncestors()
        {
            m_typeTable.Remove(s_childTypeId);
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            NodeId added = new(5000);
            proposed.AddSubtype(added, s_rootTypeId);
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(merged.IsKnown(s_childTypeId), Is.False);
                Assert.That(merged.FindSuperType(s_grandchildTypeId), Is.EqualTo(s_childTypeId));
                Assert.That(merged.IsTypeOf(s_grandchildTypeId, s_rootTypeId), Is.True);
                Assert.That(merged.IsTypeOf(added, s_rootTypeId), Is.True);
            }
        }

        /// <summary>
        /// Verifies that additive preparation preserves serving registrations and independent ownership.
        /// </summary>
        [Test]
        public void AdditiveMergePreservesServingRegistrationsAndIndependentOwnership()
        {
            Assert.That(m_typeTable.AddEncoding(s_dataTypeId, s_encodingId1), Is.True);
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            proposed.AddSubtype(s_dataTypeId, NodeId.Null);
            Assert.That(proposed.AddEncoding(s_dataTypeId, s_encodingId2), Is.True);
            proposed.Remove(s_refChildTypeId);
            NodeId added = new(5000);
            proposed.AddSubtype(added, s_grandchildTypeId);

            TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(merged.FindDataTypeId(s_encodingId1), Is.EqualTo(s_dataTypeId));
                Assert.That(merged.FindDataTypeId(s_encodingId2), Is.EqualTo(s_dataTypeId));
                Assert.That(merged.FindReferenceType(s_refChildBrowseName), Is.EqualTo(s_refChildTypeId));
                Assert.That(merged.IsTypeOf(added, s_rootTypeId), Is.True);
                Assert.That(m_typeTable.IsKnown(added), Is.False);
                Assert.That(m_typeTable.FindDataTypeId(s_encodingId2).IsNull, Is.True);
                Assert.That(proposed.FindDataTypeId(s_encodingId1).IsNull, Is.True);
                Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
            }
            merged.Remove(added);
            Assert.That(proposed.IsKnown(added), Is.True);
        }

        /// <summary>
        /// Verifies that a serving hierarchy cannot be redefined by a staged graph.
        /// </summary>
        [Test]
        public void AdditiveMergeRejectsServingSupertypeChanges()
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            proposed.AddSubtype(s_grandchildTypeId, s_rootTypeId);

            Assert.Throws<InvalidOperationException>(() =>
                m_typeTable.PrepareAdditiveMerge(proposed, source, revision));
            Assert.That(m_typeTable.FindSuperType(s_grandchildTypeId), Is.EqualTo(s_childTypeId));
        }

        /// <summary>
        /// Verifies that reference names cannot be renamed or reassigned while serving.
        /// </summary>
        /// <param name="rename">Whether to rename an existing reference rather than reuse its name.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void AdditiveMergeRejectsServingReferenceNameChanges(bool rename)
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            proposed.AddReferenceSubtype(
                rename ? s_refTypeId : new NodeId(5000),
                NodeId.Null,
                rename ? new QualifiedName("RenamedReference") : s_refBrowseName);

            Assert.Throws<InvalidOperationException>(() =>
                m_typeTable.PrepareAdditiveMerge(proposed, source, revision));
            Assert.That(m_typeTable.FindReferenceType(s_refBrowseName), Is.EqualTo(s_refTypeId));
        }

        /// <summary>
        /// Verifies that a serving encoding cannot be reassigned to another data type.
        /// </summary>
        [Test]
        public void AdditiveMergeRejectsServingEncodingReassignment()
        {
            Assert.That(m_typeTable.AddEncoding(s_dataTypeId, s_encodingId1), Is.True);
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            Assert.That(proposed.AddEncoding(s_rootTypeId, s_encodingId1), Is.True);

            Assert.Throws<InvalidOperationException>(() =>
                m_typeTable.PrepareAdditiveMerge(proposed, source, revision));
            Assert.That(m_typeTable.FindDataTypeId(s_encodingId1), Is.EqualTo(s_dataTypeId));
        }

        /// <summary>
        /// Verifies that a candidate cannot create a hierarchy cycle by redefining a local type.
        /// </summary>
        [Test]
        public void AdditiveMergeRejectsCyclicNewTypes()
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            NodeId first = new(5000);
            NodeId second = new(5001);
            proposed.AddSubtype(first, NodeId.Null);
            proposed.AddSubtype(second, first);

            Assert.Throws<InvalidOperationException>(() => proposed.AddSubtype(first, second));
            Assert.That(proposed.FindSuperType(first), Is.EqualTo(NodeId.Null));
            Assert.That(proposed.FindSuperType(second), Is.EqualTo(first));
            Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
            Assert.That(m_typeTable.IsKnown(first), Is.False);
        }

        /// <summary>
        /// Verifies that preparation cannot merge against a different or changed source.
        /// </summary>
        /// <param name="changeRevision">Whether the revision rather than the source identity changes.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void AdditiveMergeRejectsChangedSource(bool changeRevision)
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            if (changeRevision)
            {
                m_typeTable.AddSubtype(new NodeId(5000), NodeId.Null);
            }
            else
            {
                source = new TypeTable(m_namespaceTable);
            }
            Assert.Throws<OptimisticPublicationConflictException>(() =>
                m_typeTable.PrepareAdditiveMerge(proposed, source, revision));
        }

        /// <summary>
        /// Verifies that snapshot owns hierarchy encodings and reference names.
        /// </summary>
        [Test]
        public void SnapshotOwnsHierarchyEncodingsAndReferenceNames()
        {
            Assert.That(m_typeTable.AddEncoding(s_dataTypeId, s_encodingId1), Is.True);
            TypeTable snapshot = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);

            snapshot.AddSubtype(s_grandchildTypeId, s_rootTypeId);
            snapshot.Remove(s_refChildTypeId);
            Assert.That(snapshot.AddEncoding(s_dataTypeId, s_encodingId2), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(source, Is.SameAs(m_typeTable));
                Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
                Assert.That(snapshot.FindSuperType(s_grandchildTypeId), Is.EqualTo(s_rootTypeId));
                Assert.That(m_typeTable.FindSuperType(s_grandchildTypeId), Is.EqualTo(s_childTypeId));
                Assert.That(m_typeTable.FindSubTypes(s_childTypeId).ToList(), Does.Contain(s_grandchildTypeId));
                Assert.That(m_typeTable.FindReferenceType(s_refChildBrowseName), Is.EqualTo(s_refChildTypeId));
                Assert.That(snapshot.FindReferenceType(s_refChildBrowseName).IsNull, Is.True);
                Assert.That(snapshot.FindDataTypeId(s_encodingId1), Is.EqualTo(s_dataTypeId));
                Assert.That(snapshot.FindDataTypeId(s_encodingId2), Is.EqualTo(s_dataTypeId));
                Assert.That(m_typeTable.FindDataTypeId(s_encodingId2).IsNull, Is.True);
            }
            m_typeTable.Clear();
            Assert.That(snapshot.IsKnown(s_rootTypeId), Is.True);
            Assert.That(snapshot.FindDataTypeId(s_encodingId1), Is.EqualTo(s_dataTypeId));
        }

        /// <summary>
        /// Verifies that snapshot preserves deleted ancestor links without sharing them.
        /// </summary>
        [Test]
        public void SnapshotPreservesDeletedAncestorLinksWithoutSharingThem()
        {
            m_typeTable.Remove(s_childTypeId);
            TypeTable snapshot = m_typeTable.CaptureSnapshot(out _, out _);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshot.IsKnown(s_childTypeId), Is.False);
                Assert.That(snapshot.FindSuperType(s_grandchildTypeId), Is.EqualTo(s_childTypeId));
                Assert.That(snapshot.IsTypeOf(s_grandchildTypeId, s_childTypeId), Is.False);
                Assert.That(snapshot.IsTypeOf(s_grandchildTypeId, s_rootTypeId), Is.True);
            }
            snapshot.Remove(s_rootTypeId);
            Assert.That(snapshot.IsTypeOf(s_grandchildTypeId, s_rootTypeId), Is.False);
            Assert.That(m_typeTable.IsTypeOf(s_grandchildTypeId, s_rootTypeId), Is.True);
        }

        /// <summary>
        /// Verifies that cached staging handles observe compatible publication and future additions.
        /// </summary>
        [Test]
        public async Task PublishedStagingHandlesObserveCanonicalAdditionsAsync()
        {
            TypeTable staged = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            NodeId child = new(5000);
            NodeId reference = new(5001);
            QualifiedName name = new("SelectedReference");
            staged.AddSubtype(child, s_childTypeId);
            staged.AddReferenceSubtype(reference, s_refTypeId, name);
            Assert.That(staged.AddEncoding(s_dataTypeId, s_encodingId1), Is.True);
            Assert.That(m_typeTable.IsKnown(child), Is.False);
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(staged, source, revision);
            using (TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision))
            {
                publication.Complete(merged);
                staged.BindTo(m_typeTable);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(m_typeTable.IsKnown(child), Is.True);
                Assert.That(m_typeTable.IsKnown(new ExpandedNodeId(child)), Is.True);
                Assert.That(m_typeTable.FindSuperType(child), Is.EqualTo(s_childTypeId));
                Assert.That(m_typeTable.FindSuperType(new ExpandedNodeId(child)), Is.EqualTo(s_childTypeId));
                Assert.That(m_typeTable.FindSubTypes(s_childTypeId).ToList(), Does.Contain(child));
                Assert.That(m_typeTable.IsTypeOf(child, s_rootTypeId), Is.True);
                Assert.That(m_typeTable.IsTypeOf(new ExpandedNodeId(child), s_rootTypeId), Is.True);
                Assert.That(m_typeTable.FindReferenceTypeName(reference), Is.EqualTo(name));
                Assert.That(m_typeTable.FindReferenceType(name), Is.EqualTo(reference));
                Assert.That(m_typeTable.FindDataTypeId(s_encodingId1), Is.EqualTo(s_dataTypeId));
                Assert.That(m_typeTable.FindDataTypeId(new ExpandedNodeId(s_encodingId1)), Is.EqualTo(s_dataTypeId));
                Assert.That(m_typeTable.IsEncodingOf(s_encodingId1, s_dataTypeId), Is.True);
                var extension = new ExtensionObject(new ExpandedNodeId(s_encodingId1));
                Assert.That(m_typeTable.IsEncodingFor(s_dataTypeId, extension), Is.True);
                Assert.That(m_typeTable.IsEncodingFor(s_dataTypeId, new Variant(extension)), Is.True);
            }
            Assert.That(await m_typeTable.FindSuperTypeAsync(child, CancellationToken.None).ConfigureAwait(false),
                Is.EqualTo(s_childTypeId));
            Assert.That(await m_typeTable.FindSuperTypeAsync(new ExpandedNodeId(child), CancellationToken.None)
                .ConfigureAwait(false), Is.EqualTo(s_childTypeId));
            m_typeTable.AddSubtype(new NodeId(6000), child);
            Assert.That(staged.IsTypeOf(new NodeId(6000), s_rootTypeId), Is.True);
            staged.Detach();
            staged.Clear();
            Assert.That(m_typeTable.IsKnown(child), Is.True);
            m_typeTable.Remove(reference);
            Assert.That(m_typeTable.FindReferenceType(name).IsNull, Is.True);
        }

        /// <summary>
        /// Verifies that publication invalidates the captured revision, not the canonical identity.
        /// </summary>
        [Test]
        public void SharedPublicationInvalidatesCapturedRevision()
        {
            TypeTable next = m_typeTable.CaptureSnapshot(out TypeTable owner, out long revision);
            Assert.That(m_typeTable.IsCurrentSnapshot(owner, revision), Is.True);
            using TypeTable.Publication publication = m_typeTable.BeginPublication(owner, revision);
            publication.Complete(next);
            Assert.That(m_typeTable.IsCurrentSnapshot(owner, revision), Is.False);
        }

        /// <summary>
        /// Verifies that unrelated private copies never acquire canonical storage implicitly.
        /// </summary>
        [Test]
        public void PrivateCopiesDoNotObserveLaterServingMutations()
        {
            TypeTable selected = m_typeTable.CaptureSnapshot(out _, out _);
            NodeId addedId = new(6000);
            m_typeTable.AddSubtype(addedId, s_rootTypeId);
            Assert.That(selected.IsKnown(addedId), Is.False);
            Assert.That(m_typeTable.IsKnown(addedId), Is.True);
        }

        /// <summary>
        /// Verifies that concurrent snapshot writers detach from the shared registration graph.
        /// </summary>
        [Test]
        public async Task ConcurrentCopyOnWriteSnapshotsRemainIsolatedAsync()
        {
            TypeTable first = m_typeTable.CaptureSnapshot(out _, out _);
            TypeTable second = m_typeTable.CaptureSnapshot(out _, out _);
            NodeId firstId = new(6000);
            NodeId secondId = new(6001);

            await Task.WhenAll(
                Task.Run(() => first.AddSubtype(firstId, s_childTypeId)),
                Task.Run(() => second.AddSubtype(secondId, s_rootTypeId))).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(first.IsKnown(firstId), Is.True);
                Assert.That(first.IsKnown(secondId), Is.False);
                Assert.That(second.IsKnown(secondId), Is.True);
                Assert.That(second.IsKnown(firstId), Is.False);
                Assert.That(m_typeTable.IsKnown(firstId), Is.False);
                Assert.That(m_typeTable.IsKnown(secondId), Is.False);
                Assert.That(first.IsTypeOf(firstId, s_rootTypeId), Is.True);
                Assert.That(second.IsTypeOf(secondId, s_rootTypeId), Is.True);
            }
        }

        /// <summary>
        /// Verifies that serving mutation invalidates captured type revision.
        /// </summary>
        [TestCase("clear")]
        [TestCase("node")]
        [TestCase("subtype")]
        [TestCase("reference")]
        [TestCase("encoding")]
        [TestCase("remove")]
        public void ServingMutationInvalidatesCapturedTypeRevision(string operation)
        {
            _ = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
            MutateTypeTable(operation);
            Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.False);
        }

        /// <summary>
        /// Verifies that publication protects type image until decision.
        /// </summary>
        /// <param name="publish">The publish flag for this test case.</param>
        [TestCase("clear", false)]
        [TestCase("clear", true)]
        [TestCase("node", false)]
        [TestCase("node", true)]
        [TestCase("subtype", false)]
        [TestCase("subtype", true)]
        [TestCase("reference", false)]
        [TestCase("reference", true)]
        [TestCase("encoding", false)]
        [TestCase("encoding", true)]
        [TestCase("remove", false)]
        [TestCase("remove", true)]
        public void PublicationProtectsTypeImageUntilDecision(string operation, bool publish)
        {
            TypeTable next = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            using (TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision))
            {
                Assert.Throws<InvalidOperationException>(() => MutateTypeTable(operation));
                Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
                Assert.That(m_typeTable.FindSuperType(s_childTypeId), Is.EqualTo(s_rootTypeId));
                if (publish)
                {
                    publication.Complete(next);
                }
            }
            MutateTypeTable(operation);
            Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.False);
        }

        /// <summary>
        /// Removes the captured registration after a reserved publication commits or aborts.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void CapturedTypeRemovalWaitsForPublicationDecision(bool publish)
        {
            long registration = m_typeTable.GetRegistrationVersion(s_childTypeId);
            TypeTable staged = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            staged.AddSubtype(new NodeId(6000), s_rootTypeId);
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(staged, source, revision);
            TypeTable immutable = m_typeTable.CaptureImmutableSnapshot();

            using (TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision))
            {
                Assert.That(m_typeTable.TryRemoveRegistration(s_childTypeId, registration), Is.False);
                Assert.That(m_typeTable.IsKnown(s_childTypeId), Is.True);
                if (publish)
                {
                    publication.Complete(merged);
                }
            }

            Assert.That(m_typeTable.TryRemoveRegistration(s_childTypeId, registration), Is.True);
            Assert.That(m_typeTable.IsKnown(s_childTypeId), Is.False);
            Assert.That(immutable.IsKnown(s_childTypeId), Is.True);
        }

        /// <summary>
        /// Keeps a later registration when an earlier removal is retried.
        /// </summary>
        [Test]
        public void CapturedTypeRemovalPreservesLaterRegistration()
        {
            long original = m_typeTable.GetRegistrationVersion(s_childTypeId);
            m_typeTable.AddSubtype(s_childTypeId, s_rootTypeId);
            long replacement = m_typeTable.GetRegistrationVersion(s_childTypeId);

            Assert.That(replacement, Is.Not.EqualTo(original));
            Assert.That(m_typeTable.TryRemoveRegistration(s_childTypeId, original), Is.True);
            Assert.That(m_typeTable.IsKnown(s_childTypeId), Is.True);
            Assert.That(m_typeTable.TryRemoveRegistration(s_childTypeId, replacement), Is.True);
            Assert.That(m_typeTable.IsKnown(s_childTypeId), Is.False);
        }

        /// <summary>
        /// Keeps a candidate's same-identifier registration when an earlier removal is retried.
        /// </summary>
        [Test]
        public void CapturedTypeRemovalPreservesPublishedCandidateRegistration()
        {
            long original = m_typeTable.GetRegistrationVersion(s_childTypeId);
            TypeTable staged = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            staged.AddSubtype(s_childTypeId, s_rootTypeId);
            long replacement = staged.GetRegistrationVersion(s_childTypeId);
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(staged, source, revision);

            using (TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision))
            {
                Assert.That(m_typeTable.TryRemoveRegistration(s_childTypeId, original), Is.False);
                publication.Complete(merged);
            }

            Assert.That(m_typeTable.GetRegistrationVersion(s_childTypeId), Is.EqualTo(replacement));
            Assert.That(m_typeTable.TryRemoveRegistration(s_childTypeId, original), Is.True);
            Assert.That(m_typeTable.IsKnown(s_childTypeId), Is.True);
        }

        /// <summary>
        /// Verifies that publication allows idempotent encoding registration.
        /// </summary>
        [Test]
        public void PublicationAllowsIdempotentEncodingRegistration()
        {
            Assert.That(m_typeTable.AddEncoding(s_dataTypeId, s_encodingId1), Is.True);
            _ = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            using TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision);
            Assert.That(m_typeTable.AddEncoding(s_dataTypeId, s_encodingId1), Is.True);
            Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
            Assert.That(m_typeTable.FindDataTypeId(s_encodingId1), Is.EqualTo(s_dataTypeId));
        }

        /// <summary>
        /// Verifies that publication rejects a stale serving revision before reserving it.
        /// </summary>
        [Test]
        public void ChangedTypeTableCannotPublishAnEarlierCapture()
        {
            _ = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            m_typeTable.AddSubtype(new NodeId(6001), s_rootTypeId);
            Assert.Throws<OptimisticPublicationConflictException>(
                () => m_typeTable.BeginPublication(source, revision));
        }

        /// <summary>
        /// Verifies concurrent additive preparations cannot publish against the same stale revision.
        /// </summary>
        [Test]
        public async Task ConcurrentAdditivePreparationsRejectTheStalePublicationAsync()
        {
            TypeTable first = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            TypeTable second = m_typeTable.CaptureSnapshot(out _, out _);
            NodeId firstType = new(6002);
            NodeId secondType = new(6003);
            first.AddSubtype(firstType, s_rootTypeId);
            second.AddSubtype(secondType, s_rootTypeId);

            TypeTable[] merged = await Task.WhenAll(
                Task.Run(() => m_typeTable.PrepareAdditiveMerge(first, source, revision)),
                Task.Run(() => m_typeTable.PrepareAdditiveMerge(second, source, revision)))
                .ConfigureAwait(false);

            using (TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision))
            {
                publication.Complete(merged[0]);
            }

            Assert.Throws<OptimisticPublicationConflictException>(
                () => m_typeTable.BeginPublication(source, revision));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(m_typeTable.IsKnown(firstType), Is.True);
                Assert.That(m_typeTable.IsKnown(secondType), Is.False);
                Assert.That(merged[1].IsKnown(secondType), Is.True);
            }
        }

        /// <summary>
        /// Verifies that publication rejects another owner and releases exactly once.
        /// </summary>
        [Test]
        public void PublicationRejectsAnotherOwnerAndReleasesExactlyOnce()
        {
            _ = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            using TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision);
            Assert.Throws<InvalidOperationException>(() => m_typeTable.BeginPublication(source, revision));
            publication.Dispose();
            publication.Dispose();
            Assert.Throws<ObjectDisposedException>(() => publication.Complete(m_typeTable));
            m_typeTable.AddSubtype(new NodeId(6000), s_rootTypeId);
            Assert.That(m_typeTable.FindSuperType(new NodeId(6000)), Is.EqualTo(s_rootTypeId));
        }

        private void MutateTypeTable(string operation)
        {
            switch (operation)
            {
                case "clear":
                    m_typeTable.Clear();
                    break;
                case "node":
                    m_typeTable.Add(CreateMockNode(new NodeId(6000), NodeClass.ObjectType).Object);
                    break;
                case "subtype":
                    m_typeTable.AddSubtype(new NodeId(6000), s_rootTypeId);
                    break;
                case "reference":
                    m_typeTable.AddReferenceSubtype(new NodeId(6000), s_refTypeId, new QualifiedName("NewReference"));
                    break;
                case "encoding":
                    Assert.That(m_typeTable.AddEncoding(s_dataTypeId, s_encodingId1), Is.True);
                    break;
                case "remove":
                    m_typeTable.Remove(s_childTypeId);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }

        /// <summary>
        /// Verifies that two cached handles keep observing one canonical graph.
        /// </summary>
        [Test]
        public void MultipleCachedHandlesShareCanonicalHierarchy()
        {
            TypeTable selected = m_typeTable.CaptureSnapshot(out _, out _);
            selected.BindTo(m_typeTable);
            NodeId child = new(5100);
            m_typeTable.AddSubtype(child, s_childTypeId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(m_typeTable.FindSuperType(child), Is.EqualTo(s_childTypeId));
                Assert.That(selected.IsKnown(child), Is.True);
            }
            TypeTable next = m_typeTable.CaptureSnapshot(out _, out _);
            next.BindTo(m_typeTable);
            selected.AddSubtype(new NodeId(5101), child);
            Assert.That(next.IsKnown(new NodeId(5101)), Is.True);
        }

        /// <summary>
        /// Verifies that detaching a retired handle does not detach another live handle.
        /// </summary>
        [Test]
        public void DetachingOneHandlePreservesOtherLiveHandles()
        {
            TypeTable first = m_typeTable.CaptureSnapshot(out _, out _);
            TypeTable second = m_typeTable.CaptureSnapshot(out _, out _);
            first.BindTo(m_typeTable);
            second.BindTo(m_typeTable);
            first.Detach();
            first.Remove(s_childTypeId);
            Assert.That(second.IsKnown(s_childTypeId), Is.True);
            Assert.That(m_typeTable.IsKnown(s_childTypeId), Is.True);
        }

        /// <summary>
        /// Verifies retirement cleanup cannot remove a type used by another published generation.
        /// </summary>
        [Test]
        public void RetiredHandleCannotRemovePublishedContribution()
        {
            TypeTable candidate = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            NodeId contributionId = new(7000);
            candidate.AddSubtype(contributionId, s_rootTypeId);
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(candidate, source, revision);
            using (TypeTable.Publication publication = m_typeTable.BeginPublication(source, revision))
            {
                publication.Complete(merged);
                candidate.BindTo(m_typeTable);
            }
            TypeTable active = m_typeTable.CaptureSnapshot(out _, out _);
            active.BindTo(m_typeTable);

            candidate.Detach();
            candidate.Remove(contributionId);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(candidate.IsKnown(contributionId), Is.False);
                Assert.That(active.IsKnown(contributionId), Is.True);
                Assert.That(m_typeTable.IsKnown(contributionId), Is.True);
            }
        }

        /// <summary>
        /// Verifies that a cached handle can be safely rebound to the same canonical storage.
        /// </summary>
        [Test]
        public void RebindingCanonicalHandlePreservesRegistrations()
        {
            m_typeTable.BindTo(m_typeTable);
            Assert.That(m_typeTable.IsKnown(s_childTypeId), Is.True);
        }

        /// <summary>
        /// A second declaration in the same private image must not erase the first relationship.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void CandidateLocalDataTypeSupertypeConflictPreservesFirstDeclaration(bool useLocalNode)
        {
            TypeTable candidate = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            NodeId dataType = new(9100);
            Declare(s_rootTypeId);
            Assert.That(candidate.FindSuperType(dataType), Is.EqualTo(s_rootTypeId));
            _ = candidate.CaptureSnapshot(out TypeTable candidateSource, out long candidateRevision);

            using (Assert.EnterMultipleScope())
            {
                Assert.Throws<InvalidOperationException>(() => Declare(s_childTypeId));
                Assert.That(candidate.IsCurrentSnapshot(candidateSource, candidateRevision), Is.True);
                Assert.That(candidate.FindSuperType(dataType), Is.EqualTo(s_rootTypeId));
                Assert.That(candidate.FindSubTypes(s_rootTypeId).ToList(), Does.Contain(dataType));
                Assert.That(candidate.FindSubTypes(s_childTypeId).ToList(), Does.Not.Contain(dataType));
                Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
                Assert.That(m_typeTable.IsKnown(dataType), Is.False);
                Assert.That(m_typeTable.FindSuperType(s_grandchildTypeId), Is.EqualTo(s_childTypeId));
            }

            void Declare(NodeId parent)
            {
                if (!useLocalNode)
                {
                    candidate.AddSubtype(dataType, parent);
                    return;
                }
                var node = new DataTypeNode
                {
                    NodeId = dataType,
                    NodeClass = NodeClass.DataType,
                    BrowseName = new QualifiedName("CandidateDataType")
                };
                node.ReferenceTable.Add(ReferenceTypeIds.HasSubtype, true, parent);
                candidate.Add(node);
            }
        }

        /// <summary>
        /// Conflicting encoding ownership must be checked before inserting the second type or encoding.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void CandidateLocalEncodingConflictPreservesFirstOwner(bool useLocalNode)
        {
            Assert.That(m_typeTable.AddEncoding(s_dataTypeId, s_encodingId1), Is.True);
            TypeTable candidate = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            NodeId first = new(9110);
            NodeId second = new(9111);
            NodeId encoding = new(9112);
            if (!useLocalNode)
            {
                candidate.AddSubtype(first, s_dataTypeId);
                candidate.AddSubtype(second, s_dataTypeId);
            }
            Declare(first);
            Assert.That(candidate.FindDataTypeId(encoding), Is.EqualTo(first));
            _ = candidate.CaptureSnapshot(out TypeTable candidateSource, out long candidateRevision);

            using (Assert.EnterMultipleScope())
            {
                Assert.Throws<InvalidOperationException>(() => Declare(second));
                Assert.That(candidate.IsCurrentSnapshot(candidateSource, candidateRevision), Is.True);
                Assert.That(candidate.FindDataTypeId(encoding), Is.EqualTo(first));
                Assert.That(candidate.IsEncodingOf(encoding, first), Is.True);
                Assert.That(candidate.IsEncodingOf(encoding, second), Is.False);
                Assert.That(candidate.IsKnown(second), Is.EqualTo(!useLocalNode));
                Assert.That(m_typeTable.IsCurrentSnapshot(source, revision), Is.True);
                Assert.That(m_typeTable.FindDataTypeId(encoding), Is.EqualTo(NodeId.Null));
                Assert.That(m_typeTable.FindDataTypeId(s_encodingId1), Is.EqualTo(s_dataTypeId));
                Assert.That(m_typeTable.IsKnown(first), Is.False);
                Assert.That(m_typeTable.IsKnown(second), Is.False);
            }

            void Declare(NodeId owner)
            {
                if (!useLocalNode)
                {
                    Assert.That(candidate.AddEncoding(owner, encoding), Is.True);
                    return;
                }
                var node = new DataTypeNode
                {
                    NodeId = owner,
                    NodeClass = NodeClass.DataType,
                    BrowseName = new QualifiedName("CandidateEncodingOwner")
                };
                node.ReferenceTable.Add(ReferenceTypeIds.HasSubtype, true, s_dataTypeId);
                node.ReferenceTable.Add(ReferenceTypeIds.HasEncoding, false, encoding);
                candidate.Add(node);
            }
        }

        /// <summary>
        /// Verifies that a rebased merge adds the candidate's registrations onto a newer serving image.
        /// </summary>
        [Test]
        public void RebasedMergeAddsCandidateRegistrationsOntoNewerServingTypes()
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            var serving = new NodeId(5000);
            var candidate = new NodeId(6000);
            proposed.AddSubtype(candidate, s_rootTypeId);
            m_typeTable.AddSubtype(serving, s_rootTypeId);

            Assert.Throws<OptimisticPublicationConflictException>(() =>
                m_typeTable.PrepareAdditiveMerge(proposed, source, revision));
            TypeTable merged = m_typeTable.PrepareAdditiveMerge(
                proposed, source, revision, rebase: true, out long mergedRevision);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(merged.IsTypeOf(candidate, s_rootTypeId), Is.True);
                Assert.That(merged.IsTypeOf(serving, s_rootTypeId), Is.True);
                Assert.That(merged.IsTypeOf(s_grandchildTypeId, s_rootTypeId), Is.True);
                Assert.That(mergedRevision, Is.Not.EqualTo(revision));
                Assert.That(m_typeTable.IsCurrentSnapshot(source, mergedRevision), Is.True);
                Assert.That(m_typeTable.IsKnown(candidate), Is.False);
            }
        }

        /// <summary>
        /// Verifies that a rebased merge does not bring back types removed after the capture.
        /// </summary>
        [Test]
        public void RebasedMergeDoesNotRestoreTypesRemovedAfterCapture()
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            var candidate = new NodeId(6000);
            proposed.AddSubtype(candidate, s_rootTypeId);
            m_typeTable.Remove(s_grandchildTypeId);

            TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision, rebase: true, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(merged.IsKnown(s_grandchildTypeId), Is.False);
                Assert.That(merged.IsKnown(candidate), Is.True);
            }
        }

        /// <summary>
        /// Verifies that a re-registered type keeps the candidate's registration version after a rebase, so the
        /// retirement of the replaced registration does not remove it.
        /// </summary>
        [Test]
        public void RebasedMergeKeepsCandidateRegistrationVersionOfReregisteredType()
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            long replaced = m_typeTable.GetRegistrationVersion(s_grandchildTypeId);
            proposed.AddSubtype(s_grandchildTypeId, s_childTypeId);
            m_typeTable.AddSubtype(new NodeId(5000), s_rootTypeId);

            TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision, rebase: true, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(merged.GetRegistrationVersion(s_grandchildTypeId),
                    Is.EqualTo(proposed.GetRegistrationVersion(s_grandchildTypeId)));
                Assert.That(merged.GetRegistrationVersion(s_grandchildTypeId), Is.Not.EqualTo(replaced));
                Assert.That(merged.IsTypeOf(s_grandchildTypeId, s_childTypeId), Is.True);
            }
        }

        /// <summary>
        /// Verifies that a type the candidate removed and re-added privately keeps its captured serving version, so
        /// an unrelated publication does not make the batch stale.
        /// </summary>
        [Test]
        public void RebasedMergeAcceptsTypeRemovedAndReaddedByCandidate()
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            proposed.Remove(s_grandchildTypeId);
            proposed.AddSubtype(s_grandchildTypeId, s_childTypeId);
            m_typeTable.AddSubtype(new NodeId(5000), s_rootTypeId);

            TypeTable merged = m_typeTable.PrepareAdditiveMerge(proposed, source, revision, rebase: true, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(merged.IsTypeOf(s_grandchildTypeId, s_childTypeId), Is.True);
                Assert.That(merged.GetRegistrationVersion(s_grandchildTypeId),
                    Is.EqualTo(proposed.GetRegistrationVersion(s_grandchildTypeId)));
                Assert.That(merged.IsKnown(new NodeId(5000)), Is.True);
            }
        }

        /// <summary>
        /// Verifies that a rebased merge rejects a type that another publication registered, replaced or removed
        /// after the capture, and a supertype that disappeared.
        /// </summary>
        /// <param name="change">The serving change made after the capture.</param>
        [TestCase("SameNewType")]
        [TestCase("ReregisteredType")]
        [TestCase("RemovedType")]
        [TestCase("RemovedSupertype")]
        [TestCase("RemovedSupertypeOfReregisteredType")]
        [TestCase("SameNewEncodingForDifferentTypes")]
        public void RebasedMergeRejectsOverlappingTypeChanges(string change)
        {
            TypeTable proposed = m_typeTable.CaptureSnapshot(out TypeTable source, out long revision);
            var added = new NodeId(6000);
            switch (change)
            {
                case "SameNewType":
                    proposed.AddSubtype(added, s_rootTypeId);
                    m_typeTable.AddSubtype(added, s_rootTypeId);
                    break;
                case "ReregisteredType":
                    proposed.AddSubtype(s_grandchildTypeId, s_childTypeId);
                    m_typeTable.AddSubtype(s_grandchildTypeId, s_childTypeId);
                    break;
                case "RemovedType":
                    proposed.AddSubtype(s_grandchildTypeId, s_childTypeId);
                    m_typeTable.Remove(s_grandchildTypeId);
                    break;
                case "SameNewEncodingForDifferentTypes":
                    // Both assign a previously unused encoding to different, otherwise unchanged types.
                    Assert.That(proposed.AddEncoding(s_childTypeId, new ExpandedNodeId(7001)), Is.True);
                    Assert.That(m_typeTable.AddEncoding(s_grandchildTypeId, new ExpandedNodeId(7001)), Is.True);
                    break;
                case "RemovedSupertypeOfReregisteredType":
                    // The surviving child keeps its deleted parent pointer; its re-registration must still conflict.
                    proposed.AddSubtype(s_grandchildTypeId, s_childTypeId);
                    m_typeTable.Remove(s_childTypeId);
                    break;
                default:
                    proposed.AddSubtype(added, s_childTypeId);
                    m_typeTable.Remove(s_grandchildTypeId);
                    m_typeTable.Remove(s_childTypeId);
                    break;
            }

            Assert.Throws<OptimisticPublicationConflictException>(() =>
                m_typeTable.PrepareAdditiveMerge(proposed, source, revision, rebase: true, out _));
        }
    }
}
