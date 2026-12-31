// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using Opc.Ua.OpenUsd.Scene;

namespace Opc.Ua.OpenUsd.Server.Scene
{
    public static partial class UsdSceneMaterializer
    {
        /// <summary>
        /// Checks the hierarchy, retained samples and represented values without building any UA nodes.
        /// </summary>
        private static void ValidateResourceLimits(UsdStage stage, UsdMaterializationOptions options)
        {
            int maxDepth = options.MaxHierarchyDepth;
            if (maxDepth is < 0 or > 256)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options), maxDepth, "MaxHierarchyDepth must be between 0 and 256.");
            }

            int maxSamples = options.MaxRetainedTimeSamples;
            if (maxSamples < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options), maxSamples, "MaxRetainedTimeSamples must be nonnegative.");
            }

            int maxArrayElements = options.MaxArrayElements;
            if (maxArrayElements < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options), maxArrayElements, "MaxArrayElements must be nonnegative.");
            }

            int maxValueDepth = options.MaxValueNestingDepth;
            if (maxValueDepth is < 1 or > 256)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options), maxValueDepth, "MaxValueNestingDepth must be between 1 and 256.");
            }

            int remainingSamples = maxSamples;
            int remainingArrayElements = maxArrayElements;
            foreach (UsdPrim root in stage.RootPrims)
            {
                CheckPrim(root, 1);
            }

            void CheckPrim(UsdPrim prim, int depth)
            {
                if (depth > maxDepth)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "Scene exceeds MaxHierarchyDepth ({0}).", maxDepth);
                }

                foreach (UsdAttribute attribute in prim.Attributes)
                {
                    int count = attribute.TimeSamples.Count;
                    if (count > remainingSamples)
                    {
                        throw ServiceResultException.Create(
                            StatusCodes.BadEncodingLimitsExceeded,
                            "Scene exceeds MaxRetainedTimeSamples ({0}).", maxSamples);
                    }
                    remainingSamples -= count;

                    CheckValue(attribute.Value, 1);
                    if (count > 0)
                    {
                        foreach (KeyValuePair<double, UsdValue> sample in attribute.TimeSamples)
                        {
                            CheckValue(sample.Value, 1);
                        }
                    }
                }

                if (options.MaterializeMetadata && prim.Metadata.Count > 0)
                {
                    CheckMetadataEntries(prim.Metadata, 1);
                }

                if (options.MaterializeComposition)
                {
                    foreach (UsdVariantSet set in prim.VariantSets)
                    {
                        foreach (UsdPrim branch in set.Variants)
                        {
                            CheckPrim(branch, depth + 1);
                        }
                    }
                }

                foreach (UsdPrim child in prim.Children)
                {
                    CheckPrim(child, depth + 1);
                }
            }

            void CheckMetadataEntries(IEnumerable<KeyValuePair<string, UsdValue>> entries, int depth)
            {
                foreach (KeyValuePair<string, UsdValue> entry in entries)
                {
                    if (!string.IsNullOrEmpty(entry.Key))
                    {
                        CheckValue(entry.Value, depth, metadataEntry: true);
                    }
                }
            }

            void CheckValue(in UsdValue value, int depth, bool insideArray = false, bool metadataEntry = false)
            {
                if (value.TryGetItems(out ArrayOf<UsdValue> items))
                {
                    CheckValueDepth(depth);
                    bool countItems = insideArray || value.Kind == UsdValueKind.Array;
                    if (countItems)
                    {
                        // The parent already paid for one slot, even for an empty group.
                        // Charge the additional components without summing or multiplying lengths.
                        int slots = items.Count - (insideArray && items.Count > 0 ? 1 : 0);
                        if (slots > remainingArrayElements)
                        {
                            throw ServiceResultException.Create(
                                StatusCodes.BadEncodingLimitsExceeded,
                                "Scene exceeds MaxArrayElements ({0}).", maxArrayElements);
                        }
                        remainingArrayElements -= slots;
                    }

                    foreach (ref readonly UsdValue item in items)
                    {
                        CheckValue(in item, depth + 1, countItems);
                    }
                }
                else if (value.TryGetDictionary(out IReadOnlyDictionary<string, UsdValue> entries))
                {
                    CheckValueDepth(depth);
                    if (metadataEntry)
                    {
                        CheckMetadataEntries(entries, depth + 1);
                    }
                    else
                    {
                        // Unlike a metadata folder, an inline dictionary retains empty keys.
                        foreach (KeyValuePair<string, UsdValue> entry in entries)
                        {
                            CheckValue(entry.Value, depth + 1);
                        }
                    }
                }
            }

            void CheckValueDepth(int depth)
            {
                if (depth > maxValueDepth)
                {
                    throw ServiceResultException.Create(
                        StatusCodes.BadEncodingLimitsExceeded,
                        "Scene exceeds MaxValueNestingDepth ({0}).", maxValueDepth);
                }
            }
        }
    }
}
