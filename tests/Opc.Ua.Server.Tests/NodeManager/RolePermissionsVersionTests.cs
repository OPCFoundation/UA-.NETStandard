// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.NodeManager
{
    /// <summary>
    /// Verifies which role permission writes retire the cached permission verdicts.
    /// </summary>
    /// <remarks>
    /// The version is process wide, so the fixture does not run alongside other tests.
    /// </remarks>
    [TestFixture]
    [NonParallelizable]
    public sealed class RolePermissionsVersionTests
    {
        /// <summary>
        /// Verifies that a new event copies its source's role permissions without retiring
        /// the cached verdicts of the server.
        /// </summary>
        [Test]
        public void InitializingEventFromSourceKeepsVersion()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var context = new SystemContext(telemetry)
            {
                NamespaceUris = ServiceMessageContext.Create(telemetry).NamespaceUris
            };
            BaseObjectState source = CreateSource();
            long version = NodeState.RolePermissionsVersion;

            var e = new BaseEventState(null);
            e.Initialize(context, source, EventSeverity.Medium, new LocalizedText("event"));

            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version));
            Assert.That(e.SourceNode!.RolePermissions, Is.EqualTo(source.RolePermissions));
            Assert.That(e.SourceNode.UserRolePermissions, Is.EqualTo(source.UserRolePermissions));
        }

        /// <summary>
        /// Verifies that a copy takes the role permissions of its original without retiring
        /// the cached verdicts of the server.
        /// </summary>
        [Test]
        public void CloningNodeKeepsVersion()
        {
            BaseObjectState source = CreateSource();
            long version = NodeState.RolePermissionsVersion;

            var copy = (BaseObjectState)source.Clone();

            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version));
            Assert.That(copy.RolePermissions, Is.EqualTo(source.RolePermissions));
            Assert.That(copy.UserRolePermissions, Is.EqualTo(source.UserRolePermissions));
        }

        /// <summary>
        /// Verifies that a generated factory stores the declared role permissions of a new
        /// instance (the SessionSecurityDiagnostics of each new session) without retiring the
        /// cached verdicts of the server.
        /// </summary>
        [Test]
        public void CreatingGeneratedInstanceKeepsVersion()
        {
            ITelemetryContext telemetry = NUnitTelemetryContext.Create();
            var context = new SystemContext(telemetry)
            {
                NamespaceUris = ServiceMessageContext.Create(telemetry).NamespaceUris
            };
            long version = NodeState.RolePermissionsVersion;

            // the prototype that SessionDiagnosticsObjectState.Create initializes its children from.
            SessionDiagnosticsObjectState prototype = context.CreateInstanceOfSessionDiagnosticsObjectType(
                browseName: new QualifiedName("session", 1));

            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version));
            Assert.That(prototype.SessionSecurityDiagnostics, Is.Not.Null);
            Assert.That(prototype.SessionSecurityDiagnostics.RolePermissions.IsEmpty, Is.False);

            var session = new SessionDiagnosticsObjectState(null);
            session.Create(context, new NodeId("session", 1), new QualifiedName("session", 1), default, false);

            Assert.That(NodeState.RolePermissionsVersion, Is.EqualTo(version));
        }

        /// <summary>
        /// Verifies that changing the role permissions of a node still retires the cached
        /// verdicts.
        /// </summary>
        [Test]
        public void ChangingRolePermissionsMovesVersion()
        {
            BaseObjectState source = CreateSource();
            long version = NodeState.RolePermissionsVersion;
            source.RolePermissions = [new RolePermissionType
            {
                RoleId = ObjectIds.WellKnownRole_Operator,
                Permissions = (uint)PermissionType.ReceiveEvents
            }];
            Assert.That(NodeState.RolePermissionsVersion, Is.GreaterThan(version));

            version = NodeState.RolePermissionsVersion;
            source.UserRolePermissions = default;
            Assert.That(NodeState.RolePermissionsVersion, Is.GreaterThan(version));
        }

        private static BaseObjectState CreateSource()
        {
            return new BaseObjectState(null)
            {
                NodeId = new NodeId("source", 1),
                BrowseName = new QualifiedName("source", 1),
                RolePermissions = [new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Observer,
                    Permissions = (uint)(PermissionType.Browse | PermissionType.ReceiveEvents)
                }],
                UserRolePermissions = [new RolePermissionType
                {
                    RoleId = ObjectIds.WellKnownRole_Observer,
                    Permissions = (uint)PermissionType.ReceiveEvents
                }]
            };
        }
    }
}
