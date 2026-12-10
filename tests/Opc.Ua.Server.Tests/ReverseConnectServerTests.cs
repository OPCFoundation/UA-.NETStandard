// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.ObjectModel;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    [TestFixture]
    [Category("ReverseConnect")]
    [SetCulture("en-us")]
    [SetUICulture("en-us")]
    [Parallelizable]
    public class ReverseConnectServerTests
    {
        private ITelemetryContext m_telemetry;

        [SetUp]
        public void SetUp()
        {
            m_telemetry = NUnitTelemetryContext.Create();
        }

        [Test]
        public void GetReverseConnections_EmptyByDefault()
        {
            using var server = new StandardServer(m_telemetry);
            ReadOnlyDictionary<Uri, ReverseConnectProperty> connections = server.ReverseConnect.GetReverseConnections();

            Assert.That(connections, Is.Not.Null);
            Assert.That(connections, Is.Empty);
        }

        [Test]
        public void AddReverseConnection_AddsConnection()
        {
            using var server = new StandardServer(m_telemetry);
            var url = new Uri("opc.tcp://localhost:4840");

            server.ReverseConnect.AddReverseConnection(url, timeout: 5000);

            ReadOnlyDictionary<Uri, ReverseConnectProperty> connections = server.ReverseConnect.GetReverseConnections();
            Assert.That(connections, Has.Count.EqualTo(1));
            Assert.That(connections.ContainsKey(url), Is.True);
        }

        [Test]
        public void AddReverseConnection_DuplicateUrl_ThrowsArgumentException()
        {
            using var server = new StandardServer(m_telemetry);
            var url = new Uri("opc.tcp://localhost:4840");

            server.ReverseConnect.AddReverseConnection(url);

            Assert.That(
                () => server.ReverseConnect.AddReverseConnection(url),
                Throws.TypeOf<ArgumentException>());
        }

        [Test]
        public void AddReverseConnection_MultipleUrls_AllAdded()
        {
            using var server = new StandardServer(m_telemetry);
            var url1 = new Uri("opc.tcp://host1:4840");
            var url2 = new Uri("opc.tcp://host2:4840");
            var url3 = new Uri("opc.tcp://host3:4840");

            server.ReverseConnect.AddReverseConnection(url1);
            server.ReverseConnect.AddReverseConnection(url2);
            server.ReverseConnect.AddReverseConnection(url3);

            ReadOnlyDictionary<Uri, ReverseConnectProperty> connections = server.ReverseConnect.GetReverseConnections();
            Assert.That(connections, Has.Count.EqualTo(3));
        }

        [Test]
        public void RemoveReverseConnection_ExistingUrl_ReturnsTrue()
        {
            using var server = new StandardServer(m_telemetry);
            var url = new Uri("opc.tcp://localhost:4840");
            server.ReverseConnect.AddReverseConnection(url);

            bool removed = server.ReverseConnect.RemoveReverseConnection(url);

            Assert.That(removed, Is.True);
            Assert.That(server.ReverseConnect.GetReverseConnections(), Is.Empty);
        }

        [Test]
        public void RemoveReverseConnection_NonExistingUrl_ReturnsFalse()
        {
            using var server = new StandardServer(m_telemetry);
            var url = new Uri("opc.tcp://localhost:4840");

            bool removed = server.ReverseConnect.RemoveReverseConnection(url);

            Assert.That(removed, Is.False);
        }

        [Test]
        public void RemoveReverseConnection_NullUrl_ThrowsArgumentNullException()
        {
            using var server = new StandardServer(m_telemetry);

            Assert.That(
                () => server.ReverseConnect.RemoveReverseConnection(null!),
                Throws.TypeOf<ArgumentNullException>());
        }

        [Test]
        public void AddAndRemove_Lifecycle()
        {
            using var server = new StandardServer(m_telemetry);
            var url1 = new Uri("opc.tcp://host1:4840");
            var url2 = new Uri("opc.tcp://host2:4840");

            server.ReverseConnect.AddReverseConnection(url1);
            server.ReverseConnect.AddReverseConnection(url2);
            Assert.That(server.ReverseConnect.GetReverseConnections(), Has.Count.EqualTo(2));

            server.ReverseConnect.RemoveReverseConnection(url1);
            ReadOnlyDictionary<Uri, ReverseConnectProperty> remaining = server.ReverseConnect.GetReverseConnections();
            Assert.That(remaining, Has.Count.EqualTo(1));
            Assert.That(remaining.ContainsKey(url2), Is.True);

            server.ReverseConnect.RemoveReverseConnection(url2);
            Assert.That(server.ReverseConnect.GetReverseConnections(), Is.Empty);
        }

        [Test]
        public void DefaultConstants_HaveExpectedValues()
        {
            Assert.That(ReverseConnectService.DefaultReverseConnectInterval, Is.EqualTo(15000));
            Assert.That(ReverseConnectService.DefaultReverseConnectTimeout, Is.EqualTo(30000));
            Assert.That(ReverseConnectService.DefaultReverseConnectRejectTimeout, Is.EqualTo(60000));
        }
    }
}
