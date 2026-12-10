// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using NUnit.Framework;
using Opc.Ua.Server.NodeManager;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Checks the NodeVersion bump scope during nested notifications and failures.
    /// </summary>
    [TestFixture]
    [Category("Server")]
    [Category("NodeManagerLifecycle")]
    [Category("NodeState")]
    [Parallelizable(ParallelScope.All)]
    public sealed class NodeManagerModelChangeScopeTests
    {
        /// <summary>
        /// Nested bumps suppress reentrant writes until the outer callback returns.
        /// </summary>
        [Test]
        public void NestedFrameworkBumpsRestoreOuterSuppression()
        {
            var outer = new BaseObjectState(null);
            var inner = new BaseObjectState(null);
            int notifications = 0;
            NodeState? notificationOwner = null;
            PropertyState<string> outerVersion = outer.EnableModelChangeTracking(
                1, (_, owner) =>
                {
                    notifications++;
                    notificationOwner = owner;
                });
            PropertyState<string> innerVersion = inner.EnableModelChangeTracking(1);
            int outerCallbacks = 0;
            int innerCallbacks = 0;
            bool outerBeforeNested = false;
            bool innerActive = false;
            bool outerAfterNested = false;
            bool reentrantWriteSucceeded = false;
            innerVersion.OnStateChanged = (_, _, _) =>
            {
                innerCallbacks++;
                innerActive = NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump;
            };
            outerVersion.OnStateChanged = (_, _, _) =>
            {
                outerCallbacks++;
                outerBeforeNested = NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump;
                inner.BumpNodeVersion(null!);
                outerAfterNested = NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump;
                reentrantWriteSucceeded = ServiceResult.IsGood(WriteNodeVersion(outerVersion, "2"));
            };

            Assert.That(NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump, Is.False);
            outer.BumpNodeVersion(null!);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(outerCallbacks, Is.EqualTo(1));
                Assert.That(innerCallbacks, Is.EqualTo(1));
                Assert.That(outerBeforeNested, Is.True);
                Assert.That(innerActive, Is.True);
                Assert.That(outerAfterNested, Is.True);
                Assert.That(reentrantWriteSucceeded, Is.True);
                Assert.That(notifications, Is.Zero);
                Assert.That(outerVersion.Value, Is.EqualTo("2"));
                Assert.That(innerVersion.Value, Is.EqualTo("2"));
                Assert.That(NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump, Is.False);
            }

            ServiceResult result = WriteNodeVersion(outerVersion, "4");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
                Assert.That(notifications, Is.EqualTo(1));
                Assert.That(notificationOwner, Is.SameAs(outer));
                Assert.That(outerVersion.Value, Is.EqualTo("4"));
            }
        }

        /// <summary>
        /// A failed nested bump restores both scopes before a later NodeVersion write.
        /// </summary>
        [Test]
        public void FailedNestedFrameworkBumpRestoresSuppression()
        {
            var outer = new BaseObjectState(null);
            var inner = new BaseObjectState(null);
            int notifications = 0;
            NodeState? notificationOwner = null;
            PropertyState<string> outerVersion = outer.EnableModelChangeTracking(
                1, (_, owner) =>
                {
                    notifications++;
                    notificationOwner = owner;
                });
            PropertyState<string> innerVersion = inner.EnableModelChangeTracking(1);
            var failure = new InvalidOperationException("Nested notification failed.");
            bool outerBeforeNested = false;
            bool innerActive = false;
            bool outerAfterNestedFailure = false;
            innerVersion.OnStateChanged = (_, _, _) =>
            {
                innerActive = NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump;
                throw failure;
            };
            outerVersion.OnStateChanged = (_, _, _) =>
            {
                outerBeforeNested = NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump;
                try
                {
                    inner.BumpNodeVersion(null!);
                }
                catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure))
                {
                    outerAfterNestedFailure = NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump;
                    throw;
                }
            };

            Assert.That(NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump, Is.False);
            InvalidOperationException? observed =
                Assert.Throws<InvalidOperationException>(() => outer.BumpNodeVersion(null!));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(observed, Is.SameAs(failure));
                Assert.That(outerBeforeNested, Is.True);
                Assert.That(innerActive, Is.True);
                Assert.That(outerAfterNestedFailure, Is.True);
                Assert.That(NodeStateModelChangeExtensions.IsInsideFrameworkNodeVersionBump, Is.False);
                Assert.That(notifications, Is.Zero);
            }

            ServiceResult result = WriteNodeVersion(outerVersion, "4");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
                Assert.That(notifications, Is.EqualTo(1));
                Assert.That(notificationOwner, Is.SameAs(outer));
                Assert.That(outerVersion.Value, Is.EqualTo("4"));
            }
        }

        /// <summary>
        /// Invokes the NodeVersion write handler with a string value.
        /// </summary>
        /// <exception cref="InvalidOperationException"></exception>
        private static ServiceResult WriteNodeVersion(PropertyState<string> nodeVersion, string value)
        {
            if (nodeVersion.ValueSource is not CallbackValueSource { Write: not null })
            {
                throw new InvalidOperationException("NodeVersion has no write handler.");
            }
            var namespaces = new NamespaceTable();
            var context = new SystemContext(NUnitTelemetryContext.Create())
            {
                NamespaceUris = namespaces,
                TypeTable = new TypeTable(namespaces)
            };
            return nodeVersion.WriteAttribute(
                context,
                Attributes.Value,
                NumericRange.Null,
                new DataValue(new Variant(value)));
        }
    }
}
