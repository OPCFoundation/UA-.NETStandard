// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua.Gds.Server.Diagnostics;
using Opc.Ua.Gds.Server.Onboarding;
using Opc.Ua.Security.Certificates;
using Opc.Ua.Server;

namespace Opc.Ua.Gds.Server
{
    public partial class ApplicationsNodeManager
    {
        /// <summary>
        /// Gets the actual host's namespace table for durable push request identifiers.
        /// </summary>
        internal NamespaceTable PushNamespaceUris => Server.NamespaceUris;

        /// <summary>
        /// Validates the existing local authority and application before a device creates a signing key.
        /// </summary>
        internal void ValidatePushCertificateSelection(
            NodeId applicationId,
            ExpandedNodeId certificateGroupId,
            NodeId certificateTypeId)
        {
            ResolvePushCertificateGroup(certificateGroupId, certificateTypeId);
            if (m_database.GetApplication(applicationId) == null)
            {
                throw new ServiceResultException(StatusCodes.BadNotFound);
            }
        }

        /// <summary>
        /// Binds renewed external approval to the original shared DCA record rather than a different application.
        /// </summary>
        internal void ValidateExternalDcaApplication(NodeId applicationId, ApplicationRecordDataType approved)
        {
            ApplicationRecordDataType application = m_database.GetApplication(applicationId) ??
                throw new ServiceResultException(StatusCodes.BadNotFound);
            if (application.ApplicationUri != approved.ApplicationUri ||
                application.ApplicationType != approved.ApplicationType)
            {
                throw new ServiceResultException(StatusCodes.BadRequestNotAllowed);
            }
        }

        /// <summary>
        /// Validates operator-recovered original CSR evidence and, when supplied, its unaccepted queue entry.
        /// An accepted entry has erased its CSR and cannot establish this recovery binding.
        /// </summary>
        internal async ValueTask ValidatePushSigningRecoveryAsync(
            NodeId applicationId,
            ExpandedNodeId certificateGroupId,
            NodeId certificateTypeId,
            ByteString certificateRequest,
            NodeId requestId,
            CancellationToken ct)
        {
            ICertificateGroup group = ResolvePushCertificateGroup(certificateGroupId, certificateTypeId);
            ApplicationRecordDataType application = m_database.GetApplication(applicationId) ??
                throw new ServiceResultException(StatusCodes.BadNotFound);
            await group.VerifySigningRequestAsync(application, certificateTypeId, certificateRequest, ct)
                .ConfigureAwait(false);
            if (!requestId.IsNull)
            {
                CertificateRequestState state = CertificateRequestStore.ReadRequest(
                    applicationId, requestId, out string? requestedGroup, out string? requestedType,
                    out ByteString requestedCsr, out _, out _, out _, out _);
                if (state is not (CertificateRequestState.New or CertificateRequestState.Approved) ||
                    requestedGroup != group.Configuration.Id ||
                    requestedType != m_certTypeMap[certificateTypeId] ||
                    requestedCsr != certificateRequest)
                {
                    throw new ServiceResultException(
                        StatusCodes.BadSecurityChecksFailed, "The recovered request does not retain the original CSR.");
                }
            }
        }

        /// <summary>
        /// Validates and starts a locally authorized push request on the same queue and authority as pull requests.
        /// This is a local registrar action, not an incoming call authenticated as the device.
        /// </summary>
        internal async ValueTask<NodeId> StartPushSigningRequestAsync(
            NodeId applicationId,
            ExpandedNodeId certificateGroupId,
            NodeId certificateTypeId,
            ByteString certificateRequest,
            CancellationToken ct)
        {
            ICertificateGroup group = ResolvePushCertificateGroup(certificateGroupId, certificateTypeId);
            ApplicationRecordDataType application = m_database.GetApplication(applicationId) ??
                throw new ServiceResultException(StatusCodes.BadNotFound);
            Exception? failure = null;
            try
            {
                await group.VerifySigningRequestAsync(application, certificateTypeId, certificateRequest, ct)
                    .ConfigureAwait(false);
                NodeId requestId = CertificateRequestStore.StartSigningRequest(
                    applicationId, group.Configuration.Id!, m_certTypeMap[certificateTypeId],
                    certificateRequest, "OnboardingRegistrarPush");
                return requestId;
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                var method = new StartSigningRequestMethodState(null)
                {
                    NodeId = ExpandedNodeId.ToNodeId(MethodIds.Directory_StartSigningRequest, Server.NamespaceUris)
                };
                Server.ReportCertificateRequestedAuditEvent(
                    SystemContext, m_directoryId, method,
                    [applicationId, group.Id, certificateTypeId, certificateRequest],
                    group.Id, certificateTypeId, m_logger, failure);
            }
        }

        /// <summary>
        /// Completes an approved local push request using the existing issuance generator and immutable receipts.
        /// Accepted requests recover only through that receipt, never through an unrelated current assignment.
        /// </summary>
        internal async ValueTask<DeviceRegistrarPushEnrollment> CompletePushSigningRequestAsync(
            OnboardingIdentitySelection identity,
            NodeId applicationId,
            NodeId requestId,
            ExpandedNodeId certificateGroupId,
            NodeId certificateTypeId,
            ByteString certificateRequest,
            IDeviceRegistrarIdentityLifecycle candidates,
            IDeviceRegistrarCertificateLifecycle devices,
            CancellationToken ct)
        {
            ICertificateRequestIssuanceStore receipts = CertificateRequestIssuanceStore ??
                throw new ServiceResultException(StatusCodes.BadConfigurationError);
            await m_finishRequestGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await RequirePushApprovalAsync(identity, applicationId, candidates, devices, ct).ConfigureAwait(false);
                ICertificateGroup group = ResolvePushCertificateGroup(certificateGroupId, certificateTypeId);
                string groupName = group.Configuration.Id!;
                string typeName = m_certTypeMap[certificateTypeId];
                ApplicationRecordDataType application = m_database.GetApplication(applicationId) ??
                    throw new ServiceResultException(StatusCodes.BadNotFound);
                await group.VerifySigningRequestAsync(application, certificateTypeId, certificateRequest, ct)
                    .ConfigureAwait(false);
                CertificateRequestState state = CertificateRequestStore.ReadRequest(
                    applicationId, requestId, out string? requestedGroup, out string? requestedType,
                    out ByteString requestedCsr, out _, out _, out _, out _);
                if (state == CertificateRequestState.New && m_autoApprove)
                {
                    CertificateRequestStore.ApproveRequest(requestId, false);
                    state = CertificateRequestStore.ReadRequest(
                        applicationId, requestId, out requestedGroup, out requestedType,
                        out requestedCsr, out _, out _, out _, out _);
                }
                if (state != CertificateRequestState.Accepted)
                {
                    ServiceResult? approval = VerifyApprovedState(state);
                    if (approval != null && ServiceResult.IsBad(approval))
                    {
                        throw new ServiceResultException(approval);
                    }
                    if (requestedGroup != groupName || requestedType != typeName || requestedCsr != certificateRequest)
                    {
                        throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed);
                    }
                }
                CertificateRequestIssuance receipt = await receipts.GetOrCreateAsync(applicationId, requestId,
                    async token =>
                    {
                        if (state == CertificateRequestState.Accepted)
                        {
                            throw new ServiceResultException(
                                StatusCodes.BadInvalidState, "Accepted push issuance has no retained receipt.");
                        }
                        FinishRequestMethodStateResult result = await GenerateCertificateIssuanceAsync(
                            application, applicationId, requestId, group, certificateTypeId,
                            default, default, token).ConfigureAwait(false);
                        if (ServiceResult.IsBad(result.ServiceResult))
                        {
                            throw new ServiceResultException(result.ServiceResult);
                        }
                        return new CertificateRequestIssuance(
                            groupName, typeName, result.Certificate, result.PrivateKey, result.IssuerCertificates);
                    }, ct).ConfigureAwait(false);
                if (receipt.CertificateGroupId != groupName ||
                    receipt.CertificateTypeId != typeName ||
                    !receipt.PrivateKey.IsEmpty)
                {
                    throw new ServiceResultException(StatusCodes.BadSecurityChecksFailed);
                }
                await RequirePushApprovalAsync(identity, applicationId, candidates, devices, ct).ConfigureAwait(false);
                await PublishCertificateIssuanceAsync(
                    applicationId, requestId, group, certificateTypeId, receipt.Certificate, ct).ConfigureAwait(false);
                TrustListDataType trustList = await ReadPushTrustListAsync(group, ct).ConfigureAwait(false);
                var method = new FinishRequestMethodState(null)
                {
                    NodeId = ExpandedNodeId.ToNodeId(MethodIds.Directory_FinishRequest, Server.NamespaceUris)
                };
                Server.ReportCertificateDeliveredAuditEvent(
                    SystemContext, m_directoryId, method, [applicationId, requestId], m_logger);
                return new DeviceRegistrarPushEnrollment(
                    identity, applicationId, requestId, groupName, typeName, trustList, certificateRequest);
            }
            finally
            {
                m_finishRequestGate.Release();
            }
        }

        /// <summary>
        /// Rechecks persisted software approval and DCA ownership before local issuance publication.
        /// A managed application is accepted only when the same device has a confirmed DCA credential,
        /// is not singleton-restricted and records that application as one of its managed relations.
        /// </summary>
        internal static async ValueTask RequirePushApprovalAsync(
            OnboardingIdentitySelection identity,
            NodeId applicationId,
            IDeviceRegistrarIdentityLifecycle candidates,
            IDeviceRegistrarCertificateLifecycle devices,
            CancellationToken ct)
        {
            DeviceRegistrarIdentityCandidate? candidate = await candidates.FindCandidateByCertificateAsync(
                identity.SelectedIdentity, ct).ConfigureAwait(false);
            DeviceRegistrarDevice? device = await devices.FindDeviceAsync(identity.ProductInstanceUri, ct)
                .ConfigureAwait(false);
            if (candidate == null ||
                candidate.ProductInstanceUri != identity.ProductInstanceUri ||
                applicationId.IsNull ||
                !candidate.CertificateIssuanceAllowed ||
                device == null ||
                device.DcaApplicationId != candidate.ApplicationId ||
                (device.IsSingletonRestricted && !device.Applications.IsEmpty))
            {
                throw new ServiceResultException(StatusCodes.BadRequestNotAllowed);
            }
            if (applicationId != device.DcaApplicationId &&
                (device.IsSingletonRestricted ||
                    device.DcaCertificate.IsEmpty ||
                    !device.PendingDcaCertificate.IsEmpty ||
                    !IsManagedApplication(device, applicationId)))
            {
                throw new ServiceResultException(StatusCodes.BadRequestNotAllowed);
            }
        }

        /// <summary>
        /// Checks the persisted managed-application relations of one device.
        /// </summary>
        private static bool IsManagedApplication(DeviceRegistrarDevice device, NodeId applicationId)
        {
            foreach (DeviceRegistrarApplication application in device.Applications)
            {
                if (application.ApplicationId == applicationId)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Publishes an exact issued credential to the shared application store, database and request queue.
        /// </summary>
        private async ValueTask PublishCertificateIssuanceAsync(
            NodeId applicationId,
            NodeId requestId,
            ICertificateGroup certificateGroup,
            NodeId certificateTypeId,
            ByteString encodedCertificate,
            CancellationToken ct)
        {
            // UnregisterApplication revokes the issued certificates and
            // removes the record under the same lock, so a certificate is
            // either published to a registered application or revoked.
            // The wait is not cancelled with the request, so a cancelled
            // request cannot skip that decision.
            await m_publicationLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (m_database.GetApplication(applicationId) == null)
                {
                    await RevokeUnpublishedCertificateAsync(applicationId, encodedCertificate).ConfigureAwait(false);
                    throw new ServiceResultException(
                        StatusCodes.BadNotFound,
                        "The application was unregistered while the certificate was issued.");
                }
                await PublishCertificateIssuanceCoreAsync(
                    applicationId, requestId, certificateGroup, certificateTypeId, encodedCertificate, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                m_publicationLock.Release();
            }
        }

        private async ValueTask PublishCertificateIssuanceCoreAsync(
            NodeId applicationId,
            NodeId requestId,
            ICertificateGroup certificateGroup,
            NodeId certificateTypeId,
            ByteString encodedCertificate,
            CancellationToken ct)
        {
            using Certificate certificate = Certificate.FromRawData(encodedCertificate);
            var identifier = new CertificateStoreIdentifier(
                m_globalDiscoveryServerConfiguration.ApplicationCertificatesStorePath!);
            using ICertificateStore store = OpenStore(identifier);
            using CertificateCollection existing = await store.FindByThumbprintAsync(certificate.Thumbprint, ct)
                .ConfigureAwait(false);
            string certificateTypeName = m_certTypeMap[certificateTypeId];
            if (!m_database.GetApplicationCertificate(applicationId, certificateTypeName, out ByteString previous))
            {
                previous = default;
            }
            bool replacesPrevious = !previous.IsEmpty && !Utils.IsEqual(previous, encodedCertificate);

            // The request is accepted only after the certificate is in the
            // application store and in the record, so an accepted request was
            // published completely before. If the record holds another
            // certificate now, this is a retried FinishRequest of an older
            // request: the newer certificate stays and the older one is not
            // made current again. A request that is not accepted yet is an
            // issuance that stopped part way and is published completely.
            // The record decides which certificate acts for the application
            // (ApplicationSelfAdmin); the replaced certificates stay in the
            // application store, so RevokeCertificate and UnregisterApplication
            // can still revoke them. They are not revoked here, because the
            // application still uses the replaced certificate until it has
            // installed the new one.
            if (!replacesPrevious || !IsRequestAccepted(applicationId, requestId))
            {
                if (existing.Count == 0)
                {
                    await store.AddAsync(certificate, null, ct).ConfigureAwait(false);
                }
                m_database.SetApplicationCertificate(applicationId, certificateTypeName, encodedCertificate);
                m_database.SetApplicationTrustLists(
                    applicationId, certificateTypeName, certificateGroup.Configuration.TrustedListPath);
            }
            CertificateRequestStore.AcceptRequest(requestId, encodedCertificate);
        }

        /// <summary>
        /// Checks whether the request was accepted, which is the last step of
        /// publishing its certificate.
        /// </summary>
        private bool IsRequestAccepted(NodeId applicationId, NodeId requestId)
        {
            try
            {
                return CertificateRequestStore.ReadRequest(
                    applicationId,
                    requestId,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _) == CertificateRequestState.Accepted;
            }
            catch (Exception ex) when (ex is ServiceResultException or ArgumentException or NotSupportedException)
            {
                // No readable state: publish completely.
                return false;
            }
        }

        /// <summary>
        /// Resolves the selected local authority without creating or replacing certificate groups.
        /// </summary>
        private ICertificateGroup ResolvePushCertificateGroup(ExpandedNodeId groupId, NodeId certificateTypeId)
        {
            NodeId localId = ExpandedNodeId.ToNodeId(groupId, Server.NamespaceUris);
            if (localId.IsNull ||
                !m_certificateGroups.TryGetValue(localId, out ICertificateGroup? group) ||
                !group.CertificateTypes.Contains(certificateTypeId) ||
                !m_certTypeMap.ContainsKey(certificateTypeId))
            {
                throw new ServiceResultException(StatusCodes.BadInvalidArgument);
            }
            return group;
        }

        /// <summary>
        /// Snapshots the selected authority's existing trust stores for delivery to the device.
        /// </summary>
        private async ValueTask<TrustListDataType> ReadPushTrustListAsync(
            ICertificateGroup group,
            CancellationToken ct)
        {
            using ICertificateStore trusted =
                OpenStore(new CertificateStoreIdentifier(group.Configuration.TrustedListPath!));
            using ICertificateStore issuers =
                OpenStore(new CertificateStoreIdentifier(group.Configuration.IssuerListPath!));
            using CertificateCollection trustedCertificates = await trusted.EnumerateAsync(ct).ConfigureAwait(false);
            using CertificateCollection issuerCertificates = await issuers.EnumerateAsync(ct).ConfigureAwait(false);
            X509CRLCollection trustedCrls = await trusted.EnumerateCRLsAsync(ct).ConfigureAwait(false);
            X509CRLCollection issuerCrls = await issuers.EnumerateCRLsAsync(ct).ConfigureAwait(false);
            return new TrustListDataType
            {
                SpecifiedLists = (uint)TrustListMasks.All,
                TrustedCertificates = trustedCertificates.Select(value => ByteString.From(value.RawData.AsSpan()))
                    .ToArrayOf(),
                IssuerCertificates = issuerCertificates.Select(value => ByteString.From(value.RawData.AsSpan()))
                    .ToArrayOf(),
                TrustedCrls = trustedCrls.Select(value => ByteString.From(value.RawData.AsSpan())).ToArrayOf(),
                IssuerCrls = issuerCrls.Select(value => ByteString.From(value.RawData.AsSpan())).ToArrayOf()
            };
        }
    }
}
