// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading.Tasks;
using NUnit.Framework;
using static Opc.Ua.InformationModel.Tests.DataAccessArrayItemTestHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests (suite 3335) of the Data Access ArrayItemType conformance unit
    /// for the one-dimensional subtypes YArrayItemType and XYArrayItemType, and the
    /// Data Access Semantic Changes case for them.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("DataAccessArrayItemType")]
    public class DataAccessArrayItemComplianceTests : DataAccessArrayItemComplianceBase
    {
        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 001")]
        public Task YArrayBrowseForwardReferencesAsync()
        {
            return BrowseItemStepAsync(YArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 002")]
        public Task YArrayTranslatePropertyPathsAsync()
        {
            return TranslatePropertiesStepAsync(YArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 003")]
        public Task YArrayReadValueAsync()
        {
            return ReadValueStepAsync(YArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 004")]
        public Task YArrayReadIndexRangeAsync()
        {
            return ReadIndexRangeStepAsync(YArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 005")]
        public Task YArrayReadPropertiesAsync()
        {
            return ReadPropertiesStepAsync(YArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 006")]
        public Task YArrayWriteAllElementsAsync()
        {
            return WriteAllElementsStepAsync(YArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 007")]
        public Task YArrayWriteOneElementInsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(YArray, insideEuRange: true);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 008")]
        public Task YArrayWriteOneElementOutsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(YArray, insideEuRange: false);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 009")]
        public Task YArraySubscribeWriteAllElementsAsync()
        {
            return SubscribeWriteStepAsync(YArray, ArrayWrite.AllElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 010")]
        public Task YArraySubscribeWriteFirstElementAsync()
        {
            return SubscribeWriteStepAsync(YArray, ArrayWrite.FirstElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 011")]
        public Task YArraySubscribeWriteLastElementAsync()
        {
            return SubscribeWriteStepAsync(YArray, ArrayWrite.LastElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 012")]
        public Task YArraySubscribeWriteMiddleTwoElementsAsync()
        {
            return SubscribeWriteStepAsync(YArray, ArrayWrite.MiddleTwoElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 013")]
        public Task XYArrayBrowseForwardReferencesAsync()
        {
            return BrowseItemStepAsync(XYArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 014")]
        public Task XYArrayTranslatePropertyPathsAsync()
        {
            return TranslatePropertiesStepAsync(XYArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 015")]
        public Task XYArrayReadValueAsync()
        {
            return ReadValueStepAsync(XYArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 016")]
        public Task XYArrayReadIndexRangeAsync()
        {
            return ReadIndexRangeStepAsync(XYArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 017")]
        public Task XYArrayReadPropertiesAsync()
        {
            return ReadPropertiesStepAsync(XYArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 018")]
        public Task XYArrayWriteAllElementsAsync()
        {
            return WriteAllElementsStepAsync(XYArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 019")]
        public Task XYArrayWriteOneElementInsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(XYArray, insideEuRange: true);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 020")]
        public Task XYArrayWriteOneElementOutsideEuRangeAsync()
        {
            return WriteOneElementStepAsync(XYArray, insideEuRange: false);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 021")]
        public Task XYArraySubscribeWriteAllElementsAsync()
        {
            return SubscribeWriteStepAsync(XYArray, ArrayWrite.AllElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 022")]
        public Task XYArraySubscribeWriteFirstElementAsync()
        {
            return SubscribeWriteStepAsync(XYArray, ArrayWrite.FirstElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 023")]
        public Task XYArraySubscribeWriteLastElementAsync()
        {
            return SubscribeWriteStepAsync(XYArray, ArrayWrite.LastElement);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | 024")]
        public Task XYArraySubscribeWriteMiddleTwoElementsAsync()
        {
            return SubscribeWriteStepAsync(XYArray, ArrayWrite.MiddleTwoElements);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-001")]
        public Task YArrayReadIndexRangeOutOfBoundsAsync()
        {
            return ReadOutOfBoundsStepAsync(YArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-002")]
        public Task YArrayWriteIndexRangeOutOfBoundsAsync()
        {
            return WriteOutOfBoundsStepAsync(YArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-004")]
        public Task XYArrayReadIndexRangeOutOfBoundsAsync()
        {
            return ReadOutOfBoundsStepAsync(XYArray);
        }

        [Test]
        [Property("Compliance", "Data Access ArrayItemType | Err-005")]
        public Task XYArrayWriteIndexRangeOutOfBoundsAsync()
        {
            return WriteOutOfBoundsStepAsync(XYArray);
        }

        [Test]
        [Property("Compliance", "Data Access Semantic Changes | 014")]
        public async Task YAndXYArraySemanticsChangedOnPropertyWriteAsync()
        {
            await SemanticChangeStepAsync(YArray).ConfigureAwait(false);
            await SemanticChangeStepAsync(XYArray).ConfigureAwait(false);
        }
    }
}
