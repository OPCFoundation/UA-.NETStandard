// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Moq;
using NUnit.Framework;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies that the server-internal lifecycle members reject implementations of the public
    /// contracts that are not the built-in ones.
    /// </summary>
    [TestFixture]
    [Category("NodeManager")]
    [Parallelizable(ParallelScope.All)]
    public sealed class LifecycleInternalExtensionsTests
    {
        /// <summary>
        /// A custom lifecycle has no internal registration handles.
        /// </summary>
        [Test]
        public void RegistrationsRejectACustomLifecycle()
        {
            INodeManagerLifecycle lifecycle = Mock.Of<INodeManagerLifecycle>();

            Assert.That(() => lifecycle.Registrations, Throws.TypeOf<NotSupportedException>());
        }

        /// <summary>
        /// A custom writer cannot prepare read images.
        /// </summary>
        [Test]
        public void PrepareReadImagesRejectsACustomWriter()
        {
            ILifecycleWriter writer = Mock.Of<ILifecycleWriter>();

            Assert.That(
                () => writer.PrepareReadImagesAsync(ArrayOf<INodeManagerReadImage>.Empty),
                Throws.TypeOf<NotSupportedException>());
        }

        /// <summary>
        /// Custom prepared changes have no internal registrations and cannot bind metadata.
        /// </summary>
        [Test]
        public void InternalPreparedMembersRejectCustomPreparedChanges()
        {
            IPreparedChanges prepared = Mock.Of<IPreparedChanges>();

            Assert.That(() => prepared.Registrations, Throws.TypeOf<NotSupportedException>());
        }

        /// <summary>
        /// A null contract reports the missing argument instead of an unsupported implementation.
        /// </summary>
        [Test]
        public void RegistrationsRejectANullLifecycle()
        {
            INodeManagerLifecycle? lifecycle = null;

            Assert.That(() => lifecycle!.Registrations, Throws.ArgumentNullException);
        }
    }
}
