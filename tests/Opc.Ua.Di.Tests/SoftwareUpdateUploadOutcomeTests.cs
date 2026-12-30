// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Di.Client;

namespace Opc.Ua.Di.Tests
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public sealed class SoftwareUpdateUploadOutcomeTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public async Task UploadPreservesCommitCompletionEvidenceAndDoesNotOwnTheInputAsync(bool asynchronous)
        {
            var fixture = new UploadResponses
            {
                CompletionId = asynchronous ? new NodeId("completion", 1) : NodeId.Null
            };
            using var stream = new MemoryStream(s_payload, writable: false);
            SoftwareUpdateUploadResult result = await fixture.Client.UploadPackageWithResultAsync(
                stream,
                "package",
                2).ConfigureAwait(false);

            Assert.That(result.BytesUploaded, Is.EqualTo(5));
            Assert.That(result.CompletionStateMachine, Is.EqualTo(fixture.CompletionId));
            Assert.That(fixture.Payload, Is.EqualTo(s_payload));
            Assert.That(fixture.Methods, Is.EqualTo(s_successfulMethods));
            Assert.That(stream.CanRead, Is.True);
            fixture.Session.Verify(value => value.Dispose(), Times.Never);
        }

        [TestCase("GenerateFileForWrite")]
        [TestCase("Open")]
        [TestCase("Write")]
        [TestCase("Close")]
        [TestCase("CloseAndCommit")]
        public async Task BadServiceHeaderCannotBecomeSuccessfulUploadAsync(string method)
        {
            var fixture = new UploadResponses { HeaderFailure = method };
            using var stream = new MemoryStream(s_payload, writable: false);
            await Assert.ThatAsync(
                () => fixture.Client.UploadPackageWithResultAsync(stream).AsTask(),
                Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadUserAccessDenied)).ConfigureAwait(false);
            if (method != "CloseAndCommit")
            {
                Assert.That(fixture.Methods, Does.Not.Contain("CloseAndCommit"));
            }
            Assert.That(stream.CanRead, Is.True);
        }

        /// <summary>
        /// An uncertain or malformed Open response still releases the issued handle without sending payload bytes.
        /// </summary>
        [TestCase("method")]
        [TestCase("service")]
        [TestCase("extra")]
        [TestCase("diagnostics")]
        public async Task UnconfirmedOrMalformedOpenReleasesTheHandleWithoutWritingAsync(string problem)
        {
            var fixture = new UploadResponses { OpenProblem = problem };
            using var stream = new MemoryStream(s_payload, writable: false);
            StatusCode expected = problem switch
            {
                "extra" => StatusCodes.BadDecodingError,
                "diagnostics" => StatusCodes.BadUnexpectedError,
                _ => StatusCodes.Uncertain
            };
            MethodOutputException? failure = await Assert.ThrowsAsync<MethodOutputException>(
                () => fixture.Client.UploadPackageWithResultAsync(stream).AsTask()).ConfigureAwait(false);
            Assert.That(failure!.StatusCode, Is.EqualTo(expected));
            Assert.That(failure.Response.Results[0].OutputArguments.Count, Is.GreaterThanOrEqualTo(1));
            Assert.That(failure.CleanupResult, Is.Not.Null);
            Assert.That(fixture.Methods, Is.EqualTo(s_rejectedOpenMethods));
            Assert.That(fixture.Payload, Is.Empty);
        }

        [TestCase("empty")]
        [TestCase("type")]
        [TestCase("extra")]
        public async Task InvalidCommitOutputDoesNotInventSynchronousCompletionAsync(string invalid)
        {
            var fixture = new UploadResponses { InvalidCommit = invalid };
            using var stream = new MemoryStream(s_payload, writable: false);
            await Assert.ThatAsync(
                () => fixture.Client.UploadPackageWithResultAsync(stream).AsTask(),
                Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadDecodingError)).ConfigureAwait(false);
            Assert.That(fixture.Payload, Is.EqualTo(s_payload));
            Assert.That(fixture.Methods[^1], Is.EqualTo("CloseAndCommit"));
        }

        [Test]
        public async Task FailedTranslationCannotGenerateAFileEvenWhenItsResultsLookGoodAsync()
        {
            var fixture = new UploadResponses { TranslationFailure = true };
            using var stream = new MemoryStream(s_payload, writable: false);
            await Assert.ThatAsync(
                () => fixture.Client.UploadPackageWithResultAsync(stream).AsTask(),
                Throws.TypeOf<ServiceResultException>().With.Property(nameof(ServiceResultException.StatusCode))
                    .EqualTo(StatusCodes.BadTimeout)).ConfigureAwait(false);
            Assert.That(fixture.Methods, Is.Empty);
        }

        [Test]
        public async Task CancellationClosesTheOpenHandleWithAnIndependentTokenAndNeverCommitsAsync()
        {
            using var cancellation = new CancellationTokenSource();
            var fixture = new UploadResponses { CancelOnWrite = cancellation };
            using var stream = new MemoryStream(s_payload, writable: false);
            await Assert.ThatAsync(
                () => fixture.Client.UploadPackageWithResultAsync(
                    stream,
                    ct: cancellation.Token).AsTask(),
                Throws.InstanceOf<OperationCanceledException>())
                .ConfigureAwait(false);
            Assert.That(fixture.Methods, Is.EqualTo(s_canceledMethods));
            Assert.That(fixture.CloseWasCanceled, Is.False);
            Assert.That(fixture.Methods, Does.Not.Contain("CloseAndCommit"));
            Assert.That(stream.CanRead, Is.True);
        }

        [Test]
        public async Task AlreadyCanceledUploadDoesNotTranslateOrGenerateAsync()
        {
            var fixture = new UploadResponses();
            using var stream = new MemoryStream(s_payload, writable: false);
            await Assert.ThatAsync(
                () => fixture.Client.UploadPackageWithResultAsync(
                    stream,
                    ct: new CancellationToken(true)).AsTask(),
                Throws.InstanceOf<OperationCanceledException>())
                .ConfigureAwait(false);
            fixture.Session.Verify(
                value => value.TranslateBrowsePathsToNodeIdsAsync(
                    It.IsAny<RequestHeader?>(),
                    It.IsAny<ArrayOf<BrowsePath>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.That(fixture.Methods, Is.Empty);
        }

        private static readonly byte[] s_payload = [1, 3, 5, 7, 9];

        /// <summary>
        /// Expected method sequence when the update file is generated but Open cannot be accepted.
        /// </summary>
        private static readonly string[] s_rejectedOpenMethods = ["GenerateFileForWrite", "Open", "Close"];
        private static readonly string[] s_canceledMethods = ["GenerateFileForWrite", "Open", "Write", "Close"];

        private static readonly string[] s_successfulMethods =
            ["GenerateFileForWrite", "Open", "Write", "Write", "Write", "Close", "CloseAndCommit"];

        private sealed class UploadResponses
        {
            public UploadResponses()
            {
                var namespaces = new NamespaceTable();
                namespaces.GetIndexOrAppend(Namespaces.OpcUaDi);
                Session.SetupGet(value => value.NamespaceUris).Returns(namespaces);
                Session.SetupGet(value => value.SessionId).Returns(new NodeId(1));
                Session.SetupGet(value => value.TransportChannel).Returns(new Mock<ITransportChannel>().Object);
                Session.SetupGet(value => value.MessageContext)
                    .Returns(ServiceMessageContext.Create(DefaultTelemetry.Create(static _ => { })));
                Session.Setup(
                    value => value.TranslateBrowsePathsToNodeIdsAsync(
                        It.IsAny<RequestHeader?>(),
                        It.IsAny<ArrayOf<BrowsePath>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(
                        (RequestHeader? _, ArrayOf<BrowsePath> paths, CancellationToken _) =>
                        {
                            var results = new BrowsePathResult[paths.Count];
                            for (int i = 0; i < paths.Count; i++)
                            {
                                string name = paths[i].RelativePath.Elements[^1].TargetName.Name!;
                                results[i] = new BrowsePathResult
                                {
                                    Targets =
                                    [
                                        new BrowsePathTarget
                                        {
                                            TargetId = new ExpandedNodeId(new NodeId(name, 1)),
                                            RemainingPathIndex = uint.MaxValue
                                        }
                                    ]
                                };
                            }
                            return new ValueTask<TranslateBrowsePathsToNodeIdsResponse>(
                                new TranslateBrowsePathsToNodeIdsResponse
                                {
                                    ResponseHeader = new ResponseHeader
                                    {
                                        ServiceResult = TranslationFailure ? StatusCodes.BadTimeout : StatusCodes.Good
                                    },
                                    Results = results
                                });
                        });
                Session.Setup(
                    value => value.CallAsync(
                        It.IsAny<RequestHeader?>(),
                        It.IsAny<ArrayOf<CallMethodRequest>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(
                        (RequestHeader? _, ArrayOf<CallMethodRequest> calls, CancellationToken token) =>
                        {
                            Assert.That(calls.Count, Is.EqualTo(1));
                            CallMethodRequest call = calls[0];
                            Assert.That(call.MethodId.TryGetValue(out string method), Is.True);
                            Methods.Add(method);
                            ArrayOf<Variant> output = [];
                            switch (method)
                            {
                                case "GenerateFileForWrite":
                                    output = [Variant.From(new NodeId("upload", 1)), Variant.From(0u)];
                                    break;
                                case "Open":
                                    output = OpenProblem == "extra"
                                        ? [Variant.From(17u), Variant.From(1)] : [Variant.From(17u)];
                                    break;
                                case "Write":
                                    if (CancelOnWrite is { } cancellation)
                                    {
                                        cancellation.Cancel();
                                        throw new OperationCanceledException(cancellation.Token);
                                    }
                                    Assert.That(call.InputArguments[1].TryGetValue(out ByteString bytes), Is.True);
                                    Payload.AddRange(bytes.Span.ToArray());
                                    break;
                                case "Close":
                                    CloseWasCanceled = token.IsCancellationRequested;
                                    break;
                                case "CloseAndCommit":
                                    output = InvalidCommit switch
                                    {
                                        "empty" => [],
                                        "type" => [Variant.From("not a NodeId")],
                                        "extra" => [Variant.From(CompletionId), Variant.From(1u)],
                                        _ => [Variant.From(CompletionId)]
                                    };
                                    break;
                                default:
                                    throw new InvalidOperationException("Unexpected method " + call.MethodId);
                            }
                            return new ValueTask<CallResponse>(
                                new CallResponse
                                {
                                    ResponseHeader = new ResponseHeader
                                    {
                                        ServiceResult = method == HeaderFailure ? StatusCodes.BadUserAccessDenied :
                                            method == "Open" && OpenProblem == "service"
                                                ? StatusCodes.Uncertain : StatusCodes.Good
                                    },
                                    DiagnosticInfos = method == "Open" && OpenProblem == "diagnostics"
                                        ? [new DiagnosticInfo(), new DiagnosticInfo()] : [],
                                    Results =
                                    [
                                        new CallMethodResult
                                        {
                                            StatusCode = method == "Open" && OpenProblem == "method"
                                                ? StatusCodes.Uncertain : StatusCodes.Good,
                                            OutputArguments = output
                                        }
                                    ]
                                });
                        });
                Client = new SoftwareUpdateClient(
                    Session.Object,
                    new NodeId("software", 1),
                    DefaultTelemetry.Create(static _ => { }));
            }

            public Mock<ISession> Session { get; } = new(MockBehavior.Strict);
            public SoftwareUpdateClient Client { get; }
            public List<string> Methods { get; } = [];
            public List<byte> Payload { get; } = [];
            public NodeId CompletionId { get; init; }
            public string? HeaderFailure { get; init; }
            public string? InvalidCommit { get; init; }

            /// <summary>
            /// Gets the simulated status, diagnostic or output problem applied to the Open response.
            /// </summary>
            public string? OpenProblem { get; init; }
            public bool TranslationFailure { get; init; }
            public CancellationTokenSource? CancelOnWrite { get; init; }
            public bool CloseWasCanceled { get; private set; }
        }
    }
}
