// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Opc.Ua.AI.Tests
{
    /// <summary>
    /// Runs CTT-AiModelManagement-DataTypes-02 against the shared signed AI host.
    /// </summary>
    public sealed partial class AiTransferLiveTests
    {
        /// <summary>
        /// Compares every native AI Structure subtype with the frozen normative NodeSet.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Explicit("Requires the staged exact AI model and the frozen normative NodeSet.")]
        public Task SignedSessionExposesFrozenAiStructureDefinitionsAsync()
        {
            Assume.That(TestContext.Parameters["PhysicalAiC1ExactModel"], Is.EqualTo("true"),
                "The staged exact AI model is not active.");
            string frozen = Environment.GetEnvironmentVariable("OPCUA_AI_FROZEN_NODESET")
                ?? throw new AssertionException("Set OPCUA_AI_FROZEN_NODESET to the frozen AI NodeSet path.");
            return WithReadOnlyAiSessionAsync((session, ct) =>
                AiStructureConformanceTests.AssertStagedStructuresAsync(session, frozen, ct));
        }
    }
}
