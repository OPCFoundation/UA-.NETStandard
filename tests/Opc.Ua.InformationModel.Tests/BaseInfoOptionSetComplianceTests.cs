// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Quickstarts.ReferenceServer;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) for the Base Info OptionSet conformance unit,
    /// run against the OptionSet variables of the reference server.
    /// </summary>
    /// <remarks>
    /// The suite predates the current write rules of Part 3 8.40. Where it asks for a
    /// write to be ignored or answered with Bad_NothingToDo, but the current text
    /// requires Bad_OutOfRange (a different array size, or ValidBits that select a bit
    /// without a meaning), the tests check the status code of the specification. The
    /// other half of the expectation, an unchanged value and no notification, is the
    /// same in both.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    [Category("Conformance")]
    [Category("BaseInfoOptionSetCompliance")]
    public class BaseInfoOptionSetComplianceTests : DataAccessComplianceTestBase
    {
        /// <summary>
        /// The bits of the variable that have a meaning: ten of sixteen.
        /// </summary>
        private static readonly byte[] s_validBits = [0xFF, 0x03];

        private static readonly byte[] s_initialValue = [0x05, 0x01];

        private NodeId FeaturesNode => Ref("DataAccess_OptionSet_Features");

        [OneTimeSetUp]
        public void RegisterOptionSetType()
        {
            Session.MessageContext.Factory.Builder
                .AddEncodeableType(typeof(ReferenceFeaturesOptionSet))
                .Commit();
        }

        [SetUp]
        public async Task ResetValueAsync()
        {
            Assert.That(
                await WriteOptionSetAsync(s_initialValue, s_validBits).ConfigureAwait(false),
                Is.EqualTo(StatusCodes.Good));
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 001")]
        public async Task ReadOptionSetVariableAsync()
        {
            OptionSet optionSet = await ReadOptionSetAsync().ConfigureAwait(false);
            Assert.That(optionSet.Value.IsEmpty, Is.False);
            Assert.That(optionSet.ValidBits.Length, Is.EqualTo(optionSet.Value.Length));
            Assert.That(optionSet.Value.ToArray(), Is.EqualTo(s_initialValue));
            Assert.That(optionSet.ValidBits.ToArray(), Is.EqualTo(s_validBits));

            DataValue dataType = await ReadAsync(FeaturesNode, Attributes.DataType).ConfigureAwait(false);
            List<ReferenceDescription> super = await BrowseAllAsync(
                dataType.WrappedValue.GetNodeId(),
                BrowseDirection.Inverse,
                ReferenceTypeIds.HasSubtype,
                false).ConfigureAwait(false);
            Assert.That(super.Select(r => ExpandedNodeId.ToNodeId(r.NodeId, Session.NamespaceUris)),
                Is.EqualTo(new[] { DataTypeIds.OptionSet }));
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 002")]
        public async Task OptionSetValuesMatchTheValidBitsAsync()
        {
            // Part 3 8.40: the DataType Node of a concrete OptionSet has the property.
            DataValue dataType = await ReadAsync(FeaturesNode, Attributes.DataType).ConfigureAwait(false);
            OptionSet optionSet = await ReadOptionSetAsync().ConfigureAwait(false);
            await AssertOptionSetValuesAsync(
                dataType.WrappedValue.GetNodeId(),
                CountBits(optionSet.ValidBits.ToArray())).ConfigureAwait(false);

            // Part 3 5.8.3: the DataTypeDefinition of an OptionSet is an EnumDefinition.
            DataValue attribute = await ReadAsync(
                dataType.WrappedValue.GetNodeId(), Attributes.DataTypeDefinition).ConfigureAwait(false);
            Assert.That(attribute.WrappedValue.TryGetStructure<EnumDefinition>(out EnumDefinition? definition), Is.True);
            Assert.That(definition!.Fields.Count, Is.EqualTo(10));

            // Part 5 7.17: a Variable of the OptionSetType has the property itself.
            NodeId maskNode = Ref("DataAccess_OptionSet_FeatureMask");
            List<ReferenceDescription> type = await BrowseAllAsync(
                maskNode, BrowseDirection.Forward, ReferenceTypeIds.HasTypeDefinition, false).ConfigureAwait(false);
            Assert.That(ExpandedNodeId.ToNodeId(type.Single().NodeId, Session.NamespaceUris),
                Is.EqualTo(VariableTypeIds.OptionSetType));
            Assert.That((await ReadGoodValueAsync(maskNode).ConfigureAwait(false)).TypeInfo.BuiltInType,
                Is.EqualTo(BuiltInType.UInt16));
            await AssertOptionSetValuesAsync(maskNode, 10).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 003")]
        public Task FlipSecondWritableBitAsync()
        {
            return AssertAppliedAsync([0x07, 0x01], s_validBits, [0x07, 0x01]);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 004")]
        public Task FlipEveryOddWritableBitAsync()
        {
            return AssertAppliedAsync([0x50, 0x00], [0x55, 0x01], [0x50, 0x00]);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 005")]
        public Task SetAllWritableBitsAsync()
        {
            return AssertAppliedAsync([0xFF, 0x03], s_validBits, [0xFF, 0x03]);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 006")]
        public Task ClearAllWritableBitsAsync()
        {
            return AssertAppliedAsync([0x00, 0x00], s_validBits, [0x00, 0x00]);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 007")]
        public Task FlipNonWritableBitsAsync()
        {
            return AssertUnchangedAsync([0x05, 0xFD], [0x00, 0xFC], StatusCodes.BadOutOfRange);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 008")]
        public async Task WriteMaximumByteStringLengthAsync()
        {
            Variant limit = await ReadGoodValueAsync(
                VariableIds.Server_ServerCapabilities_MaxByteStringLength).ConfigureAwait(false);

            // Value and ValidBits share one message, so the length stays below the
            // message size limit even if the server allows longer ByteStrings.
            int length = (int)Math.Min(limit.GetUInt32() == 0 ? 65536 : limit.GetUInt32(), 65536);
            byte[] value = new byte[length];
            byte[] validBits = new byte[length];
            value[0] = 0xFF;
            validBits[0] = 0xFF;

            await AssertUnchangedAsync(value, validBits, StatusCodes.BadOutOfRange).ConfigureAwait(false);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 009")]
        public Task WriteOneByteValueWithTwoByteValidBitsAsync()
        {
            return AssertUnchangedAsync([0x18], [0x00, 0xFF], StatusCodes.BadOutOfRange);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 010")]
        public Task WriteOneByteValueAndValidBitsAsync()
        {
            return AssertUnchangedAsync([0x18], [0xFF], StatusCodes.BadOutOfRange);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 011")]
        public Task WriteEmptyValueAndValidBitsAsync()
        {
            return AssertUnchangedAsync([], [], StatusCodes.BadOutOfRange);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 012")]
        public Task WriteValueWithEmptyValidBitsAsync()
        {
            return AssertUnchangedAsync([0xFF, 0x03], [], StatusCodes.BadOutOfRange);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 013")]
        public Task WriteEmptyValueWithOneByteValidBitsAsync()
        {
            return AssertUnchangedAsync([], [0xFF], StatusCodes.BadOutOfRange);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 014")]
        public Task WriteValueWithZeroValidBitsAsync()
        {
            // Part 3 8.40 applies no bit and defines no error for this write.
            return AssertUnchangedAsync([0xFF, 0x03], [0x00, 0x00], StatusCodes.Good);
        }

        [Test]
        [Property("Compliance", "Base Info OptionSet | 015")]
        public Task WriteWritableAndNonWritableBitsAsync()
        {
            // The value also sets bits without a meaning; the ValidBits do not select them.
            return AssertAppliedAsync([0xFA, 0xFE], s_validBits, [0xFA, 0x02]);
        }

        /// <summary>
        /// A write that selects writable bits and also bits without a meaning is
        /// rejected as a whole (Part 3 8.40).
        /// </summary>
        [Test]
        public Task WriteSelectingWritableAndNonWritableBitsIsRejectedAsync()
        {
            return AssertUnchangedAsync([0xFA, 0xFE], [0xFF, 0xFF], StatusCodes.BadOutOfRange);
        }

        /// <summary>
        /// Writes an OptionSet that changes the value and verifies the result with
        /// Read and with a data change notification.
        /// </summary>
        private async Task AssertAppliedAsync(byte[] value, byte[] validBits, byte[] expected)
        {
            uint subscriptionId = await CreateMonitoredFeaturesAsync().ConfigureAwait(false);
            try
            {
                Assert.That(await WriteOptionSetAsync(value, validBits).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));

                AssertOptionSet(await ReadOptionSetAsync().ConfigureAwait(false), expected);

                List<MonitoredItemNotification> changes = await PublishUntilAsync(
                    subscriptionId, c => c.Count > 0).ConfigureAwait(false);
                Assert.That(changes, Is.Not.Empty, "The new value must be reported.");
                AssertOptionSet(ToOptionSet(changes[^1].Value.WrappedValue), expected);
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Writes an OptionSet that must not change the value and verifies that Read
        /// returns the initial value and that no data change is reported.
        /// </summary>
        private async Task AssertUnchangedAsync(byte[] value, byte[] validBits, StatusCode expectedStatus)
        {
            uint subscriptionId = await CreateMonitoredFeaturesAsync().ConfigureAwait(false);
            try
            {
                Assert.That(await WriteOptionSetAsync(value, validBits).ConfigureAwait(false),
                    Is.EqualTo(expectedStatus));

                AssertOptionSet(await ReadOptionSetAsync().ConfigureAwait(false), s_initialValue);

                // A valid write follows: the first change that is reported must be that one.
                byte[] marker = [0xAA, 0x02];
                Assert.That(await WriteOptionSetAsync(marker, s_validBits).ConfigureAwait(false),
                    Is.EqualTo(StatusCodes.Good));
                List<MonitoredItemNotification> changes = await PublishUntilAsync(
                    subscriptionId, c => c.Count > 0).ConfigureAwait(false);
                Assert.That(changes, Has.Count.EqualTo(1), "Only the valid write may be reported.");
                AssertOptionSet(ToOptionSet(changes[0].Value.WrappedValue), marker);
            }
            finally
            {
                await DeleteSubscriptionAsync(subscriptionId).ConfigureAwait(false);
            }
        }

        private async Task<uint> CreateMonitoredFeaturesAsync()
        {
            uint subscriptionId = await CreateFastSubscriptionAsync().ConfigureAwait(false);
            IList<MonitoredItemCreateResult> created = await CreateValueItemsAsync(
                subscriptionId, [FeaturesNode]).ConfigureAwait(false);
            Assert.That(StatusCode.IsGood(created[0].StatusCode), Is.True);
            List<MonitoredItemNotification> initial = await PublishUntilAsync(
                subscriptionId, c => c.Count > 0).ConfigureAwait(false);
            Assert.That(initial, Is.Not.Empty, "The initial value must be reported.");
            AssertOptionSet(ToOptionSet(initial[^1].Value.WrappedValue), s_initialValue);
            return subscriptionId;
        }

        private Task<StatusCode> WriteOptionSetAsync(byte[] value, byte[] validBits)
        {
            return WriteAsync(
                FeaturesNode,
                Variant.From(new ExtensionObject(new ReferenceFeaturesOptionSet
                {
                    Value = ByteString.From(value),
                    ValidBits = ByteString.From(validBits)
                })));
        }

        private async Task<OptionSet> ReadOptionSetAsync()
        {
            return ToOptionSet(await ReadGoodValueAsync(FeaturesNode).ConfigureAwait(false));
        }

        private static OptionSet ToOptionSet(Variant value)
        {
            Assert.That(value.TryGetStructure<OptionSet>(out OptionSet? optionSet), Is.True,
                "The value must be an OptionSet.");
            return optionSet!;
        }

        private static void AssertOptionSet(OptionSet optionSet, byte[] expected)
        {
            Assert.That(optionSet.Value.ToArray(), Is.EqualTo(expected));
            Assert.That(optionSet.ValidBits.ToArray(), Is.EqualTo(s_validBits),
                "A write must not change the ValidBits of the variable.");
        }

        private async Task AssertOptionSetValuesAsync(NodeId nodeId, int expectedCount)
        {
            NodeId propertyId = await RequireChildAsync(nodeId, BrowseNames.OptionSetValues).ConfigureAwait(false);
            Variant value = await ReadGoodValueAsync(propertyId).ConfigureAwait(false);
            Assert.That(value.TryGetValue(out ArrayOf<LocalizedText> texts), Is.True);
            Assert.That(texts.Count, Is.EqualTo(expectedCount));
            foreach (LocalizedText text in texts)
            {
                Assert.That(text.Text, Is.Not.Null.And.Not.Empty);
            }
        }

        private static int CountBits(byte[] bytes)
        {
            int count = 0;
            foreach (byte value in bytes)
            {
                for (int bit = 0; bit < 8; bit++)
                {
                    count += (value >> bit) & 1;
                }
            }
            return count;
        }
    }
}
