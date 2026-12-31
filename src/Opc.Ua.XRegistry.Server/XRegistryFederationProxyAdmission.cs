// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// The Registry owner that admits a verified federation Proxy into its own collection hierarchy.
    /// The owner records the binding durably before it places or changes any node. Remote verification
    /// supplies evidence about the target; it never grants local placement.
    /// </summary>
    public interface IXRegistryFederationProxyOwner
    {
        /// <summary>
        /// Durably records the binding, then places the logical Proxy under the admitted Group's
        /// Resource collection. Nothing is placed unless the decision is durable.
        /// </summary>
        /// <param name="request">The verified target and the requested local identity.</param>
        /// <param name="cancellationToken">
        /// Cancels the attempt; after publication starts the outcome is indeterminate.
        /// </param>
        ValueTask<XRegistryProxyAdmissionResult> AdmitFederationProxyAsync(
            XRegistryProxyAdmissionRequest request,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Durably records a reverified locator for an admitted Proxy, then changes its ResourceUrl.
        /// The Origin, remote Xid, FederationRole and remote Node identity stay unchanged.
        /// </summary>
        /// <param name="request">The same binding with the reverified locator.</param>
        /// <param name="cancellationToken">
        /// Cancels the attempt; after publication starts the outcome is indeterminate.
        /// </param>
        ValueTask<XRegistryProxyAdmissionResult> RelocateFederationProxyAsync(
            XRegistryProxyAdmissionRequest request,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Owner policy for federation Proxy admission. It authorizes each attempt against an exact state
    /// revision and owns the encoding of the binding in the complete checkpoint manifest.
    /// </summary>
    public interface IXRegistryFederationAdmissionPolicy
    {
        /// <summary>
        /// Returns the authorization view key for the exact revision, or null to deny. The owner calls this
        /// before preparing a candidate and again inside the store fence; it must not reenter the store.
        /// </summary>
        ValueTask<string?> AuthorizeAsync(
            XRegistryStateRevision revision,
            XRegistryProxyAdmission admission,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the exact source authority key whose retained assignment reserves the local ResourceId.
        /// </summary>
        string GetSourceAuthorityKey(XRegistryProxyAdmission admission);

        /// <summary>
        /// Encodes the complete next manifest from the captured checkpoint. The policy is the only owner of the
        /// manifest: it must preserve every other record, replace any binding with the same Proxy key with
        /// <paramref name="binding"/>, and keep all other bindings exactly. The Registry owner reads the
        /// candidate back with <see cref="ReadProxyBindings"/> and refuses to publish it otherwise.
        /// </summary>
        ByteString ComposeManifest(XRegistryStateCheckpoint current, XRegistryProxyBinding binding);

        /// <summary>
        /// Reads the exact typed Proxy bindings recorded in a checkpoint manifest. Throw when the manifest
        /// cannot be read; never return a partial or empty set for unreadable state.
        /// </summary>
        ArrayOf<XRegistryProxyBinding> ReadProxyBindings(XRegistryStateCheckpoint checkpoint);
    }

    /// <summary>
    /// The durable, typed binding of a logical Proxy: its local key, the immutable verified target, the last
    /// verified locator, the format and the source authority key of its retained identifier assignment.
    /// A binding read from a checkpoint is evidence for re-verification, not permission to publish.
    /// </summary>
    public sealed class XRegistryProxyBinding
    {
        /// <summary>
        /// Creates a binding.
        /// </summary>
        /// <exception cref="ArgumentNullException">The key or target is null.</exception>
        /// <exception cref="ArgumentException">The key is not a logical Resource, or a value is empty.</exception>
        public XRegistryProxyBinding(
            XRegistryEntityKey proxy,
            XRegistryFederationTarget target,
            string endpointUrl,
            string format,
            string authorityKey)
        {
            Proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
            if (proxy.Role != XRegistryEntityRole.LogicalResource)
            {
                throw new ArgumentException("A Proxy is always a logical Resource.", nameof(proxy));
            }
            Target = target ?? throw new ArgumentNullException(nameof(target));
            XRegistryFederationTarget.ValidateEndpoint(endpointUrl);
            if (string.IsNullOrEmpty(authorityKey))
            {
                throw new ArgumentException("The source authority key is required.", nameof(authorityKey));
            }
            EndpointUrl = endpointUrl;
            Format = format ?? string.Empty;
            AuthorityKey = authorityKey;
        }

        /// <summary>
        /// Gets the local logical Resource key.
        /// </summary>
        public XRegistryEntityKey Proxy { get; }

        /// <summary>
        /// Gets the immutable verified target.
        /// </summary>
        public XRegistryFederationTarget Target { get; }

        /// <summary>
        /// Gets the last verified locator.
        /// </summary>
        public string EndpointUrl { get; }

        /// <summary>
        /// Gets the advertised document format.
        /// </summary>
        public string Format { get; }

        /// <summary>
        /// Gets the source authority key of the retained identifier assignment.
        /// </summary>
        public string AuthorityKey { get; }

        /// <summary>
        /// Returns whether both bindings have the same key, target identity, format and authority key.
        /// The locator may differ.
        /// </summary>
        public bool HasSameIdentity(XRegistryProxyBinding other)
        {
            if (other is null)
            {
                return false;
            }
            XRegistryFederationTarget a = Target;
            XRegistryFederationTarget b = other.Target;
            var originA = a.OriginRegistry;
            var originB = b.OriginRegistry;
            return Proxy == other.Proxy &&
                string.Equals(a.ServerUri, b.ServerUri, StringComparison.Ordinal) &&
                a.ResourceNodeId == b.ResourceNodeId &&
                string.Equals(a.ResourceXid, b.ResourceXid, StringComparison.Ordinal) &&
                string.Equals(originA.OriginUri, originB.OriginUri, StringComparison.Ordinal) &&
                string.Equals(originA.ServerUri, originB.ServerUri, StringComparison.Ordinal) &&
                originA.RegistryNodeId == originB.RegistryNodeId &&
                string.Equals(Format, other.Format, StringComparison.Ordinal) &&
                string.Equals(AuthorityKey, other.AuthorityKey, StringComparison.Ordinal);
        }

        /// <summary>
        /// Returns whether both bindings are exactly equal, including the locator.
        /// </summary>
        public bool Matches(XRegistryProxyBinding other)
        {
            return HasSameIdentity(other) &&
                string.Equals(EndpointUrl, other.EndpointUrl, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A verified federation target and the local identity requested for its logical Proxy.
    /// </summary>
    public sealed class XRegistryProxyAdmissionRequest
    {
        /// <summary>
        /// Creates a request. The caller must have verified the target through the locator first.
        /// </summary>
        /// <exception cref="ArgumentNullException">The target is null.</exception>
        /// <exception cref="ArgumentException">An identifier or the locator is empty.</exception>
        public XRegistryProxyAdmissionRequest(
            XRegistryFederationTarget target,
            string endpointUrl,
            string groupId,
            string resourceId,
            string format)
        {
            Target = target ?? throw new ArgumentNullException(nameof(target));
            XRegistryFederationTarget.ValidateEndpoint(endpointUrl);
            if (string.IsNullOrEmpty(groupId) || string.IsNullOrEmpty(resourceId))
            {
                throw new ArgumentException("The local Group and Resource identifiers are required.");
            }
            EndpointUrl = endpointUrl;
            GroupId = groupId;
            ResourceId = resourceId;
            Format = format ?? string.Empty;
        }

        /// <summary>
        /// Gets the immutable, verified binding: Origin, remote Xid and remote Node identity.
        /// </summary>
        public XRegistryFederationTarget Target { get; }

        /// <summary>
        /// Gets the verified locator. It is not identity authority.
        /// </summary>
        public string EndpointUrl { get; }

        /// <summary>
        /// Gets the identifier of the existing local Group that owns the Proxy.
        /// </summary>
        public string GroupId { get; }

        /// <summary>
        /// Gets the requested local ResourceId of the logical Proxy.
        /// </summary>
        public string ResourceId { get; }

        /// <summary>
        /// Gets the advertised document format.
        /// </summary>
        public string Format { get; }
    }

    /// <summary>
    /// The binding the owner asks policy to authorize and encode. A Proxy always targets a logical Resource.
    /// </summary>
    public sealed class XRegistryProxyAdmission
    {
        internal XRegistryProxyAdmission(
            XRegistryEntityKey proxy,
            XRegistryProxyAdmissionRequest request,
            bool relocation,
            bool restoration = false)
        {
            Proxy = proxy;
            Request = request;
            IsRelocation = relocation;
            IsRestoration = restoration;
        }

        /// <summary>
        /// Gets the local logical Resource key of the Proxy.
        /// </summary>
        public XRegistryEntityKey Proxy { get; }

        /// <summary>
        /// Gets the verified request.
        /// </summary>
        public XRegistryProxyAdmissionRequest Request { get; }

        /// <summary>
        /// Gets whether this attempt only changes the locator of an admitted Proxy.
        /// </summary>
        public bool IsRelocation { get; }

        /// <summary>
        /// Gets whether this attempt re-exposes a durable binding after successful remote re-verification,
        /// without publishing a new revision.
        /// </summary>
        public bool IsRestoration { get; }
    }

    /// <summary>
    /// The owner's outcome. Only <see cref="XRegistryProxyAdmissionStatus.Admitted"/> placed or changed a node.
    /// </summary>
    public enum XRegistryProxyAdmissionStatus
    {
        /// <summary>
        /// The binding is durable and the Proxy is placed or relocated.
        /// </summary>
        Admitted,

        /// <summary>
        /// The owner or store established that nothing was recorded or placed.
        /// </summary>
        Denied,

        /// <summary>
        /// The outcome of the durable decision is unknown; resolve it by exact lookup before any retry.
        /// Nothing was placed.
        /// </summary>
        Indeterminate,

        /// <summary>
        /// The binding is durable but the address space could not be updated. The durable decision
        /// stands; recovery must project it, not record it again.
        /// </summary>
        DurableNotProjected,

        /// <summary>
        /// Remote re-verification of a durable binding failed. Nothing was placed; the binding is unchanged.
        /// </summary>
        NotVerified
    }

    /// <summary>
    /// The result of an admission or relocation attempt.
    /// </summary>
    public sealed class XRegistryProxyAdmissionResult
    {
        internal XRegistryProxyAdmissionResult(
            XRegistryProxyAdmissionStatus status,
            StatusCode statusCode,
            XRegistryStateDecision? decision = null,
            XRegistryEntityKey? proxy = null,
            NodeId nodeId = default)
        {
            Status = status;
            StatusCode = statusCode;
            Decision = decision;
            Proxy = proxy;
            NodeId = nodeId;
        }

        /// <summary>
        /// Gets the outcome.
        /// </summary>
        public XRegistryProxyAdmissionStatus Status { get; }

        /// <summary>
        /// Gets the status code describing a refusal or failure.
        /// </summary>
        public StatusCode StatusCode { get; }

        /// <summary>
        /// Gets the exact store decision, if publication was attempted.
        /// </summary>
        public XRegistryStateDecision? Decision { get; }

        /// <summary>
        /// Gets the local key of the Proxy.
        /// </summary>
        public XRegistryEntityKey? Proxy { get; }

        /// <summary>
        /// Gets the NodeId of the placed Proxy, or null when nothing was placed.
        /// </summary>
        public NodeId NodeId { get; }

        internal static XRegistryProxyAdmissionResult Denied(StatusCode statusCode)
        {
            return new(XRegistryProxyAdmissionStatus.Denied, statusCode);
        }
    }
}
