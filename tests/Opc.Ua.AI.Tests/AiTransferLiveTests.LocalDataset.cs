// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Opc.Ua.AI.Client;
using Opc.Ua.AI.Server;
using Opc.Ua.Client;
using Opc.Ua.Server.TestFramework;
using IServerContext = Opc.Ua.Server.IServerContext;
using IServerInternal = Opc.Ua.Server.IServerInternal;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// An unconfigured server does not materialize the optional Datasets folder.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task LocalDatasetIsNotPublishedWithoutApplicationEvidenceAsync()
        {
            return WithOwnedAiSessionsAsync(async (owner, _, _, telemetry, ct) =>
            {
                var client = new AIClient(owner, telemetry);
                NodeId folder = await client.Operations.ResolveChildAsync(client.AIRootId, BrowseNames.Datasets, ct)
                    .ConfigureAwait(false);
                Assert.That(folder.IsNull, Is.True);
            });
        }

        /// <summary>
        /// The exact immutable Dataset is visible only to its current owner, not after revocation.
        /// </summary>
        [Test]
        [Category("Integration")]
        public Task LocalDatasetPublishesExactOwnerMetadataAndDeniesStaleAuthorityAsync()
        {
            byte[] bytes = Encoding.UTF8.GetBytes(k_datasetArtifact);
            byte[] expected = ComputeFixtureSha256(bytes);
            Assert.That(CoreUtils.ToHexString(expected),
                Is.EqualTo("394AD85F5F13CA2965C3020C5F98C8C8DB1F2386715B4C44BB7E451984DC4176"));
            AILocalDatasetPublication publication =
                DatasetPublication(ByteString.From(bytes), ByteString.From(expected));
            Array.Clear(bytes, 0, bytes.Length);
            Array.Clear(expected, 0, expected.Length);
            return WithOwnedAiSessionsAsync(VerifyAsync, services => services.AddSingleton(publication));

            async Task VerifyAsync(ISession owner, ISession foreign, IServerContext server, ITelemetryContext telemetry,
                CancellationToken ct)
            {
                var client = new AIClient(owner, telemetry);
                NodeId folder = await client.Operations.ResolveChildAsync(client.AIRootId, BrowseNames.Datasets, ct)
                    .ConfigureAwait(false);
                Assert.That(folder.IsNull, Is.False);

                ArrayOf<ReferenceDescription> instances = await BrowseLocalDatasetFolderAsync(owner, folder, ct)
                    .ConfigureAwait(false);
                Assert.That(instances.Count, Is.EqualTo(1));
                Assert.That(ExpandedNodeId.ToNodeId(instances[0].TypeDefinition, owner.NamespaceUris),
                    Is.EqualTo(ExpandedNodeId.ToNodeId(ObjectTypeIds.DatasetType, owner.NamespaceUris)));
                string? datasetBrowseName = instances[0].BrowseName.Name;
                Assert.That(datasetBrowseName, Is.EqualTo("LocalDataset"));
                NodeId datasetId = ExpandedNodeId.ToNodeId(instances[0].NodeId, owner.NamespaceUris);
                (_, Opc.Ua.Server.IAsyncNodeManager? manager) = await ((IServerInternal)server).NodeManager
                    .GetManagerHandleAsync(datasetId, ct).ConfigureAwait(false);
                Assert.That(manager, Is.InstanceOf<AINodeManager>());
                var ai = (AINodeManager)manager!;
                Assert.That(ai.IndexedNode(datasetId), Is.InstanceOf<DatasetState>());
                Assert.That(ai.CountIndexed<DatasetState>(), Is.EqualTo(1));

                string[] names =
                [
                    BrowseNames.DatasetId, BrowseNames.Version, BrowseNames.SourceKind, BrowseNames.SampleCount,
                    BrowseNames.Digest
                ];
                ArrayOf<NodeId> resolved = await client.Operations.ResolveChildrenAsync(datasetId, names, ct)
                    .ConfigureAwait(false);
                Assert.That(resolved.Count, Is.EqualTo(names.Length));
                NodeId[] fields = resolved.ToArray()!;
                Assert.That(fields.Distinct().Count(), Is.EqualTo(names.Length));
                Assert.That(fields.All(id => !id.IsNull), Is.True);
                ReadValueId[] values = fields.Select(id => new ReadValueId
                {
                    NodeId = id,
                    AttributeId = Attributes.Value
                }).ToArray();
                ReadResponse read = await owner.ReadAsync(null, 0, TimestampsToReturn.Neither, values.ToArrayOf(), ct)
                    .ConfigureAwait(false);
                Assert.That(read.Results.Count, Is.EqualTo(fields.Length));
                DataValue[] metadata = read.Results.ToArray()!;
                Assert.That(metadata.Select(value => value.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(metadata.Select(value => value.WrappedValue), Is.EqualTo(new[]
                {
                    Variant.From("fixture:synthetic-pump-vibration"),
                    Variant.From("run-01"),
                    Variant.From((int)DatasetSourceEnum.Synthetic),
                    Variant.From(3UL),
                    Variant.From(ByteString.From(ComputeFixtureSha256(Encoding.UTF8.GetBytes(k_datasetArtifact))))
                }));
                ReadResponse types = await owner.ReadAsync(null, 0, TimestampsToReturn.Neither, fields.Select(id =>
                    new ReadValueId { NodeId = id, AttributeId = Attributes.DataType }).ToArrayOf(), ct)
                    .ConfigureAwait(false);
                Assert.That(types.Results.Count, Is.EqualTo(fields.Length));
                DataValue[] dataTypes = types.Results.ToArray()!;
                Assert.That(dataTypes.Select(value => value.StatusCode), Is.All.EqualTo(StatusCodes.Good));
                Assert.That(dataTypes.Select(value => value.WrappedValue), Is.EqualTo(new[]
                {
                    Variant.From(Ua.DataTypeIds.String),
                    Variant.From(Ua.DataTypeIds.String),
                    Variant.From(ExpandedNodeId.ToNodeId(DataTypeIds.DatasetSourceEnum, owner.NamespaceUris)),
                    Variant.From(Ua.DataTypeIds.UInt64),
                    Variant.From(Ua.DataTypeIds.ByteString)
                }));
                WriteResponse write = await owner.WriteAsync(null,
                    [
                        new WriteValue
                        {
                            NodeId = fields[1],
                            AttributeId = Attributes.Value,
                            Value = new DataValue("other")
                        }
                    ], ct).ConfigureAwait(false);
                Assert.That(write.Results[0], Is.EqualTo(StatusCodes.BadNotWritable));

                await AssertDeniedAsync(foreign).ConfigureAwait(false);
                NodeState version = ai.IndexedNode(fields[1])!;
                ArrayOf<RolePermissionType> originalPermissions = version.RolePermissions;
                version.RolePermissions =
                    [new RolePermissionType { RoleId = Ua.ObjectIds.WellKnownRole_Anonymous, Permissions = 0 }];
                try
                {
                    ReadResponse deniedVersion = await owner.ReadAsync(null, 0, TimestampsToReturn.Neither,
                        [values[1]], ct).ConfigureAwait(false);
                    Assert.That(deniedVersion.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                    Assert.That(deniedVersion.Results[0].WrappedValue.IsNull, Is.True);
                }
                finally
                {
                    version.RolePermissions = originalPermissions;
                }

                var liveOwner = ((IServerInternal)server).SessionManager.GetSessions()
                    .Single(session => session.Id == owner.SessionId);
                IUserIdentity original = liveOwner.EffectiveIdentity;
                TestSessions.RefreshEffectiveIdentity(liveOwner, new UserIdentity());
                try
                {
                    await AssertDeniedAsync(owner).ConfigureAwait(false);
                }
                finally
                {
                    TestSessions.RefreshEffectiveIdentity(liveOwner, original);
                }

                await AssertDatasetStartupRefusedAsync(publication, StatusCodes.BadInvalidState,
                    "already belongs to a node manager")
                    .ConfigureAwait(false);
                Assert.That((await BrowseLocalDatasetFolderAsync(owner, folder, ct).ConfigureAwait(false)).Count,
                    Is.EqualTo(1), "A foreign manager's refusal must not revoke the active owner.");

                publication.Revoke();
                await AssertDeniedAsync(owner).ConfigureAwait(false);
                NodeId jobs = await client.GetJobsFolderIdAsync(ct).ConfigureAwait(false);
                Assert.That(jobs.IsNull, Is.False);
                Assert.That((await BrowseLocalDatasetFolderAsync(owner, jobs, ct).ConfigureAwait(false)).Count,
                    Is.Zero);
                Assert.That(ai.LearningJobId.IsNull, Is.True);
                Assert.That(ai.CountIndexed<LearningJobState>(), Is.Zero);
                Assert.That(ai.CountIndexed<InferenceJobState>(), Is.Zero);

                async Task AssertDeniedAsync(ISession denied)
                {
                    Assert.That((await BrowseLocalDatasetFolderAsync(denied, folder, ct).ConfigureAwait(false)).Count,
                        Is.Zero);
                    BrowseResponse browse = await denied.BrowseAsync(null, null, 0,
                        [
                            new BrowseDescription
                            {
                                NodeId = datasetId,
                                BrowseDirection = BrowseDirection.Forward,
                                ReferenceTypeId = Ua.ReferenceTypeIds.HasProperty,
                                IncludeSubtypes = true,
                                ResultMask = (uint)BrowseResultMask.All
                            }
                        ], ct).ConfigureAwait(false);
                    Assert.That(browse.Results.Count, Is.EqualTo(1));
                    Assert.That(browse.Results[0].StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                    Assert.That(browse.Results[0].References.Count, Is.Zero);

                    var deniedClient = new AIClient(denied, telemetry);
                    NodeId viaPath = await deniedClient.Operations.ResolveChildAsync(
                        folder, datasetBrowseName!, ct).ConfigureAwait(false);
                    Assert.That(viaPath.IsNull, Is.True);
                    ArrayOf<NodeId> deniedFields = await deniedClient.Operations.ResolveChildrenAsync(
                        datasetId, names, ct).ConfigureAwait(false);
                    Assert.That(deniedFields.Count, Is.EqualTo(names.Length));
                    foreach (NodeId deniedField in deniedFields)
                    {
                        Assert.That(deniedField.IsNull, Is.True);
                    }

                    ReadValueId[] requests =
                    [
                        new ReadValueId { NodeId = datasetId, AttributeId = Attributes.BrowseName },
                        .. values,
                        .. fields.Select(id => new ReadValueId { NodeId = id, AttributeId = Attributes.DataType })
                    ];
                    ReadResponse response = await denied.ReadAsync(null, 0, TimestampsToReturn.Neither,
                        requests.ToArrayOf(), ct).ConfigureAwait(false);
                    Assert.That(response.Results.Count, Is.EqualTo(requests.Length));
                    foreach (DataValue result in response.Results)
                    {
                        Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                        Assert.That(result.WrappedValue.IsNull, Is.True);
                    }
                }
            }
        }

        /// <summary>
        /// A withdrawn publication never becomes current, and conflicting expected bytes fail startup.
        /// </summary>
        [TestCase(false, TestName = "LocalDatasetRefusesRevokedPublicationAtStartup")]
        [TestCase(true, TestName = "LocalDatasetRefusesConflictingArtifactDigestAtStartup")]
        [Category("Integration")]
        public Task LocalDatasetRejectsNoncurrentOrConflictingEvidenceAsync(bool conflictingDigest)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(k_datasetArtifact);
            AILocalDatasetPublication publication = DatasetPublication(ByteString.From(bytes),
                ByteString.From(conflictingDigest ? new byte[32] : ComputeFixtureSha256(bytes)));
            if (!conflictingDigest)
            {
                publication.Revoke();
            }
            return conflictingDigest
                ? AssertDatasetStartupRefusedAsync(publication, StatusCodes.BadConfigurationError,
                    "does not match the expected SHA-256")
                : AssertDatasetStartupRefusedAsync(publication, StatusCodes.BadInvalidState,
                    "publication was revoked");
        }

        /// <summary>
        /// An invalid provenance enum or empty artifact cannot be injected.
        /// </summary>
        [Test]
        public void LocalDatasetRejectsInvalidMetadataAndMissingArtifact()
        {
            Assert.That(() => new AILocalDatasetPublication("id", "v1", (DatasetSourceEnum)int.MaxValue, 1,
                k_readOnlyFixtureOwner, ByteString.From(new byte[] { 1 }), ByteString.From(new byte[32])),
                Throws.TypeOf<ArgumentOutOfRangeException>().With.Property("ParamName").EqualTo("sourceKind"));
            Assert.That(() => DatasetPublication(ByteString.Empty, ByteString.From(new byte[32])),
                Throws.TypeOf<ArgumentException>().With.Property("ParamName").EqualTo("artifact"));
        }

        private static AILocalDatasetPublication DatasetPublication(ByteString artifact, ByteString sha256)
        {
            return new AILocalDatasetPublication("fixture:synthetic-pump-vibration", "run-01",
                DatasetSourceEnum.Synthetic, 3, k_readOnlyFixtureOwner, artifact, sha256);
        }

        private static byte[] ComputeFixtureSha256(byte[] bytes)
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            sha256.AppendData(bytes);
            return sha256.GetHashAndReset();
        }

        private static async Task<ArrayOf<ReferenceDescription>> BrowseLocalDatasetFolderAsync(
            ISession session, NodeId folder, CancellationToken ct)
        {
            (ArrayOf<ArrayOf<ReferenceDescription>> results, ArrayOf<ServiceResult> errors) =
                await session.ManagedBrowseAsync(null, null, [folder], 0, BrowseDirection.Forward,
                    Ua.ReferenceTypeIds.HierarchicalReferences, true, (uint)NodeClass.Object, ct).ConfigureAwait(false);
            Assert.That(errors.Count, Is.EqualTo(1));
            Assert.That(ServiceResult.IsGood(errors[0]), Is.True);
            return results[0];
        }

        private static async Task AssertDatasetStartupRefusedAsync(
            AILocalDatasetPublication publication,
            StatusCode status,
            string reason)
        {
            await Assert.ThatAsync(() => WithOwnedAiSessionsAsync(
                    static (_, _, _, _, _) => throw new AssertionException("Unexpected Dataset host startup."),
                    services => services.AddSingleton(publication)),
                Throws.TypeOf<ServiceResultException>()
                    .With.Property(nameof(ServiceResultException.StatusCode)).EqualTo(status)
                    .And.Property(nameof(Exception.InnerException))
                        .Property(nameof(Exception.Message)).Contains(reason))
                .ConfigureAwait(false);
        }

        private const string k_datasetArtifact = "sample,vibration_mm_s\n1,0.14\n2,0.21\n3,0.19\n";
    }
}
