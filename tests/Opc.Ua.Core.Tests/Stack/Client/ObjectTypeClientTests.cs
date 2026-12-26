// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Core.Tests.Stack.Client
{
    [TestFixture]
    [Category("Client")]
    [Parallelizable]
    public sealed class ObjectTypeClientTests
    {
        [Test]
        public void ConstructorValidatesRequiredArguments()
        {
            Mock<ISessionClient> session = CreateSession();
            NodeId objectId = new(1000);

            Assert.That(
                () => _ = new TestObjectTypeClient(null!, objectId, NUnitTelemetryContext.Create()),
                Throws.ArgumentNullException);
            Assert.That(
                () => _ = new TestObjectTypeClient(session.Object, objectId, null!),
                Throws.ArgumentNullException);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public async Task CallWithStatusPreservesStatusAndOutputsWithoutRetry(int scenario)
        {
            StatusCode status = scenario switch
            {
                0 => StatusCodes.Good,
                1 => StatusCodes.GoodClamped,
                _ => StatusCodes.Uncertain
            };
            Mock<ISessionClient> session = CreateSession();
            ArrayOf<Variant> expected = [new Variant(17)];
            session.Setup(s => s.CallAsync(
                    null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<CallResponse>(CreateCallResponse(status, expected)));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            (StatusCode callStatus, ArrayOf<Variant> outputs) = await client
                .CallWithStatusAsync(new NodeId(2000), CancellationToken.None).ConfigureAwait(false);

            Assert.That(callStatus, Is.EqualTo(status));
            Assert.That(outputs, Is.EqualTo(expected));
            session.Verify(s => s.CallAsync(
                null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()), Times.Once());
            session.Verify(s => s.TranslateBrowsePathsToNodeIdsAsync(
                null, It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()), Times.Never());
        }

        [Test]
        public async Task CallWithStatusThrowsBadBeforeReturningMalformedOutputsWithoutRetry()
        {
            Mock<ISessionClient> session = CreateSession();
            session.Setup(s => s.CallAsync(
                    null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<CallResponse>(
                    CreateCallResponse(StatusCodes.BadUserAccessDenied, [new Variant("not an integer")])));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await client.CallWithStatusAsync(new NodeId(2000), CancellationToken.None).ConfigureAwait(false));

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            session.Verify(s => s.CallAsync(
                null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()), Times.Once());
            session.Verify(s => s.TranslateBrowsePathsToNodeIdsAsync(
                null, It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()), Times.Never());
        }

        [Test]
        public async Task CallWithStatusDoesNotRetryTransportFailure()
        {
            Mock<ISessionClient> session = CreateSession();
            var failure = new ServiceResultException(StatusCodes.BadConnectionClosed);
            session.Setup(s => s.CallAsync(
                    null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()))
                .Throws(failure);
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            ServiceResultException error = await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await client.CallWithStatusAsync(new NodeId(2000), CancellationToken.None).ConfigureAwait(false));

            Assert.That(error, Is.SameAs(failure));
            session.Verify(s => s.CallAsync(
                null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()), Times.Once());
            session.Verify(s => s.TranslateBrowsePathsToNodeIdsAsync(
                null, It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()), Times.Never());
        }

        [Test]
        public async Task CallWithStatusFallsBackAndCachesOnlyBadMethodInvalid()
        {
            Mock<ISessionClient> session = CreateSession();
            session.SetupSequence(s => s.CallAsync(
                    null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<CallResponse>(CreateCallResponse(StatusCodes.BadMethodInvalid, [])))
                .Returns(new ValueTask<CallResponse>(CreateCallResponse(StatusCodes.Uncertain, [new Variant(7)])))
                .Returns(new ValueTask<CallResponse>(CreateCallResponse(StatusCodes.Good, [new Variant(8)])));
            session.Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                    null, It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(CreateTranslateResponse(new NodeId(3000))));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            var first = await client.CallWithStatusAsync(new NodeId(2000), CancellationToken.None).ConfigureAwait(false);
            var second = await client.CallWithStatusAsync(new NodeId(2000), CancellationToken.None).ConfigureAwait(false);
            ArrayOf<Variant> expectedFirst = [new Variant(7)];
            ArrayOf<Variant> expectedSecond = [new Variant(8)];

            Assert.That(first.CallStatus, Is.EqualTo(StatusCodes.Uncertain));
            Assert.That(first.OutputArguments, Is.EqualTo(expectedFirst));
            Assert.That(second.CallStatus, Is.EqualTo(StatusCodes.Good));
            Assert.That(second.OutputArguments, Is.EqualTo(expectedSecond));
            session.Verify(s => s.CallAsync(
                null, It.Is<ArrayOf<CallMethodRequest>>(r => r[0].MethodId == new NodeId(2000)),
                It.IsAny<CancellationToken>()), Times.Once());
            session.Verify(s => s.CallAsync(
                null, It.Is<ArrayOf<CallMethodRequest>>(r => r[0].MethodId == new NodeId(3000)),
                It.IsAny<CancellationToken>()), Times.Exactly(2));
            session.Verify(s => s.TranslateBrowsePathsToNodeIdsAsync(
                null, It.IsAny<ArrayOf<BrowsePath>>(), It.IsAny<CancellationToken>()), Times.Once());
        }

        /// <summary>
        /// A typed method forwards both input arguments in order rather than nesting them in another array.
        /// </summary>
        [Test]
        public async Task TypedMethodCallPreservesArgumentCardinalityAsync()
        {
            Mock<ISessionClient> session = CreateSession();
            session.Setup(s => s.CallAsync(null, It.IsAny<ArrayOf<CallMethodRequest>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CreateCallResponse(StatusCodes.Good, []));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());
            ArrayOf<Variant> arguments = [Variant.From(4), Variant.From("next")];
            await client.CallTypedAsync(arguments).ConfigureAwait(false);
            session.Verify(s => s.CallAsync(null,
                It.Is<ArrayOf<CallMethodRequest>>(r => r[0].InputArguments.Equals(arguments)),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task CallMethodAsyncReturnsOutputArguments()
        {
            Mock<ISessionClient> session = CreateSession();
            NodeId methodId = new(2000);
            var expected = new ArrayOf<Variant>(new[] { new Variant(42) });
            session.Setup(s => s.CallAsync(
                    null,
                    It.IsAny<ArrayOf<CallMethodRequest>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<CallResponse>(CreateCallResponse(StatusCodes.Good, expected)));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            ArrayOf<Variant> output = await client.CallAsync(methodId, CancellationToken.None, new Variant("input"))
                .ConfigureAwait(false);

            Assert.That(output, Is.EqualTo(expected));
            session.Verify(s => s.CallAsync(
                null,
                It.Is<ArrayOf<CallMethodRequest>>(requests =>
                    requests.Count == 1 &&
                    requests[0].ObjectId == client.ObjectId &&
                    requests[0].MethodId == methodId &&
                    requests[0].InputArguments.Count == 1),
                It.IsAny<CancellationToken>()), Times.Once());
        }

        [Test]
        public async Task CallMethodAsyncThrowsForBadResultStatus()
        {
            Mock<ISessionClient> session = CreateSession();
            session.Setup(s => s.CallAsync(
                    null,
                    It.IsAny<ArrayOf<CallMethodRequest>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<CallResponse>(CreateCallResponse(StatusCodes.BadUserAccessDenied, [])));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            ServiceResultException ex = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await client.CallAsync(new NodeId(2000), CancellationToken.None).ConfigureAwait(false));

            Assert.That(ex.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        [Test]
        public async Task CallMethodAsyncFallsBackToResolvedInstanceMethodAndCachesIt()
        {
            Mock<ISessionClient> session = CreateSession();
            NodeId typeMethodId = new(2000);
            NodeId instanceMethodId = new(3000);
            var expected = new ArrayOf<Variant>(new[] { new Variant("ok") });
            var callMethodIds = new List<NodeId>();
            session.Setup(s => s.CallAsync(
                    null,
                    It.IsAny<ArrayOf<CallMethodRequest>>(),
                    It.IsAny<CancellationToken>()))
                .Returns<RequestHeader, ArrayOf<CallMethodRequest>, CancellationToken>(
                    (_, requests, _) =>
                    {
                        NodeId methodId = requests[0].MethodId;
                        callMethodIds.Add(methodId);
                        if (methodId == typeMethodId)
                        {
                            return new ValueTask<CallResponse>(
                                CreateCallResponse(StatusCodes.BadMethodInvalid, []));
                        }
                        if (methodId == instanceMethodId)
                        {
                            return new ValueTask<CallResponse>(
                                CreateCallResponse(StatusCodes.Good, expected));
                        }
                        throw new InvalidOperationException($"Unexpected method id {methodId}.");
                    });
            session.Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                    null,
                    It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(
                    CreateTranslateResponse(instanceMethodId)));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            ArrayOf<Variant> first = await client
                .CallWithFallbackAsync(typeMethodId, "urn:test", "Method", CancellationToken.None)
                .ConfigureAwait(false);
            ArrayOf<Variant> second = await client
                .CallWithFallbackAsync(typeMethodId, "urn:test", "Method", CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(first, Is.EqualTo(expected));
            Assert.That(second, Is.EqualTo(expected));
            Assert.That(
                callMethodIds,
                Is.EqualTo(new[] { typeMethodId, instanceMethodId, instanceMethodId }));
            session.Verify(s => s.TranslateBrowsePathsToNodeIdsAsync(
                null,
                It.IsAny<ArrayOf<BrowsePath>>(),
                It.IsAny<CancellationToken>()), Times.Once());
        }

        [Test]
        public async Task ResolveChildNodeIdAsyncReturnsNullWhenNamespaceOrTargetMissing()
        {
            Mock<ISessionClient> session = CreateSession();
            session.Setup(s => s.TranslateBrowsePathsToNodeIdsAsync(
                    null,
                    It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(
                    new TranslateBrowsePathsToNodeIdsResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = new ArrayOf<BrowsePathResult>(new[]
                        {
                            new BrowsePathResult { StatusCode = StatusCodes.BadNotFound }
                        }),
                        DiagnosticInfos = []
                    }));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            NodeId unknownNamespace = await client.ResolveAsync("urn:missing", "Child", CancellationToken.None)
                .ConfigureAwait(false);
            NodeId missingTarget = await client.ResolveAsync("urn:test", "Child", CancellationToken.None)
                .ConfigureAwait(false);

            Assert.That(unknownNamespace.IsNull, Is.True);
            Assert.That(missingTarget.IsNull, Is.True);
        }

        /// <summary>
        /// A denied child must not be misreported as an unselected optional feature.
        /// </summary>
        [Test]
        public async Task ResolveChildPropagatesAccessDenied()
        {
            Mock<ISessionClient> session = CreateSession();
            session.Setup(value => value.TranslateBrowsePathsToNodeIdsAsync(
                    null,
                    It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(
                    new TranslateBrowsePathsToNodeIdsResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = [new BrowsePathResult { StatusCode = StatusCodes.BadUserAccessDenied }],
                        DiagnosticInfos = []
                    }));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            ServiceResultException error = (await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await client.ResolveAsync("urn:test", "Child", CancellationToken.None).ConfigureAwait(false)))!;

            Assert.That(error.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
        }

        /// <summary>
        /// A truncated service response is an error rather than evidence of absent optional nodes.
        /// </summary>
        [Test]
        public async Task ResolveChildRejectsMissingOperationResults()
        {
            Mock<ISessionClient> session = CreateSession();
            session.Setup(value => value.TranslateBrowsePathsToNodeIdsAsync(
                    null,
                    It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(
                    new TranslateBrowsePathsToNodeIdsResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = [],
                        DiagnosticInfos = []
                    }));
            var client = new TestObjectTypeClient(session.Object, new NodeId(1000), NUnitTelemetryContext.Create());

            await Assert.ThrowsAsync<ServiceResultException>(async () =>
                await client.ResolveAsync("urn:test", "Child", CancellationToken.None).ConfigureAwait(false));
        }

        private static Mock<ISessionClient> CreateSession()
        {
            var context = ServiceMessageContext.Create(NUnitTelemetryContext.Create());
            context.NamespaceUris.Append("urn:test");
            var session = new Mock<ISessionClient>(MockBehavior.Strict);
            session.SetupGet(s => s.MessageContext).Returns(context);
            return session;
        }

        private static CallResponse CreateCallResponse(StatusCode statusCode, ArrayOf<Variant> outputArguments)
        {
            return new CallResponse
            {
                ResponseHeader = new ResponseHeader(),
                Results = new ArrayOf<CallMethodResult>(new[]
                {
                    new CallMethodResult
                    {
                        StatusCode = statusCode,
                        OutputArguments = outputArguments
                    }
                }),
                DiagnosticInfos = []
            };
        }

        private static TranslateBrowsePathsToNodeIdsResponse CreateTranslateResponse(NodeId targetId)
        {
            return new TranslateBrowsePathsToNodeIdsResponse
            {
                ResponseHeader = new ResponseHeader(),
                Results = new ArrayOf<BrowsePathResult>(new[]
                {
                    new BrowsePathResult
                    {
                        StatusCode = StatusCodes.Good,
                        Targets = new ArrayOf<BrowsePathTarget>(new[]
                        {
                            new BrowsePathTarget { TargetId = new ExpandedNodeId(targetId) }
                        })
                    }
                }),
                DiagnosticInfos = []
            };
        }

        private sealed class TestObjectTypeClient : ObjectTypeClient
        {
            public TestObjectTypeClient(
                ISessionClient session,
                NodeId objectId,
                ITelemetryContext telemetry)
                : base(session, objectId, telemetry)
            {
            }

            public ValueTask<ArrayOf<Variant>> CallAsync(
                NodeId methodId,
                CancellationToken ct,
                params Variant[] args)
            {
                return CallMethodAsync(methodId, ct, args);
            }

            /// <summary>
            /// Invokes the test method through the typed output guard with the supplied input arguments.
            /// </summary>
            public async ValueTask<ArrayOf<Variant>> CallTypedAsync(ArrayOf<Variant> args)
            {
                CallResponse response = await CallMethodForProjectionAsync(
                    EnsureTypedOutputsSupported(), new NodeId(2000), "urn:test", "Method",
                    CancellationToken.None, args).ConfigureAwait(false);
                return response.Results[0].OutputArguments;
            }

            public ValueTask<(StatusCode CallStatus, ArrayOf<Variant> OutputArguments)> CallWithStatusAsync(
                NodeId methodId,
                CancellationToken ct)
            {
                return CallMethodWithStatusAsync(methodId, "urn:test", "Method", ct);
            }

            public ValueTask<ArrayOf<Variant>> CallWithFallbackAsync(
                NodeId methodId,
                string methodNamespaceUri,
                string methodBrowseName,
                CancellationToken ct)
            {
                return CallMethodAsync(methodId, methodNamespaceUri, methodBrowseName, ct);
            }

            public ValueTask<NodeId> ResolveAsync(
                string namespaceUri,
                string browseName,
                CancellationToken ct)
            {
                return ResolveChildNodeIdAsync(namespaceUri, browseName, ct);
            }
        }
    }
}
