// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Initialization;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Opens a previously installed initial FDO 1.1 Device record authorized for reuse by the local host.
    /// </summary>
    public interface IFdo11InitialProvisioningProvider
    {
        /// <summary>
        /// Validates provenance and installed state, binds the record and both reopened handles to this Device,
        /// and leases them through enrollment. Refuse replacement, stale, and unauthorized records.
        /// </summary>
        ValueTask<IFdo11InitialProvisioningLease> OpenAsync(Guid recordId, CancellationToken ct = default);
    }

    /// <summary>
    /// Keeps the installed credential, its handle bindings, and host authorization current until disposed.
    /// </summary>
    public interface IFdo11InitialProvisioningLease : IAsyncDisposable
    {
        /// <summary>
        /// Gets the exact installed bytes, independent Device identity anchors, and host-owned handles.
        /// </summary>
        Fdo11InitialDeviceCredentialOptions Credential { get; }

        /// <summary>
        /// Gets the host-admitted Rendezvous destination, which must also be in the installed directives.
        /// </summary>
        Fdo11OnboardingEndpoint Rendezvous { get; }

        /// <summary>
        /// Gets the separately admitted Owner destination, which must also match a candidate in the TO1 redirect.
        /// </summary>
        Fdo11OnboardingEndpoint Owner { get; }
    }
}
