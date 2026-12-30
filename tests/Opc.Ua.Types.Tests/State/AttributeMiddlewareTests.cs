// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Types.Tests.State
{
    /// <summary>
    /// Tests the node attribute middleware (<see cref="NodeState.UseMiddleware"/>): the
    /// pre and post phases around the value source, their order, short-circuiting and
    /// value conversion.
    /// </summary>
    [TestFixture]
    [Category("NodeState")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class AttributeMiddlewareTests
    {
        private static readonly string[] s_readOrder = ["a.OnReading", "b.OnReading", "source", "a.OnRead", "b.OnRead"];

        private static readonly string[] s_writeOrder =
            ["a.OnWriting", "b.OnWriting", "source", "a.OnWritten", "b.OnWritten"];

        private static readonly string[] s_rejectedWriteOrder = ["reject.OnWriting", "reject.OnWritten"];

        [Test]
        public async Task ReadRunsPreHooksThenTheSourceThenPostHooksInRegistrationOrderAsync()
        {
            var log = new List<string>();
            BaseDataVariableState variable = CreateVariable();
            variable.ValueSource = new CallbackValueSource((_, _, request) =>
            {
                log.Add("source");
                return new ValueTask<ValueReadResult>(new ValueReadResult(request.CachedValue));
            });
            variable.UseMiddleware(new RecordingMiddleware("a", log));
            variable.UseMiddleware(new RecordingMiddleware("b", log));

            (ServiceResult result, DataValue value) = await variable.ReadAttributeAsync(
                CreateContext(), Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue())
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(value.WrappedValue.GetDouble(), Is.EqualTo(1.0));
            Assert.That(log, Is.EqualTo(s_readOrder));
        }

        [Test]
        public async Task WriteRunsPreHooksThenTheSourceThenPostHooksInRegistrationOrderAsync()
        {
            var log = new List<string>();
            BaseDataVariableState variable = CreateVariable();
            variable.ValueSource = new CallbackValueSource(null, (_, _, _) =>
            {
                log.Add("source");
                return new ValueTask<AttributeWriteResult>(new AttributeWriteResult(ServiceResult.Good));
            });
            var a = new RecordingMiddleware("a", log);
            variable.UseMiddleware(a);
            variable.UseMiddleware(new RecordingMiddleware("b", log));

            ServiceResult result = await variable.WriteAttributeAsync(
                CreateContext(), Attributes.Value, NumericRange.Null, new DataValue(new Variant(2.0)))
                .ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(log, Is.EqualTo(s_writeOrder));
            Assert.That(a.LastAccess.Node, Is.SameAs(variable));
            Assert.That(a.LastAccess.AttributeId, Is.EqualTo(Attributes.Value));
            Assert.That(a.WrittenResult, Is.Not.Null);
            Assert.That(ServiceResult.IsGood(a.WrittenResult), Is.True);
            Assert.That(a.WrittenValue.WrappedValue.GetDouble(), Is.EqualTo(2.0));
        }

        [Test]
        public async Task DenyingReadShortCircuitsTheSourceButStillRunsPostHooksAsync()
        {
            var log = new List<string>();
            BaseDataVariableState variable = CreateVariable();
            variable.ValueSource = new CallbackValueSource((_, _, request) =>
            {
                log.Add("source");
                return new ValueTask<ValueReadResult>(new ValueReadResult(request.CachedValue));
            });
            variable.UseMiddleware(new RecordingMiddleware("deny", log) { DenyRead = StatusCodes.BadUserAccessDenied });
            variable.UseMiddleware(new RecordingMiddleware("next", log));

            (ServiceResult result, DataValue value) = await variable.ReadAttributeAsync(
                CreateContext(), Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue())
                .ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(value.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(value.WrappedValue.IsNull, Is.True);
            Assert.That(log, Does.Not.Contain("source"));
            Assert.That(log, Does.Not.Contain("next.OnReading"));
            Assert.That(log, Does.Contain("deny.OnRead").And.Contain("next.OnRead"));
        }

        [Test]
        public async Task RejectingWriteShortCircuitsTheSourceAndKeepsTheCacheAsync()
        {
            var log = new List<string>();
            BaseDataVariableState variable = CreateVariable();
            var reject = new RecordingMiddleware("reject", log) { RejectWrite = StatusCodes.BadOutOfRange };
            variable.UseMiddleware(reject);

            ServiceResult result = await variable.WriteAttributeAsync(
                CreateContext(), Attributes.Value, NumericRange.Null, new DataValue(new Variant(2.0)))
                .ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(1.0));
            Assert.That(log, Is.EqualTo(s_rejectedWriteOrder));
            Assert.That(reject.WrittenResult!.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
        }

        [Test]
        public async Task ValidateWriteCanConvertTheValueBeforeItIsStoredAsync()
        {
            BaseDataVariableState variable = CreateVariable();
            variable.UseMiddleware(AttributeMiddleware.ValidateWrite(
                Attributes.Value,
                (in AttributeAccess _, ref DataValue value) =>
                {
                    double requested = value.WrappedValue.GetDouble();
                    if (requested < 0)
                    {
                        return StatusCodes.BadOutOfRange;
                    }
                    value = value.WithWrappedValue(new Variant(Math.Round(requested)));
                    return null;
                }));
            SystemContext context = CreateContext();

            ServiceResult converted = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(2.6))).ConfigureAwait(false);
            ServiceResult rejected = await variable.WriteAttributeAsync(
                context, Attributes.Value, NumericRange.Null, new DataValue(new Variant(-1.0))).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(converted), Is.True);
            Assert.That(rejected.StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
            Assert.That(variable.Value.GetDouble(), Is.EqualTo(3.0));
        }

        [Test]
        public async Task ValidateWriteIgnoresOtherAttributesAsync()
        {
            BaseDataVariableState variable = CreateVariable();
            variable.WriteMask = AttributeWriteMask.DisplayName;
            variable.UserWriteMask = AttributeWriteMask.DisplayName;
            variable.UseMiddleware(AttributeMiddleware.ValidateWrite(
                Attributes.Value,
                (in AttributeAccess _, ref DataValue _) => StatusCodes.BadOutOfRange));

            ServiceResult result = await variable.WriteAttributeAsync(
                CreateContext(), Attributes.DisplayName, NumericRange.Null,
                new DataValue(new Variant(new LocalizedText("Renamed")))).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(variable.DisplayName.Text, Is.EqualTo("Renamed"));
        }

        [Test]
        public async Task TransformReadChangesOnlyGoodReadsOfItsAttributeAsync()
        {
            BaseDataVariableState variable = CreateVariable();
            variable.UseMiddleware(AttributeMiddleware.TransformRead(
                Attributes.Value,
                (in AttributeAccess _, ref DataValue value) =>
                    value = value.WithWrappedValue(new Variant(value.WrappedValue.GetDouble() * 10))));
            SystemContext context = CreateContext();

            (ServiceResult result, DataValue value) = await variable.ReadAttributeAsync(
                context, Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue()).ConfigureAwait(false);
            (_, DataValue name) = await variable.ReadAttributeAsync(
                context, Attributes.BrowseName, NumericRange.Null, QualifiedName.Null, new DataValue()).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(value.WrappedValue.GetDouble(), Is.EqualTo(10.0));
            Assert.That(name.WrappedValue.GetQualifiedName().Name, Is.EqualTo("Value"));

            variable.AccessLevel = AccessLevels.None;
            (ServiceResult denied, DataValue deniedValue) = await variable.ReadAttributeAsync(
                context, Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue()).ConfigureAwait(false);
            Assert.That(denied.StatusCode, Is.EqualTo(StatusCodes.BadNotReadable));
            Assert.That(deniedValue.WrappedValue.IsNull, Is.True);
        }

        [Test]
        public async Task PostReadHookCanReplaceTheResultAsync()
        {
            BaseDataVariableState variable = CreateVariable();
            variable.UseMiddleware(new ResultOverride());

            (ServiceResult result, DataValue value) = await variable.ReadAttributeAsync(
                CreateContext(), Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue())
                .ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(Ua.StatusCodes.UncertainSubstituteValue));
            Assert.That(value.WrappedValue.GetDouble(), Is.EqualTo(-1.0));
        }

        [Test]
        public async Task RemovedMiddlewareNoLongerRunsAsync()
        {
            var log = new List<string>();
            BaseDataVariableState variable = CreateVariable();
            var middleware = new RecordingMiddleware("m", log);
            variable.UseMiddleware(middleware);

            Assert.That(variable.RemoveMiddleware(middleware), Is.True);
            Assert.That(variable.RemoveMiddleware(middleware), Is.False);
            _ = await variable.ReadAttributeAsync(
                CreateContext(), Attributes.Value, NumericRange.Null, QualifiedName.Null, new DataValue())
                .ConfigureAwait(false);

            Assert.That(log, Is.Empty);
            Assert.Throws<ArgumentNullException>(() => variable.UseMiddleware(null!));
        }

        [Test]
        public async Task MiddlewareSeesTheCallbackContextOfTheOperationAsync()
        {
            BaseDataVariableState variable = CreateVariable();
            var middleware = new RecordingMiddleware("m", []);
            variable.UseMiddleware(middleware);
            SystemContext context = CreateContext();
            using var cancellation = new System.Threading.CancellationTokenSource();

            _ = await variable.ReadAttributeAsync(
                context, Attributes.Value, NumericRange.Parse("0"), QualifiedName.Null, new DataValue(),
                cancellation.Token).ConfigureAwait(false);

            Assert.That(middleware.LastAccess.Context.SystemContext, Is.SameAs(context));
            Assert.That(middleware.LastAccess.Context.CancellationToken, Is.EqualTo(cancellation.Token));
            Assert.That(middleware.LastAccess.IndexRange.ToString(), Is.EqualTo("0"));
        }

        private static SystemContext CreateContext()
        {
            var namespaces = new NamespaceTable();
            return new SystemContext(NUnitTelemetryContext.Create())
            {
                NamespaceUris = namespaces,
                TypeTable = new TypeTable(namespaces)
            };
        }

        private static BaseDataVariableState CreateVariable()
        {
            return new BaseDataVariableState(null)
            {
                NodeId = new NodeId("Value", 0),
                BrowseName = new QualifiedName("Value", 0),
                DisplayName = new LocalizedText("Value"),
                DataType = DataTypeIds.Double,
                ValueRank = ValueRanks.Scalar,
                AccessLevel = AccessLevels.CurrentReadOrWrite,
                UserAccessLevel = AccessLevels.CurrentReadOrWrite,
                Value = new Variant(1.0),
                StatusCode = StatusCodes.Good
            };
        }

        /// <summary>
        /// Records every phase in a shared log.
        /// </summary>
        private sealed class RecordingMiddleware : AttributeMiddleware
        {
            public RecordingMiddleware(string name, List<string> log)
            {
                m_name = name;
                m_log = log;
            }

            public StatusCode? DenyRead { get; init; }

            public StatusCode? RejectWrite { get; init; }

            public AttributeAccess LastAccess { get; private set; }

            public ServiceResult? WrittenResult { get; private set; }

            public DataValue WrittenValue { get; private set; } = new();

            public override ServiceResult? OnReading(in AttributeAccess access)
            {
                m_log.Add(m_name + ".OnReading");
                LastAccess = access;
                return DenyRead is { } status ? new ServiceResult(status) : null;
            }

            public override void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
            {
                m_log.Add(m_name + ".OnRead");
            }

            public override ServiceResult? OnWriting(in AttributeAccess access, ref DataValue value)
            {
                m_log.Add(m_name + ".OnWriting");
                LastAccess = access;
                return RejectWrite is { } status ? new ServiceResult(status) : null;
            }

            public override void OnWritten(in AttributeAccess access, in DataValue value, ServiceResult result)
            {
                m_log.Add(m_name + ".OnWritten");
                WrittenValue = value;
                WrittenResult = result;
            }

            private readonly string m_name;
            private readonly List<string> m_log;
        }

        /// <summary>
        /// Substitutes the value and the result after the read.
        /// </summary>
        private sealed class ResultOverride : AttributeMiddleware
        {
            public override void OnRead(in AttributeAccess access, ref DataValue value, ref ServiceResult result)
            {
                result = new ServiceResult(Ua.StatusCodes.UncertainSubstituteValue);
                value = new DataValue(new Variant(-1.0), Ua.StatusCodes.UncertainSubstituteValue);
            }
        }
    }
}
