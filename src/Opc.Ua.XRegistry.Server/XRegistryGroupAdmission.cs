// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.XRegistry.Server
{
    /// <summary>
    /// Owner policy for durable standalone Group admission. It authorizes each attempt against an exact state
    /// revision and owns the encoding of the Group record in the complete checkpoint manifest.
    /// </summary>
    public interface IXRegistryGroupAdmissionPolicy
    {
        /// <summary>
        /// Returns the authorization view key for the exact revision, or null to deny. The owner calls this
        /// before preparing a candidate and again inside the store fence; it must not reenter the store.
        /// </summary>
        ValueTask<string?> AuthorizeAsync(
            XRegistryStateRevision revision,
            XRegistryGroupAdmission admission,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// Gets the exact source authority key whose retained assignment reserves the local GroupId.
        /// </summary>
        string GetSourceAuthorityKey(XRegistryGroupAdmission admission);

        /// <summary>
        /// Encodes the complete next manifest from the captured checkpoint. The policy is the only owner of the
        /// manifest: it must preserve every other record, including every Proxy binding, and add
        /// <paramref name="binding"/>. The Registry owner reads the candidate back with
        /// <see cref="ReadGroupBindings"/> and refuses to publish it otherwise.
        /// </summary>
        ByteString ComposeManifest(XRegistryStateCheckpoint current, XRegistryGroupBinding binding);

        /// <summary>
        /// Reads the exact typed Group records of a checkpoint manifest. Throw when the manifest cannot be
        /// read; never return a partial or empty set for unreadable state.
        /// </summary>
        ArrayOf<XRegistryGroupBinding> ReadGroupBindings(XRegistryStateCheckpoint checkpoint);
    }

    /// <summary>
    /// The durable, typed record of an admitted standalone Group: its local key and the source authority key
    /// of its retained identifier assignment. A record read from a checkpoint is evidence for restoration,
    /// not permission to project.
    /// </summary>
    public sealed class XRegistryGroupBinding
    {
        /// <summary>
        /// Creates a record.
        /// </summary>
        /// <exception cref="ArgumentNullException">The key is null.</exception>
        /// <exception cref="ArgumentException">The key is not a Group, or the authority key is empty.</exception>
        public XRegistryGroupBinding(XRegistryEntityKey group, string authorityKey)
        {
            Group = group ?? throw new ArgumentNullException(nameof(group));
            if (group.Role != XRegistryEntityRole.Group)
            {
                throw new ArgumentException("The key must identify a Group.", nameof(group));
            }
            if (string.IsNullOrEmpty(authorityKey))
            {
                throw new ArgumentException("The source authority key is required.", nameof(authorityKey));
            }
            AuthorityKey = authorityKey;
        }

        /// <summary>
        /// Gets the local Group key.
        /// </summary>
        public XRegistryEntityKey Group { get; }

        /// <summary>
        /// Gets the source authority key of the retained identifier assignment.
        /// </summary>
        public string AuthorityKey { get; }

        /// <summary>
        /// Returns whether both records are exactly equal.
        /// </summary>
        public bool Matches(XRegistryGroupBinding other)
        {
            return other is not null &&
                Group == other.Group &&
                string.Equals(AuthorityKey, other.AuthorityKey, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The Group the owner asks policy to authorize and encode.
    /// </summary>
    public sealed class XRegistryGroupAdmission
    {
        internal XRegistryGroupAdmission(XRegistryEntityKey group, bool restoration)
        {
            Group = group;
            IsRestoration = restoration;
        }

        /// <summary>
        /// Gets the local Group key.
        /// </summary>
        public XRegistryEntityKey Group { get; }

        /// <summary>
        /// Gets whether this attempt re-exposes a durable record after restart without publishing a revision.
        /// </summary>
        public bool IsRestoration { get; }
    }

    /// <summary>
    /// The result of a Group admission or restoration. Only <see cref="XRegistryProxyAdmissionStatus.Admitted"/>
    /// placed a node; <see cref="XRegistryProxyAdmissionStatus.NotVerified"/> is never returned for a Group.
    /// </summary>
    public sealed class XRegistryGroupAdmissionResult
    {
        internal XRegistryGroupAdmissionResult(
            XRegistryProxyAdmissionStatus status,
            StatusCode statusCode,
            XRegistryStateDecision? decision = null,
            XRegistryEntityKey? group = null,
            NodeId nodeId = default)
        {
            Status = status;
            StatusCode = statusCode;
            Decision = decision;
            Group = group;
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
        /// Gets the exact store decision, if one was reached.
        /// </summary>
        public XRegistryStateDecision? Decision { get; }

        /// <summary>
        /// Gets the local key of the Group.
        /// </summary>
        public XRegistryEntityKey? Group { get; }

        /// <summary>
        /// Gets the NodeId of the placed Group, or null when nothing was placed.
        /// </summary>
        public NodeId NodeId { get; }

        internal static XRegistryGroupAdmissionResult Denied(StatusCode statusCode)
        {
            return new(XRegistryProxyAdmissionStatus.Denied, statusCode);
        }
    }
}
