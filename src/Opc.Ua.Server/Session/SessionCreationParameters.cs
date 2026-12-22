// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using Opc.Ua.Security.Certificates;

namespace Opc.Ua.Server
{
    /// <summary>
    /// What a <see cref="SessionManager"/> creates a <see cref="Session"/> from.
    /// </summary>
    /// <remarks>
    /// <see cref="SessionManager"/> builds the parameters for a CreateSession request and passes
    /// them to <see cref="SessionManager.ConfigureNewSession"/>, where a derived manager can
    /// change them, for example to request a SessionId that is unique across the replicas of a
    /// redundant server set. A derived manager that restores a mirrored session builds its own
    /// parameters and passes them to <see cref="SessionManager.CreateSession"/>.
    /// The session takes ownership of <see cref="ServerNonce"/>, <see cref="ClientCertificate"/> and
    /// <see cref="ClientCertificateChain"/> when it is created, and adds its own reference to
    /// <see cref="ServerCertificate"/>.
    /// </remarks>
    public sealed record SessionCreationParameters
    {
        /// <summary>
        /// The context of the request that creates or restores the session.
        /// </summary>
        public required OperationContext Context { get; init; }

        /// <summary>
        /// The certificate of the server endpoint the session is created on.
        /// </summary>
        public required Certificate ServerCertificate { get; init; }

        /// <summary>
        /// The secret authentication token of the session.
        /// </summary>
        public required NodeId AuthenticationToken { get; init; }

        /// <summary>
        /// The nonce the client sent in CreateSession.
        /// </summary>
        public required ByteString ClientNonce { get; init; }

        /// <summary>
        /// The nonce the server returns in CreateSession.
        /// </summary>
        public required Nonce ServerNonce { get; init; }

        /// <summary>
        /// The session name (OPC 10000-4 5.7.2.2).
        /// </summary>
        public required string SessionName { get; init; }

        /// <summary>
        /// The description of the client application.
        /// </summary>
        public required ApplicationDescription ClientDescription { get; init; }

        /// <summary>
        /// The endpoint URL the client used.
        /// </summary>
        public required string EndpointUrl { get; init; }

        /// <summary>
        /// The client application certificate, or <c>null</c> on an unsecured channel.
        /// </summary>
        public required Certificate? ClientCertificate { get; init; }

        /// <summary>
        /// The issuers of the client application certificate.
        /// </summary>
        public required CertificateCollection? ClientCertificateChain { get; init; }

        /// <summary>
        /// The revised session timeout in milliseconds.
        /// </summary>
        public required double SessionTimeout { get; init; }

        /// <summary>
        /// The SessionId to assign, for example one that is unique across the replicas of a
        /// redundant server set, or the id of a session restored from another replica. A null
        /// id, or one that is already in use, lets the server diagnostics assign its own.
        /// </summary>
        public NodeId RequestedId { get; init; }

        /// <summary>
        /// The certificate of the server that created the session, when it is restored on another
        /// replica. A client may keep signing the certificate it received in CreateSession
        /// (OPC 10000-4 5.7.3.2), so the client signature is also verified against it.
        /// </summary>
        public ByteString OriginalServerCertificate { get; init; }
    }
}
