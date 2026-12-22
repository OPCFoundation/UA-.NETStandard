// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using Opc.Ua.OpenUsd.Scene;

namespace Opc.Ua.OpenUsd.Server.Scene
{
    public static partial class UsdSceneMaterializer
    {
        /// <summary>
        /// Checks the hierarchy and sample budgets without building any UA nodes.
        /// </summary>
        private static void ValidateHierarchyAndSampleLimits(UsdStage stage, UsdMaterializationOptions options)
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

            int remainingSamples = maxSamples;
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
        }
    }
}
