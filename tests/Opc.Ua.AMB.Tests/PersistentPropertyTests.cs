// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Opc.Ua.AMB.Server.Configuration;
using Opc.Ua.AMB.Server.Structure;

namespace Opc.Ua.AMB.Tests
{
    /// <summary>
    /// Binding a persisted property never replaces a value source the application assigned.
    /// </summary>
    [TestFixture]
    [Category("AMB")]
    public sealed class PersistentPropertyTests
    {
        /// <summary>
        /// External sources (read-only ones included) and write callbacks are rejected
        /// before the store is read, and the source stays in place.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task BindRejectsSourcePersistenceWouldReplaceAsync(bool external)
        {
            var variable = new BaseDataVariableState(null)
            {
                BrowseName = new QualifiedName("Value"),
                ValueSource = external
                    ? new ExternalValueSource(new Mock<IExternalValueProvider>().Object) { Writable = false }
                    : new CallbackValueSource(null, static (_, _, _) =>
                        new ValueTask<AttributeWriteResult>(new AttributeWriteResult(StatusCodes.Good)))
            };
            VariableValueSource original = variable.ValueSource;
            var store = new Mock<IAssetConfigurationStore>(MockBehavior.Strict);

            await Assert.ThatAsync(
                async () => await PersistentProperty.BindAsync(
                    variable, store.Object, "urn:example:asset", "Value", StringCodec.RequiredInstance,
                    maxLength: null, NullLogger.Instance, CancellationToken.None).ConfigureAwait(false),
                Throws.InvalidOperationException).ConfigureAwait(false);

            Assert.That(variable.ValueSource, Is.SameAs(original));
        }
    }
}
