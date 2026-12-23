// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using ISession = Opc.Ua.Client.ISession;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance tests for the number of browse continuation points a Session may hold
    /// across Browse calls. OPC 10000-4 7.9: a Server frees the ContinuationPoints of prior
    /// requests of the Session when a new request needs them, and answers a released one with
    /// Bad_ContinuationPointInvalid. Bad_NoContinuationPoints is only for the operations of
    /// one request that do not fit.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("ViewServices")]
    public class ViewContinuationPointLimitComplianceTests : TestFixture
    {
        private const int ConformanceUnitLimit = 10;

        /// <summary>
        /// 2X Browse calls, then BrowseNext with each continuation point in the same order:
        /// the X oldest points were freed, the X newest ones continue.
        /// </summary>
        [Test]
        [Property("Compliance", "View Minimum Continuation Point 01 | 003")]
        public async Task BrowseTwiceTheLimitFreesTheOldestContinuationPointsAsync()
        {
            ISession session = await ClientFixture.ConnectAsync(ServerUrl, SecurityPolicies.None).ConfigureAwait(false);
            try
            {
                int limit = await ReadLimitAsync(session).ConfigureAwait(false);
                await AssertOldestFreedAsync(session, limit, 2 * limit).ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync(5000, true, CancellationToken.None).ConfigureAwait(false);
                session.Dispose();
            }
        }

        /// <summary>
        /// One Browse call more than the conformance unit supports: it succeeds and only the
        /// oldest continuation point is freed for it.
        /// </summary>
        [Test]
        [Property("Compliance", "View Minimum Continuation Point 10 | Err-001")]
        public async Task BrowseOneMoreThanTheLimitFreesTheOldestContinuationPointAsync()
        {
            ISession session = await ClientFixture.ConnectAsync(ServerUrl, SecurityPolicies.None).ConfigureAwait(false);
            try
            {
                int limit = await ReadLimitAsync(session).ConfigureAwait(false);
                Assert.That(limit, Is.EqualTo(ConformanceUnitLimit), "MaxBrowseContinuationPoints");
                await AssertOldestFreedAsync(session, limit, limit + 1).ConfigureAwait(false);
            }
            finally
            {
                await session.CloseAsync(5000, true, CancellationToken.None).ConfigureAwait(false);
                session.Dispose();
            }
        }

        private static async Task<int> ReadLimitAsync(ISession session)
        {
            DataValue value = await session.ReadValueAsync(
                VariableIds.Server_ServerCapabilities_MaxBrowseContinuationPoints,
                CancellationToken.None).ConfigureAwait(false);
            Assert.That(value.WrappedValue.TryGetValue(out ushort limit), Is.True, "MaxBrowseContinuationPoints");
            Assert.That(limit, Is.GreaterThan(0), "The server must limit the continuation points.");
            return limit;
        }

        private static async Task AssertOldestFreedAsync(ISession session, int limit, int browseCalls)
        {
            var continuationPoints = new List<ByteString>();
            for (int ii = 0; ii < browseCalls; ii++)
            {
                BrowseResponse response = await session.BrowseAsync(
                    null,
                    null,
                    1,
                    new BrowseDescription[]
                    {
                        new()
                        {
                            NodeId = ObjectIds.RootFolder,
                            BrowseDirection = BrowseDirection.Forward,
                            ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
                            IncludeSubtypes = true,
                            ResultMask = (uint)BrowseResultMask.All
                        }
                    }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                BrowseResult result = response.Results[0];
                Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), $"Browse {ii}");
                Assert.That(result.References.Count, Is.EqualTo(1), $"Browse {ii}");
                Assert.That(result.ContinuationPoint.IsEmpty, Is.False, $"Browse {ii}");
                continuationPoints.Add(result.ContinuationPoint);
            }

            int freed = browseCalls - limit;
            for (int ii = 0; ii < browseCalls; ii++)
            {
                BrowseNextResponse response = await session.BrowseNextAsync(
                    null,
                    false,
                    new[] { continuationPoints[ii] }.ToArrayOf(),
                    CancellationToken.None).ConfigureAwait(false);
                BrowseResult result = response.Results[0];
                if (ii < freed)
                {
                    Assert.That(
                        result.StatusCode,
                        Is.EqualTo(StatusCodes.BadContinuationPointInvalid),
                        $"BrowseNext {ii} uses a freed continuation point.");
                }
                else
                {
                    Assert.That(result.StatusCode, Is.EqualTo(StatusCodes.Good), $"BrowseNext {ii}");
                    Assert.That(result.References.Count, Is.EqualTo(1), $"BrowseNext {ii}");
                }
            }
        }
    }
}
