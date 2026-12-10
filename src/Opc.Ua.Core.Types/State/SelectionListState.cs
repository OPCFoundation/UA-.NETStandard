// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;

namespace Opc.Ua
{
    /// <summary>
    /// Enforces the SelectionListType write contract from OPC UA Part 5 section 7.18:
    /// when the optional RestrictToList property is present and true, a written value
    /// must be one of the entries in the mandatory Selections property. Access level,
    /// data type and index range validation continue to be handled by the base class.
    /// </summary>
    public partial class SelectionListState
    {
        /// <inheritdoc/>
        protected override AttributeWriteResult ValidateValueWrite(
            ISystemContext context,
            NumericRange indexRange,
            Variant value)
        {
            // Runs after the access level, user access and data type checks, so their
            // error codes keep precedence over BadOutOfRange.
            if (indexRange.IsNull &&
                IsRestrictedToList(context) &&
                !IsMemberOfSelections(context, value))
            {
                return StatusCodes.BadOutOfRange;
            }

            return base.ValidateValueWrite(context, indexRange, value);
        }

        /// <summary>
        /// Returns true when the RestrictToList property exists and is set to true.
        /// </summary>
        private bool IsRestrictedToList(ISystemContext context)
        {
            return FindChild(context, new QualifiedName(BrowseNames.RestrictToList)) is BaseVariableState restrictToList &&
                restrictToList.WrappedValue.TryGetValue(out bool enabled) &&
                enabled;
        }

        /// <summary>
        /// Determines whether <paramref name="value"/> is one of the entries in the
        /// mandatory Selections property. Selections is mandatory: a missing or non-array
        /// value is a malformed node and rejects the write, and an empty array permits no
        /// value. Expand lifts each entry into a Variant, so membership is a data-type
        /// independent Variant equality check across every OPC UA built-in type.
        /// </summary>
        private bool IsMemberOfSelections(ISystemContext context, Variant value)
        {
            Variant selections = FindChild(context, new QualifiedName(BrowseNames.Selections)) is BaseVariableState property
                ? property.WrappedValue
                : Variant.Null;

            return selections.TypeInfo.IsArray && selections.Expand().Contains(value);
        }
    }
}
