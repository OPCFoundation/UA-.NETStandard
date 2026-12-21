// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client.TestFramework;
using static Opc.Ua.InformationModel.Tests.DataAccessArrayItemTestHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Shared test steps of the Data Access ArrayItemType compliance cases
    /// (suite 3335). Each derived fixture has one small test per case that calls
    /// one of these steps for one ArrayItemType subtype instance of the reference
    /// server (YArray, XYArray, Image, Cube, NDimension).
    /// </summary>
    public abstract class DataAccessArrayItemComplianceBase : TestFixture
    {
        private const uint kClientHandle = 4711;

        private static readonly NodeId[] s_allowedNumericDataTypes =
        [
            DataTypeIds.SByte,
            DataTypeIds.Int16,
            DataTypeIds.Int32,
            DataTypeIds.Int64,
            DataTypeIds.Float,
            DataTypeIds.Double,
            DataTypeIds.ComplexNumberType,
            DataTypeIds.DoubleComplexNumberType
        ];

        protected NodeId Item(string item)
        {
            return ItemId(Session, item);
        }

        /// <summary>
        /// Browse all forward references: the type definition, the mandatory
        /// Properties and the DataType and ValueRank of the item.
        /// </summary>
        protected async Task BrowseItemStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            List<ReferenceDescription> refs = await BrowseForwardAsync(Session, nodeId)
                .ConfigureAwait(false);

            ReferenceDescription? typeDefinition = refs.FirstOrDefault(
                r => r.ReferenceTypeId == ReferenceTypeIds.HasTypeDefinition);
            Assert.That(typeDefinition, Is.Not.Null, "HasTypeDefinition reference is missing.");
            Assert.That(
                ExpandedNodeId.ToNodeId(typeDefinition!.NodeId, Session.NamespaceUris),
                Is.EqualTo(TypeDefinition(item)));

            var properties = refs
                .Where(r => r.ReferenceTypeId == ReferenceTypeIds.HasProperty)
                .Select(r => r.BrowseName.Name)
                .ToList();
            foreach (string name in MandatoryProperties(item))
            {
                Assert.That(properties, Does.Contain(name), $"Mandatory Property {name} missing.");
            }
            foreach (ReferenceDescription r in refs.Where(r => r.ReferenceTypeId == ReferenceTypeIds.HasProperty))
            {
                Assert.That(r.NodeClass, Is.EqualTo(NodeClass.Variable), $"{r.BrowseName} is not a Variable.");
            }

            DataValue dataType = await ReadAsync(Session, nodeId, Attributes.DataType).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(dataType.StatusCode), Is.True);
            NodeId dataTypeId = dataType.WrappedValue.GetNodeId();
            if (item == XYArray)
            {
                Assert.That(dataTypeId, Is.EqualTo(DataTypeIds.XVType));
            }
            else
            {
                Assert.That(s_allowedNumericDataTypes, Does.Contain(dataTypeId),
                    $"DataType {dataTypeId} is not allowed for {item}.");
            }

            DataValue valueRank = await ReadAsync(Session, nodeId, Attributes.ValueRank).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(valueRank.StatusCode), Is.True);
            Assert.That(valueRank.WrappedValue.GetInt32(), Is.EqualTo(ExpectedValueRank(item)));
        }

        /// <summary>
        /// TranslateBrowsePathsToNodeIds for all Properties: mandatory ones resolve
        /// to exactly one target, the optional InstrumentRange resolves or is BadNoMatch.
        /// </summary>
        protected async Task TranslatePropertiesStepAsync(string item)
        {
            string[] mandatory = MandatoryProperties(item);
            string[] all = [.. mandatory, BrowseNames.InstrumentRange];
            Dictionary<string, BrowsePathResult> results = await TranslatePropertiesAsync(
                Session, Item(item), all).ConfigureAwait(false);
            foreach (string name in mandatory)
            {
                Assert.That(results[name].StatusCode, Is.EqualTo(StatusCodes.Good), name);
                Assert.That(results[name].Targets.Count, Is.EqualTo(1), name);
                Assert.That(results[name].Targets[0].TargetId.IsNull, Is.False, name);
            }
            StatusCode optional = results[BrowseNames.InstrumentRange].StatusCode;
            Assert.That(
                optional == StatusCodes.Good || optional == StatusCodes.BadNoMatch,
                Is.True,
                $"InstrumentRange: {optional}");
        }

        /// <summary>
        /// Read the Value (and ValueRank, ArrayDimensions) and check that the
        /// value has the dimensions the item declares.
        /// </summary>
        protected async Task ReadValueStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            List<DataValue> results = await ReadManyAsync(Session,
            [
                new ReadValueId { NodeId = nodeId, AttributeId = Attributes.Value },
                new ReadValueId { NodeId = nodeId, AttributeId = Attributes.ValueRank },
                new ReadValueId { NodeId = nodeId, AttributeId = Attributes.ArrayDimensions }
            ]).ConfigureAwait(false);
            Assert.That(results[0].StatusCode, Is.EqualTo(StatusCodes.Good));
            Assert.That(results[1].StatusCode, Is.EqualTo(StatusCodes.Good));
            int valueRank = results[1].WrappedValue.GetInt32();
            Assert.That(valueRank, Is.EqualTo(ExpectedValueRank(item)));

            int[] dimensions;
            if (item == XYArray)
            {
                XVType[] values = ToXvArray(results[0].WrappedValue);
                Assert.That(values, Is.Not.Empty);
                dimensions = [values.Length];
            }
            else
            {
                NumericArray values = ToNumericArray(results[0].WrappedValue);
                Assert.That(values.Values, Is.Not.Empty);
                dimensions = values.Dimensions;
            }
            Assert.That(dimensions, Has.Length.EqualTo(valueRank), "Value rank differs from ValueRank.");

            if (StatusCode.IsGood(results[2].StatusCode) && !results[2].WrappedValue.IsNull)
            {
                Assert.That(results[2].WrappedValue.TryGetValue(out ArrayOf<uint> arrayDimensions), Is.True);
                Assert.That(arrayDimensions.Count, Is.EqualTo(valueRank));
                for (int ii = 0; ii < arrayDimensions.Count; ii++)
                {
                    Assert.That(
                        arrayDimensions[ii] == 0 || arrayDimensions[ii] == (uint)dimensions[ii],
                        Is.True,
                        $"ArrayDimensions[{ii}]={arrayDimensions[ii]} but value length {dimensions[ii]}.");
                }
            }
        }

        /// <summary>
        /// Read the Value with an IndexRange that selects one element, a range of
        /// elements and the last elements, and compare with the raw value.
        /// </summary>
        protected async Task ReadIndexRangeStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            if (item == XYArray)
            {
                XVType[] raw = await ReadXvAsync(Session, nodeId).ConfigureAwait(false);
                Assert.That(raw, Has.Length.GreaterThanOrEqualTo(4), "XYArray needs four elements.");
                await AssertXvRangeAsync(nodeId, "3", raw, 3, 1).ConfigureAwait(false);
                await AssertXvRangeAsync(nodeId, "1:3", raw, 1, 3).ConfigureAwait(false);
                await AssertXvRangeAsync(
                    nodeId, Range1D(raw.Length - 3, raw.Length - 1), raw, raw.Length - 3, 3)
                    .ConfigureAwait(false);
                return;
            }

            NumericArray value = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
            if (value.Rank == 1)
            {
                Assert.That(value.Values, Has.Length.GreaterThanOrEqualTo(4), $"{item} needs four elements.");
                await AssertNumericRangeAsync(nodeId, "3", value.Values.Skip(3).Take(1)).ConfigureAwait(false);
                await AssertNumericRangeAsync(nodeId, "1:3", value.Values.Skip(1).Take(3)).ConfigureAwait(false);
                await AssertNumericRangeAsync(
                    nodeId,
                    Range1D(value.Values.Length - 3, value.Values.Length - 1),
                    value.Values.Skip(value.Values.Length - 3)).ConfigureAwait(false);
                return;
            }

            // multi-dimensional: all dimensions must be given (Part 4 7.27).
            int last = value.Values.Length - 1;
            int middle = value.Values.Length / 2;
            await AssertNumericRangeAsync(
                nodeId, value.IndexRangeOf(middle), [value.Values[middle]]).ConfigureAwait(false);
            await AssertNumericRangeAsync(
                nodeId, value.IndexRangeOf(last), [value.Values[last]]).ConfigureAwait(false);

            // a block of the first two entries of every dimension
            string block = string.Join(",", value.Dimensions.Select(d => "0:1"));
            NumericArray blockValue = await ReadNumericAsync(Session, nodeId, block).ConfigureAwait(false);
            Assert.That(blockValue.Dimensions, Is.EqualTo(Enumerable.Repeat(2, value.Rank).ToArray()));
            for (int ii = 0; ii < blockValue.Values.Length; ii++)
            {
                int[] indexes = blockValue.IndexesOf(ii);
                Assert.That(blockValue.Values[ii], Is.EqualTo(value.Values[value.FlatIndexOf(indexes)]),
                    $"Element {string.Join(",", indexes)} of block {block}.");
            }
        }

        /// <summary>
        /// Read all mandatory and optional Properties in one Read and check their
        /// DataTypes and values.
        /// </summary>
        protected async Task ReadPropertiesStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            string[] all = [.. MandatoryProperties(item), BrowseNames.InstrumentRange];
            Dictionary<string, BrowsePathResult> paths = await TranslatePropertiesAsync(
                Session, nodeId, all).ConfigureAwait(false);
            var names = new List<string>();
            var nodesToRead = new List<ReadValueId>();
            foreach (string name in all)
            {
                if (StatusCode.IsGood(paths[name].StatusCode) && paths[name].Targets.Count > 0)
                {
                    names.Add(name);
                    nodesToRead.Add(new ReadValueId
                    {
                        NodeId = ExpandedNodeId.ToNodeId(paths[name].Targets[0].TargetId, Session.NamespaceUris),
                        AttributeId = Attributes.Value
                    });
                }
            }
            List<DataValue> values = await ReadManyAsync(Session, nodesToRead).ConfigureAwait(false);
            int rank = ExpectedValueRank(item);
            for (int ii = 0; ii < names.Count; ii++)
            {
                Assert.That(StatusCode.IsGood(values[ii].StatusCode), Is.True, $"{names[ii]}: {values[ii].StatusCode}");
                AssertPropertyValue(names[ii], values[ii].WrappedValue, rank);
            }
        }

        /// <summary>
        /// Write a new value to all elements of the array and read it back.
        /// </summary>
        protected async Task WriteAllElementsStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            if (item == XYArray)
            {
                XVType[] original = await ReadXvAsync(Session, nodeId).ConfigureAwait(false);
                XVType[] changed = ChangedXv(original);
                try
                {
                    StatusCode result = await WriteAsync(Session, nodeId, ToVariant(changed)).ConfigureAwait(false);
                    Assert.That(result, Is.EqualTo(StatusCodes.Good));
                    XVType[] readBack = await ReadXvAsync(Session, nodeId).ConfigureAwait(false);
                    AssertXvEqual(readBack, changed);
                }
                finally
                {
                    await WriteAsync(Session, nodeId, ToVariant(original)).ConfigureAwait(false);
                }
                return;
            }

            NumericArray value = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
            Range range = await ReadEuRangeAsync(Session, nodeId).ConfigureAwait(false);
            NumericArray changedValue = ChangedNumeric(value, range);
            try
            {
                StatusCode result = await WriteAsync(Session, nodeId, changedValue.ToVariant()).ConfigureAwait(false);
                Assert.That(result, Is.EqualTo(StatusCodes.Good));
                NumericArray readBack = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
                Assert.That(readBack.Dimensions, Is.EqualTo(changedValue.Dimensions));
                Assert.That(readBack.Values, Is.EqualTo(changedValue.Values));
            }
            finally
            {
                await WriteAsync(Session, nodeId, value.ToVariant()).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Write one element (first, last and middle) with an IndexRange, with a
        /// value inside or outside the EURange. Inside the EURange the write must
        /// succeed; outside the EURange the server may reject it with BadOutOfRange,
        /// otherwise the value must be written.
        /// </summary>
        protected async Task WriteOneElementStepAsync(string item, bool insideEuRange)
        {
            NodeId nodeId = Item(item);
            Range range = await ReadEuRangeAsync(Session, nodeId).ConfigureAwait(false);
            if (item == XYArray)
            {
                XVType[] original = await ReadXvAsync(Session, nodeId).ConfigureAwait(false);
                try
                {
                    foreach (int index in new[] { 0, original.Length - 1, original.Length / 2 })
                    {
                        XVType[] before = await ReadXvAsync(Session, nodeId).ConfigureAwait(false);
                        var element = new XVType
                        {
                            X = before[index].X,
                            Value = (float)(insideEuRange
                                ? InRangeValue(range, before[index].Value)
                                : range.High + 10.0)
                        };
                        StatusCode result = await WriteAsync(
                            Session,
                            nodeId,
                            ToVariant([element]),
                            index.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                        XVType[] after = await ReadXvAsync(Session, nodeId).ConfigureAwait(false);
                        XVType[] expected = CloneXv(before);
                        if (AssertElementWriteResult(result, insideEuRange))
                        {
                            expected[index] = element;
                        }
                        AssertXvEqual(after, expected);
                    }
                }
                finally
                {
                    await WriteAsync(Session, nodeId, ToVariant(original)).ConfigureAwait(false);
                }
                return;
            }

            NumericArray value = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
            try
            {
                foreach (int flat in new[] { 0, value.Values.Length - 1, value.Values.Length / 2 })
                {
                    NumericArray before = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
                    double newValue = insideEuRange
                        ? InRangeValue(range, before.Values[flat])
                        : range.High + 10.0;
                    StatusCode result = await WriteAsync(
                        Session,
                        nodeId,
                        before.SingleElement(newValue),
                        before.IndexRangeOf(flat)).ConfigureAwait(false);
                    NumericArray after = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
                    NumericArray expected = before.Clone();
                    if (AssertElementWriteResult(result, insideEuRange))
                    {
                        expected.Values[flat] = newValue;
                    }
                    Assert.That(after.Dimensions, Is.EqualTo(expected.Dimensions));
                    Assert.That(after.Values, Is.EqualTo(expected.Values), $"After write of [{before.IndexRangeOf(flat)}].");
                }
            }
            finally
            {
                await WriteAsync(Session, nodeId, value.ToVariant()).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// The kinds of writes the subscription cases perform.
        /// </summary>
        protected enum ArrayWrite
        {
            AllElements,
            FirstElement,
            LastElement,
            MiddleTwoElements,
            XAxisElements,
            YAxisElements,
            XAndYAxisElements
        }

        /// <summary>
        /// Monitor the item, receive the initial value, write, and receive the data
        /// change with the written value. For a write of all elements a further
        /// Publish must not report another change of the item.
        /// </summary>
        protected async Task SubscribeWriteStepAsync(string item, ArrayWrite write)
        {
            NodeId nodeId = Item(item);
            uint subscriptionId = await CreateSubscriptionAsync(Session).ConfigureAwait(false);
            bool isXy = item == XYArray;
            XVType[] originalXv = [];
            NumericArray originalNumeric = null!;
            if (isXy)
            {
                originalXv = await ReadXvAsync(Session, nodeId).ConfigureAwait(false);
            }
            else
            {
                originalNumeric = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
            }

            try
            {
                await MonitorValueAsync(Session, subscriptionId, nodeId, kClientHandle).ConfigureAwait(false);
                DataValue? initial = await WaitForDataChangeAsync(
                    Session, subscriptionId, kClientHandle, _ => true).ConfigureAwait(false);
                Assert.That(initial, Is.Not.Null, "No initial data change received.");

                List<(string? IndexRange, Variant Value)> writes;
                Func<DataValue, bool> isExpected;
                if (isXy)
                {
                    (writes, XVType[] expected) = PlanXvWrites(originalXv, write);
                    isExpected = dv => XvSequenceEqual(ToXvArray(dv.WrappedValue), expected);
                }
                else
                {
                    Range range = await ReadEuRangeAsync(Session, nodeId).ConfigureAwait(false);
                    (writes, NumericArray expected) = PlanNumericWrites(originalNumeric, range, write);
                    isExpected = dv => ToNumericArray(dv.WrappedValue).Values.SequenceEqual(expected.Values);
                }

                foreach ((string? indexRange, Variant value) in writes)
                {
                    StatusCode result = await WriteAsync(Session, nodeId, value, indexRange).ConfigureAwait(false);
                    Assert.That(result, Is.EqualTo(StatusCodes.Good), $"Write [{indexRange}] failed.");
                }

                var sameResponse = new List<DataValue>();
                DataValue? change = await WaitForDataChangeAsync(
                    Session, subscriptionId, kClientHandle, isExpected, remainder: sameResponse).ConfigureAwait(false);
                Assert.That(change, Is.Not.Null, "No data change with the written value received.");
                Assert.That(StatusCode.IsGood(change!.Value.StatusCode), Is.True);

                if (write == ArrayWrite.AllElements)
                {
                    // Neither the rest of the matching response nor a later Publish may carry
                    // another notification: the value did not change again.
                    Assert.That(sameResponse, Is.Empty, "Unexpected duplicate data change in the same response.");
                    List<DataValue> more = await CollectDataChangesAsync(
                        Session, subscriptionId, kClientHandle, 1000).ConfigureAwait(false);
                    Assert.That(more, Is.Empty, "Unexpected data change without a value change.");
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
                await WriteAsync(
                    Session,
                    nodeId,
                    isXy ? ToVariant(originalXv) : originalNumeric.ToVariant()).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Read with an IndexRange beyond the bounds of the array: Bad_IndexRangeNoData.
        /// </summary>
        protected async Task ReadOutOfBoundsStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            string indexRange = await OutOfBoundsRangeAsync(item, nodeId).ConfigureAwait(false);
            DataValue dv = await ReadAsync(Session, nodeId, Attributes.Value, indexRange).ConfigureAwait(false);
            Assert.That(dv.StatusCode, Is.EqualTo(StatusCodes.BadIndexRangeNoData), $"IndexRange {indexRange}");
        }

        /// <summary>
        /// Write with an IndexRange beyond the bounds of the array: the write fails
        /// with Bad_IndexRangeNoData and the value is unchanged.
        /// </summary>
        protected async Task WriteOutOfBoundsStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            string indexRange = await OutOfBoundsRangeAsync(item, nodeId).ConfigureAwait(false);
            DataValue before = await ReadAsync(Session, nodeId).ConfigureAwait(false);
            Variant element;
            if (item == XYArray)
            {
                element = ToVariant([new XVType { X = 1.0, Value = 1.0f }]);
            }
            else
            {
                element = ToNumericArray(before.WrappedValue).SingleElement(1.0);
            }
            StatusCode result = await WriteAsync(Session, nodeId, element, indexRange).ConfigureAwait(false);
            try
            {
                Assert.That(result, Is.EqualTo(StatusCodes.BadIndexRangeNoData), $"IndexRange {indexRange}");
                DataValue after = await ReadAsync(Session, nodeId).ConfigureAwait(false);
                Assert.That(after.WrappedValue, Is.EqualTo(before.WrappedValue), "Value changed.");
            }
            finally
            {
                if (StatusCode.IsGood(result))
                {
                    await WriteAsync(Session, nodeId, before.WrappedValue).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Write a new value to every Property: writable Properties accept and
        /// return the value, the others reject it with BadNotWritable or
        /// BadUserAccessDenied. All values are restored.
        /// </summary>
        protected async Task WriteAllPropertiesStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            int writable = 0;
            foreach (string name in MandatoryProperties(item))
            {
                NodeId propertyId = await GetPropertyIdAsync(Session, nodeId, name).ConfigureAwait(false);
                DataValue original = await ReadAsync(Session, propertyId).ConfigureAwait(false);
                Variant changed = ChangedPropertyValue(name, original.WrappedValue);
                StatusCode result = await WriteAsync(Session, propertyId, changed).ConfigureAwait(false);
                try
                {
                    if (StatusCode.IsGood(result))
                    {
                        writable++;
                        DataValue readBack = await ReadAsync(Session, propertyId).ConfigureAwait(false);
                        Assert.That(readBack.WrappedValue, Is.EqualTo(changed), $"{name} read back.");
                    }
                    else
                    {
                        Assert.That(
                            result == StatusCodes.BadNotWritable || result == StatusCodes.BadUserAccessDenied,
                            Is.True,
                            $"{name}: {result}");
                        DataValue after = await ReadAsync(Session, propertyId).ConfigureAwait(false);
                        Assert.That(after.WrappedValue, Is.EqualTo(original.WrappedValue), $"{name} changed.");
                    }
                }
                finally
                {
                    if (StatusCode.IsGood(result))
                    {
                        await WriteAsync(Session, propertyId, original.WrappedValue).ConfigureAwait(false);
                    }
                }
            }
            Assert.That(writable, Is.GreaterThan(0), "No Property of the item is writable.");
        }

        /// <summary>
        /// Monitor the item and change each semantic Property in turn: every
        /// accepted Property write must be followed by a data change with the
        /// SemanticsChanged bit set; rejected writes must be BadNotWritable or
        /// BadUserAccessDenied.
        /// </summary>
        protected async Task SemanticChangeStepAsync(string item)
        {
            NodeId nodeId = Item(item);
            uint subscriptionId = await CreateSubscriptionAsync(Session).ConfigureAwait(false);
            int semanticChanges = 0;
            try
            {
                await MonitorValueAsync(Session, subscriptionId, nodeId, kClientHandle).ConfigureAwait(false);
                DataValue? initial = await WaitForDataChangeAsync(
                    Session, subscriptionId, kClientHandle, _ => true).ConfigureAwait(false);
                Assert.That(initial, Is.Not.Null, "No initial data change received.");
                Assert.That(initial!.Value.StatusCode.SemanticsChanged, Is.False, "Initial value has SemanticsChanged.");

                foreach (string name in SemanticProperties(item))
                {
                    NodeId propertyId = await GetPropertyIdAsync(Session, nodeId, name).ConfigureAwait(false);
                    DataValue original = await ReadAsync(Session, propertyId).ConfigureAwait(false);
                    Variant changed = ChangedPropertyValue(name, original.WrappedValue);
                    StatusCode result = await WriteAsync(Session, propertyId, changed).ConfigureAwait(false);
                    if (!StatusCode.IsGood(result))
                    {
                        Assert.That(
                            result == StatusCodes.BadNotWritable || result == StatusCodes.BadUserAccessDenied,
                            Is.True,
                            $"{name}: {result}");
                        continue;
                    }

                    try
                    {
                        DataValue? change = await WaitForDataChangeAsync(
                            Session,
                            subscriptionId,
                            kClientHandle,
                            dv => dv.StatusCode.SemanticsChanged).ConfigureAwait(false);
                        Assert.That(change, Is.Not.Null,
                            $"No data change with SemanticsChanged after the write of {name}.");
                        semanticChanges++;
                    }
                    finally
                    {
                        await WriteAsync(Session, propertyId, original.WrappedValue).ConfigureAwait(false);
                    }

                    // the restore is a semantic change as well: consume it.
                    DataValue? restored = await WaitForDataChangeAsync(
                        Session,
                        subscriptionId,
                        kClientHandle,
                        dv => dv.StatusCode.SemanticsChanged).ConfigureAwait(false);
                    Assert.That(restored, Is.Not.Null, $"No SemanticsChanged after restoring {name}.");
                }
            }
            finally
            {
                await DeleteSubscriptionAsync(Session, subscriptionId).ConfigureAwait(false);
            }
            Assert.That(semanticChanges, Is.GreaterThan(0), "No semantic Property of the item is writable.");
        }

        protected static int ExpectedValueRank(string item)
        {
            return item switch
            {
                YArray or XYArray => ValueRanks.OneDimension,
                Image or NDimension => ValueRanks.TwoDimensions,
                Cube => 3,
                _ => throw new ArgumentOutOfRangeException(nameof(item))
            };
        }

        protected static void AssertPropertyValue(string name, Variant value, int rank)
        {
            switch (name)
            {
                case BrowseNames.EURange:
                case BrowseNames.InstrumentRange:
                    Range? range = AsStructure<Range>(value);
                    Assert.That(range, Is.Not.Null, $"{name} is not a Range.");
                    Assert.That(range!.Low, Is.LessThanOrEqualTo(range!.High), $"{name}: low > high.");
                    break;
                case BrowseNames.EngineeringUnits:
                    EUInformation? eu = AsStructure<EUInformation>(value);
                    Assert.That(eu, Is.Not.Null, $"{name} is not an EUInformation.");
                    Assert.That(eu!.DisplayName.Text, Is.Not.Null.And.Not.Empty, "EngineeringUnits.DisplayName.");
                    break;
                case BrowseNames.Title:
                    Assert.That(
                        value.IsNull || value.TypeInfo.BuiltInType == BuiltInType.LocalizedText,
                        Is.True,
                        $"Title is {value.TypeInfo}.");
                    break;
                case BrowseNames.AxisScaleType:
                    Assert.That(value.TryGetValue(out int scale), Is.True, $"AxisScaleType is {value.TypeInfo}.");
                    Assert.That(scale, Is.InRange(0, 2), "AxisScaleType out of AxisScaleEnumeration.");
                    break;
                case BrowseNames.AxisDefinition:
                    Assert.That(value.TryGetStructure(out ArrayOf<AxisInformation> axes), Is.True,
                        $"AxisDefinition is {value.TypeInfo}.");
                    Assert.That(axes.Count, Is.EqualTo(rank), "One AxisInformation per dimension.");
                    foreach (AxisInformation axis in axes)
                    {
                        AssertAxis(name, axis);
                    }
                    break;
                default:
                    AxisInformation? single = AsStructure<AxisInformation>(value);
                    Assert.That(single, Is.Not.Null,
                        $"{name} is not an AxisInformation ({value.TypeInfo}).");
                    AssertAxis(name, single!);
                    break;
            }
        }

        private static void AssertAxis(string name, AxisInformation axis)
        {
            Assert.That(axis.EURange, Is.Not.Null, $"{name}.EURange");
            Assert.That(axis.EURange.Low, Is.LessThanOrEqualTo(axis.EURange.High), $"{name}.EURange low > high.");
            Assert.That(axis.EngineeringUnits, Is.Not.Null, $"{name}.EngineeringUnits");
            Assert.That((int)axis.AxisScaleType, Is.InRange(0, 2), $"{name}.AxisScaleType");
        }

        /// <summary>
        /// Returns a different value of the same DataType for a Property.
        /// </summary>
        protected static Variant ChangedPropertyValue(string name, Variant value)
        {
            if (AsStructure<Range>(value) is { } range)
            {
                return Variant.FromStructure(new Range { Low = range!.Low + 1, High = range!.High - 1 });
            }
            if (AsStructure<EUInformation>(value) is { } eu)
            {
                return Variant.FromStructure(new EUInformation
                {
                    NamespaceUri = eu!.NamespaceUri,
                    UnitId = eu.UnitId,
                    DisplayName = new LocalizedText("#CTT#"),
                    Description = eu.Description
                });
            }
            if (value.TryGetStructure(out ArrayOf<AxisInformation> axes))
            {
                return Variant.FromStructure(axes.ToArray()!.Select(ChangedAxis).ToArrayOf());
            }
            if (AsStructure<AxisInformation>(value) is { } axis)
            {
                return Variant.FromStructure(ChangedAxis(axis!));
            }
            if (value.TryGetValue(out int scale))
            {
                return Variant.From(scale == 0 ? 1 : 0);
            }
            if (name == BrowseNames.Title)
            {
                return Variant.From(new LocalizedText("en", "Changed title"));
            }
            Assert.Fail($"No changed value for {name} ({value.TypeInfo}).");
            return default;
        }

        private static AxisInformation ChangedAxis(AxisInformation axis)
        {
            return new AxisInformation
            {
                EngineeringUnits = axis.EngineeringUnits,
                EURange = axis.EURange,
                Title = new LocalizedText("en", "Changed axis"),
                AxisScaleType = axis.AxisScaleType,
                AxisSteps = axis.AxisSteps
            };
        }

        private static string Range1D(int first, int last)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1}", first, last);
        }

        private async Task<string> OutOfBoundsRangeAsync(string item, NodeId nodeId)
        {
            if (item == XYArray)
            {
                XVType[] raw = await ReadXvAsync(Session, nodeId).ConfigureAwait(false);
                return (raw.Length + 5).ToString(CultureInfo.InvariantCulture);
            }
            NumericArray value = await ReadNumericAsync(Session, nodeId).ConfigureAwait(false);
            return string.Join(",", value.Dimensions.Select(d => (d + 5).ToString(CultureInfo.InvariantCulture)));
        }

        private async Task AssertNumericRangeAsync(NodeId nodeId, string indexRange, IEnumerable<double> expected)
        {
            NumericArray result = await ReadNumericAsync(Session, nodeId, indexRange).ConfigureAwait(false);
            Assert.That(result.Values, Is.EqualTo(expected.ToArray()), $"IndexRange {indexRange}");
        }

        private async Task AssertXvRangeAsync(NodeId nodeId, string indexRange, XVType[] raw, int start, int count)
        {
            XVType[] result = await ReadXvAsync(Session, nodeId, indexRange).ConfigureAwait(false);
            AssertXvEqual(result, [.. raw.Skip(start).Take(count)]);
        }

        protected static void AssertXvEqual(XVType[] actual, XVType[] expected)
        {
            Assert.That(actual, Has.Length.EqualTo(expected.Length), "XVType array length.");
            for (int ii = 0; ii < expected.Length; ii++)
            {
                Assert.That(XvEqual(actual[ii], expected[ii]), Is.True,
                    $"Element {ii}: ({actual[ii].X},{actual[ii].Value}) != ({expected[ii].X},{expected[ii].Value}).");
            }
        }

        private static bool XvSequenceEqual(XVType[] a, XVType[] b)
        {
            return a.Length == b.Length && a.Zip(b, XvEqual).All(x => x);
        }

        /// <summary>
        /// Returns true if the element write was applied. Inside the EURange the
        /// write must succeed; outside it may also fail with BadOutOfRange.
        /// </summary>
        private static bool AssertElementWriteResult(StatusCode result, bool insideEuRange)
        {
            if (insideEuRange || StatusCode.IsGood(result))
            {
                Assert.That(result, Is.EqualTo(StatusCodes.Good));
                return true;
            }
            Assert.That(result, Is.EqualTo(StatusCodes.BadOutOfRange));
            return false;
        }

        private static XVType[] ChangedXv(XVType[] original)
        {
            return [.. original.Select(v => new XVType { X = v.X + 0.5, Value = v.Value + 1.0f })];
        }

        private static NumericArray ChangedNumeric(NumericArray value, Range range)
        {
            NumericArray changed = value.Clone();
            for (int ii = 0; ii < changed.Values.Length; ii++)
            {
                changed.Values[ii] = InRangeValue(range, value.Values[ii]) + ii;
            }
            return changed;
        }

        private static (List<(string?, Variant)>, XVType[]) PlanXvWrites(XVType[] original, ArrayWrite write)
        {
            XVType[] expected = CloneXv(original);
            var writes = new List<(string?, Variant)>();
            switch (write)
            {
                case ArrayWrite.AllElements:
                    expected = ChangedXv(original);
                    writes.Add((null, ToVariant(expected)));
                    break;
                case ArrayWrite.FirstElement:
                case ArrayWrite.LastElement:
                    int index = write == ArrayWrite.FirstElement ? 0 : original.Length - 1;
                    expected[index] = new XVType { X = original[index].X, Value = original[index].Value + 1.0f };
                    writes.Add((index.ToString(CultureInfo.InvariantCulture), ToVariant([expected[index]])));
                    break;
                case ArrayWrite.MiddleTwoElements:
                    int start = Math.Max(0, (original.Length / 2) - 1);
                    expected[start] = new XVType { X = original[start].X, Value = original[start].Value + 1.0f };
                    expected[start + 1] = new XVType { X = original[start + 1].X, Value = original[start + 1].Value + 1.0f };
                    writes.Add((Range1D(start, start + 1), ToVariant([expected[start], expected[start + 1]])));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(write));
            }
            return (writes, expected);
        }

        private static (List<(string?, Variant)>, NumericArray) PlanNumericWrites(
            NumericArray original,
            Range range,
            ArrayWrite write)
        {
            NumericArray expected = original.Clone();
            var writes = new List<(string?, Variant)>();
            int last = original.Values.Length - 1;
            void WriteElements(IEnumerable<int[]> indexes)
            {
                foreach (int[] index in indexes)
                {
                    int flat = original.FlatIndexOf(index);
                    double value = InRangeValue(range, original.Values[flat]) + 1.0;
                    expected.Values[flat] = value;
                    writes.Add((original.IndexRangeOf(flat), original.SingleElement(value)));
                }
            }
            int[] dims = original.Dimensions;
            switch (write)
            {
                case ArrayWrite.AllElements:
                    expected = ChangedNumeric(original, range);
                    writes.Add((null, expected.ToVariant()));
                    break;
                case ArrayWrite.FirstElement:
                    WriteElements([original.IndexesOf(0)]);
                    break;
                case ArrayWrite.LastElement:
                    WriteElements([original.IndexesOf(last)]);
                    break;
                case ArrayWrite.MiddleTwoElements:
                    // a block of two entries around the middle of every dimension
                    int[] starts = [.. dims.Select(d => Math.Max(0, (d / 2) - 1))];
                    int[] blockDims = [.. dims.Select(_ => 2)];
                    var block = new NumericArray(new double[1 << dims.Length], blockDims);
                    for (int ii = 0; ii < block.Values.Length; ii++)
                    {
                        int[] offset = block.IndexesOf(ii);
                        int flat = original.FlatIndexOf([.. offset.Select((o, d) => starts[d] + o)]);
                        block.Values[ii] = InRangeValue(range, original.Values[flat]) + 1.0 + ii;
                        expected.Values[flat] = block.Values[ii];
                    }
                    writes.Add((
                        string.Join(",", starts.Select(s => Range1D(s, s + 1))),
                        block.ToVariant()));
                    break;
                case ArrayWrite.XAxisElements:
                    // X is the first dimension (Part 8 5.3.4.4): first, last, middle column of row 0
                    WriteElements([[0, 0], [dims[0] - 1, 0], [dims[0] / 2, 0]]);
                    break;
                case ArrayWrite.YAxisElements:
                    WriteElements([[0, 0], [0, dims[1] - 1], [0, dims[1] / 2]]);
                    break;
                case ArrayWrite.XAndYAxisElements:
                    WriteElements([[0, 0], [dims[0] - 1, dims[1] - 1], [dims[0] / 2, dims[1] / 2]]);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(write));
            }
            return (writes, expected);
        }
    }
}
