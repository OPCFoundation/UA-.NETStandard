// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.AliasNames;

namespace Opc.Ua.Client.Tests.AliasNames
{
    /// <summary>
    /// Mocked-session unit tests for <see cref="AliasNameClient"/>
    /// — covers <c>FindAlias</c> / <c>AddAliasesToCategory</c> /
    /// <c>DeleteAliasesFromCategory</c> / <c>ReadLastChange</c> and the
    /// hardcoded standard-method-id fast-path used when the client is
    /// rooted at the well-known categories.
    /// </summary>
    [TestFixture]
    [Category("AliasNames")]
    [Parallelizable]
    public class AliasNameClientTests
    {
        [Test]
        public async Task FindAliasAsyncTargetsAliasesFindAliasMethodAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            // Server returns a single AliasNameDataType.
            harness.CallHandler = _ =>
            {
                var entry = new AliasNameDataType
                {
                    AliasName = new QualifiedName("Tag1"),
                    ReferencedNodes = new[] { new ExpandedNodeId("Target", 2) }
                        .ToArrayOf()
                };
                ArrayOf<AliasNameDataType> arr = new[] { entry }.ToArrayOf();
                return new CallMethodResult
                {
                    StatusCode = StatusCodes.Good,
                    OutputArguments =
                        new[] { Variant.FromStructure(arr) }.ToArrayOf()
                };
            };

            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            IReadOnlyList<AliasNameDataType> result = await client
                .FindAliasAsync("%", referenceTypeFilter: null).ConfigureAwait(false);

            Assert.That(harness.CallRequests, Has.Count.EqualTo(1));
            Assert.That(harness.CallRequests[0].ObjectId, Is.EqualTo(ObjectIds.Aliases));
            Assert.That(harness.CallRequests[0].MethodId,
                Is.EqualTo(MethodIds.AliasNameCategoryType_FindAlias),
                "Generated AliasNameCategoryTypeClient proxy invokes the " +
                "type's method-declaration NodeId; the server resolves it " +
                "against the supplied ObjectId.");
            Assert.That(harness.CallRequests[0].InputArguments.Count, Is.EqualTo(2));
            Assert.That(result, Has.Count.EqualTo(1));
            Assert.That(result[0].AliasName.Name, Is.EqualTo("Tag1"));
        }

        [Test]
        public async Task FindAliasAsyncPassesNullFilterAsNodeIdNullAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            CallMethodRequest? captured = null;
            harness.CallHandler = req =>
            {
                captured = req;
                return new CallMethodResult
                {
                    StatusCode = StatusCodes.Good,
                    OutputArguments = new[]
                    {
                        Variant.FromStructure(
                            System.Array.Empty<AliasNameDataType>().ToArrayOf())
                    }.ToArrayOf()
                };
            };

            var client = AliasNameClient.OpenStandardTopics(harness.Session);
            await client.FindAliasAsync("Foo", null).ConfigureAwait(false);

            Assert.That(captured, Is.Not.Null);
            Assert.That(captured.ObjectId, Is.EqualTo(ObjectIds.Topics));
            Assert.That(captured.MethodId,
                Is.EqualTo(MethodIds.AliasNameCategoryType_FindAlias));
            captured.InputArguments[1].TryGetValue(out NodeId filter);
            Assert.That(filter.IsNull, Is.True);
        }

        [Test]
        public async Task ReadLastChangeAsyncTargetsStandardAliasesLastChangeAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            harness.ReadHandler = read =>
            {
                Assert.That(read.NodeId,
                    Is.EqualTo(VariableIds.Aliases_LastChange));
                return new DataValue(new Variant((uint)42), StatusCodes.Good);
            };
            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            uint? lastChange = await client.ReadLastChangeAsync().ConfigureAwait(false);
            Assert.That(lastChange, Is.EqualTo((uint?)42));
        }

        [Test]
        public async Task AddAliasesToCategoryAsyncReturnsPerEntryStatusCodesAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            harness.CallHandler = _ =>
            {
                ArrayOf<StatusCode> codes = new StatusCode[]
                {
                    StatusCodes.Good,
                    StatusCodes.BadBrowseNameDuplicated
                }.ToArrayOf();
                return new CallMethodResult
                {
                    StatusCode = StatusCodes.Good,
                    OutputArguments = new[] { Variant.From(codes) }.ToArrayOf()
                };
            };

            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            client.Options.AllowVerboseProbe = false;
            StatusCode[] result = await client.AddAliasesToCategoryAsync(
                [
                    new AliasNameAddRequest("A",
                        new ExpandedNodeId("T1", 2),
                        null, ReferenceTypeIds.AliasFor),
                    new AliasNameAddRequest("A",
                        new ExpandedNodeId("T1", 2),
                        null, ReferenceTypeIds.AliasFor)
                ]).ConfigureAwait(false);

            Assert.That(result, Has.Length.EqualTo(2));
            Assert.That(result[0].Code, Is.EqualTo(StatusCodes.Good));
            Assert.That(result[1].Code,
                Is.EqualTo(StatusCodes.BadBrowseNameDuplicated));
        }

        [Test]
        public void AddAliasesToCategoryRejectsMixedReferenceTypes()
        {
            var harness = AliasNameSessionHarness.Create();
            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            Assert.That(async () =>
            {
                await client.AddAliasesToCategoryAsync(
                [
                    new AliasNameAddRequest("A",
                        new ExpandedNodeId("T", 2),
                        null, ReferenceTypeIds.AliasFor),
                    new AliasNameAddRequest("B",
                        new ExpandedNodeId("T", 2),
                        null, ReferenceTypeIds.Organizes)
                ]).ConfigureAwait(false);
            }, Throws.ArgumentException);
        }

        [Test]
        public async Task DeleteAliasesFromCategoryAsyncSendsParallelArraysAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            harness.CallHandler = _ =>
            {
                ArrayOf<StatusCode> codes =
                    new StatusCode[] { StatusCodes.Good }.ToArrayOf();
                return new CallMethodResult
                {
                    StatusCode = StatusCodes.Good,
                    OutputArguments = new[] { Variant.From(codes) }.ToArrayOf()
                };
            };

            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            StatusCode[] result = await client.DeleteAliasesFromCategoryAsync(
                [
                    new AliasNameDeleteRequest("A", new ExpandedNodeId("T", 2))
                ]).ConfigureAwait(false);
            Assert.That(result, Has.Length.EqualTo(1));
            Assert.That(harness.CallRequests, Has.Count.EqualTo(1));
            Assert.That(harness.CallRequests[0].InputArguments.Count, Is.EqualTo(2));
        }

        /// <summary>
        /// A local delivery error retains the successful alias result and does not trigger another AddAliases call.
        /// </summary>
        [Test]
        public async Task AddAliasesPreservesCompletedResultOnLocalFailureAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            var failure = new ComplexTypeDeliveryException(
                new CallResponse { Results = [new CallMethodResult { StatusCode = StatusCodes.Good }] },
                ["ResponseHeader.AdditionalHeader"], new ServiceResultException(StatusCodes.BadUserAccessDenied));
            harness.CallHandler = _ => throw failure;
            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            ComplexTypeDeliveryException? thrown = await Assert.ThrowsAsync<ComplexTypeDeliveryException>(
                async () => await client.AddAliasesToCategoryAsync(
                    [new AliasNameAddRequest("A", new ExpandedNodeId("T", 2), null, ReferenceTypeIds.AliasFor)])
                    .ConfigureAwait(false)).ConfigureAwait(false);
            Assert.That(thrown, Is.SameAs(failure));
            Assert.That(harness.CallRequests, Has.Count.EqualTo(1));
        }

        [Test]
        public void AddAliasesMapsBadUserAccessDeniedToUnauthorizedAccessException()
        {
            var harness = AliasNameSessionHarness.Create();
            harness.CallHandler = _ => new CallMethodResult
            {
                StatusCode = StatusCodes.BadUserAccessDenied
            };
            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            Assert.That(async () =>
            {
                await client.AddAliasesToCategoryAsync(
                [
                    new AliasNameAddRequest("A",
                        new ExpandedNodeId("T", 2),
                        null, ReferenceTypeIds.AliasFor)
                ]).ConfigureAwait(false);
            }, Throws.TypeOf<System.UnauthorizedAccessException>());
        }

        [Test]
        public async Task EnumerateSubCategoriesAsyncFollowsBrowseContinuationPointsAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            var continuationPoint = new ByteString(new byte[] { 0x01 });

            harness.BrowseHandler = description =>
            {
                Assert.That(description.NodeId, Is.EqualTo(ObjectIds.Aliases));
                return new BrowseResult
                {
                    StatusCode = StatusCodes.Good,
                    ContinuationPoint = continuationPoint,
                    References = new[]
                    {
                        CreateCategoryReference("Page1", "Page1")
                    }.ToArrayOf()
                };
            };

            harness.BrowseNextHandler = cp =>
            {
                Assert.That(cp, Is.EqualTo(continuationPoint));
                return new BrowseResult
                {
                    StatusCode = StatusCodes.Good,
                    ContinuationPoint = ByteString.Empty,
                    References = new[]
                    {
                        CreateCategoryReference("Page2", "Page2")
                    }.ToArrayOf()
                };
            };

            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            var names = new List<string>();

            await foreach (AliasNameSubCategoryInfo info in
                client.EnumerateSubCategoriesAsync().ConfigureAwait(false))
            {
                names.Add(info.BrowseName.Name!);
            }

            var expectedNames = new[] { "Page1", "Page2" };
            Assert.That(names, Is.EqualTo(expectedNames));
            Assert.That(harness.BrowseRequests, Has.Count.EqualTo(1));
            Assert.That(harness.BrowseNextRequests, Has.Count.EqualTo(1));

            static ReferenceDescription CreateCategoryReference(
                string browseName,
                string nodeId)
            {
                return new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(new NodeId(nodeId, 2)),
                    BrowseName = new QualifiedName(browseName, 2),
                    DisplayName = new LocalizedText(browseName),
                    TypeDefinition = ObjectTypeIds.AliasNameCategoryType
                };
            }
        }

        /// <summary>
        /// The shared browser releases the latest point, not a point consumed by a previous page.
        /// </summary>
        [Test]
        public async Task EnumerateSubCategoriesReleasesOnlyTheCurrentPageOnEarlyExitAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            ByteString first = ByteString.From(1);
            ByteString second = ByteString.From(2);
            harness.BrowseHandler = _ => new BrowseResult { ContinuationPoint = first };
            harness.BrowseNextHandler = point => point == first
                ? new BrowseResult
                {
                    ContinuationPoint = second,
                    References =
                    [
                        new ReferenceDescription
                        {
                            NodeId = new ExpandedNodeId(123u, 2),
                            TypeDefinition = ObjectTypeIds.AliasNameCategoryType
                        }
                    ]
                }
                : new BrowseResult();

            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            await using (IAsyncEnumerator<AliasNameSubCategoryInfo> iterator =
                client.EnumerateSubCategoriesAsync().GetAsyncEnumerator())
            {
                Assert.That(await iterator.MoveNextAsync().ConfigureAwait(false), Is.True);
                Assert.That(harness.BrowseNextRequests, Is.EqualTo(new[] { first }));
            }
            Assert.That(harness.BrowseNextRequests, Is.EqualTo(new[] { first, second }));
            harness.SessionMock.Verify(s => s.BrowseNextAsync(null, true,
                It.Is<ArrayOf<ByteString>>(points => points.Count == 1 && points[0] == second),
                CancellationToken.None), Times.Once);
        }

        [Test]
        public async Task EnumerateSubCategoriesAsyncIncludesSubtypesOfAliasNameCategoryTypeAsync()
        {
            var harness = AliasNameSessionHarness.Create();
            var vendorCategoryType = new ExpandedNodeId(new NodeId("VendorCategoryType", 2));
            var derivedCategoryType = new ExpandedNodeId(new NodeId("DerivedCategoryType", 2));
            harness.Supertypes[vendorCategoryType] = ObjectTypeIds.AliasNameCategoryType;
            harness.Supertypes[derivedCategoryType] = vendorCategoryType;

            harness.BrowseHandler = _ => new BrowseResult
            {
                StatusCode = StatusCodes.Good,
                ContinuationPoint = ByteString.Empty,
                References = new[]
                {
                    CreateReference("Standard", ObjectTypeIds.AliasNameCategoryType),
                    CreateReference("Vendor", vendorCategoryType),
                    CreateReference("Derived", derivedCategoryType),
                    CreateReference("Folder", ObjectTypeIds.FolderType),
                    CreateReference("Untyped", ExpandedNodeId.Null)
                }.ToArrayOf()
            };

            var client = AliasNameClient.OpenStandardAliases(harness.Session);
            var names = new List<string>();

            await foreach (AliasNameSubCategoryInfo info in
                client.EnumerateSubCategoriesAsync().ConfigureAwait(false))
            {
                names.Add(info.BrowseName.Name!);
            }

            string[] expectedNames = ["Standard", "Vendor", "Derived"];
            Assert.That(names, Is.EqualTo(expectedNames));

            static ReferenceDescription CreateReference(
                string name,
                ExpandedNodeId typeDefinition)
            {
                return new ReferenceDescription
                {
                    NodeId = new ExpandedNodeId(new NodeId(name, 2)),
                    BrowseName = new QualifiedName(name, 2),
                    DisplayName = new LocalizedText(name),
                    TypeDefinition = typeDefinition
                };
            }
        }
    }
}
