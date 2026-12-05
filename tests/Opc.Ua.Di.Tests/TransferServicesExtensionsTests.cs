// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Di.Server.Transfer;

namespace Opc.Ua.Di.Tests
{
    [TestFixture]
    [Category("DI")]
    [Category("Transfer")]
    public sealed class TransferServicesExtensionsTests
    {
        [Test]
        public void BindToTransferServiceRejectsInvalidArguments()
        {
            ITransferService service = Mock.Of<ITransferService>();
            BaseObjectState transferServices = CreateTransferServices().Object;

            Assert.That(
                () => TransferServicesExtensions.BindToTransferService(
                    null!,
                    new NodeId("Device", 2),
                    service),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("transferServices"));
            Assert.That(
                () => transferServices.BindToTransferService(NodeId.Null, service),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("elementId"));
            Assert.That(
                () => transferServices.BindToTransferService(new NodeId("Device", 2), null!),
                Throws.ArgumentNullException.With.Property("ParamName").EqualTo("service"));
        }

        [Test]
        public void BindToTransferServiceRequiresAllMethodChildren()
        {
            var transferServices = new BaseObjectState(null)
            {
                BrowseName = new QualifiedName("TransferServices", 2)
            };
            transferServices.AddChild(CreateMethod(
                transferServices,
                BrowseNames.TransferToDevice));

            Assert.That(
                () => transferServices.BindToTransferService(
                    new NodeId("Device", 2),
                    Mock.Of<ITransferService>()),
                Throws.InstanceOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadNodeIdUnknown));
        }

        [Test]
        public async Task BoundTransferMethodsRouteToServiceAsync()
        {
            NodeId elementId = new("Device", 2);
            var service = new Mock<ITransferService>(MockBehavior.Strict);
            service
                .Setup(s => s.TransferToDeviceAsync(
                    It.IsAny<ISystemContext>(),
                    elementId,
                    It.Is<ParameterSet>(set => set.ElementId == elementId),
                    default))
                .ReturnsAsync(11);
            service
                .Setup(s => s.TransferFromDeviceAsync(
                    It.IsAny<ISystemContext>(),
                    elementId,
                    default))
                .ReturnsAsync(12);
            (BaseObjectState Object, MethodState To, MethodState From, _) =
                CreateTransferServices();
            Object.BindToTransferService(elementId, service.Object);
            var toOutputs = new Variant[2];
            var fromOutputs = new Variant[2];
            var context = new SystemContext(telemetry: null!);

            ServiceResult toResult = await InvokeAsync(To, context, Object.NodeId, [], toOutputs)
                .ConfigureAwait(false);
            ServiceResult fromResult = await InvokeAsync(From, context, Object.NodeId, [], fromOutputs)
                .ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(ServiceResult.IsGood(toResult), Is.True);
                Assert.That(toOutputs[0].GetInt32(), Is.EqualTo(11));
                Assert.That(toOutputs[1].GetInt32(), Is.EqualTo((int)(uint)StatusCodes.Good));
                Assert.That(ServiceResult.IsGood(fromResult), Is.True);
                Assert.That(fromOutputs[0].GetInt32(), Is.EqualTo(12));
                Assert.That(fromOutputs[1].GetInt32(), Is.EqualTo((int)(uint)StatusCodes.Good));
            });
        }

        [Test]
        public async Task BoundFetchValidatesAndRoutesArgumentsAsync()
        {
            var service = new Mock<ITransferService>(MockBehavior.Strict);
            service
                .SetupSequence(s => s.FetchAsync(
                    It.IsAny<ISystemContext>(),
                    7,
                    3,
                    25,
                    true,
                    default))
                .ReturnsAsync(new FetchResult(3, true, [], StatusCodes.Good))
                .ReturnsAsync(new FetchResult(3, true, [], StatusCodes.BadInternalError));
            (BaseObjectState Object, _, _, MethodState Fetch) = CreateTransferServices();
            Object.BindToTransferService(new NodeId("Device", 2), service.Object);
            var context = new SystemContext(telemetry: null!);
            ArrayOf<Variant> inputs =
            [
                new Variant(7),
                new Variant(3),
                new Variant(25),
                new Variant(true)
            ];
            var outputs = new Variant[1];

            ServiceResult missing = await InvokeAsync(
                Fetch,
                context,
                Object.NodeId,
                [new Variant(7)],
                new Variant[1]).ConfigureAwait(false);
            ServiceResult success = await InvokeAsync(
                Fetch,
                context,
                Object.NodeId,
                inputs,
                outputs).ConfigureAwait(false);
            ServiceResult failure = await InvokeAsync(
                Fetch,
                context,
                Object.NodeId,
                inputs,
                new Variant[1]).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(missing.StatusCode, Is.EqualTo(StatusCodes.BadArgumentsMissing));
                Assert.That(ServiceResult.IsGood(success), Is.True);
                Assert.That(outputs, Has.Length.EqualTo(1));
                Assert.That(outputs[0].IsNull, Is.True);
                Assert.That(failure.StatusCode, Is.EqualTo(StatusCodes.BadInternalError));
            });
        }

        /// <summary>
        /// Runs the bound handler directly. The test methods declare no output
        /// arguments, so the caller sizes the output slots the handler fills.
        /// </summary>
        private static ValueTask<ServiceResult> InvokeAsync(
            MethodState method,
            ISystemContext context,
            NodeId objectId,
            ArrayOf<Variant> inputs,
            Variant[] outputs)
        {
            return method.OnCall!(
                new NodeCallbackContext(context),
                new MethodCall(method, objectId, inputs, outputs));
        }

        private static (
            BaseObjectState Object,
            MethodState To,
            MethodState From,
            MethodState Fetch) CreateTransferServices()
        {
            var transferServices = new BaseObjectState(null)
            {
                NodeId = new NodeId("TransferServices", 2),
                BrowseName = new QualifiedName("TransferServices", 2)
            };
            MethodState transferTo = CreateMethod(
                transferServices,
                BrowseNames.TransferToDevice);
            MethodState transferFrom = CreateMethod(
                transferServices,
                BrowseNames.TransferFromDevice);
            MethodState fetch = CreateMethod(
                transferServices,
                BrowseNames.FetchTransferResultData);
            transferServices.AddChild(transferTo);
            transferServices.AddChild(transferFrom);
            transferServices.AddChild(fetch);
            return (transferServices, transferTo, transferFrom, fetch);
        }

        private static MethodState CreateMethod(BaseObjectState parent, string browseName)
        {
            return new MethodState(parent)
            {
                NodeId = new NodeId(browseName, 2),
                BrowseName = new QualifiedName(browseName, 2)
            };
        }
    }
}
