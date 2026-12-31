// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

namespace Opc.Ua.Wot
{
    /// <summary>
    /// Applies Unicode 15.0.0 full default uppercase to OPC 10101-3 projection names.
    /// </summary>
    internal static partial class WotProjectionUppercase
    {
        /// <summary>
        /// Uppercases only the first code point, without tailoring or normalizing the name.
        /// </summary>
        internal static string ToUpperFirst(string name)
        {
            if (name.Length == 0)
            {
                return name;
            }

            bool isPair = char.IsSurrogatePair(name, 0);
            int scalar = isPair ? char.ConvertToUtf32(name, 0) : name[0];
            string? mapped = GetExpansion(scalar);
            if (mapped is null)
            {
                int upper = FindSingleMapping(scalar);
                if (upper == scalar)
                {
                    return name;
                }
                mapped = char.ConvertFromUtf32(upper);
            }
            return mapped + name[(isPair ? 2 : 1)..];
        }

        private static int FindSingleMapping(int scalar)
        {
            int low = 0;
            int high = s_singleMappings.Length - 1;
            while (low <= high)
            {
                int mid = low + ((high - low) / 2);
                (int source, int upper) = s_singleMappings[mid];
                if (source == scalar)
                {
                    return upper;
                }
                if (source < scalar)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }
            return scalar;
        }
    }
}
