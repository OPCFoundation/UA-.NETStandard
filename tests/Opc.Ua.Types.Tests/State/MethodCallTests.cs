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
    /// Tests the one method binding (<see cref="MethodState.OnCall"/>) and <see cref="MethodCall"/>.
    /// </summary>
    [TestFixture]
    [Category("NodeState")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public sealed class MethodCallTests
    {
        [Test]
        public async Task HandlerAssignsPreSizedOutputsByIndexAsync()
        {
            MethodState method = CreateMethod(outputs: 2);
            int outputCount = -1;
            method.OnCall = (_, call) =>
            {
                outputCount = call.OutputArguments.Length;
                Assert.That(call.InputArguments[0].TryGetValue(out int input), Is.True);
                call.OutputArguments[0] = new Variant(input + 1);
                call.OutputArguments[1] = new Variant(input + 2);
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            };
            var outputs = new List<Variant>();

            ServiceResult result = await method.CallAsync(
                CreateContext(), new NodeId(7u), [new Variant(10)], [], outputs).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(outputCount, Is.EqualTo(2));
            Assert.That(outputs, Has.Count.EqualTo(2));
            Assert.That(outputs[0].TryGetValue(out int first) && first == 11, Is.True);
            Assert.That(outputs[1].TryGetValue(out int second) && second == 12, Is.True);
        }

        [Test]
        public async Task UnassignedOutputsKeepTheirDeclaredDefaultsAsync()
        {
            MethodState method = CreateMethod(outputs: 1);
            method.OnCall = (_, _) => new ValueTask<ServiceResult>(ServiceResult.Good);
            var outputs = new List<Variant>();

            ServiceResult result = await method.CallAsync(
                CreateContext(), NodeId.Null, [new Variant(1)], [], outputs).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(outputs, Has.Count.EqualTo(1));
            Assert.That(outputs[0].TryGetValue(out int value) && value == 0, Is.True);
        }

        [Test]
        public async Task BadResultReturnsNoOutputsAsync()
        {
            MethodState method = CreateMethod(outputs: 1);
            method.OnCall = (_, call) =>
            {
                call.OutputArguments[0] = new Variant(5);
                return new ValueTask<ServiceResult>(Ua.StatusCodes.BadInvalidState);
            };
            var outputs = new List<Variant>();

            ServiceResult result = await method.CallAsync(
                CreateContext(), NodeId.Null, [new Variant(1)], [], outputs).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(Ua.StatusCodes.BadInvalidState));
            Assert.That(outputs, Is.Empty);
        }

        [Test]
        public async Task HandlerExceptionBecomesTheCallResultAsync()
        {
            MethodState method = CreateMethod(outputs: 0);
            method.OnCall = (_, _) => throw new ServiceResultException(Ua.StatusCodes.BadDeviceFailure);

            ServiceResult result = await method.CallAsync(
                CreateContext(), NodeId.Null, [new Variant(1)], [], []).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(Ua.StatusCodes.BadDeviceFailure));
        }

        [Test]
        public async Task InputArgumentResultsReplaceTheValidationResultsAsync()
        {
            MethodState method = CreateMethod(outputs: 0);
            method.OnCall = (_, call) =>
            {
                call.SetInputArgumentResult(0, new ServiceResult(StatusCodes.BadOutOfRange));
                return new ValueTask<ServiceResult>(StatusCodes.BadInvalidArgument);
            };
            var errors = new List<ServiceResult>();

            ServiceResult result = await method.CallAsync(
                CreateContext(), NodeId.Null, [new Variant(1)], errors, []).ConfigureAwait(false);

            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadInvalidArgument));
            Assert.That(errors, Has.Count.EqualTo(1));
            Assert.That(errors[0].StatusCode, Is.EqualTo(StatusCodes.BadOutOfRange));
        }

        [Test]
        public async Task SynchronousHandlerAdapterRunsInlineAsync()
        {
            MethodState method = CreateMethod(outputs: 1);
            NodeCallbackContext seen = default;
            method.OnCall = MethodCall.FromSync((context, call) =>
            {
                seen = context;
                call.OutputArguments[0] = new Variant(42);
                return ServiceResult.Good;
            });
            SystemContext systemContext = CreateContext();
            var outputs = new List<Variant>();

            ValueTask<ServiceResult> pending = method.CallAsync(
                systemContext, NodeId.Null, [new Variant(1)], [], outputs);

            Assert.That(pending.IsCompletedSuccessfully, Is.True);
            ServiceResult result = await pending.ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(seen.SystemContext, Is.SameAs(systemContext));
            Assert.That(outputs[0].TryGetValue(out int value) && value == 42, Is.True);
            Assert.Throws<ArgumentNullException>(() => MethodCall.FromSync(null!));
        }

        [Test]
        public void CompleteCopiesOutputsAndInputResultsOfAGoodResult()
        {
            var call = new MethodCall(new MethodState(null), NodeId.Null, [new Variant(1)], new Variant[1]);

            ServiceResult result = call.Complete(new MethodInvocationResult(
                Ua.StatusCodes.UncertainNoCommunicationLastUsableValue,
                [new Variant(3)],
                [new ServiceResult(Ua.StatusCodes.GoodClamped)]));

            Assert.That(result.StatusCode, Is.EqualTo(Ua.StatusCodes.UncertainNoCommunicationLastUsableValue));
            Assert.That(call.OutputArguments[0].TryGetValue(out int value) && value == 3, Is.True);
            Assert.That(call.InputArgumentResults, Is.Not.Null);
            Assert.That(call.InputArgumentResults![0].StatusCode, Is.EqualTo(Ua.StatusCodes.GoodClamped));
        }

        [Test]
        public void CompleteOfABadResultKeepsTheOutputs()
        {
            var call = new MethodCall(new MethodState(null), NodeId.Null, [], [new Variant(9)]);

            ServiceResult result = call.Complete(new MethodInvocationResult(Ua.StatusCodes.BadInvalidState));

            Assert.That(result.StatusCode, Is.EqualTo(Ua.StatusCodes.BadInvalidState));
            Assert.That(call.OutputArguments[0].TryGetValue(out int value) && value == 9, Is.True);
            Assert.That(call.InputArgumentResults, Is.Null);
        }

        [Test]
        public void CompleteRejectsMalformedResults()
        {
            var call = new MethodCall(new MethodState(null), NodeId.Null, [new Variant(1)], new Variant[1]);

            Assert.That(call.Complete(null!).StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(call.Complete(new MethodInvocationResult(ServiceResult.Good, [])).StatusCode,
                Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(call.Complete(new MethodInvocationResult(
                ServiceResult.Good,
                [new Variant(1)],
                [ServiceResult.Good, ServiceResult.Good])).StatusCode,
                Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(call.InputArgumentResults, Is.Null);
        }

        [Test]
        public void SetInputArgumentResultValidatesTheIndexAndDefaultsToGood()
        {
            var call = new MethodCall(
                new MethodState(null), NodeId.Null, [new Variant(1), new Variant(2)], []);

            Assert.Throws<ArgumentOutOfRangeException>(() => call.SetInputArgumentResult(2, ServiceResult.Good));
            Assert.Throws<ArgumentOutOfRangeException>(() => call.SetInputArgumentResult(-1, ServiceResult.Good));
            call.SetInputArgumentResult(1, null!);

            Assert.That(call.InputArgumentResults, Has.Length.EqualTo(2));
            Assert.That(call.InputArgumentResults![0], Is.SameAs(ServiceResult.Good));
            Assert.That(call.InputArgumentResults[1], Is.SameAs(ServiceResult.Good));
            Assert.Throws<ArgumentNullException>(() => _ = new MethodCall(null!, NodeId.Null, [], []));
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

        [Test]
        public async Task MethodWithoutDeclaredOutputsReturnsUndeclaredOutputsAsync()
        {
            MethodState method = CreateMethod(outputs: 0);
            method.OutputArguments = null;
            method.OnCall = (_, call) =>
            {
                call.SetUndeclaredOutputArguments([new Variant(1), new Variant("two")]);
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            };
            var outputs = new List<Variant>();

            ServiceResult result = await method.CallAsync(
                CreateContext(), NodeId.Null, [new Variant(1)], [], outputs).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(outputs, Has.Count.EqualTo(2));
            Assert.That(outputs[1].TryGetValue(out string? second) && second == "two", Is.True);
        }

        [Test]
        public void UndeclaredOutputsAreRejectedWhenTheMethodDeclaresOutputs()
        {
            MethodState method = CreateMethod(outputs: 1);
            var call = new MethodCall(method, NodeId.Null, [new Variant(1)], new Variant[1]);

            Assert.Throws<InvalidOperationException>(
                () => call.SetUndeclaredOutputArguments([new Variant(1), new Variant(2)]));
            Assert.Throws<ArgumentNullException>(() => call.SetUndeclaredOutputArguments(null!));
        }

        [Test]
        public void DefaultBindingIsReplaceableAndApplicationBindingIsNot()
        {
            MethodState method = CreateMethod(outputs: 0);
            Assert.That(method.CanBindDefaultOnCall, Is.True);
            Assert.That(method.HasDefaultOnCall, Is.False);

            method.OnCall = (_, _) => new ValueTask<ServiceResult>(ServiceResult.Good);
            Assert.That(method.CanBindDefaultOnCall, Is.False);

            method.MarkOnCallAsDefault();
            MethodCallHandler? marked = method.OnCall;
            Assert.That(method.HasDefaultOnCall, Is.True);
            Assert.That(method.CanBindDefaultOnCall, Is.True);

            method.MarkOnCallAsDefault();
            Assert.That(method.OnCall, Is.SameAs(marked), "Marking twice does not wrap again.");

            method.OnCall = (_, _) => new ValueTask<ServiceResult>(StatusCodes.BadNotSupported);
            Assert.That(method.HasDefaultOnCall, Is.False);
        }

        [Test]
        public async Task DefaultBindingStillInvokesTheHandlerAsync()
        {
            MethodState method = CreateMethod(outputs: 1);
            method.OnCall = (_, call) =>
            {
                call.OutputArguments[0] = new Variant(42);
                return new ValueTask<ServiceResult>(ServiceResult.Good);
            };
            method.MarkOnCallAsDefault();
            var outputs = new List<Variant>();

            ServiceResult result = await method.CallAsync(
                CreateContext(), NodeId.Null, [new Variant(1)], [], outputs).ConfigureAwait(false);

            Assert.That(ServiceResult.IsGood(result), Is.True);
            Assert.That(outputs[0].TryGetValue(out int value) && value == 42, Is.True);
        }

        private static MethodState CreateMethod(int outputs)
        {
            var method = new MethodState(null);
            method.InputArguments = PropertyState<ArrayOf<Argument>>.With<StructureBuilder<Argument>>(method);
            method.InputArguments.Value =
            [
                new Argument { Name = "Input", DataType = DataTypeIds.Int32, ValueRank = ValueRanks.Scalar }
            ];
            method.OutputArguments = PropertyState<ArrayOf<Argument>>.With<StructureBuilder<Argument>>(method);
            var declared = new Argument[outputs];
            for (int ii = 0; ii < outputs; ii++)
            {
                declared[ii] = new Argument
                {
                    Name = "Output" + ii,
                    DataType = DataTypeIds.Int32,
                    ValueRank = ValueRanks.Scalar
                };
            }
            method.OutputArguments.Value = declared.ToArrayOf();
            return method;
        }
    }
}
