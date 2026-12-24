// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Tests;
using Opc.Ua.XRegistry.Client;

namespace Opc.Ua.XRegistry.Tests
{
    /// <summary>
    /// Exercises the generated Cloud Origin through the federation Client's public read path.
    /// </summary>
    [TestFixture]
    public sealed class XRegistryFederationOriginTests
    {
        /// <summary>
        /// Continues only after accepting the declared binary Origin and matching the pinned identity.
        /// </summary>
        [TestCaseSource(nameof(OriginCases))]
        public async Task FollowChecksTheDeclaredCloudOriginBeforeTheExternalReference(
            uint declaredType, uint binaryEncoding, string observedRoot, StatusCode expectedStatus, int expectedBrowses)
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            ServiceMessageContext context = ServiceMessageContext.CreateEmpty(telemetry);
            context.NamespaceUris.Append(kRegistryNamespace);
            ushort ns = context.NamespaceUris.GetIndexOrAppend(XRegistryWellKnown.XRegistryNamespaceUri);
            var proxyId = new NodeId("proxy", ns);
            var originId = new NodeId(121u, ns);
            var originName = new QualifiedName("OriginRegistry", ns);
            var typeId = new NodeId(declaredType, ns);
            using var encoder = new BinaryEncoder(context);
            encoder.WriteString(null, string.Empty);
            encoder.WriteString(null, kServer);
            encoder.WriteExpandedNodeId(null, new ExpandedNodeId(observedRoot, kRegistryNamespace));
            var encodedOrigin = new ExtensionObject(
                new ExpandedNodeId(binaryEncoding, XRegistryWellKnown.XRegistryNamespaceUri),
                ByteString.From(encoder.CloseAndReturnBuffer()));
            var target = new XRegistryFederationTarget(
                new OriginDataType
                {
                    OriginUri = string.Empty,
                    ServerUri = kServer,
                    RegistryNodeId = new ExpandedNodeId("root", kRegistryNamespace)
                },
                kServer,
                new ExpandedNodeId("resource", kRegistryNamespace),
                "/groups/schemas/resources/one");
            int propertyBrowses = 0;
            var binding = new Mock<ISessionClient>(MockBehavior.Strict);
            binding.SetupGet(s => s.MessageContext).Returns(context);
            binding.Setup(s => s.CloseAsync(CancellationToken.None)).ReturnsAsync(StatusCodes.Good);
            binding.Setup(s => s.Dispose());
            binding.Setup(s => s.ReadAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<double>(), It.IsAny<TimestampsToReturn>(),
                    It.IsAny<ArrayOf<ReadValueId>>(), It.IsAny<CancellationToken>()))
                .Returns<RequestHeader, double, TimestampsToReturn, ArrayOf<ReadValueId>, CancellationToken>(
                    (_, _, _, items, _) => new ValueTask<ReadResponse>(new ReadResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = items.ConvertAll(ReadAttribute)
                    }));
            binding.Setup(s => s.BrowseAsync(
                    It.IsAny<RequestHeader>(), It.IsAny<ViewDescription>(), It.IsAny<uint>(),
                    It.IsAny<ArrayOf<BrowseDescription>>(), It.IsAny<CancellationToken>()))
                .Returns<RequestHeader, ViewDescription, uint, ArrayOf<BrowseDescription>, CancellationToken>(
                    (_, _, _, items, _) => new ValueTask<BrowseResponse>(new BrowseResponse
                    {
                        ResponseHeader = new ResponseHeader(),
                        Results = items.ConvertAll(BrowseProxy)
                    }));
            var session = new Mock<ISession>();
            session.SetupGet(s => s.NamespaceUris).Returns(context.NamespaceUris);
            session.As<ISessionBindingProvider>().Setup(s => s.CreateBindingAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(binding.Object);
            var client = new GenericXRegistryClient(
                session.Object, XRegistryWellKnown.XRegistryNamespaceUri, telemetry);

            ServiceResultException? error = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await client.FollowExternalReferenceAsync(session.Object, proxyId, target)
                    .ConfigureAwait(false)).ConfigureAwait(false);

            Assert.That(error!.StatusCode, Is.EqualTo(expectedStatus), error.Message);
            Assert.That(propertyBrowses, Is.EqualTo(expectedBrowses));
            binding.Verify(s => s.CloseAsync(CancellationToken.None), Times.Once);

            DataValue ReadAttribute(ReadValueId item)
            {
                bool isOrigin = item.NodeId == originId;
                Assert.That(isOrigin || item.NodeId == proxyId, Is.True);
                var name = isOrigin ? originName : new QualifiedName("proxy", ns);
                return item.AttributeId switch
                {
                    Attributes.NodeId => new DataValue(item.NodeId),
                    Attributes.NodeClass => new DataValue(
                        Variant.From(isOrigin ? NodeClass.Variable : NodeClass.Object)),
                    Attributes.BrowseName => new DataValue(name),
                    Attributes.DisplayName => new DataValue(new LocalizedText(name.Name)),
                    Attributes.EventNotifier => new DataValue((byte)0),
                    Attributes.DataType when isOrigin => new DataValue(typeId),
                    Attributes.ValueRank when isOrigin => new DataValue(ValueRanks.Scalar),
                    Attributes.AccessLevel or Attributes.UserAccessLevel when isOrigin
                        => new DataValue((byte)AccessLevels.CurrentRead),
                    Attributes.Historizing when isOrigin => new DataValue(false),
                    Attributes.Value when isOrigin => new DataValue(Variant.From(encodedOrigin)),
                    _ => new DataValue(Variant.Null, StatusCodes.BadAttributeIdInvalid)
                };
            }

            BrowseResult BrowseProxy(BrowseDescription item)
            {
                Assert.That(item.NodeId, Is.EqualTo(proxyId));
                if (item.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition)
                {
                    return new BrowseResult
                    {
                        References = [new ReferenceDescription { NodeId = new NodeId(3u, ns) }]
                    };
                }
                Assert.That(item.ReferenceTypeId, Is.EqualTo(ReferenceTypeIds.HasProperty));
                propertyBrowses++;
                return new BrowseResult
                {
                    References = [new ReferenceDescription
                    {
                        NodeId = originId,
                        BrowseName = originName,
                        NodeClass = NodeClass.Variable
                    }]
                };
            }
        }

        private static TestCaseData[] OriginCases =>
        [
            new TestCaseData(118u, 119u, "root", StatusCodes.BadNotSupported, 2)
                .SetName("FollowReadsExternalReferenceOnlyAfterMatchingCloudOrigin"),
            new TestCaseData(118u, 119u, "other-root", StatusCodes.BadSecurityChecksFailed, 1)
                .SetName("FollowRejectsMismatchedCloudOrigin"),
            new TestCaseData(63026u, 119u, "root", StatusCodes.BadTypeMismatch, 1)
                .SetName("FollowRejectsStockOriginDeclarationOnTheCloudModel"),
            new TestCaseData(118u, 63591u, "root", StatusCodes.BadTypeMismatch, 1)
                .SetName("FollowRejectsStockOriginEncodingOnTheCloudModel")
        ];

        private const string kRegistryNamespace = "urn:fixture:registry";
        private const string kServer = "urn:fixture:server";
    }
}
