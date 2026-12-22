// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using Opc.Ua.Client;
using Opc.Ua.Client.TestFramework;
using static Opc.Ua.InformationModel.Tests.ComplianceEventHelpers;

namespace Opc.Ua.InformationModel.Tests
{
    /// <summary>
    /// Compliance test (suite 3335) for the Base Info System Status conformance unit: shuts
    /// down this fixture's own in-process reference server (every <see cref="TestFixture"/>
    /// starts its own server, so no other fixture is affected) and observes ServerState and
    /// SecondsTillShutdown while the server announces the shutdown.
    /// </summary>
    [TestFixture]
    [Category("Conformance")]
    [Category("BaseInfoSystemStatus")]
    public class BaseInfoSystemStatusShutdownComplianceTests : TestFixture
    {
        /// <inheritdoc/>
        protected override void ConfigureServer(ApplicationConfiguration configuration)
        {
            // announce the shutdown for a few seconds while clients are connected.
            configuration.ServerConfiguration!.ShutdownDelay = ShutdownDelaySeconds;
        }

        [Test]
        [Property("Compliance", "Base Info System Status | 003")]
        public async Task ShutdownAnnouncesStateAndSecondsTillShutdownAsync()
        {
            ISession session = Session;
            uint subscriptionId = await CreateSubscriptionAsync(session).ConfigureAwait(false);
            await CreateGoodItemsAsync(session, subscriptionId,
                ValueItem(VariableIds.Server_ServerStatus_State, 1),
                ValueItem(VariableIds.Server_ServerStatus_SecondsTillShutdown, 2)).ConfigureAwait(false);

            var dataChanges = new List<(uint Handle, DataValue Value)>();
            var acks = new List<SubscriptionAcknowledgement>();
            for (int i = 0; i < 20 && dataChanges.Count < 2; i++)
            {
                await PublishOnceAsync(session, acks, null, dataChanges).ConfigureAwait(false);
            }
            Assert.That(StateOf(dataChanges.Last(d => d.Handle == 1).Value), Is.EqualTo(ServerState.Running));
            dataChanges.Clear();

            var sw = Stopwatch.StartNew();
            Task stop = ReferenceServer.StopAsync().AsTask();
            long shutdownSeenAt = -1;
            uint maxSecondsTillShutdown = 0;
            while (!stop.IsCompleted && sw.ElapsedMilliseconds < 30_000)
            {
                try
                {
                    await PublishOnceAsync(session, acks, null, dataChanges, 2000).ConfigureAwait(false);
                }
                catch (ServiceResultException ex)
                {
                    // the server closes the session at the end of the countdown.
                    TestContext.Out.WriteLine($"Publish failed after {sw.ElapsedMilliseconds} ms: {ex.StatusCode}");
                    await Task.Delay(100).ConfigureAwait(false);
                    continue;
                }
                if (shutdownSeenAt < 0 &&
                    dataChanges.Any(d => d.Handle == 1 && StateOf(d.Value) == ServerState.Shutdown))
                {
                    shutdownSeenAt = sw.ElapsedMilliseconds;
                }
                foreach ((uint handle, DataValue value) in dataChanges.Where(d => d.Handle == 2))
                {
                    if (value.WrappedValue.TryGetValue(out uint seconds) && seconds > maxSecondsTillShutdown)
                    {
                        maxSecondsTillShutdown = seconds;
                    }
                }
            }
            await stop.ConfigureAwait(false);
            long stoppedAt = sw.ElapsedMilliseconds;

            // the session is gone with the server: do not close it again in the teardown.
            session.Dispose();
            Session = null!;

            Assert.That(shutdownSeenAt, Is.GreaterThanOrEqualTo(0), "ServerState=Shutdown (4) was not reported.");
            Assert.That(maxSecondsTillShutdown, Is.GreaterThan(0u), "SecondsTillShutdown was not counted down.");
            Assert.That(maxSecondsTillShutdown, Is.LessThanOrEqualTo((uint)ShutdownDelaySeconds));
            Assert.That(stoppedAt - shutdownSeenAt, Is.GreaterThanOrEqualTo(1000),
                "The server shut down immediately after announcing the shutdown.");
        }

        private static ServerState StateOf(DataValue value)
        {
            Assert.That(value.WrappedValue.TryGetValue(out int state), Is.True, $"ServerState value {value}");
            return (ServerState)state;
        }

        private const int ShutdownDelaySeconds = 3;
    }
}
