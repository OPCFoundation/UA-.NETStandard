// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using IServerInternal = Opc.Ua.Server.IServerInternal;
using Ua = Opc.Ua;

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

        /// <summary>
        /// Runs the DataTypes-03 declaration subset without creating or reading any structured instance.
        /// </summary>
        [Test]
        [Category("Integration")]
        [Explicit("Requires the staged exact AI model and the frozen normative NodeSet.")]
        public Task SignedSessionExposesFrozenAiBinaryEncodingDeclarationsAsync()
        {
            Assert.That(TestContext.Parameters["PhysicalAiC1ExactModel"], Is.EqualTo("true"));
            string frozen = Environment.GetEnvironmentVariable("OPCUA_AI_FROZEN_NODESET")
                ?? throw new AssertionException("Set OPCUA_AI_FROZEN_NODESET to the frozen AI NodeSet path.");
            return RunSignedAiFixtureAsync(async (session, server, _, ct) =>
            {
                Ua.Server.ISession accepted = ((IServerInternal)server).SessionManager.GetSessions()
                    .Single(candidate => candidate.Id == session.SessionId);
                var before = accepted.ReadDiagnostics(d => (d.CallCount.TotalCount, d.CallCount.ErrorCount,
                    Writes: d.WriteCount.TotalCount));
                await AiStructureConformanceTests.AssertStagedBinaryEncodingsAsync(session, frozen, ct)
                    .ConfigureAwait(false);
                var after = accepted.ReadDiagnostics(d => (d.CallCount.TotalCount, d.CallCount.ErrorCount,
                    Writes: d.WriteCount.TotalCount));
                Assert.That(before, Is.EqualTo((0u, 0u, 0u)));
                Assert.That(after, Is.EqualTo(before));
                TestContext.Out.WriteLine($"Call, Call errors, Write before={before}; after={after}");
                TestContext.Out.WriteLine("DataTypes-03 partial: structured instance reads unassessed.");
            });
        }
    }
}
