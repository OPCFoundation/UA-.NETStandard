// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Opc.Ua.Tests;

namespace Opc.Ua.Server.Tests.KeyCredential
{
    /// <summary>
    /// The KeyCredential push methods raise the OPC 10000-12 §8.6 audit events: UpdateCredential
    /// a KeyCredentialUpdatedAuditEventType, DeleteCredential a KeyCredentialDeletedAuditEventType
    /// (both with the ResourceUri), CreateCredential an AuditUpdateMethodEventType.
    /// </summary>
    [TestFixture]
    [Category("KeyCredential")]
    [Category("Auditing")]
    public class KeyCredentialPushAuditTests
    {
        private const string kAuditEntryId = "key-credential-audit";
        private const string kResourceUri = "urn:test:resource";
        private const string kClientUserId = "push-admin";
        private static readonly ITelemetryContext s_telemetry = NUnitTelemetryContext.Create();

        [Test]
        public async Task PushMethodsRaiseTheirSpecificAuditEventsAsync()
        {
            (Mock<IServerInternal> server, List<AuditEventState> events) = CreateServer(auditing: true);
            using var store = new InMemoryKeyCredentialStore();
            var subject = new KeyCredentialPushSubject(store);
            KeyCredentialConfigurationFolderState folder = CreateFolder();
            ServerSystemContext context = CreateContext(server.Object, UserTokenType.UserName,
                ObjectIds.WellKnownRole_SecurityAdmin);
            await subject.BindAsync(folder, context).ConfigureAwait(false);
            DateTime before = DateTime.UtcNow;

            CreateCredentialMethodStateResult create = await folder.CreateCredential!.OnCall!(
                new NodeCallbackContext(context),
                folder.CreateCredential, folder.NodeId, "ServiceA", kResourceUri,
                KeyCredentialBridgeOptions.DefaultProfileUri, []).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(create.ServiceResult), Is.True);
            KeyCredentialConfigurationState node = FindCredential(folder, context, create.CredentialNodeId);

            KeyCredentialUpdateMethodStateResult update = await node.UpdateCredential!.OnCall!(
                new NodeCallbackContext(context),
                node.UpdateCredential, node.NodeId, "credential-1", ByteString.From([9, 8, 7, 6]),
                string.Empty, string.Empty).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(update.ServiceResult), Is.True);

            ServiceResult delete = await node.DeleteCredential!.InvokeOnCallAsync(
                context, node.NodeId, [], []).ConfigureAwait(false);
            Assert.That(ServiceResult.IsGood(delete), Is.True);

            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[0].GetType(), Is.EqualTo(typeof(AuditUpdateMethodEventState)));
            AssertMethodAudit(events[0], folder.CreateCredential, folder.NodeId, status: true, before);

            Assert.That(events[1], Is.InstanceOf<KeyCredentialUpdatedAuditEventState>());
            AssertMethodAudit(events[1], node.UpdateCredential, node.NodeId, status: true, before);
            Assert.That(((KeyCredentialAuditEventState)events[1]).ResourceUri!.Value, Is.EqualTo(kResourceUri));
            ArrayOf<Variant> updateArguments = ((AuditUpdateMethodEventState)events[1]).InputArguments!.Value;
            Assert.That(updateArguments[0], Is.EqualTo(Variant.From("credential-1")));
            Assert.That(updateArguments[1], Is.EqualTo(Variant.From(AuditEvents.RedactedPrivateKey)),
                "The credential secret must not be copied into the audit event.");

            Assert.That(events[2], Is.InstanceOf<KeyCredentialDeletedAuditEventState>());
            AssertMethodAudit(events[2], node.DeleteCredential!, node.NodeId, status: true, before);
            Assert.That(((KeyCredentialAuditEventState)events[2]).ResourceUri!.Value, Is.EqualTo(kResourceUri));
        }

        [Test]
        public async Task DeniedUpdateCredentialIsAuditedAsFailureAsync()
        {
            (Mock<IServerInternal> server, List<AuditEventState> events) = CreateServer(auditing: true);
            using var store = new InMemoryKeyCredentialStore();
            var subject = new KeyCredentialPushSubject(store);
            KeyCredentialConfigurationFolderState folder = CreateFolder();
            ServerSystemContext admin = CreateContext(server.Object, UserTokenType.UserName,
                ObjectIds.WellKnownRole_SecurityAdmin);
            await subject.BindAsync(folder, admin).ConfigureAwait(false);
            CreateCredentialMethodStateResult create = await folder.CreateCredential!.OnCall!(
                new NodeCallbackContext(admin),
                folder.CreateCredential, folder.NodeId, "ServiceA", kResourceUri,
                KeyCredentialBridgeOptions.DefaultProfileUri, []).ConfigureAwait(false);
            KeyCredentialConfigurationState node = FindCredential(folder, admin, create.CredentialNodeId);
            events.Clear();

            KeyCredentialUpdateMethodStateResult update = await node.UpdateCredential!.OnCall!(
                new NodeCallbackContext(CreateContext(server.Object, UserTokenType.Anonymous)),
                node.UpdateCredential, node.NodeId,
                "credential-1", ByteString.From([1, 2, 3, 4]), string.Empty, string.Empty)
                .ConfigureAwait(false);

            Assert.That(update.ServiceResult.StatusCode, Is.EqualTo(StatusCodes.BadUserAccessDenied));
            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0], Is.InstanceOf<KeyCredentialUpdatedAuditEventState>());
            Assert.That(events[0].Status!.Value, Is.False);
        }

        [Test]
        public async Task PushMethodsRaiseNothingWhenAuditingIsOffAsync()
        {
            (Mock<IServerInternal> server, List<AuditEventState> events) = CreateServer(auditing: false);
            using var store = new InMemoryKeyCredentialStore();
            var subject = new KeyCredentialPushSubject(store);
            KeyCredentialConfigurationFolderState folder = CreateFolder();
            ServerSystemContext context = CreateContext(server.Object, UserTokenType.UserName,
                ObjectIds.WellKnownRole_SecurityAdmin);
            await subject.BindAsync(folder, context).ConfigureAwait(false);

            CreateCredentialMethodStateResult create = await folder.CreateCredential!.OnCall!(
                new NodeCallbackContext(context),
                folder.CreateCredential, folder.NodeId, "ServiceA", kResourceUri,
                KeyCredentialBridgeOptions.DefaultProfileUri, []).ConfigureAwait(false);
            KeyCredentialConfigurationState node = FindCredential(folder, context, create.CredentialNodeId);
            await node.DeleteCredential!.InvokeOnCallAsync(
                context, node.NodeId, [], []).ConfigureAwait(false);

            Assert.That(events, Is.Empty);
        }

        [Test]
        public async Task UpdateCredentialWhoseStoreThrowsIsAuditedAsFailureAsync()
        {
            (Mock<IServerInternal> server, List<AuditEventState> events) = CreateServer(auditing: true);
            using var inner = new InMemoryKeyCredentialStore();
            var store = new ThrowingKeyCredentialStore(inner);
            var subject = new KeyCredentialPushSubject(store);
            KeyCredentialConfigurationFolderState folder = CreateFolder();
            ServerSystemContext context = CreateContext(server.Object, UserTokenType.UserName,
                ObjectIds.WellKnownRole_SecurityAdmin);
            await subject.BindAsync(folder, context).ConfigureAwait(false);
            CreateCredentialMethodStateResult create = await folder.CreateCredential!.OnCall!(
                new NodeCallbackContext(context),
                folder.CreateCredential, folder.NodeId, "ServiceA", kResourceUri,
                KeyCredentialBridgeOptions.DefaultProfileUri, []).ConfigureAwait(false);
            KeyCredentialConfigurationState node = FindCredential(folder, context, create.CredentialNodeId);
            events.Clear();
            store.Throw = true;
            DateTime before = DateTime.UtcNow;

            Assert.That(
                async () => await node.UpdateCredential!.OnCall!(
                    new NodeCallbackContext(context),
                    node.UpdateCredential, node.NodeId, "credential-1", ByteString.From([5, 6, 7, 8]),
                    string.Empty, string.Empty).ConfigureAwait(false),
                Throws.InvalidOperationException);

            Assert.That(events, Has.Count.EqualTo(1));
            Assert.That(events[0], Is.InstanceOf<KeyCredentialUpdatedAuditEventState>());
            AssertMethodAudit(events[0], node.UpdateCredential!, node.NodeId, status: false, before);
            Assert.That(((KeyCredentialAuditEventState)events[0]).ResourceUri!.Value, Is.EqualTo(kResourceUri));
            Assert.That(((AuditUpdateMethodEventState)events[0]).InputArguments!.Value[1],
                Is.EqualTo(Variant.From(AuditEvents.RedactedPrivateKey)));
        }

        [Test]
        public async Task CallsRejectedByArgumentValidationAreAuditedWithTheirTypeAsync()
        {
            (Mock<IServerInternal> server, List<AuditEventState> events) = CreateServer(auditing: true);
            using var store = new InMemoryKeyCredentialStore();
            var subject = new KeyCredentialPushSubject(store);
            KeyCredentialConfigurationFolderState folder = CreateFolder();
            ServerSystemContext context = CreateContext(server.Object, UserTokenType.UserName,
                ObjectIds.WellKnownRole_SecurityAdmin);
            await subject.BindAsync(folder, context).ConfigureAwait(false);
            CreateCredentialMethodStateResult create = await folder.CreateCredential!.OnCall!(
                new NodeCallbackContext(context),
                folder.CreateCredential, folder.NodeId, "ServiceA", kResourceUri,
                KeyCredentialBridgeOptions.DefaultProfileUri, []).ConfigureAwait(false);
            KeyCredentialConfigurationState node = FindCredential(folder, context, create.CredentialNodeId);
            events.Clear();

            // missing arguments, and a secret in the wrong position: neither reaches a handler
            ServiceResult createResult = await CallAsync(folder.CreateCredential, context, folder.NodeId,
                Variant.From("ServiceB")).ConfigureAwait(false);
            ServiceResult updateResult = await CallAsync(node.UpdateCredential!, context, node.NodeId,
                Variant.From(ByteString.From([1, 2, 3])), Variant.From("secret")).ConfigureAwait(false);
            ServiceResult deleteResult = await CallAsync(node.DeleteCredential!, context, node.NodeId,
                Variant.From("unexpected")).ConfigureAwait(false);

            Assert.That(ServiceResult.IsBad(createResult), Is.True);
            Assert.That(ServiceResult.IsBad(updateResult), Is.True);
            Assert.That(ServiceResult.IsBad(deleteResult), Is.True);
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[0].GetType(), Is.EqualTo(typeof(AuditUpdateMethodEventState)));
            AssertMethodAudit(events[0], folder.CreateCredential, folder.NodeId, status: false, DateTime.MinValue);
            Assert.That(events[1], Is.InstanceOf<KeyCredentialUpdatedAuditEventState>());
            AssertMethodAudit(events[1], node.UpdateCredential!, node.NodeId, status: false, DateTime.MinValue);
            Assert.That(((KeyCredentialAuditEventState)events[1]).ResourceUri!.Value, Is.EqualTo(kResourceUri));
            Assert.That(events[2], Is.InstanceOf<KeyCredentialDeletedAuditEventState>());
            AssertMethodAudit(events[2], node.DeleteCredential!, node.NodeId, status: false, DateTime.MinValue);
            Assert.That(((KeyCredentialAuditEventState)events[2]).ResourceUri!.Value, Is.EqualTo(kResourceUri));
            foreach (AuditEventState e in events)
            {
                Assert.That(((AuditUpdateMethodEventState)e).InputArguments?.Value.Count ?? 0, Is.Zero,
                    "Unvalidated arguments are not copied into the audit event.");
            }
        }

        private static async Task<ServiceResult> CallAsync(
            MethodState method,
            ISystemContext context,
            NodeId objectId,
            params Variant[] inputArguments)
        {
            return await method.CallAsync(
                context, objectId, ArrayOf.Wrapped(inputArguments), new List<ServiceResult>(), new List<Variant>(),
                CancellationToken.None).ConfigureAwait(false);
        }

        private sealed class ThrowingKeyCredentialStore : IKeyCredentialStore
        {
            private readonly IKeyCredentialStore m_inner;

            public ThrowingKeyCredentialStore(IKeyCredentialStore inner)
            {
                m_inner = inner;
            }

            public bool Throw { get; set; }

            public Task<Opc.Ua.Server.KeyCredential?> GetAsync(string credentialId, CancellationToken ct)
            {
                return m_inner.GetAsync(credentialId, ct);
            }

            public Task UpdateAsync(string credentialId, Opc.Ua.Server.KeyCredential credential, CancellationToken ct)
            {
                return Throw
                    ? throw new InvalidOperationException("The store is unavailable.")
                    : m_inner.UpdateAsync(credentialId, credential, ct);
            }

            public Task DeleteAsync(string credentialId, CancellationToken ct)
            {
                return m_inner.DeleteAsync(credentialId, ct);
            }

            public Task<IReadOnlyList<string>> ListAsync(CancellationToken ct)
            {
                return m_inner.ListAsync(ct);
            }
        }

        private static void AssertMethodAudit(
            AuditEventState e,
            MethodState method,
            NodeId objectId,
            bool status,
            DateTime before)
        {
            var methodEvent = (AuditUpdateMethodEventState)e;
            Assert.Multiple(() =>
            {
                Assert.That(methodEvent.MethodId!.Value, Is.EqualTo(method.NodeId));
                Assert.That(e.SourceNode!.Value, Is.EqualTo(objectId));
                Assert.That(e.SourceName!.Value, Is.EqualTo("Attribute/Call"));
                Assert.That(e.Status!.Value, Is.EqualTo(status));
                Assert.That(e.ActionTimeStamp!.Value.ToDateTime(), Is.GreaterThanOrEqualTo(before));
                Assert.That(e.ClientAuditEntryId!.Value, Is.EqualTo(kAuditEntryId));
                Assert.That(e.ClientUserId!.Value, Is.EqualTo(kClientUserId));
                Assert.That(e.ServerId!.Value, Is.EqualTo("urn:test:server"));
            });
        }

        private static (Mock<IServerInternal> Server, List<AuditEventState> Events) CreateServer(bool auditing)
        {
            var events = new List<AuditEventState>();
            var namespaceUris = new NamespaceTable();
            namespaceUris.Append("urn:test:server");
            var server = new Mock<IServerInternal>();
            server.Setup(s => s.NamespaceUris).Returns(namespaceUris);
            server.Setup(s => s.ServerUris).Returns(new StringTable());
            server.Setup(s => s.TypeTree).Returns(new TypeTable(namespaceUris));
            server.Setup(s => s.Factory).Returns(EncodeableFactory.Create());
            server.Setup(s => s.Telemetry).Returns(s_telemetry);
            server.Setup(s => s.Auditing).Returns(auditing);
            server.Setup(s => s.ReportAuditEvent(It.IsAny<ISystemContext>(), It.IsAny<AuditEventState>()))
                .Callback<ISystemContext, AuditEventState>((_, e) => events.Add(e));
            return (server, events);
        }

        private static ServerSystemContext CreateContext(
            IServerInternal server,
            UserTokenType tokenType,
            params NodeId[] grantedRoles)
        {
            var identity = new Mock<IUserIdentity>();
            identity.Setup(i => i.TokenType).Returns(tokenType);
            identity.Setup(i => i.DisplayName).Returns(tokenType.ToString());
            identity.Setup(i => i.GrantedRoleIds).Returns(ArrayOf.Wrapped(grantedRoles));
            if (tokenType == UserTokenType.UserName)
            {
                identity.Setup(i => i.TokenHandler).Returns(
                    new UserNameIdentityTokenHandler(new UserNameIdentityToken { UserName = kClientUserId }));
            }
            var endpoint = new EndpointDescription { SecurityMode = MessageSecurityMode.SignAndEncrypt };
            var operationContext = new OperationContext(
                new RequestHeader { AuditEntryId = kAuditEntryId },
                new SecureChannelContext("test", endpoint, RequestEncoding.Binary),
                RequestType.Call,
                RequestLifetime.None,
                identity.Object);
            return new ServerSystemContext(server, operationContext);
        }

        private static KeyCredentialConfigurationState FindCredential(
            KeyCredentialConfigurationFolderState folder,
            ISystemContext context,
            NodeId credentialNodeId)
        {
            IList<BaseInstanceState> children = [];
            folder.GetChildren(context, children);
            return children.OfType<KeyCredentialConfigurationState>().Single(c => c.NodeId == credentialNodeId);
        }

        private static KeyCredentialConfigurationFolderState CreateFolder()
        {
            return new KeyCredentialConfigurationFolderState(null)
            {
                NodeId = KeyCredentialPushSubject.StandardConfigurationFolderNodeId,
                BrowseName = new QualifiedName("KeyCredentialConfiguration"),
                DisplayName = LocalizedText.From("KeyCredentialConfiguration"),
                TypeDefinitionId = ObjectTypeIds.KeyCredentialConfigurationFolderType
            };
        }
    }
}
