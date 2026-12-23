// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Tests for the namespace default permissions remembered on <see cref="OperationContext"/>
    /// for the duration of one service request.
    /// </summary>
    [TestFixture]
    [Category("OperationContext")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [NonParallelizable]
    public class OperationContextDefaultPermissionsCacheTests
    {
        /// <summary>
        /// A service request remembers the defaults of each namespace separately.
        /// </summary>
        [Test]
        public void ServiceRequestRemembersDefaultsPerNamespace()
        {
            using OperationContext operation = CreateOperation(RequestType.Read);
            ArrayOf<RolePermissionType> roles = new[]
            {
                new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Anonymous,
                    Permissions = (uint)PermissionType.Browse
                }
            }.ToArrayOf();

            Assert.That(operation.Execution.TryGetDefaultPermissions(2, out _), Is.False);

            operation.Execution.SetDefaultPermissions(operation, new NamespaceDefaultPermissions(
                2, AccessRestrictionType.EncryptionRequired, roles, default));
            operation.Execution.SetDefaultPermissions(operation, new NamespaceDefaultPermissions(
                3, AccessRestrictionType.None, default, default));

            Assert.That(operation.Execution.TryGetDefaultPermissions(2, out NamespaceDefaultPermissions ns2), Is.True);
            Assert.That(ns2.DefaultAccessRestrictions, Is.EqualTo(AccessRestrictionType.EncryptionRequired));
            Assert.That(ns2.DefaultRolePermissions.Count, Is.EqualTo(1));
            Assert.That(operation.Execution.TryGetDefaultPermissions(3, out NamespaceDefaultPermissions ns3), Is.True);
            Assert.That(ns3.DefaultAccessRestrictions, Is.EqualTo(AccessRestrictionType.None));
            Assert.That(ns3.DefaultRolePermissions.IsNull, Is.True);
            Assert.That(operation.Execution.TryGetDefaultPermissions(4, out _), Is.False);
        }

        /// <summary>
        /// Requests share one box of defaults without role entries; each request still returns
        /// its own namespaces, the first one replaced in place, and a shared box of a retired
        /// generation is not remembered.
        /// </summary>
        [Test]
        public void ServiceRequestsShareBoxedDefaults()
        {
            var shared = new StrongBox<NamespaceDefaultPermissions>(new NamespaceDefaultPermissions(
                2, AccessRestrictionType.SigningRequired, default, default));
            using OperationContext first = CreateOperation(RequestType.Read);
            using OperationContext second = CreateOperation(RequestType.Read);

            first.Execution.SetDefaultPermissions(first, shared);
            second.Execution.SetDefaultPermissions(second, shared);
            second.Execution.SetDefaultPermissions(second, new NamespaceDefaultPermissions(
                3, AccessRestrictionType.None, default, default));
            second.Execution.SetDefaultPermissions(second, new NamespaceDefaultPermissions(
                2, AccessRestrictionType.EncryptionRequired, default, default));

            Assert.That(first.Execution.TryGetDefaultPermissions(2, out NamespaceDefaultPermissions a), Is.True);
            Assert.That(a.DefaultAccessRestrictions, Is.EqualTo(AccessRestrictionType.SigningRequired));
            Assert.That(first.Execution.TryGetDefaultPermissions(3, out _), Is.False);
            Assert.That(second.Execution.TryGetDefaultPermissions(2, out NamespaceDefaultPermissions b), Is.True);
            Assert.That(b.DefaultAccessRestrictions, Is.EqualTo(AccessRestrictionType.EncryptionRequired));
            Assert.That(second.Execution.TryGetDefaultPermissions(3, out NamespaceDefaultPermissions c), Is.True);
            Assert.That(c.NamespaceIndex, Is.EqualTo(3));

            NamespaceDefaultPermissionReader.Invalidate();
            using OperationContext third = CreateOperation(RequestType.Read);
            third.Execution.SetDefaultPermissions(third, shared);
            Assert.That(third.Execution.TryGetDefaultPermissions(2, out _), Is.False);
        }

        /// <summary>
        /// The empty defaults of a namespace without a metadata node are one shared box per
        /// namespace and generation, also for namespace indexes beyond the initial table, and
        /// a box each beyond the cached range.
        /// </summary>
        [Test]
        public void UnconfiguredNamespacesShareOneBoxPerGeneration()
        {
            const long generation = 0x5A5A_0001;
            foreach (ushort namespaceIndex in new ushort[] { 3, 40, 1000 })
            {
                var defaults = new NamespaceDefaultPermissions(
                    namespaceIndex, AccessRestrictionType.None, default, default, generation);
                StrongBox<NamespaceDefaultPermissions> box =
                    NamespaceDefaultPermissionReader.GetUnconfigured(defaults);
                Assert.That(box.Value.NamespaceIndex, Is.EqualTo(namespaceIndex));
                Assert.That(
                    NamespaceDefaultPermissionReader.GetUnconfigured(defaults), Is.SameAs(box),
                    $"namespace {namespaceIndex}");

                var next = new NamespaceDefaultPermissions(
                    namespaceIndex, AccessRestrictionType.None, default, default, generation + 1);
                StrongBox<NamespaceDefaultPermissions> renewed =
                    NamespaceDefaultPermissionReader.GetUnconfigured(next);
                Assert.That(renewed, Is.Not.SameAs(box), "a new generation gets a new box");
                Assert.That(renewed.Value.Generation, Is.EqualTo(generation + 1));
            }

            var beyond = new NamespaceDefaultPermissions(
                NamespaceDefaultPermissionReader.kMaxUnconfiguredBoxes, AccessRestrictionType.None,
                default, default, generation);
            Assert.That(
                NamespaceDefaultPermissionReader.GetUnconfigured(beyond),
                Is.Not.SameAs(NamespaceDefaultPermissionReader.GetUnconfigured(beyond)));
        }

        /// <summary>
        /// A context that is not a service request, such as one kept for a monitored item,
        /// remembers nothing, so a changed default applies to it on the next check.
        /// </summary>
        [Test]
        public void NonRequestContextRemembersNothing()
        {
            using OperationContext operation = CreateOperation(RequestType.Unknown);

            operation.Execution.SetDefaultPermissions(operation, new NamespaceDefaultPermissions(
                2, AccessRestrictionType.EncryptionRequired, default, default));

            Assert.That(operation.Execution.TryGetDefaultPermissions(2, out _), Is.False);
        }

        /// <summary>
        /// A request over many namespaces, below and beyond the slot array, returns the
        /// defaults of each namespace, and an entry of a retired generation is not returned.
        /// </summary>
        [Test]
        public void ServiceRequestRemembersDefaultsAcrossManyNamespaces()
        {
            using OperationContext operation = CreateOperation(RequestType.Read);
            for (ushort ii = 0; ii < 300; ii++)
            {
                operation.Execution.SetDefaultPermissions(operation, new NamespaceDefaultPermissions(
                    ii, RestrictionsOf(ii), default, default));
            }

            for (ushort ii = 0; ii < 300; ii++)
            {
                Assert.That(operation.Execution.TryGetDefaultPermissions(ii, out NamespaceDefaultPermissions entry), Is.True);
                Assert.That(entry.NamespaceIndex, Is.EqualTo(ii));
                Assert.That(entry.DefaultAccessRestrictions, Is.EqualTo(RestrictionsOf(ii)));
            }

            Assert.That(operation.Execution.TryGetDefaultPermissions(300, out _), Is.False);

            NamespaceDefaultPermissionReader.Invalidate();

            Assert.That(operation.Execution.TryGetDefaultPermissions(1, out _), Is.False);
            Assert.That(operation.Execution.TryGetDefaultPermissions(200, out _), Is.False);
        }

        /// <summary>
        /// Node managers validating the nodes of one request concurrently never observe the
        /// defaults of another namespace.
        /// </summary>
        [Test]
        public void ConcurrentValidationReturnsTheRequestedNamespace()
        {
            using OperationContext operation = CreateOperation(RequestType.Read);
            int mismatches = 0;
            Parallel.For(0, 64_000, new ParallelOptions { MaxDegreeOfParallelism = 8 }, ii =>
            {
                ushort namespaceIndex = (ushort)(ii % 160);
                if (operation.Execution.TryGetDefaultPermissions(namespaceIndex, out NamespaceDefaultPermissions entry))
                {
                    if (entry.NamespaceIndex != namespaceIndex ||
                        entry.DefaultAccessRestrictions != RestrictionsOf(namespaceIndex))
                    {
                        Interlocked.Increment(ref mismatches);
                    }

                    return;
                }

                operation.Execution.SetDefaultPermissions(operation, new NamespaceDefaultPermissions(
                    namespaceIndex, RestrictionsOf(namespaceIndex), default, default));
            });

            Assert.That(mismatches, Is.Zero);
            for (ushort ii = 0; ii < 160; ii++)
            {
                Assert.That(operation.Execution.TryGetDefaultPermissions(ii, out _), Is.True);
            }
        }

        /// <summary>
        /// A context that stops remembering drops what it remembered.
        /// </summary>
        [Test]
        public void DisablingTheCacheDropsEntries()
        {
            using OperationContext operation = CreateOperation(RequestType.Read);
            operation.Execution.SetDefaultPermissions(operation, new NamespaceDefaultPermissions(
                2, AccessRestrictionType.None, default, default));
            operation.Execution.SetDefaultPermissions(operation, new NamespaceDefaultPermissions(
                100, AccessRestrictionType.None, default, default));

            operation.Execution.DisableDefaultPermissionCache();
            operation.Execution.SetDefaultPermissions(operation, new NamespaceDefaultPermissions(
                3, AccessRestrictionType.None, default, default));

            Assert.That(operation.Execution.TryGetDefaultPermissions(2, out _), Is.False);
            Assert.That(operation.Execution.TryGetDefaultPermissions(100, out _), Is.False);
            Assert.That(operation.Execution.TryGetDefaultPermissions(3, out _), Is.False);
        }

        private static AccessRestrictionType RestrictionsOf(ushort namespaceIndex)
        {
            return (AccessRestrictionType)(namespaceIndex % 16);
        }

        private static OperationContext CreateOperation(RequestType requestType)
        {
            return new OperationContext(
                new RequestHeader(),
                null,
                requestType,
                RequestLifetime.None);
        }
    }
}
