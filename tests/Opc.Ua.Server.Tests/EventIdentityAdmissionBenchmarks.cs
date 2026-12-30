// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Moq;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Cost of admitting an event to the identity table of the server, with room in the table
    /// and with a table that is full of live events.
    /// </summary>
    [MemoryDiagnoser]
    // CA1001: benchmark class; ownership/disposal is handled by BenchmarkDotNet's
    // [GlobalSetup]/[GlobalCleanup] lifecycle.
#pragma warning disable CA1001
    public class EventIdentityAdmissionBenchmarks
#pragma warning restore CA1001
    {
        /// <summary>
        /// Whether live events use up the default capacity of the table.
        /// </summary>
        [Params(false, true)]
        public bool TableFull { get; set; }

        [GlobalSetup]
        public void Setup()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var server = new Mock<IServerInternal>();
            var namespaceUris = new NamespaceTable();
            server.Setup(s => s.Telemetry).Returns(telemetry);
            server.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            server.Setup(s => s.ServerUris).Returns(new StringTable());
            server.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            server.Setup(s => s.Factory).Returns(new Mock<IEncodeableFactory>().Object);
            m_context = new ServerSystemContext(server.Object);
            m_manager = new EventManager(server.Object, 1000, 1000, new EventIdentityAdmissionOptions());

            m_admitted = NewEvent();
            m_manager.AdmitEvent(m_context, m_admitted);
            m_sealed = (BaseEventState)m_admitted.Clone();
            m_manager.TransferEventIdentity(m_context, m_admitted, m_sealed);

            int live = TableFull ? new EventIdentityAdmissionOptions().MaxEventIdentities - 1 : 0;
            m_live = [.. Enumerable.Range(0, live).Select(_ => NewEvent())];
            foreach (BaseEventState e in m_live)
            {
                m_manager.AdmitEvent(m_context, e);
            }
            m_new = NewEvent();
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            m_manager.Dispose();
        }

        /// <summary>
        /// Admits the snapshot that the publication pipeline queues to every item.
        /// </summary>
        [Benchmark]
        public int AdmitSealedSnapshot()
        {
            m_manager.AdmitEvent(m_context, m_sealed);
            return 1;
        }

        /// <summary>
        /// Admits an event again that was admitted before if the table had room.
        /// </summary>
        [Benchmark]
        public int AdmitEvent()
        {
            m_manager.AdmitEvent(m_context, m_new);
            return 1;
        }

        private BaseEventState NewEvent()
        {
            var e = new BaseEventState(null);
            e.Initialize(m_context, null, EventSeverity.Low, new LocalizedText("event"));
            return e;
        }

        private ServerSystemContext m_context = null!;
        private EventManager m_manager = null!;
        private BaseEventState m_admitted = null!;
        private BaseEventState m_sealed = null!;
        private BaseEventState m_new = null!;
        private BaseEventState[] m_live = null!;
    }
}
