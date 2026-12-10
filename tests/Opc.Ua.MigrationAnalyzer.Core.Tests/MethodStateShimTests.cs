// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Server.Fluent;
using Opc.Ua.Tests;

namespace Opc.Ua.MigrationAnalyzer.Core.Tests
{
    [TestFixture]
    [Category("MigrationShim")]
    [Parallelizable]
    public class MethodStateShimTests
    {
        [Test]
        public async Task OnCallMethod2ReceivesObjectAndReturnsOutputsAsync()
        {
            MethodState method = CreateMethod();
            var objectId = new NodeId(2000);
            NodeId? received = null;
            method.OnCallMethod2 = (context, m, objectIdArg, inputs, outputs) =>
            {
                received = objectIdArg;
                outputs.Add(Variant.From(42));
                return ServiceResult.Good;
            };

            (ServiceResult result, List<Variant> outputs) =
                await CallAsync(method, objectId).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(received, Is.EqualTo(objectId));
            Assert.That(outputs, Is.EqualTo(new[] { Variant.From(42) }));
        }

        [Test]
        public async Task OnCallMethodReturnsOutputsAsync()
        {
            MethodState method = CreateMethod();
            method.OnCallMethod = (context, m, inputs, outputs) =>
            {
                outputs.Add(Variant.From("done"));
                return ServiceResult.Good;
            };

            (ServiceResult result, List<Variant> outputs) =
                await CallAsync(method, new NodeId(2000)).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(outputs, Is.EqualTo(new[] { Variant.From("done") }));
        }

        [Test]
        public async Task AsyncSlotTakesPrecedenceOverSyncSlotAsync()
        {
            MethodState method = CreateMethod();
            method.OnCallMethod2 = (context, m, objectId, inputs, outputs) =>
            {
                outputs.Add(Variant.From(1));
                return ServiceResult.Good;
            };
            method.OnCallMethod2Async = (context, m, objectId, inputs, outputs, ct) =>
            {
                outputs.Add(Variant.From(2));
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            };

            (_, List<Variant> outputs) = await CallAsync(method, new NodeId(2000)).ConfigureAwait(false);

            Assert.That(outputs, Is.EqualTo(new[] { Variant.From(2) }));
        }

        [Test]
        public async Task OnCallMethodWithResultAsyncTakesPrecedenceAsync()
        {
            MethodState method = CreateMethod();
            method.OnCallMethod2Async = (context, m, objectId, inputs, outputs, ct) =>
                new ValueTask<ServiceResult>(StatusCodes.BadInternalError);
            method.OnCallMethodWithResultAsync = (context, m, objectId, inputs, ct) =>
                new ValueTask<MethodInvocationResult>(
                    new MethodInvocationResult(StatusCodes.GoodCompletesAsynchronously));

            (ServiceResult result, _) = await CallAsync(method, new NodeId(2000)).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.GoodCompletesAsynchronously));
        }

        [Test]
        public void SyncCallBlocksOnTheAsyncCall()
        {
            MethodState method = CreateMethod();
            method.OnCallMethod2Async = async (context, m, objectId, inputs, outputs, ct) =>
            {
                await Task.Yield();
                outputs.Add(Variant.From(true));
                return ServiceResult.Good;
            };
            var errors = new List<ServiceResult>();
            var outputs = new List<Variant>();

            ServiceResult result = method.Call(
                new SystemContext(NUnitTelemetryContext.Create()),
                new NodeId(2000),
                default,
                errors,
                outputs);

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(outputs, Is.EqualTo(new[] { Variant.From(true) }));
        }

        [Test]
        public void ClearingEverySlotClearsOnCall()
        {
            MethodState method = CreateMethod();
            GenericMethodCalledEventHandler2 handler = (context, m, objectId, inputs, outputs) =>
                ServiceResult.Good;
            method.OnCallMethod2 = handler;

            Assert.That(method.OnCallMethod2, Is.SameAs(handler));
            Assert.That(method.OnCall, Is.Not.Null);

            method.OnCallMethod2 = null;

            Assert.That(method.OnCall, Is.Null);
            Assert.That(method.OnCallMethod2, Is.Null);
        }

        [Test]
        public void AssigningOnCallDiscardsTheSlots()
        {
            MethodState method = CreateMethod();
            method.OnCallMethod2 = (context, m, objectId, inputs, outputs) => ServiceResult.Good;

            method.OnCall = (context, call) => new ValueTask<ServiceResult>(ServiceResult.Good);

            Assert.That(method.OnCallMethod2, Is.Null);
        }

        [Test]
        public async Task DeclaredOutputsAreSetByIndexAsync()
        {
            MethodState method = CreateMethod();
            method.OutputArguments = new PropertyState<ArrayOf<Argument>>.Implementation<StructureBuilder<Argument>>(method)
            {
                Value =
                [
                    new Argument { Name = "Result", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar }
                ]
            };
            method.OnCallMethod = (context, m, inputs, outputs) =>
            {
                outputs[0] = Variant.From(11);
                return ServiceResult.Good;
            };

            (ServiceResult result, List<Variant> outputs) =
                await CallAsync(method, new NodeId(2000)).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True, result.ToString());
            Assert.That(outputs, Is.EqualTo(new[] { Variant.From(11) }));
        }

        [Test]
        public async Task BadResultIsReturnedWithoutOutputsAsync()
        {
            MethodState method = CreateMethod();
            method.OnCallMethod2 = (context, m, objectId, inputs, outputs) =>
            {
                outputs.Add(Variant.From(1));
                return StatusCodes.BadInvalidState;
            };

            (ServiceResult result, List<Variant> outputs) =
                await CallAsync(method, new NodeId(2000)).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo((StatusCode)StatusCodes.BadInvalidState));
            Assert.That(outputs, Is.Empty);
        }

        [Test]
        public void EverySlotReturnsTheAssignedHandler()
        {
            MethodState method = CreateMethod();
            GenericMethodCalledEventHandler call = (context, m, inputs, outputs) => ServiceResult.Good;
            GenericMethodCalledEventHandler2Async call2Async = (context, m, objectId, inputs, outputs, ct) =>
                new ValueTask<ServiceResult>(ServiceResult.Good);
            MethodCalledWithResultEventHandlerAsync withResult = (context, m, objectId, inputs, ct) =>
                new ValueTask<MethodInvocationResult>(new MethodInvocationResult(ServiceResult.Good));

            method.OnCallMethod = call;
            method.OnCallMethod2Async = call2Async;
            method.OnCallMethodWithResultAsync = withResult;

            Assert.Multiple(() =>
            {
                Assert.That(method.OnCallMethod, Is.SameAs(call));
                Assert.That(method.OnCallMethod2Async, Is.SameAs(call2Async));
                Assert.That(method.OnCallMethodWithResultAsync, Is.SameAs(withResult));
            });
        }

        [Test]
        public void NullMethodThrows()
        {
            MethodState method = null!;

            Assert.Throws<System.ArgumentNullException>(() => _ = method.OnCallMethod);
            Assert.Throws<System.ArgumentNullException>(() => method.OnCallMethod = null);
        }

        private static MethodState CreateMethod()
        {
            return new MethodState(null)
            {
                NodeId = new NodeId(1000),
                BrowseName = new QualifiedName("Method"),
                Executable = true,
                UserExecutable = true
            };
        }

        private static async Task<(ServiceResult, List<Variant>)> CallAsync(
            MethodState method,
            NodeId objectId,
            params Variant[] inputs)
        {
            var errors = new List<ServiceResult>();
            var outputs = new List<Variant>();
            ServiceResult result = await method.CallAsync(
                new SystemContext(NUnitTelemetryContext.Create()),
                objectId,
                inputs,
                errors,
                outputs).ConfigureAwait(false);
            return (result, outputs);
        }
    }
}
