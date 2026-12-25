// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using Opc.Ua.Tests;

namespace Opc.Ua.Client.Tests
{
    /// <summary>
    /// Tests for <see cref="Browser"/> continuation point handling.
    /// Verifies that null and empty ContinuationPoints are not treated
    /// as valid continuation points per OPC 10000-4 Section 7.9.
    /// </summary>
    [TestFixture]
    [Category("Client")]
    [Category("Browser")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class BrowserTests
    {
        /// <summary>
        /// A failed BrowseNext delivery does not release a continuation point the server has already consumed.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task DeliveryFailureAfterBrowseNextDoesNotReleaseTheConsumedPointAgainAsync(bool useIterator)
        {
            await using SessionMock session = SessionMock.Create();
            ByteString point = ByteString.From(1, 2, 3);
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BrowseResponse
                {
                    Results = [new BrowseResult { ContinuationPoint = point }]
                });
            var error = new ComplexTypeDeliveryException(new BrowseNextResponse
            {
                Results = [new BrowseResult { ContinuationPoint = point }]
            }, ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError))
            {
                CleanupResult = ServiceResult.Good
            };
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseNextRequest>(), It.IsAny<CancellationToken>()))
                .Throws(error);
            var browser = new Browser(session);
            await Assert.ThrowsAsync<ComplexTypeDeliveryException>(async () =>
            {
                if (useIterator)
                {
                    await foreach (ReferenceDescription reference in session.EnumerateReferencesAsync(
                        ObjectIds.ObjectsFolder, ReferenceTypeIds.References).ConfigureAwait(false))
                    {
                        Assert.Fail($"Unexpected reference: {reference.BrowseName}");
                    }
                    return;
                }
                await foreach (BrowseResult page in browser.BrowseStreamAsync(null, null,
                    [new BrowseDescription { NodeId = ObjectIds.ObjectsFolder }]).ConfigureAwait(false))
                {
                    Assert.That(page.ContinuationPoint, Is.EqualTo(point));
                }
            }).ConfigureAwait(false);
            session.Channel.Verify(c => c.SendRequestAsync(It.IsAny<BrowseNextRequest>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// When BrowseNext returns too few results, cleanup releases only the points without a matching result.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task TruncatedBrowseNextReleasesOnlyUnansweredPointsAsync(bool stream)
        {
            await using SessionMock session = SessionMock.Create();
            ByteString first = ByteString.From(1);
            ByteString second = ByteString.From(2);
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new BrowseResponse
                {
                    Results = [new BrowseResult { ContinuationPoint = first },
                        new BrowseResult { ContinuationPoint = second }]
                });
            var failure = new ComplexTypeDeliveryException(
                new BrowseNextResponse { Results = [new BrowseResult { ContinuationPoint = first }] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadDecodingError));
            session.Channel.Setup(c => c.SendRequestAsync(
                It.Is<BrowseNextRequest>(r => !r.ReleaseContinuationPoints), It.IsAny<CancellationToken>()))
                .Throws(failure);
            var released = new List<ByteString>();
            session.Channel.Setup(c => c.SendRequestAsync(
                It.Is<BrowseNextRequest>(r => r.ReleaseContinuationPoints), It.IsAny<CancellationToken>()))
                .Returns<IServiceRequest, CancellationToken>((request, _) =>
                {
                    foreach (ByteString point in ((BrowseNextRequest)request).ContinuationPoints)
                    {
                        released.Add(point);
                    }
                    return new ValueTask<IServiceResponse>(new BrowseNextResponse());
                });
            var browser = new Browser(session);
            ComplexTypeDeliveryException? thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(async () =>
            {
                if (!stream)
                {
                    ArrayOf<NodeId> nodes = [ObjectIds.ObjectsFolder, ObjectIds.TypesFolder];
                    await browser.BrowseAsync(nodes, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                await foreach (BrowseResult page in browser.BrowseStreamAsync(
                    null, null, [new BrowseDescription(), new BrowseDescription()]).ConfigureAwait(false))
                {
                    Assert.That(page.ContinuationPoint.IsEmpty, Is.False);
                }
            }).ConfigureAwait(false);
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(released, Is.EqualTo(new[] { second }));
        }

        /// <summary>
        /// Streaming discovery must send the configured page bound rather than requesting an unbounded first page.
        /// </summary>
        [TestCase(0u)]
        [TestCase(64u)]
        public async Task BrowseStreamHonorsConfiguredReferenceLimitAsync(uint maximumReferences)
        {
            using SessionMock session = SessionMock.Create();
            session.Channel
                .Setup(channel => channel.SendRequestAsync(
                    It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results = [new BrowseResult { References = [CreateReferenceDescription("Bounded")] }],
                    DiagnosticInfos = []
                }));
            var browser = new Browser(session) { MaxReferencesReturned = maximumReferences };
            int pages = 0;

            await foreach (BrowseResult page in browser.BrowseStreamAsync(null, null,
                [new BrowseDescription { NodeId = ObjectIds.ObjectsFolder }]).ConfigureAwait(false))
            {
                Assert.That(page.References.Count, Is.EqualTo(1));
                pages++;
            }

            Assert.That(pages, Is.EqualTo(1));
            session.Channel.Verify(channel => channel.SendRequestAsync(
                It.Is<BrowseRequest>(request => request.RequestedMaxReferencesPerNode == maximumReferences),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        /// <summary>
        /// When the server returns a default (null) ContinuationPoint,
        /// BrowseNext must not be called.
        /// </summary>
        [Test]
        public async Task BrowseAsyncWithNullContinuationPointDoesNotCallBrowseNext()
        {
            using var session = SessionMock.Create();
            ReferenceDescription expectedRef = CreateReferenceDescription("Object1");

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = StatusCodes.Good,
                            ContinuationPoint = default,
                            References = [expectedRef]
                        }
                    ],
                    DiagnosticInfos = []
                }));

            var browser = new Browser(session) { ContinueUntilDone = true };

            // Act
            ArrayOf<ReferenceDescription> result = await browser.BrowseAsync(
                ObjectIds.ObjectsFolder).ConfigureAwait(false);

            // Assert
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0].BrowseName, Is.EqualTo(expectedRef.BrowseName));

            session.Channel.Verify(
                c => c.SendRequestAsync(
                    It.IsAny<BrowseNextRequest>(),
                    It.IsAny<CancellationToken>()),
                Times.Never,
                "BrowseNext must not be called when ContinuationPoint is null.");
        }

        /// <summary>
        /// When the server returns an empty (zero-length) ContinuationPoint,
        /// BrowseNext must not be called.
        /// </summary>
        [Test]
        public async Task BrowseAsyncWithEmptyContinuationPointDoesNotCallBrowseNext()
        {
            using var session = SessionMock.Create();
            ReferenceDescription expectedRef = CreateReferenceDescription("Object1");

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = StatusCodes.Good,
                            ContinuationPoint = ByteString.Empty,
                            References = [expectedRef]
                        }
                    ],
                    DiagnosticInfos = []
                }));

            var browser = new Browser(session) { ContinueUntilDone = true };

            // Act
            ArrayOf<ReferenceDescription> result = await browser.BrowseAsync(
                ObjectIds.ObjectsFolder).ConfigureAwait(false);

            // Assert
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0].BrowseName, Is.EqualTo(expectedRef.BrowseName));

            session.Channel.Verify(
                c => c.SendRequestAsync(
                    It.IsAny<BrowseNextRequest>(),
                    It.IsAny<CancellationToken>()),
                Times.Never,
                "BrowseNext must not be called when ContinuationPoint is empty.");
        }

        /// <summary>
        /// When the server returns a valid ContinuationPoint, BrowseNext
        /// must be called to retrieve the remaining references.
        /// </summary>
        [Test]
        public async Task BrowseAsyncWithValidContinuationPointCallsBrowseNext()
        {
            using var session = SessionMock.Create();
            ReferenceDescription firstRef = CreateReferenceDescription("Object1");
            ReferenceDescription secondRef = CreateReferenceDescription("Object2");

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = StatusCodes.Good,
                            ContinuationPoint = new ByteString(new byte[] { 0x01, 0x02 }),
                            References = [firstRef]
                        }
                    ],
                    DiagnosticInfos = []
                }));

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseNextRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseNextResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = StatusCodes.Good,
                            ContinuationPoint = default,
                            References = [secondRef]
                        }
                    ],
                    DiagnosticInfos = []
                }));

            var browser = new Browser(session) { ContinueUntilDone = true };

            // Act
            ArrayOf<ReferenceDescription> result = await browser.BrowseAsync(
                ObjectIds.ObjectsFolder).ConfigureAwait(false);

            // Assert
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].BrowseName, Is.EqualTo(firstRef.BrowseName));
            Assert.That(result[1].BrowseName, Is.EqualTo(secondRef.BrowseName));

            session.Channel.Verify(
                c => c.SendRequestAsync(
                    It.IsAny<BrowseNextRequest>(),
                    It.IsAny<CancellationToken>()),
                Times.Once,
                "BrowseNext must be called exactly once for a valid ContinuationPoint.");
        }

        /// <summary>
        /// BrowseStreamAsync yields each result as it arrives and does
        /// not call BrowseNext when ContinuationPoint is null/empty.
        /// </summary>
        [Test]
        public async Task BrowseStreamAsyncWithoutContinuationDoesNotCallBrowseNext()
        {
            using var session = SessionMock.Create();
            ReferenceDescription firstRef = CreateReferenceDescription("Object1");
            ReferenceDescription secondRef = CreateReferenceDescription("Object2");

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = StatusCodes.Good,
                            ContinuationPoint = default,
                            References = [firstRef]
                        },
                        new BrowseResult
                        {
                            StatusCode = StatusCodes.Good,
                            ContinuationPoint = ByteString.Empty,
                            References = [secondRef]
                        }
                    ],
                    DiagnosticInfos = []
                }));

            var browser = new Browser(session);
            ArrayOf<BrowseDescription> nodesToBrowse =
            [
                new BrowseDescription { NodeId = ObjectIds.ObjectsFolder },
                new BrowseDescription { NodeId = ObjectIds.RootFolder }
            ];

            // Act
            var results = new List<BrowseResult>();
            await foreach (BrowseResult result in browser.BrowseStreamAsync(
                null, null, nodesToBrowse, default).ConfigureAwait(false))
            {
                results.Add(result);
            }

            // Assert
            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(results[0].References[0].BrowseName, Is.EqualTo(firstRef.BrowseName));
            Assert.That(results[1].References[0].BrowseName, Is.EqualTo(secondRef.BrowseName));

            session.Channel.Verify(
                c => c.SendRequestAsync(
                    It.IsAny<BrowseNextRequest>(),
                    It.IsAny<CancellationToken>()),
                Times.Never,
                "BrowseNext must not be called when no ContinuationPoint is set.");
        }

        /// <summary>
        /// BrowseStreamAsync follows continuation points and yields the
        /// follow-up results.
        /// </summary>
        [Test]
        public async Task BrowseStreamAsyncFollowsContinuationPoints()
        {
            using var session = SessionMock.Create();
            ReferenceDescription firstRef = CreateReferenceDescription("Object1");
            ReferenceDescription secondRef = CreateReferenceDescription("Object2");

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = StatusCodes.Good,
                            ContinuationPoint = new ByteString(new byte[] { 0x01, 0x02 }),
                            References = [firstRef]
                        }
                    ],
                    DiagnosticInfos = []
                }));

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseNextRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseNextResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = StatusCodes.Good,
                            ContinuationPoint = default,
                            References = [secondRef]
                        }
                    ],
                    DiagnosticInfos = []
                }));

            var browser = new Browser(session);
            ArrayOf<BrowseDescription> nodesToBrowse =
            [
                new BrowseDescription { NodeId = ObjectIds.ObjectsFolder }
            ];

            // Act
            var results = new List<BrowseResult>();
            await foreach (BrowseResult result in browser.BrowseStreamAsync(
                null, null, nodesToBrowse, default).ConfigureAwait(false))
            {
                results.Add(result);
            }

            // Assert — first the initial page, then the follow-up.
            Assert.That(results, Has.Count.EqualTo(2));
            Assert.That(results[0].References[0].BrowseName, Is.EqualTo(firstRef.BrowseName));
            Assert.That(results[1].References[0].BrowseName, Is.EqualTo(secondRef.BrowseName));

            session.Channel.Verify(
                c => c.SendRequestAsync(
                    It.IsAny<BrowseNextRequest>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        /// <summary>
        /// BrowseStreamAsync throws ServiceResultException when the
        /// browser has no attached session.
        /// </summary>
        [Test]
        public void BrowseStreamAsyncThrowsWhenNotAttached()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var browser = new Browser(telemetry);
            ArrayOf<BrowseDescription> nodesToBrowse =
            [
                new BrowseDescription { NodeId = ObjectIds.ObjectsFolder }
            ];

            Assert.That(
                async () =>
                {
                    await foreach (BrowseResult _ in browser.BrowseStreamAsync(
                        null, null, nodesToBrowse, default).ConfigureAwait(false))
                    {
                    }
                },
                Throws.TypeOf<ServiceResultException>()
                    .With.Property("StatusCode")
                    .EqualTo(StatusCodes.BadServerNotConnected));
        }

        /// <summary>
        /// Cancellation is checked before sending requests, even for an empty
        /// node list and when the transport does not observe the token.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task ManagedBrowseRejectsPreCancelledTokenAsync(bool empty, bool useSessionExtension)
        {
            using SessionMock session = SessionMock.Create();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            ArrayOf<NodeId> nodes = empty ? [] : [ObjectIds.RootFolder];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results = empty ? [] : [new BrowseResult { StatusCode = StatusCodes.Good }],
                    DiagnosticInfos = []
                }));

            await Assert.ThatAsync(
                async () =>
                {
                    if (useSessionExtension)
                    {
                        await session.ManagedBrowseAsync(
                            null, null, nodes, 0, BrowseDirection.Forward,
                            ReferenceTypeIds.HierarchicalReferences, true, 0, cancellation.Token)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var browser = new Browser(session);
                        await browser.BrowseAsync(nodes, cancellation.Token).ConfigureAwait(false);
                    }
                },
                Throws.InstanceOf<OperationCanceledException>()
                    .With.Property(nameof(OperationCanceledException.CancellationToken))
                    .EqualTo(cancellation.Token)).ConfigureAwait(false);

            session.Channel.Verify(
                c => c.SendRequestAsync(It.IsAny<IServiceRequest>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        /// <summary>
        /// Request failures and cancellation must propagate rather than return
        /// an empty or partially populated successful result.
        /// </summary>
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task ManagedBrowsePropagatesRequestFailuresAsync(bool browseNext, bool cancel)
        {
            using SessionMock session = SessionMock.Create();
            using var cancellation = new CancellationTokenSource();
            var release = new TaskCompletionSource<IServiceResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Exception expected = cancel
                ? new OperationCanceledException(cancellation.Token)
                : new ServiceResultException(StatusCodes.BadSecureChannelClosed);

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<IServiceRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns((IServiceRequest request, CancellationToken ct) =>
                {
                    if (request is BrowseNextRequest { ReleaseContinuationPoints: true })
                    {
                        return new ValueTask<IServiceResponse>(release.Task);
                    }
                    Assert.That(ct, Is.EqualTo(cancellation.Token));
                    if (browseNext && request is BrowseRequest)
                    {
                        return new ValueTask<IServiceResponse>(new BrowseResponse
                        {
                            Results =
                            [
                                new BrowseResult
                                {
                                    StatusCode = StatusCodes.Good,
                                    References = [CreateReferenceDescription("FirstPage")],
                                    ContinuationPoint = new ByteString(new byte[] { 1 })
                                }
                            ],
                            DiagnosticInfos = []
                        });
                    }
                    if (cancel)
                    {
                        cancellation.Cancel();
                    }
                    throw expected;
                });

            try
            {
                // The caller must see the original cancellation even if the release never replies.
                Task browse = session.ManagedBrowseAsync(
                    null, null, [ObjectIds.RootFolder], 1, BrowseDirection.Forward,
                    ReferenceTypeIds.HierarchicalReferences, true, 0, cancellation.Token);
                await Assert.ThatAsync(
                    () => browse.WaitAsync(TimeSpan.FromSeconds(5)),
                    Throws.Exception.With.SameAs(expected)).ConfigureAwait(false);
            }
            finally
            {
                release.TrySetResult(new BrowseNextResponse { Results = [] });
            }

            session.Channel.Verify(
                c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()),
                Times.Once);
            session.Channel.Verify(
                c => c.SendRequestAsync(
                    It.Is<BrowseNextRequest>(r => !r.ReleaseContinuationPoints), cancellation.Token),
                browseNext ? Times.Once() : Times.Never());
            session.Channel.Verify(
                c => c.SendRequestAsync(
                    It.Is<BrowseNextRequest>(r => r.ReleaseContinuationPoints), CancellationToken.None),
                browseNext && cancel ? Times.Once() : Times.Never());
        }

        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, false, true)]
        [TestCase(false, false, false)]
        public async Task ManagedBrowsePreservesPageStatusAsync(bool firstUncertain, bool nextUncertain, bool nextBad)
        {
            StatusCode firstStatus = firstUncertain ? StatusCodes.UncertainNotAllNodesAvailable : StatusCodes.Good;
            StatusCode nextStatus = nextBad
                ? StatusCodes.BadNodeIdUnknown
                : nextUncertain ? StatusCodes.UncertainNotAllNodesAvailable : StatusCodes.Good;
            StatusCode expectedStatus = nextBad
                ? StatusCodes.BadNodeIdUnknown
                : firstUncertain || nextUncertain ? StatusCodes.UncertainNotAllNodesAvailable : StatusCodes.Good;
            using SessionMock session = SessionMock.Create();
            session.Channel
                .Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = firstStatus,
                            References = [CreateReferenceDescription("FirstPage")],
                            ContinuationPoint = ByteString.From([1])
                        }
                    ],
                    DiagnosticInfos = []
                }));
            session.Channel
                .Setup(c => c.SendRequestAsync(It.IsAny<BrowseNextRequest>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseNextResponse
                {
                    Results =
                    [
                        new BrowseResult
                        {
                            StatusCode = nextStatus,
                            References = [CreateReferenceDescription("NextPage")]
                        }
                    ],
                    DiagnosticInfos = []
                }));

            (ArrayOf<ArrayOf<ReferenceDescription>> references, ArrayOf<ServiceResult> errors) =
                await session.ManagedBrowseAsync(
                    null, null, [ObjectIds.RootFolder], 1, BrowseDirection.Forward,
                    ReferenceTypeIds.HierarchicalReferences, true, 0).ConfigureAwait(false);

            Assert.That(errors[0].StatusCode, Is.EqualTo(expectedStatus));
            Assert.That(references[0], Has.Count.EqualTo(2));
            Assert.That(references[0][0].BrowseName, Is.EqualTo(new QualifiedName("FirstPage")));
            Assert.That(references[0][1].BrowseName, Is.EqualTo(new QualifiedName("NextPage")));
        }

        private static ReferenceDescription CreateReferenceDescription(string name)
        {
            return new ReferenceDescription
            {
                NodeId = new NodeId(name, 0),
                BrowseName = new QualifiedName(name),
                DisplayName = new LocalizedText(name),
                NodeClass = NodeClass.Object,
                TypeDefinition = ObjectTypeIds.BaseObjectType
            };
        }
    }
}
