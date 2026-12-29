// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.Client.Tests
{
    [TestFixture]
    [Category("Client")]
    [Category("Session")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    public sealed class NodeCacheContextTests
    {
        [Test]
        public async Task FetchValuesAsyncShouldReturnResultSetAsync()
        {
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            ArrayOf<DataValue> dataValues =
            [
                new DataValue(new Variant(123), StatusCodes.Good, DateTime.UtcNow),
                new DataValue(new Variant(456), StatusCodes.Good, DateTime.UtcNow)
            ];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new ReadResponse
                {
                    Results = dataValues,
                    DiagnosticInfos = []
                }))
                .Verifiable(Times.Once);

            // Act
            ResultSet<DataValue> result = await sut.FetchValuesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results, Is.EqualTo(dataValues));
            Assert.That(result.Errors.ToList(), Is.All.EqualTo(ServiceResult.Good));
        }

        [Test]
        public async Task FetchValueAsyncShouldReturnDataValueAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);

            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            var dataValue = new DataValue(new Variant(123), StatusCodes.Good, DateTime.UtcNow);

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new ReadResponse
                {
                    Results = [dataValue],
                    DiagnosticInfos = []
                }))
                .Verifiable(Times.Once);

            // Act
            DataValue result = await sut.FetchValueAsync(null, nodeId).ConfigureAwait(false);

            // Assert
            Assert.That(result, Is.EqualTo(dataValue));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchValuesAsyncShouldReturnEmptyResultSetForEmptyNodeIdsAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds = [];

            // Act
            ResultSet<DataValue> result = await sut.FetchValuesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results, Is.Empty);
            Assert.That(result.Errors, Is.Empty);
        }

        [Test]
        public async Task FetchValueAsyncShouldThrowServiceResultExceptionForBadStatusCode()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            var dataValue = new DataValue(new Variant(123), StatusCodes.Bad, DateTime.UtcNow);

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new ReadResponse
                {
                    Results = [dataValue],
                    DiagnosticInfos = []
                }))
                .Verifiable(Times.Once);

            await Assert.ThrowsAsync<ServiceResultException>(async () => await sut.FetchValueAsync(
                null,
                nodeId,
                CancellationToken.None).ConfigureAwait(false));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchValuesAsyncShouldReturnErrorsForBadStatusCodesAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            ArrayOf<DataValue> dataValues =
            [
                new DataValue(new Variant(123), StatusCodes.Bad, DateTime.UtcNow),
                new DataValue(new Variant(456), StatusCodes.Good, DateTime.UtcNow)
            ];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new ReadResponse
                {
                    Results = dataValues,
                    DiagnosticInfos = []
                }))
                .Verifiable(Times.Once);

            // Act
            ResultSet<DataValue> result = await sut.FetchValuesAsync(
                null,
                nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results, Is.EqualTo(dataValues));
            Assert.That(result.Errors[0].StatusCode, Is.EqualTo(StatusCodes.Bad));
            Assert.That(result.Errors[1].StatusCode, Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        public async Task FetchValueAsyncShouldHandleCancellation()
        {
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.Is<CancellationToken>(ct => ct.IsCancellationRequested)))
                .ThrowsAsync(new OperationCanceledException())
                .Verifiable(Times.Once);

            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await sut.FetchValueAsync(null, nodeId, cts.Token).ConfigureAwait(false));
        }

        [Test]
        public async Task FetchValuesAsyncShouldHandleCancellation()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.Is<CancellationToken>(ct => ct.IsCancellationRequested)))
                .ThrowsAsync(new OperationCanceledException())
                .Verifiable(Times.Once);

            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => _ = await sut.FetchValuesAsync(null, nodeIds, cts.Token).ConfigureAwait(false));
        }

        [Test]
        public async Task FetchValueAsyncShouldProcessDiagnosticInfoAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            var dataValue = new DataValue(new Variant(123), StatusCodes.Good, DateTime.UtcNow);
            var diagnosticInfo = new DiagnosticInfo();
            ArrayOf<DiagnosticInfo> diagnosticInfos = [diagnosticInfo];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new ReadResponse
                {
                    Results = [dataValue],
                    DiagnosticInfos = diagnosticInfos
                }))
                .Verifiable(Times.Once);

            // Act
            DataValue result = await sut.FetchValueAsync(null, nodeId).ConfigureAwait(false);

            // Assert
            Assert.That(result, Is.EqualTo(dataValue));
            Assert.That(diagnosticInfos.ToList(), Contains.Item(diagnosticInfo));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchValuesAsyncShouldProcessDiagnosticInfoAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            ArrayOf<DataValue> dataValues =
            [
                new DataValue(new Variant(123), StatusCodes.Good, DateTime.UtcNow),
                new DataValue(new Variant(456), StatusCodes.Good, DateTime.UtcNow)
            ];
            var diagnosticInfo = new DiagnosticInfo();
            ArrayOf<DiagnosticInfo> diagnosticInfos = [diagnosticInfo, diagnosticInfo];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new ReadResponse
                {
                    Results = dataValues,
                    DiagnosticInfos = diagnosticInfos
                }))
                .Verifiable(Times.Once);

            // Act
            ResultSet<DataValue> result = await sut.FetchValuesAsync(
                null,
                nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results, Is.EqualTo(dataValues));
            Assert.That(result.Errors.ToList(), Is.All.EqualTo(ServiceResult.Good));
            Assert.That(diagnosticInfos.ToList(), Contains.Item(diagnosticInfo));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchNodesAsyncShouldReturnResultSetAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            VariableNode[] nodes =
            [
                new VariableNode
                {
                    NodeId = nodeIds[0],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType1"),
                    Description = LocalizedText.From("TestDescription1"),
                    DisplayName = LocalizedText.From("TestDisplayName1"),
                    BrowseName = QualifiedName.From("TestBrowseName1"),
                    UserAccessLevel = 1
                },
                new VariableNode
                {
                    NodeId = nodeIds[1],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType2"),
                    Description = LocalizedText.From("TestDescription2"),
                    DisplayName = LocalizedText.From("TestDisplayName2"),
                    BrowseName = QualifiedName.From("TestBrowseName2"),
                    UserAccessLevel = 1
                }
            ];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                {
                    ArrayOf<DataValue> results = request.NodesToRead
                        .ConvertAll(r =>
                        {
                            var value = new DataValue();
                            if (r.NodeId == nodeIds[0])
                            {
                                nodes[0].Read(null!, r.AttributeId, ref value);
                            }
                            else
                            {
                                nodes[1].Read(null!, r.AttributeId, ref value);
                            }
                            return value;
                        });
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = results,
                        DiagnosticInfos = []
                    });
                })
                .Verifiable(Times.Exactly(2));

            // Act
            ResultSet<Node> result = await sut.FetchNodesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results.Count, Is.EqualTo(2));
            Assert.That(Utils.IsEqual(nodes[0], result.Results[0]), Is.True);
            Assert.That(Utils.IsEqual(nodes[1], result.Results[1]), Is.True);
            Assert.That(result.Errors.ToList(), Is.All.EqualTo(ServiceResult.Good));
        }

        [Test]
        public async Task FetchNodesAsyncShouldReturnResultSetWhenOptionalAttributesMissingAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            VariableNode[] nodes =
            [
                new VariableNode
                {
                    NodeId = nodeIds[0],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType1"),
                    Description = LocalizedText.From("TestDescription1"),
                    DisplayName = LocalizedText.From("TestDisplayName1"),
                    BrowseName = QualifiedName.From("TestBrowseName1"),
                    UserAccessLevel = 1
                },
                new VariableNode
                {
                    NodeId = nodeIds[1],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType2"),
                    Description = LocalizedText.From("TestDescription2"),
                    DisplayName = LocalizedText.From("TestDisplayName2"),
                    BrowseName = QualifiedName.From("TestBrowseName2"),
                    UserAccessLevel = 1
                }
            ];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                {
                    ArrayOf<DataValue> results = request.NodesToRead
                        .ConvertAll(r =>
                        {
                            var value = new DataValue();
                            if (r.AttributeId == Attributes.MinimumSamplingInterval)
                            {
                                return DataValue.FromStatusCode(StatusCodes.BadNotReadable);
                            }
                            if (r.AttributeId == Attributes.Description)
                            {
                                return DataValue.FromStatusCode(StatusCodes.BadAttributeIdInvalid);
                            }
                            if (r.NodeId == nodeIds[0])
                            {
                                nodes[0].Read(null!, r.AttributeId, ref value);
                            }
                            else
                            {
                                nodes[1].Read(null!, r.AttributeId, ref value);
                            }
                            return value;
                        });
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = results,
                        DiagnosticInfos = []
                    });
                })
                .Verifiable(Times.Exactly(2));

            // Act
            ResultSet<Node> result = await sut.FetchNodesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results.Count, Is.EqualTo(2));
            Assert.That(Utils.IsEqual(nodes[0], result.Results[0]), Is.False);
            Assert.That(Utils.IsEqual(nodes[1], result.Results[1]), Is.False);
            Assert.That(result.Errors.ToList(), Is.All.EqualTo(ServiceResult.Good));
        }

        /// <summary>
        /// Node readers decode retained standard metadata without materializing application values.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ExplicitNodeReadsDecodeOnlyStandardMetadataAsync(bool enumeration)
        {
            await using var session = SessionMock.Create();
            session.SetConnected();
            await using var owner = new ComplexTypeCoordinator(session,
                new ClientComplexTypeOptions { Mode = ComplexTypeMode.Explicit }, TimeProvider.System);
            DataTypeDefinition definition = enumeration
                ? new EnumDefinition { Fields = [new EnumField { Name = "Running", Value = 2 }] }
                : new StructureDefinition { BaseDataType = DataTypeIds.Structure, Fields = [] };
            var node = new DataTypeNode
            {
                NodeId = new NodeId(42),
                NodeClass = NodeClass.DataType,
                BrowseName = QualifiedName.From("Status"),
                DisplayName = LocalizedText.From("Status"),
                RolePermissions = [new RolePermissionType { RoleId = new NodeId(44), Permissions = 3 }],
                UserRolePermissions = [new RolePermissionType { RoleId = new NodeId(45), Permissions = 1 }]
            };
            Variant permissions = Capture(Variant.FromStructure(node.RolePermissions));
            Variant userPermissions = Capture(Variant.FromStructure(node.UserRolePermissions));
            Variant metadata = Capture(Variant.From(new ExtensionObject(definition)));
            Variant applicationValue = Capture(Variant.From(new ExtensionObject(new BuildInfo())));
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<ReadRequest>(), It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, _) =>
                    new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = request.NodesToRead.ConvertAll(r => r.AttributeId switch
                        {
                            Attributes.RolePermissions => new DataValue(permissions),
                            Attributes.UserRolePermissions => new DataValue(userPermissions),
                            Attributes.DataTypeDefinition => new DataValue(metadata),
                            Attributes.Value => new DataValue(applicationValue),
                            _ => ReadAttribute(r.AttributeId)
                        })
                    }));
            session.Channel.Setup(c => c.SendRequestAsync(It.IsAny<BrowseRequest>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse { Results = [new BrowseResult()] }));

            AssertMetadata(await session.ReadNodeAsync(node.NodeId).ConfigureAwait(false));
            AssertMetadata(await session.NodeCache.FindAsync(node.NodeId, CancellationToken.None)
                .ConfigureAwait(false));
            DataValue value = await session.NodeCache.GetValueAsync(new NodeId(46), CancellationToken.None)
                .ConfigureAwait(false);
            Assert.That(value.WrappedValue.GetExtensionObject().TryGetAsBinary(out _), Is.True);
            Assert.That(metadata.GetExtensionObject().TryGetAsBinary(out _), Is.True);
            Assert.That(permissions.GetExtensionObjectArray()[0].TryGetAsBinary(out _), Is.True);
            Assert.That(userPermissions.GetExtensionObjectArray()[0].TryGetAsBinary(out _), Is.True);

            void AssertMetadata(INode? result)
            {
                Assert.That(result, Is.TypeOf<DataTypeNode>());
                var dataType = (DataTypeNode)result!;
                Assert.That(dataType.RolePermissions, Is.EqualTo(node.RolePermissions));
                Assert.That(dataType.UserRolePermissions, Is.EqualTo(node.UserRolePermissions));
                Assert.That(dataType.DataTypeDefinition.TryGetValue(out DataTypeDefinition? decoded), Is.True);
                Assert.That(decoded, Is.EqualTo(definition));
            }

            Variant Capture(Variant source)
            {
                using var encoder = new BinaryEncoder(owner.Source);
                encoder.WriteVariant(null, source);
                using var decoder = new BinaryDecoder(
                    encoder.CloseAndReturnBuffer()!, owner.Origin.Create(owner.Source));
                return decoder.ReadVariant(null);
            }

            DataValue ReadAttribute(uint id)
            {
                var result = new DataValue();
                node.Read(null!, id, ref result);
                return result;
            }
        }

        [Test]
        public async Task FetchNodeAsyncShouldReturnNodeAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            var node = new VariableNode
            {
                NodeId = nodeId,
                NodeClass = NodeClass.Variable,
                AccessLevel = 1,
                DataType = NodeId.Parse("ns=2;s=TestDataType"),
                Description = LocalizedText.From("TestDescription"),
                DisplayName = LocalizedText.From("TestDisplayName"),
                BrowseName = QualifiedName.From("TestBrowseName"),
                UserAccessLevel = 1
            };

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                {
                    ArrayOf<DataValue> results = request.NodesToRead
                        .ConvertAll(r =>
                        {
                            var value = new DataValue();
                            node.Read(null!, r.AttributeId, ref value);
                            return value;
                        });
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = results,
                        DiagnosticInfos = []
                    });
                })
                .Verifiable(Times.Once);

            // Act
            Node result = await sut.FetchNodeAsync(null, nodeId).ConfigureAwait(false);

            // Assert
            Assert.That(Utils.IsEqual(node, result), Is.True);

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchNodesAsyncShouldReturnEmptyResultSetForEmptyNodeIdsAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds = [];

            // Act
            ResultSet<Node> result = await sut.FetchNodesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results, Is.Empty);
            Assert.That(result.Errors, Is.Empty);
        }

        [Test]
        public async Task FetchNodeAsyncShouldThrowServiceResultExceptionForBadStatusCode()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            var node = new VariableNode
            {
                NodeId = nodeId,
                NodeClass = NodeClass.Variable,
                AccessLevel = 1,
                DataType = NodeId.Parse("ns=2;s=TestDataType"),
                Description = LocalizedText.From("TestDescription"),
                DisplayName = LocalizedText.From("TestDisplayName"),
                BrowseName = QualifiedName.From("TestBrowseName"),
                UserAccessLevel = 1
            };

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                    new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = request.NodesToRead
                           .ConvertAll(r => DataValue.FromStatusCode(StatusCodes.BadAlreadyExists)),
                        DiagnosticInfos = request.NodesToRead.ConvertAll(_ => new DiagnosticInfo())
                    }))
                .Verifiable(Times.Once);

            ServiceResultException sre = await Assert.ThrowsAsync<ServiceResultException>(
                async () => await sut.FetchNodeAsync(null, nodeId,
                    NodeClass.Unspecified).ConfigureAwait(false));
            Assert.That(sre.StatusCode, Is.EqualTo(StatusCodes.BadAlreadyExists));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchNodesAsyncShouldReturnErrorsForBadStatusCodesAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            VariableNode[] nodes =
            [
                new VariableNode
                {
                    NodeId = nodeIds[0],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType1"),
                    Description = LocalizedText.From("TestDescription1"),
                    DisplayName = LocalizedText.From("TestDisplayName1"),
                    BrowseName = QualifiedName.From("TestBrowseName1"),
                    UserAccessLevel = 1
                },
                new VariableNode
                {
                    NodeId = nodeIds[1],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType2"),
                    Description = LocalizedText.From("TestDescription2"),
                    DisplayName = LocalizedText.From("TestDisplayName2"),
                    BrowseName = QualifiedName.From("TestBrowseName2"),
                    UserAccessLevel = 1
                }
            ];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                {
                    ArrayOf<DataValue> results = request.NodesToRead.ConvertAll(r =>
                    {
                        if (r.NodeId == nodeIds[0])
                        {
                            var value = new DataValue();
                            nodes[0].Read(null!, r.AttributeId, ref value);
                            return value;
                        }
                        return DataValue.FromStatusCode(StatusCodes.BadUnexpectedError);
                    });
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = results,
                        DiagnosticInfos = [.. results.ConvertAll(r => new DiagnosticInfo())]
                    });
                })
                .Verifiable(Times.Exactly(2));

            // Act
            ResultSet<Node> result = await sut.FetchNodesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results.Count, Is.EqualTo(2));
            Assert.That(Utils.IsEqual(nodes[0], result.Results[0]), Is.True);
            Assert.That(Utils.IsEqual(nodes[1], result.Results[1]), Is.False);
            Assert.That(result.Errors.Count, Is.EqualTo(2));
            Assert.That(result.Errors[0], Is.EqualTo(ServiceResult.Good));
            Assert.That(result.Errors[1].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
        }

        [Test]
        public async Task FetchNodesAsyncShouldReturnErrorsForBadNodeClassTypeAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            VariableNode[] nodes =
            [
                new VariableNode
                {
                    NodeId = nodeIds[0],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType1"),
                    Description = LocalizedText.From("TestDescription1"),
                    DisplayName = LocalizedText.From("TestDisplayName1"),
                    BrowseName = QualifiedName.From("TestBrowseName1"),
                    UserAccessLevel = 1
                },
                new VariableNode
                {
                    NodeId = nodeIds[1],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType2"),
                    Description = LocalizedText.From("TestDescription2"),
                    DisplayName = LocalizedText.From("TestDisplayName2"),
                    BrowseName = QualifiedName.From("TestBrowseName2"),
                    UserAccessLevel = 1
                }
            ];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                {
                    ArrayOf<DataValue> results = request.NodesToRead
                        .ConvertAll(r =>
                        {
                            if (r.AttributeId == Attributes.NodeClass)
                            {
                                return new DataValue(new Variant("Badclass"));
                            }
                            var value = new DataValue();
                            if (r.NodeId == nodeIds[0])
                            {
                                nodes[0].Read(null!, r.AttributeId, ref value);
                            }
                            else
                            {
                                nodes[1].Read(null!, r.AttributeId, ref value);
                            }
                            return value;
                        });
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = results,
                        DiagnosticInfos = results.ConvertAll(r => new DiagnosticInfo())
                    });
                })
                .Verifiable(Times.Exactly(2));

            // Act
            ResultSet<Node> result = await sut.FetchNodesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results.Count, Is.EqualTo(2));
            Assert.That(Utils.IsEqual(nodes[0], result.Results[0]), Is.False);
            Assert.That(Utils.IsEqual(nodes[1], result.Results[1]), Is.False);
            Assert.That(result.Errors.Count, Is.EqualTo(2));
            Assert.That(result.Errors[0].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
            Assert.That(result.Errors[1].StatusCode, Is.EqualTo(StatusCodes.BadUnexpectedError));
        }

        /// <summary>
        /// L9-7: reading with a NodeClass hint that does not match the node's
        /// real NodeClass threw KeyNotFoundException out of the whole batch
        /// instead of failing just that node.
        /// </summary>
        [Test]
        public async Task FetchNodesAsyncWithMismatchedNodeClassFailsOnlyThatNodeAsync()
        {
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=Object"),
                NodeId.Parse("ns=2;s=Variable")
            ];
            Node[] nodes =
            [
                new ObjectNode
                {
                    NodeId = nodeIds[0],
                    NodeClass = NodeClass.Object,
                    DisplayName = LocalizedText.From("Object"),
                    BrowseName = QualifiedName.From("Object")
                },
                new VariableNode
                {
                    NodeId = nodeIds[1],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType"),
                    DisplayName = LocalizedText.From("Variable"),
                    BrowseName = QualifiedName.From("Variable"),
                    UserAccessLevel = 1
                }
            ];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                {
                    ArrayOf<DataValue> results = request.NodesToRead
                        .ConvertAll(r =>
                        {
                            var value = new DataValue();
                            (r.NodeId == nodeIds[0] ? nodes[0] : nodes[1])
                                .Read(null!, r.AttributeId, ref value);
                            return value;
                        });
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = results,
                        DiagnosticInfos = results.ConvertAll(r => new DiagnosticInfo())
                    });
                });

            ResultSet<Node> result = await sut
                .FetchNodesAsync(null, nodeIds, NodeClass.Variable)
                .ConfigureAwait(false);

            Assert.That(result.Errors.Count, Is.EqualTo(2));
            Assert.That(
                result.Errors[0].StatusCode,
                Is.EqualTo((StatusCode)StatusCodes.BadNodeClassInvalid));
            Assert.That(ServiceResult.IsGood(result.Errors[1]), Is.True);
            Assert.That(result.Results[1].NodeClass, Is.EqualTo(NodeClass.Variable));
        }

        [Test]
        public async Task FetchNodeAsyncShouldHandleCancellation()
        {
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.Is<CancellationToken>(ct => ct.IsCancellationRequested)))
                .ThrowsAsync(new OperationCanceledException())
                .Verifiable(Times.Once);

            await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await sut.FetchNodeAsync(null, nodeId, ct: cts.Token).ConfigureAwait(false));
        }

        [Test]
        public async Task FetchNodesAsyncShouldHandleCancellation()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.Is<CancellationToken>(ct => ct.IsCancellationRequested)))
                .ThrowsAsync(new OperationCanceledException())
                .Verifiable(Times.Once);

            await Assert.ThrowsAsync<OperationCanceledException>(async () => _ = await sut.FetchNodesAsync(
                null,
                nodeIds,
                NodeClass.Unspecified,
                ct: cts.Token).ConfigureAwait(false));
        }

        [Test]
        public async Task FetchNodeAsyncShouldProcessDiagnosticInfoAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            var node = new VariableNode
            {
                NodeId = nodeId,
                NodeClass = NodeClass.Variable,
                AccessLevel = 1,
                DataType = NodeId.Parse("ns=2;s=TestDataType"),
                Description = LocalizedText.From("TestDescription"),
                DisplayName = LocalizedText.From("TestDisplayName"),
                BrowseName = QualifiedName.From("TestBrowseName"),
                UserAccessLevel = 1
            };

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                {
                    ArrayOf<DataValue> results = request.NodesToRead
                        .ConvertAll(r =>
                        {
                            var value = new DataValue();
                            node.Read(null!, r.AttributeId, ref value);
                            return value;
                        });
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = results,
                        DiagnosticInfos = results.ConvertAll(_ => new DiagnosticInfo())
                    });
                })
                .Verifiable(Times.Once);

            // Act
            Node result = await sut.FetchNodeAsync(null, nodeId).ConfigureAwait(false);

            // Assert
            Assert.That(Utils.IsEqual(node, result), Is.True);

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchNodesAsyncShouldProcessDiagnosticInfoAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            VariableNode[] nodes =
            [
                new VariableNode
                {
                    NodeId = nodeIds[0],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType1"),
                    Description = LocalizedText.From("TestDescription1"),
                    DisplayName = LocalizedText.From("TestDisplayName1"),
                    BrowseName = QualifiedName.From("TestBrowseName1"),
                    UserAccessLevel = 1
                },
                new VariableNode
                {
                    NodeId = nodeIds[1],
                    NodeClass = NodeClass.Variable,
                    AccessLevel = 1,
                    DataType = NodeId.Parse("ns=2;s=TestDataType2"),
                    Description = LocalizedText.From("TestDescription2"),
                    DisplayName = LocalizedText.From("TestDisplayName2"),
                    BrowseName = QualifiedName.From("TestBrowseName2"),
                    UserAccessLevel = 1
                }
            ];

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<ReadRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns<ReadRequest, CancellationToken>((request, ct) =>
                {
                    ArrayOf<DataValue> results = request.NodesToRead
                        .ConvertAll(r =>
                        {
                            var value = new DataValue();
                            if (r.NodeId == nodeIds[0])
                            {
                                nodes[0].Read(null!, r.AttributeId, ref value);
                            }
                            else
                            {
                                nodes[1].Read(null!, r.AttributeId, ref value);
                            }
                            return value;
                        });
                    return new ValueTask<IServiceResponse>(new ReadResponse
                    {
                        Results = results,
                        DiagnosticInfos = results.ConvertAll(r => new DiagnosticInfo())
                    });
                })
                .Verifiable(Times.Exactly(2));

            // Act
            ResultSet<Node> result = await sut.FetchNodesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results.Count, Is.EqualTo(2));
            Assert.That(Utils.IsEqual(nodes[0], result.Results[0]), Is.True);
            Assert.That(Utils.IsEqual(nodes[1], result.Results[1]), Is.True);
            Assert.That(result.Errors.Count, Is.EqualTo(2));
            Assert.That(result.Errors.ToList(), Is.All.EqualTo(ServiceResult.Good));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchReferencesAsyncShouldReturnResultSetAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            ArrayOf<ReferenceDescription> references =
            [
                new ReferenceDescription
                {
                    NodeId = ExpandedNodeId.Parse("ns=2;s=TestNode1"),
                    BrowseName = QualifiedName.From("TestBrowseName1"),
                    DisplayName = LocalizedText.From("TestDisplayName1"),
                    NodeClass = NodeClass.Variable
                },
                new ReferenceDescription
                {
                    NodeId = ExpandedNodeId.Parse("ns=2;s=TestNode2"),
                    BrowseName = QualifiedName.From("TestBrowseName2"),
                    DisplayName = LocalizedText.From("TestDisplayName2"),
                    NodeClass = NodeClass.Variable
                }
            ];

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
                            References = references
                        }
                    ],
                    DiagnosticInfos = []
                }))
                .Verifiable(Times.Once);

            // Act
            ArrayOf<ReferenceDescription> result = await sut.FetchReferencesAsync(null, nodeId).ConfigureAwait(false);

            // Assert
            Assert.That(result, Is.EqualTo(references));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchReferencesAsyncShouldReturnEmptyResultSetForEmptyNodeIdsAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeIds = ArrayOf.Empty<NodeId>();

            // Act
            ResultSet<ArrayOf<ReferenceDescription>> result =
                await sut.FetchReferencesAsync(null, nodeIds).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results, Is.Empty);
            Assert.That(result.Errors, Is.Empty);
        }

        [Test]
        public async Task FetchReferencesAsyncShouldReturnErrorsForBadStatusCodesAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            ArrayOf<ReferenceDescription> references =
            [
                new ReferenceDescription
                {
                    NodeId = ExpandedNodeId.Parse("ns=2;s=TestNode1"),
                    BrowseName = QualifiedName.From("TestBrowseName1"),
                    DisplayName = LocalizedText.From("TestDisplayName1"),
                    NodeClass = NodeClass.Variable
                },
                new ReferenceDescription
                {
                    NodeId = ExpandedNodeId.Parse("ns=2;s=TestNode2"),
                    BrowseName = QualifiedName.From("TestBrowseName2"),
                    DisplayName = LocalizedText.From("TestDisplayName2"),
                    NodeClass = NodeClass.Variable
                }
            ];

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
                            References = references,
                            StatusCode = StatusCodes.Bad
                        },
                        new BrowseResult
                        {
                            References = references,
                            StatusCode = StatusCodes.Bad
                        }
                    ],
                    DiagnosticInfos = []
                }))
                .Verifiable(Times.Once);

            // Act
            ResultSet<ArrayOf<ReferenceDescription>> result = await sut.FetchReferencesAsync(null, nodeIds,
                CancellationToken.None).ConfigureAwait(false);

            // Assert
            Assert.That(result.Results.Count, Is.EqualTo(2));
            Assert.That(Utils.IsEqual(result.Results[0], references), Is.True);
            Assert.That(Utils.IsEqual(result.Results[1], references), Is.True);
            Assert.That(result.Errors.Count, Is.EqualTo(2));
            Assert.That(result.Errors[0].StatusCode, Is.EqualTo(StatusCodes.Bad));
            Assert.That(result.Errors[1].StatusCode, Is.EqualTo(StatusCodes.Bad));
        }

        [Test]
        public async Task FetchReferencesAsyncShouldHandleCancellation()
        {
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            ArrayOf<NodeId> nodeIds =
            [
                NodeId.Parse("ns=2;s=TestNode1"),
                NodeId.Parse("ns=2;s=TestNode2")
            ];
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.Is<CancellationToken>(ct => ct.IsCancellationRequested)))
                .ThrowsAsync(new OperationCanceledException())
                .Verifiable(Times.Once);

            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => _ = await sut.FetchReferencesAsync(null, nodeIds, cts.Token).ConfigureAwait(false));
        }

        [Test]
        public async Task FetchReferenceAsyncShouldReturnReferenceDescriptionAsync()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            var reference = new ReferenceDescription
            {
                NodeId = ExpandedNodeId.Parse("ns=2;s=TestNode1"),
                BrowseName = QualifiedName.From("TestBrowseName1"),
                DisplayName = LocalizedText.From("TestDisplayName1"),
                NodeClass = NodeClass.Variable
            };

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
                            References = [reference]
                        }
                    ],
                    DiagnosticInfos = []
                }))
                .Verifiable(Times.Once);

            // Act
            ArrayOf<ReferenceDescription> result = await sut.FetchReferencesAsync(null, nodeId).ConfigureAwait(false);

            // Assert
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0], Is.EqualTo(reference));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchReferenceAsyncShouldThrowServiceResultExceptionForBadStatusCode()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            var reference = new ReferenceDescription
            {
                NodeId = ExpandedNodeId.Parse("ns=2;s=TestNode1"),
                BrowseName = QualifiedName.From("TestBrowseName1"),
                DisplayName = LocalizedText.From("TestDisplayName1"),
                NodeClass = NodeClass.Variable
            };

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IServiceResponse>(new BrowseResponse
                {
                    ResponseHeader = new ResponseHeader { ServiceResult = StatusCodes.Bad },
                    Results =
                    [
                        new BrowseResult
                        {
                            References = [reference]
                        }
                    ],
                    DiagnosticInfos = []
                }))
                .Verifiable(Times.Once);

            // Act
            await Assert.ThrowsAsync<ServiceResultException>(
                async () => await sut.FetchReferencesAsync(null, nodeId).ConfigureAwait(false));

            session.Channel.Verify();
        }

        [Test]
        public async Task FetchReferenceAsyncShouldHandleCancellation()
        {
            // Arrange
            using var session = SessionMock.Create();
            var sut = new NodeCacheContext(session);
            var nodeId = NodeId.Parse("ns=2;s=TestNode");
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            session.Channel
                .Setup(c => c.SendRequestAsync(
                    It.IsAny<BrowseRequest>(),
                    It.Is<CancellationToken>(ct => ct.IsCancellationRequested)))
                .ThrowsAsync(new OperationCanceledException())
                .Verifiable(Times.Once);

            await Assert.ThrowsAsync<OperationCanceledException>(
                async () => await sut.FetchReferencesAsync(null, nodeId, cts.Token).ConfigureAwait(false));
        }
    }
}
