// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace Opc.Ua.OpenUsd.Scene
{
    /// <summary>
    /// A composed USD stage — the root of a materialized scene
    /// (draft OPC UA — OpenUSD Scene Materialization §5.1).
    /// </summary>
    public sealed class UsdStage
    {
        /// <summary>
        /// Creates a stage.
        /// </summary>
        /// <param name="stageName">The stage name, used as the BrowseName of the
        /// materialized <c>UsdStageType</c> Object.</param>
        public UsdStage(string stageName)
        {
            StageName = stageName ?? string.Empty;
        }

        /// <summary>
        /// The stage name.
        /// </summary>
        public string StageName { get; }

        /// <summary>
        /// The identifier of the root layer the stage was composed from.
        /// </summary>
        public string RootLayerIdentifier { get; set; } = string.Empty;

        /// <summary>
        /// The stage's default prim name, when authored.
        /// </summary>
        public string DefaultPrim { get; set; } = string.Empty;

        /// <summary>
        /// The stage up axis and its source authorship. New stages use the generic Y fallback.
        /// </summary>
        public UsdStageUpAxis UpAxis { get; set; } = UsdStageUpAxis.Unauthored("Y");

        /// <summary>
        /// Metres per stage unit and source authorship. New stages use the standard 0.01 fallback.
        /// </summary>
        public UsdStageLinearUnits MetersPerUnit { get; set; } = UsdStageLinearUnits.Unauthored;

        /// <summary>
        /// Kilograms per stage mass unit, when authored.
        /// </summary>
        public double? KilogramsPerUnit { get; set; }

        /// <summary>
        /// Time codes per second, when authored. Relates USD time codes to wall clock only
        /// together with an explicit epoch declared by a recording profile (§9).
        /// </summary>
        public double? TimeCodesPerSecond { get; set; }

        /// <summary>
        /// The start of the stage timeline, when authored.
        /// </summary>
        public double? StartTimeCode { get; set; }

        /// <summary>
        /// The end of the stage timeline, when authored.
        /// </summary>
        public double? EndTimeCode { get; set; }

        /// <summary>
        /// Free-form documentation authored on the stage.
        /// </summary>
        public string Documentation { get; set; } = string.Empty;

        /// <summary>
        /// The composed root prims.
        /// </summary>
        public IList<UsdPrim> RootPrims { get; } = new List<UsdPrim>();

        /// <summary>
        /// Adds a root prim to the stage.
        /// </summary>
        /// <param name="prim">The prim to add.</param>
        /// <returns>The added prim, for chaining.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="prim"/> compares equal to <see langword="null"/>.
        /// </exception>
        public UsdPrim AddRootPrim(UsdPrim prim)
        {
            if (prim == null)
            {
                throw new ArgumentNullException(nameof(prim));
            }
            prim.Parent = null;
            RootPrims.Add(prim);
            return prim;
        }

        /// <summary>
        /// Enumerates every prim in the stage, depth first in authored order.
        /// </summary>
        /// <returns>All prims.</returns>
        public IEnumerable<UsdPrim> AllPrims()
        {
            foreach (UsdPrim root in RootPrims)
            {
                foreach (UsdPrim prim in root.DescendantsAndSelf())
                {
                    yield return prim;
                }
            }
        }

        /// <summary>
        /// Finds a prim by absolute path.
        /// </summary>
        /// <param name="path">The absolute SdfPath.</param>
        /// <returns>The prim, or <c>null</c> when the stage contains no such path.</returns>
        public UsdPrim? Find(string path)
        {
            foreach (UsdPrim root in RootPrims)
            {
                UsdPrim? found = root.Find(path);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }
    }
}
