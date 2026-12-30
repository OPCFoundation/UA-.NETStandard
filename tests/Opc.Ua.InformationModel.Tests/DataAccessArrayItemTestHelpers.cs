// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Shared service helpers for the Data Access ArrayItemType compliance tests
    /// (suite 3335). All helpers use raw services on the given session.
    /// </summary>
    internal static class DataAccessArrayItemTestHelpers
    {
        public const string YArray = "YArray";
        public const string XYArray = "XYArray";
        public const string Image = "Image";
        public const string Cube = "Cube";
        public const string NDimension = "NDimension";

        public static readonly string[] ArrayItemMandatoryProperties =
        [
            BrowseNames.EURange,
            BrowseNames.EngineeringUnits,
            BrowseNames.Title,
            BrowseNames.AxisScaleType
        ];

        /// <summary>
        /// Returns the NodeId of the reference server ArrayItemType instance.
        /// </summary>
        public static NodeId ItemId(ISession session, string item)
        {
            return ExpandedNodeId.ToNodeId(
                new ExpandedNodeId(
                    "DataAccess_ArrayItemType_" + item,
                    Constants.ReferenceServerNamespaceUri),
                session.NamespaceUris);
        }

        /// <summary>
        /// The axis definition Properties that the subtype adds to ArrayItemType.
        /// </summary>
        public static string[] AxisProperties(string item)
        {
            return item switch
            {
                YArray or XYArray => [BrowseNames.XAxisDefinition],
                Image => [BrowseNames.XAxisDefinition, BrowseNames.YAxisDefinition],
                Cube =>
                [
                    BrowseNames.XAxisDefinition,
                    BrowseNames.YAxisDefinition,
                    BrowseNames.ZAxisDefinition
                ],
                NDimension => [BrowseNames.AxisDefinition],
                _ => throw new ArgumentOutOfRangeException(nameof(item))
            };
        }

        /// <summary>
        /// All mandatory Properties of the subtype (ArrayItemType ones plus axis ones).
        /// </summary>
        public static string[] MandatoryProperties(string item)
        {
            return [.. ArrayItemMandatoryProperties, .. AxisProperties(item)];
        }

        /// <summary>
        /// The Properties whose change sets the SemanticsChanged bit (Part 8 5.3.4).
        /// InstrumentRange is optional and therefore not listed.
        /// </summary>
        public static string[] SemanticProperties(string item)
        {
            return
            [
                BrowseNames.EURange,
                BrowseNames.EngineeringUnits,
                BrowseNames.Title,
                .. AxisProperties(item)
            ];
        }

        public static NodeId TypeDefinition(string item)
        {
            return item switch
            {
                YArray => VariableTypeIds.YArrayItemType,
                XYArray => VariableTypeIds.XYArrayItemType,
                Image => VariableTypeIds.ImageItemType,
                Cube => VariableTypeIds.CubeItemType,
                NDimension => VariableTypeIds.NDimensionArrayItemType,
                _ => throw new ArgumentOutOfRangeException(nameof(item))
            };
        }

        public static async Task<DataValue> ReadAsync(
            ISession session,
            NodeId nodeId,
            uint attributeId = Attributes.Value,
            string? indexRange = null)
        {
            ReadResponse response = await session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Both,
                new ReadValueId[]
                {
                    new()
                    {
                        NodeId = nodeId,
                        AttributeId = attributeId,
                        IndexRange = indexRange
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        public static async Task<List<DataValue>> ReadManyAsync(
            ISession session,
            IReadOnlyList<ReadValueId> nodesToRead)
        {
            ReadResponse response = await session.ReadAsync(
                null,
                0,
                TimestampsToReturn.Both,
                nodesToRead.ToArray().ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(nodesToRead.Count));
            return [.. response.Results];
        }

        public static async Task<StatusCode> WriteAsync(
            ISession session,
            NodeId nodeId,
            Variant value,
            string? indexRange = null)
        {
            WriteResponse response = await session.WriteAsync(
                null,
                new WriteValue[]
                {
                    new()
                    {
                        NodeId = nodeId,
                        AttributeId = Attributes.Value,
                        IndexRange = indexRange,
                        Value = new DataValue(value)
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            return response.Results[0];
        }

        public static async Task<List<ReferenceDescription>> BrowseForwardAsync(
            ISession session,
            NodeId nodeId)
        {
            BrowseResponse response = await session.BrowseAsync(
                null,
                null,
                0,
                new BrowseDescription[]
                {
                    new()
                    {
                        NodeId = nodeId,
                        BrowseDirection = BrowseDirection.Forward,
                        ReferenceTypeId = ReferenceTypeIds.References,
                        IncludeSubtypes = true,
                        NodeClassMask = 0,
                        ResultMask = (uint)BrowseResultMask.All
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(
                StatusCode.IsGood(response.Results[0].StatusCode),
                Is.True,
                $"Browse of {nodeId} failed: {response.Results[0].StatusCode}");
            return response.Results[0].References == default!
                ? []
                : [.. response.Results[0].References];
        }

        /// <summary>
        /// Resolves the NodeIds of the given Properties of an item with one
        /// TranslateBrowsePathsToNodeIds call. Missing Properties map to null.
        /// </summary>
        public static async Task<Dictionary<string, BrowsePathResult>> TranslatePropertiesAsync(
            ISession session,
            NodeId nodeId,
            IReadOnlyList<string> propertyNames)
        {
            var paths = new List<BrowsePath>();
            foreach (string name in propertyNames)
            {
                paths.Add(new BrowsePath
                {
                    StartingNode = nodeId,
                    RelativePath = new RelativePath
                    {
                        Elements = new RelativePathElement[]
                        {
                            new()
                            {
                                ReferenceTypeId = ReferenceTypeIds.HasProperty,
                                IsInverse = false,
                                IncludeSubtypes = true,
                                TargetName = new QualifiedName(name)
                            }
                        }.ToArrayOf()
                    }
                });
            }

            TranslateBrowsePathsToNodeIdsResponse response =
                await session.TranslateBrowsePathsToNodeIdsAsync(
                    null,
                    paths.ToArray().ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(propertyNames.Count));

            var result = new Dictionary<string, BrowsePathResult>(StringComparer.Ordinal);
            for (int ii = 0; ii < propertyNames.Count; ii++)
            {
                result[propertyNames[ii]] = response.Results[ii];
            }
            return result;
        }

        /// <summary>
        /// Resolves the NodeId of one Property; fails the test if it is missing.
        /// </summary>
        public static async Task<NodeId> GetPropertyIdAsync(
            ISession session,
            NodeId nodeId,
            string propertyName)
        {
            Dictionary<string, BrowsePathResult> results = await TranslatePropertiesAsync(
                session, nodeId, [propertyName]).ConfigureAwait(false);
            BrowsePathResult result = results[propertyName];
            Assert.That(
                StatusCode.IsGood(result.StatusCode) && result.Targets.Count > 0,
                Is.True,
                $"Property {propertyName} of {nodeId} not found: {result.StatusCode}");
            return ExpandedNodeId.ToNodeId(result.Targets[0].TargetId, session.NamespaceUris);
        }

        /// <summary>
        /// A numeric array value, flattened in row-major order.
        /// </summary>
        public sealed class NumericArray
        {
            public NumericArray(double[] values, int[] dimensions)
            {
                Values = values;
                Dimensions = dimensions;
            }

            public double[] Values { get; }

            public int[] Dimensions { get; }

            public int Rank => Dimensions.Length;

            public NumericArray Clone()
            {
                return new NumericArray(
                    (double[])Values.Clone(),
                    (int[])Dimensions.Clone());
            }

            public Variant ToVariant()
            {
                return Rank == 1
                    ? Variant.From(Values.ToArrayOf())
                    : Variant.From(Values.ToMatrixOf(Dimensions));
            }

            /// <summary>
            /// Returns the IndexRange that selects the element with the flat index.
            /// </summary>
            public string IndexRangeOf(int flatIndex)
            {
                int[] indexes = IndexesOf(flatIndex);
                return string.Join(
                    ",",
                    indexes.Select(i => i.ToString(CultureInfo.InvariantCulture)));
            }

            public int[] IndexesOf(int flatIndex)
            {
                int[] indexes = new int[Rank];
                int remainder = flatIndex;
                for (int ii = Rank - 1; ii >= 0; ii--)
                {
                    indexes[ii] = remainder % Dimensions[ii];
                    remainder /= Dimensions[ii];
                }
                return indexes;
            }

            public int FlatIndexOf(params int[] indexes)
            {
                int flat = 0;
                for (int ii = 0; ii < Rank; ii++)
                {
                    flat = (flat * Dimensions[ii]) + indexes[ii];
                }
                return flat;
            }

            /// <summary>
            /// A variant with one element, shaped like a sub-range of this array
            /// (an array of one for one dimension, a 1x..x1 matrix otherwise).
            /// </summary>
            public Variant SingleElement(double value)
            {
                return Rank == 1
                    ? Variant.From(new[] { value }.ToArrayOf())
                    : Variant.From(new[] { value }.ToMatrixOf(Enumerable.Repeat(1, Rank).ToArray()));
            }
        }

        /// <summary>
        /// Decodes a numeric (Double) one- or multi-dimensional array value.
        /// </summary>
        public static NumericArray ToNumericArray(Variant value)
        {
            if (value.TryGetValue(out ArrayOf<double> array))
            {
                return new NumericArray(array.ToArray()!, [array.Count]);
            }
            if (value.TryGetValue(out MatrixOf<double> matrix))
            {
                return new NumericArray(matrix.Span.ToArray(), matrix.Dimensions);
            }
            Assert.Fail($"Value is not a Double array: {value.TypeInfo} {value}");
            return null!;
        }

        public static async Task<NumericArray> ReadNumericAsync(
            ISession session,
            NodeId nodeId,
            string? indexRange = null)
        {
            DataValue dv = await ReadAsync(session, nodeId, Attributes.Value, indexRange)
                .ConfigureAwait(false);
            Assert.That(
                StatusCode.IsGood(dv.StatusCode),
                Is.True,
                $"Read of {nodeId} [{indexRange}] failed: {dv.StatusCode}");
            return ToNumericArray(dv.WrappedValue);
        }

        public static XVType[] ToXvArray(Variant value)
        {
            if (value.TryGetStructure(out ArrayOf<XVType> array))
            {
                return array.ToArray()!;
            }
            if (value.TryGetStructure(out MatrixOf<XVType> matrix))
            {
                return matrix.Span.ToArray();
            }
            Assert.Fail($"Value is not an XVType array: {value.TypeInfo} {value}");
            return null!;
        }

        public static async Task<XVType[]> ReadXvAsync(
            ISession session,
            NodeId nodeId,
            string? indexRange = null)
        {
            DataValue dv = await ReadAsync(session, nodeId, Attributes.Value, indexRange)
                .ConfigureAwait(false);
            Assert.That(
                StatusCode.IsGood(dv.StatusCode),
                Is.True,
                $"Read of {nodeId} [{indexRange}] failed: {dv.StatusCode}");
            return ToXvArray(dv.WrappedValue);
        }

        public static Variant ToVariant(XVType[] values)
        {
            return Variant.FromStructure(values.ToArrayOf());
        }

        public static XVType[] CloneXv(XVType[] values)
        {
            return [.. values.Select(v => new XVType { X = v.X, Value = v.Value })];
        }

        public static bool XvEqual(XVType a, XVType b)
        {
            return a.X.Equals(b.X) && a.Value.Equals(b.Value);
        }

        /// <summary>
        /// Returns the structure in the variant or null if it holds another value.
        /// </summary>
        /// <typeparam name="T">The expected structure type.</typeparam>
        public static T? AsStructure<T>(Variant value)
            where T : class, IEncodeable
        {
            T result = null!;
            return value.TryGetStructure(out result!) ? result : null;
        }

        public static async Task<Range> ReadEuRangeAsync(ISession session, NodeId itemId)
        {
            NodeId euRangeId = await GetPropertyIdAsync(session, itemId, BrowseNames.EURange)
                .ConfigureAwait(false);
            DataValue dv = await ReadAsync(session, euRangeId).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(dv.StatusCode), Is.True, "EURange read failed.");
            Range? range = AsStructure<Range>(dv.WrappedValue);
            Assert.That(range, Is.Not.Null, "EURange is not a Range.");
            return range!;
        }

        /// <summary>
        /// A value inside the EURange that differs from <paramref name="current"/>.
        /// </summary>
        public static double InRangeValue(Range range, double current)
        {
            double candidate = range.Low + ((range.High - range.Low) / 3.0);
            if (candidate.Equals(current))
            {
                candidate = range.Low + ((range.High - range.Low) / 4.0);
            }
            return candidate;
        }

        /// <summary>
        /// Creates a short subscription (100 ms) on the session.
        /// </summary>
        public static async Task<uint> CreateSubscriptionAsync(ISession session)
        {
            CreateSubscriptionResponse response = await session.CreateSubscriptionAsync(
                null,
                100,
                300,
                3,
                0,
                true,
                0,
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(
                StatusCode.IsGood(response.ResponseHeader.ServiceResult),
                Is.True,
                "CreateSubscription failed.");
            return response.SubscriptionId;
        }

        public static async Task DeleteSubscriptionAsync(ISession session, uint subscriptionId)
        {
            try
            {
                await session.DeleteSubscriptionsAsync(
                    null,
                    new[] { subscriptionId }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceResultException)
            {
                // best-effort cleanup
            }
        }

        public static async Task MonitorValueAsync(
            ISession session,
            uint subscriptionId,
            NodeId nodeId,
            uint clientHandle)
        {
            CreateMonitoredItemsResponse response = await session.CreateMonitoredItemsAsync(
                null,
                subscriptionId,
                TimestampsToReturn.Both,
                new MonitoredItemCreateRequest[]
                {
                    new()
                    {
                        ItemToMonitor = new ReadValueId
                        {
                            NodeId = nodeId,
                            AttributeId = Attributes.Value
                        },
                        MonitoringMode = MonitoringMode.Reporting,
                        RequestedParameters = new MonitoringParameters
                        {
                            ClientHandle = clientHandle,
                            SamplingInterval = 50,
                            QueueSize = 10,
                            DiscardOldest = true
                        }
                    }
                }.ToArrayOf(),
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(response.Results.Count, Is.EqualTo(1));
            Assert.That(
                StatusCode.IsGood(response.Results[0].StatusCode),
                Is.True,
                $"CreateMonitoredItems failed: {response.Results[0].StatusCode}");
        }

        /// <summary>
        /// Calls Publish until a data change of <paramref name="subscriptionId"/>
        /// with <paramref name="clientHandle"/> matches <paramref name="predicate"/>
        /// or the timeout elapses. Returns the matching value or null. Notifications of the
        /// same client handle that follow the match in the same Publish response are added to
        /// <paramref name="remainder"/> when it is given.
        /// </summary>
        public static async Task<DataValue?> WaitForDataChangeAsync(
            ISession session,
            uint subscriptionId,
            uint clientHandle,
            Func<DataValue, bool> predicate,
            int timeoutMs = 10_000,
            List<DataValue>? remainder = null)
        {
            var sw = Stopwatch.StartNew();
            var acks = new List<SubscriptionAcknowledgement>();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                PublishResponse response = await session.PublishWithTimeoutAsync(
                    acks.ToArray().ToArrayOf()).ConfigureAwait(false);
                acks.Clear();
                if (response.NotificationMessage == null ||
                    response.NotificationMessage.NotificationData == default!)
                {
                    continue;
                }
                if (response.NotificationMessage.NotificationData.Count > 0)
                {
                    acks.Add(new SubscriptionAcknowledgement
                    {
                        SubscriptionId = response.SubscriptionId,
                        SequenceNumber = response.NotificationMessage.SequenceNumber
                    });
                }
                if (response.SubscriptionId != subscriptionId)
                {
                    continue;
                }
                DataValue? match = null;
                foreach (ExtensionObject eo in response.NotificationMessage.NotificationData)
                {
                    if (!eo.TryGetValue(out DataChangeNotification? dcn) ||
                        dcn.MonitoredItems == default!)
                    {
                        continue;
                    }
                    foreach (MonitoredItemNotification min in dcn.MonitoredItems)
                    {
                        if (min.ClientHandle != clientHandle)
                        {
                            continue;
                        }
                        if (match != null)
                        {
                            remainder?.Add(min.Value);
                        }
                        else if (predicate(min.Value))
                        {
                            match = min.Value;
                        }
                    }
                }
                if (match != null)
                {
                    return match;
                }
            }
            return null;
        }

        /// <summary>
        /// Calls Publish for the given duration and returns the data changes
        /// of the client handle that arrived.
        /// </summary>
        public static async Task<List<DataValue>> CollectDataChangesAsync(
            ISession session,
            uint subscriptionId,
            uint clientHandle,
            int durationMs)
        {
            var values = new List<DataValue>();
            await WaitForDataChangeAsync(
                session,
                subscriptionId,
                clientHandle,
                dv =>
                {
                    values.Add(dv);
                    return false;
                },
                durationMs).ConfigureAwait(false);
            return values;
        }
    }
}
