// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Ua = Opc.Ua;

namespace Opc.Ua.AI.Tests
{
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// CTT-AiModelManagement-01: checks native ObjectType ancestry and abstractness in the staged model.
        /// </summary>
        [Test]
        [Category("Integration")]
        public async Task StagedAiObjectTypesMatchFrozenHierarchyAsync()
        {
            if (TestContext.Parameters["PhysicalAiC1ExactModel"] != "true")
            {
                Assert.Ignore("Requires the staged C1 model and its independently derived type oracle.");
            }

            string? oraclePath = Environment.GetEnvironmentVariable("OPCUA_PHYSICAL_AI_TYPES_ORACLE");
            Assert.That(oraclePath, Is.Not.Null.And.Not.Empty, "The staged run requires the frozen type oracle.");
            byte[] oracle = File.ReadAllBytes(oraclePath!);
            const string oracleHash = "AFF50D61A0FBB44E08132F2459A649B893F67674D1B01183F57479F88036985E";
            Assert.That(CoreUtils.ToHexString(SHA256.HashData(oracle)), Is.EqualTo(oracleHash).IgnoreCase);
            string[] rows = Encoding.UTF8.GetString(oracle).Split(['\n'], StringSplitOptions.RemoveEmptyEntries);
            await WithReadOnlyAiSessionAsync((session, ct) => VerifyStagedAiTypesAsync(session, rows, ct))
                .ConfigureAwait(false);
        }

        private static async Task VerifyStagedAiTypesAsync(ISession session, string[] rows, CancellationToken ct)
        {
            const string test = "CTT-AiModelManagement-01";
            ReadResponse namespaceRead = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                [new ReadValueId { NodeId = Ua.VariableIds.Server_NamespaceArray, AttributeId = Attributes.Value }],
                ct).ConfigureAwait(false);
            Assert.That(namespaceRead.Results.Count, Is.EqualTo(1));
            Assert.That(namespaceRead.Results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(namespaceRead.Results[0].WrappedValue.TryGetValue(out ArrayOf<string> namespaces), Is.True);
            var namespaceList = namespaces.ToList();
            var indexes = new Dictionary<string, ushort>(StringComparer.Ordinal)
            {
                ["core"] = ResolveTypeNamespace(namespaceList, "http://opcfoundation.org/UA/"),
                ["cloud"] = ResolveTypeNamespace(namespaceList, "http://opcfoundation.org/UA/xRegistry/"),
                ["ai"] = ResolveTypeNamespace(namespaceList, "http://opcfoundation.org/UA/AI/")
            };
            Assert.That(indexes["core"], Is.Zero);
            TestContext.Out.WriteLine($"{test}/session endpoint={session.ConfiguredEndpoint.EndpointUrl}; " +
                $"security={session.ConfiguredEndpoint.Description.SecurityMode}; " +
                $"user={session.Identity.DisplayName}; " +
                $"NamespaceArray={string.Join(",", indexes.Values.Select(index => $"{index}:{namespaces[index]}"))}");

            Dictionary<NodeId, ExpectedAiType> oracle = rows.Select(row =>
            {
                string[] fields = row.Split('|');
                NodeId id = ResolveTypeId(indexes, fields[0], fields[1]);
                return new ExpectedAiType(fields[0], id, new QualifiedName(fields[2], id.NamespaceIndex),
                    ResolveTypeId(indexes, fields[3], fields[4]), bool.Parse(fields[5]));
            }).ToDictionary(type => type.Id);
            Assert.That(oracle.Values.Count(type => type.Scope == "ai"), Is.EqualTo(23));
            ExpectedAiType root = oracle.Values.Single(type => type.Parent.IsNull);
            Assert.That(root.Name.Name, Is.EqualTo("BaseObjectType"));

            ExpectedAiType[] types = [.. oracle.Values.OrderBy(type => TypeDepth(type, oracle))];
            NodeId[] parents = [.. types.Select(type => type.Parent).Where(parent => !parent.IsNull).Distinct()];
            NodeId[] children = [.. types.Where(type => !type.Parent.IsNull).Select(type => type.Id)];
            Dictionary<NodeId, BrowseResult> forward = await BrowseTypeEdgesAsync(
                session, parents, BrowseDirection.Forward, ct).ConfigureAwait(false);
            Dictionary<NodeId, BrowseResult> inverse = await BrowseTypeEdgesAsync(
                session, children, BrowseDirection.Inverse, ct).ConfigureAwait(false);
            ReadResponse attributes = await session.ReadAsync(null, 0, TimestampsToReturn.Neither,
                types.Select(type => new ReadValueId { NodeId = type.Id, AttributeId = Attributes.IsAbstract })
                    .ToArrayOf(), ct).ConfigureAwait(false);
            Assert.That(attributes.Results.Count, Is.EqualTo(types.Length));

            var paths = new Dictionary<NodeId, string> { [root.Id] = $"{root.Name}({root.Id})" };
            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < types.Length; i++)
                {
                    ExpectedAiType type = types[i];
                    DataValue attribute = attributes.Results[i];
                    bool scalarBoolean = attribute.WrappedValue.TryGetValue(out bool isAbstract);
                    Assert.That(attribute.StatusCode, Is.EqualTo(StatusCodes.Good), $"{type.Name}: IsAbstract status");
                    Assert.That(scalarBoolean, Is.True, $"{type.Name}: IsAbstract must be a Boolean");
                    Assert.That(isAbstract, Is.EqualTo(type.IsAbstract), $"{type.Name}: IsAbstract value");

                    string parentObservation = "none (BaseObjectType)";
                    string browseStatuses = "none (BaseObjectType)";
                    if (!type.Parent.IsNull)
                    {
                        BrowseResult forwardResult = forward[type.Parent];
                        BrowseResult inverseResult = inverse[type.Id];
                        CheckTypeBrowse(forwardResult, BrowseDirection.Forward, type.Parent);
                        CheckTypeBrowse(inverseResult, BrowseDirection.Inverse, type.Id);
                        browseStatuses = $"{forwardResult.StatusCode},{inverseResult.StatusCode}";
                        ReferenceDescription[] matches = [.. forwardResult.References.ToList().Where(
                            reference => reference.BrowseName == type.Name)];
                        Assert.That(matches, Has.Length.EqualTo(1), $"{type.Name}: forward HasSubtype");
                        if (matches.Length == 1 && CheckTypeTarget(session, matches[0], type) &&
                            paths.TryGetValue(type.Parent, out string? parentPath))
                        {
                            paths.Add(type.Id, $"{parentPath}/{DescribeTypeTarget(matches[0])}");
                        }
                        Assert.That(paths.ContainsKey(type.Id), Is.True, $"{type.Name}: path from BaseObjectType");

                        ArrayOf<ReferenceDescription> references = inverseResult.References;
                        Assert.That(references.Count, Is.EqualTo(1), $"{type.Name}: inverse HasSubtype");
                        if (references.Count == 1)
                        {
                            CheckTypeTarget(session, references[0], oracle[type.Parent]);
                        }
                        parentObservation = string.Join(",", references.ToList().Select(DescribeTypeTarget));
                    }
                    string forwardPath = paths.TryGetValue(type.Id, out string? path) ? path : "unresolved";
                    TestContext.Out.WriteLine($"{test}/type scope={type.Scope}; qualified={type.Name}; id={type.Id}; " +
                        $"forward={forwardPath}; inverse={parentObservation}; browseStatus={browseStatuses}; " +
                        $"IsAbstract={(scalarBoolean ? isAbstract.ToString() : "not Boolean")}; " +
                        $"status={attribute.StatusCode}");
                }
            }
        }

        private static ushort ResolveTypeNamespace(List<string> namespaceList, string uri)
        {
            Assert.That(namespaceList.Count(entry => entry == uri), Is.EqualTo(1), uri);
            return checked((ushort)namespaceList.IndexOf(uri));
        }

        private static NodeId ResolveTypeId(Dictionary<string, ushort> indexes, string scope, string numericId)
        {
            return scope.Length == 0 ? NodeId.Null :
                new NodeId(uint.Parse(numericId, CultureInfo.InvariantCulture), indexes[scope]);
        }

        private static int TypeDepth(ExpectedAiType type, Dictionary<NodeId, ExpectedAiType> oracle)
        {
            int depth = 0;
            while (!type.Parent.IsNull)
            {
                type = oracle[type.Parent];
                depth++;
            }
            return depth;
        }

        private static async Task<Dictionary<NodeId, BrowseResult>> BrowseTypeEdgesAsync(
            ISession session, NodeId[] nodes, BrowseDirection direction, CancellationToken ct)
        {
            BrowseResponse response = await session.BrowseAsync(null, null, 0, nodes.Select(id => new BrowseDescription
            {
                NodeId = id,
                BrowseDirection = direction,
                ReferenceTypeId = Ua.ReferenceTypeIds.HasSubtype,
                IncludeSubtypes = false,
                ResultMask = (uint)BrowseResultMask.All
            }).ToArrayOf(), ct).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(nodes.Length));
            return nodes.Select((node, index) => (node, result: response.Results[index]))
                .ToDictionary(pair => pair.node, pair => pair.result);
        }

        private static void CheckTypeBrowse(BrowseResult result, BrowseDirection direction, NodeId node)
        {
            string description = $"{direction} HasSubtype on {node}";
            Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), description);
            Assert.That(result.ContinuationPoint.IsNull || result.ContinuationPoint.IsEmpty, Is.True, description);
            Assert.That(result.References.ToList().All(reference =>
                reference.ReferenceTypeId == Ua.ReferenceTypeIds.HasSubtype &&
                reference.IsForward == (direction == BrowseDirection.Forward)), Is.True, description);
        }

        private static bool CheckTypeTarget(ISession session, ReferenceDescription actual, ExpectedAiType expected)
        {
            Assert.That(actual.NodeClass, Is.EqualTo(NodeClass.ObjectType), expected.Name.ToString());
            Assert.That(actual.BrowseName, Is.EqualTo(expected.Name));
            NodeId target = LocalDiscoveryTarget(actual.NodeId, session);
            Assert.That(target, Is.EqualTo(expected.Id), expected.Name.ToString());
            return target == expected.Id && actual.NodeClass == NodeClass.ObjectType &&
                actual.BrowseName == expected.Name;
        }

        private static string DescribeTypeTarget(ReferenceDescription target)
        {
            return $"{target.BrowseName}({target.NodeId})";
        }

        private sealed record ExpectedAiType(
            string Scope,
            NodeId Id,
            QualifiedName Name,
            NodeId Parent,
            bool IsAbstract);
    }
}
