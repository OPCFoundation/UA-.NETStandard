// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Server.UserManagement;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests
{
    /// <summary>
    /// Every UserManagement method call raises one AuditUpdateMethodEventType event (OPC 10000-4
    /// §6.5.9; OPC 10000-18 defines no specific type), on success and on failure, without the
    /// passwords.
    /// </summary>
    public partial class UserManagementBindingTests
    {
        private const string kAuditEntryId = "user-management-audit";

        [Test]
        public async Task UserManagementMethodsRaiseOneAuditUpdateMethodEventEachAsync()
        {
            List<AuditEventState> events = CaptureAuditEvents(auditing: true);
            m_userManagement.Setup(m => m.AddUser("alice", "secret-1", UserConfigurationMask.None, "Alice"))
                .Returns(ServiceResult.Good);
            m_userManagement
                .Setup(m => m.ModifyUser(
                    "alice", true, "secret-2", false, UserConfigurationMask.None, false, "Alice", "admin"))
                .Returns(ServiceResult.Good);
            m_userManagement.Setup(m => m.RemoveUser("alice", "admin"))
                .Returns(new ServiceResult(StatusCodes.BadNotFound));
            m_userManagement.Setup(m => m.ChangePassword("admin", "secret-3", "secret-4"))
                .Returns(ServiceResult.Good);
            (TestableAsyncCustomNodeManager manager, UserManagementState state) =
                CreateNodeManagerWithCreatedUserManagementNode();

            using (manager)
            using (UserManagementBinding? binding = UserManagementBinding.Bind(manager, m_userManagement.Object, null))
            {
                SessionSystemContext context = BuildAuditContext("admin", ObjectIds.WellKnownRole_SecurityAdmin);
                DateTime before = DateTime.UtcNow;

                await state.AddUser!.OnCallAsync!(context, state.AddUser, state.NodeId,
                    "alice", "secret-1", (uint)UserConfigurationMask.None, "Alice", CancellationToken.None)
                    .ConfigureAwait(false);
                await state.ModifyUser!.OnCallAsync!(context, state.ModifyUser, state.NodeId,
                    "alice", true, "secret-2", false, (uint)UserConfigurationMask.None, false, "Alice",
                    CancellationToken.None).ConfigureAwait(false);
                await state.RemoveUser!.OnCallAsync!(context, state.RemoveUser, state.NodeId,
                    "alice", CancellationToken.None).ConfigureAwait(false);
                await state.ChangePassword!.OnCallAsync!(context, state.ChangePassword, state.NodeId,
                    "secret-3", "secret-4", CancellationToken.None).ConfigureAwait(false);

                Assert.That(events, Has.Count.EqualTo(4));
                AssertMethodAudit(events[0], state.AddUser, state.NodeId, status: true, before);
                Assert.That(events[0].ClientUserId!.Value, Is.EqualTo("admin"));
                AssertMethodAudit(events[1], state.ModifyUser, state.NodeId, status: true, before);
                AssertMethodAudit(events[2], state.RemoveUser, state.NodeId, status: false, before);
                AssertMethodAudit(events[3], state.ChangePassword, state.NodeId, status: true, before);
                Assert.Multiple(() =>
                {
                    Assert.That(InputArguments(events[0])[0], Is.EqualTo(Variant.From("alice")));
                    Assert.That(InputArguments(events[2]), Is.EqualTo(new[] { Variant.From("alice") }));
                    foreach (AuditEventState e in events)
                    {
                        foreach (Variant argument in InputArguments(e))
                        {
                            Assert.That(argument.ToString(), Does.Not.Contain("secret"),
                                "A password must not be copied into an audit event.");
                        }
                    }
                });
            }
        }

        [Test]
        public async Task DeniedUserManagementCallIsAuditedAsFailureAsync()
        {
            List<AuditEventState> events = CaptureAuditEvents(auditing: true);
            (TestableAsyncCustomNodeManager manager, UserManagementState state) =
                CreateNodeManagerWithCreatedUserManagementNode();

            using (manager)
            using (UserManagementBinding? binding = UserManagementBinding.Bind(manager, m_userManagement.Object, null))
            {
                SessionSystemContext context = BuildAuditContext("observer", ObjectIds.WellKnownRole_Observer);

                AddUserMethodStateResult result = await state.AddUser!.OnCallAsync!(context, state.AddUser,
                    state.NodeId, "mallory", "secret", 0, string.Empty, CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.That(result.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
                Assert.That(events, Has.Count.EqualTo(1));
                AssertMethodAudit(events[0], state.AddUser, state.NodeId, status: false, DateTime.MinValue);
                Assert.That(events[0].ClientUserId!.Value, Is.EqualTo("observer"));
            }
        }

        [Test]
        public async Task UserManagementCallsRaiseNothingWhenAuditingIsOffAsync()
        {
            List<AuditEventState> events = CaptureAuditEvents(auditing: false);
            m_userManagement.Setup(m => m.RemoveUser("alice", "admin")).Returns(ServiceResult.Good);
            (TestableAsyncCustomNodeManager manager, UserManagementState state) =
                CreateNodeManagerWithCreatedUserManagementNode();

            using (manager)
            using (UserManagementBinding? binding = UserManagementBinding.Bind(manager, m_userManagement.Object, null))
            {
                await state.RemoveUser!.OnCallAsync!(
                    BuildAuditContext("admin", ObjectIds.WellKnownRole_SecurityAdmin),
                    state.RemoveUser, state.NodeId, "alice", CancellationToken.None).ConfigureAwait(false);

                Assert.That(events, Is.Empty);
            }
        }

        [Test]
        public async Task UserManagementCallWhoseProviderThrowsIsAuditedAsFailureAsync()
        {
            List<AuditEventState> events = CaptureAuditEvents(auditing: true);
            m_userManagement.Setup(m => m.ChangePassword("admin", "secret-1", "secret-2"))
                .Throws(new InvalidOperationException("The user store is unavailable."));
            (TestableAsyncCustomNodeManager manager, UserManagementState state) =
                CreateNodeManagerWithCreatedUserManagementNode();

            using (manager)
            using (UserManagementBinding? binding = UserManagementBinding.Bind(manager, m_userManagement.Object, null))
            {
                SessionSystemContext context = BuildAuditContext("admin", ObjectIds.WellKnownRole_SecurityAdmin);
                DateTime before = DateTime.UtcNow;

                Assert.That(
                    async () => await state.ChangePassword!.OnCallAsync!(context, state.ChangePassword,
                        state.NodeId, "secret-1", "secret-2", CancellationToken.None).ConfigureAwait(false),
                    Throws.InvalidOperationException);

                Assert.That(events, Has.Count.EqualTo(1));
                AssertMethodAudit(events[0], state.ChangePassword!, state.NodeId, status: false, before);
                Assert.That(InputArguments(events[0]), Is.EqualTo(new[] { Variant.Null, Variant.Null }));
            }
        }

        [Test]
        public async Task UserManagementCallRejectedByArgumentValidationIsAuditedAsync()
        {
            List<AuditEventState> events = CaptureAuditEvents(auditing: true);
            (TestableAsyncCustomNodeManager manager, UserManagementState state) =
                CreateNodeManagerWithCreatedUserManagementNode();

            using (manager)
            using (UserManagementBinding? binding = UserManagementBinding.Bind(manager, m_userManagement.Object, null))
            {
                SessionSystemContext context = BuildAuditContext("admin", ObjectIds.WellKnownRole_SecurityAdmin);

                // a password where the user name belongs and the rest missing: the handler never runs
                ServiceResult result = await state.AddUser!.CallAsync(
                    context, state.NodeId, ArrayOf.Wrapped(new[] { Variant.From(42), Variant.From("secret") }),
                    new List<ServiceResult>(), new List<Variant>(), CancellationToken.None).ConfigureAwait(false);

                Assert.That(ServiceResult.IsBad(result), Is.True);
                m_userManagement.Verify(
                    m => m.AddUser(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UserConfigurationMask>(),
                        It.IsAny<string>()),
                    Times.Never);
                Assert.That(events, Has.Count.EqualTo(1));
                AssertMethodAudit(events[0], state.AddUser, state.NodeId, status: false, DateTime.MinValue);
                Assert.That(InputArguments(events[0]), Is.Empty, "Unvalidated arguments are not copied.");
            }
        }

        [Test]
        public async Task ActionTimeStampIsWhenTheCallStartedAsync()
        {
            List<AuditEventState> events = CaptureAuditEvents(auditing: true);
            DateTime handlerEntered = DateTime.MinValue;
            m_userManagement.Setup(m => m.RemoveUser("alice", "admin"))
                .Returns(() =>
                {
                    handlerEntered = DateTime.UtcNow;
                    Thread.Sleep(200);
                    return ServiceResult.Good;
                });
            (TestableAsyncCustomNodeManager manager, UserManagementState state) =
                CreateNodeManagerWithCreatedUserManagementNode();

            using (manager)
            using (UserManagementBinding? binding = UserManagementBinding.Bind(manager, m_userManagement.Object, null))
            {
                await state.RemoveUser!.OnCallAsync!(
                    BuildAuditContext("admin", ObjectIds.WellKnownRole_SecurityAdmin),
                    state.RemoveUser, state.NodeId, "alice", CancellationToken.None).ConfigureAwait(false);

                Assert.That(events, Has.Count.EqualTo(1));
                Assert.That(events[0].ActionTimeStamp!.Value.ToDateTime(), Is.LessThanOrEqualTo(handlerEntered));
            }
        }

        private List<AuditEventState> CaptureAuditEvents(bool auditing)
        {
            var events = new List<AuditEventState>();
            m_mockServer.Setup(s => s.Auditing).Returns(auditing);
            m_mockServer
                .Setup(s => s.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                .Callback<ISystemContext, AuditEventState>((_, e) => events.Add(e));
            return events;
        }

        private static SessionSystemContext BuildAuditContext(string userName, NodeId role)
        {
            var endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt };
            var operationContext = new OperationContext(
                new RequestHeader { AuditEntryId = kAuditEntryId },
                new SecureChannelContext("test-channel", endpoint, RequestEncoding.Binary),
                RequestType.Call,
                RequestLifetime.None,
                BuildAuditIdentity(userName, role));
            return new SessionSystemContext(operationContext, NUnitTelemetryContext.Create())
            {
                NamespaceUris = new NamespaceTable(),
                ServerUris = new StringTable()
            };
        }

        private static IUserIdentity BuildAuditIdentity(string userName, NodeId role)
        {
            var identity = new Mock<IUserIdentity>();
            identity.Setup(i => i.TokenType).Returns(UserTokenType.UserName);
            identity.Setup(i => i.DisplayName).Returns(userName);
            identity.Setup(i => i.GrantedRoleIds).Returns(ArrayOf.Wrapped(new[] { role }));
            identity.Setup(i => i.TokenHandler).Returns(
                new UserNameIdentityTokenHandler(new UserNameIdentityToken { UserName = userName }));
            return identity.Object;
        }

        private static ArrayOf<Variant> InputArguments(AuditEventState e)
        {
            return ((AuditUpdateMethodEventState)e).InputArguments!.Value;
        }

        private static void AssertMethodAudit(
            AuditEventState e,
            MethodState method,
            NodeId objectId,
            bool status,
            DateTime before)
        {
            Assert.That(e.GetType(), Is.EqualTo(typeof(AuditUpdateMethodEventState)));
            var methodEvent = (AuditUpdateMethodEventState)e;
            Assert.Multiple(() =>
            {
                Assert.That(methodEvent.MethodId!.Value, Is.EqualTo(method.NodeId));
                Assert.That(e.SourceNode!.Value, Is.EqualTo(objectId));
                Assert.That(e.SourceName!.Value, Is.EqualTo("Attribute/Call"));
                Assert.That(e.Status!.Value, Is.EqualTo(status));
                Assert.That(e.ActionTimeStamp!.Value.ToDateTime(), Is.GreaterThanOrEqualTo(before));
                Assert.That(e.ClientAuditEntryId!.Value, Is.EqualTo(kAuditEntryId));
                Assert.That(e.ClientUserId!.Value, Is.Not.Null.And.Not.Empty);
            });
        }
    }
}
