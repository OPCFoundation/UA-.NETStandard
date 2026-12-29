// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using global::Fdo.Enrollment;
using global::Fdo.Initialization;
using global::Fdo.Rendezvous;
using global::Fdo.Transport.Http;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Enrolls a DCA certificate using a host-authorized, installed initial FDO 1.1 credential, without running DI.
    /// </summary>
    public sealed class Fdo11InstalledDeviceEnrollment
    {
        /// <summary>
        /// Uses the host's protected provisioning source. The host can register both types with dependency injection.
        /// </summary>
        public Fdo11InstalledDeviceEnrollment(IFdo11InitialProvisioningProvider provisioning)
        {
            m_provisioning = provisioning ?? throw new ArgumentNullException(nameof(provisioning));
        }

        /// <summary>
        /// Imports before network access, looks up the Owner at the admitted Rendezvous destination, and
        /// enrolls only at the separately admitted Owner destination. The handler retains the CSR key and
        /// enrollment trust, and activates the certificate only after authenticated TO2 completion.
        /// </summary>
        public async ValueTask<ByteString> RunAsync(
            Guid recordId, FdoDeviceMetadata metadata, ByteString csr,
            Func<ByteString, CancellationToken, ValueTask<FdoDeviceEnrollmentHandler>> beginEnrollment,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(beginEnrollment);
            if (recordId == Guid.Empty || csr.IsEmpty)
            {
                throw new ArgumentException("An initial provisioning record ID and DCA CSR are required.");
            }
            csr = ByteString.From(csr.Span);
            ct.ThrowIfCancellationRequested();
            IFdo11InitialProvisioningLease lease = await m_provisioning.OpenAsync(recordId, ct).ConfigureAwait(false);
            await using ConfiguredAsyncDisposable lifetime = lease.ConfigureAwait(false);
            Fdo11InitialDeviceCredentialOptions input = lease.Credential;
            if (input.ProvisioningRecordId != recordId)
            {
                throw new InvalidOperationException("The selected FDO provisioning record is not authorized.");
            }
            FdoDeviceInitializeCredential credential = Fdo11InitialDeviceCredential.ImportAuthorized(input);
            Fdo11OnboardingEndpoint rendezvous = lease.Rendezvous;
            Fdo11OnboardingEndpoint owner = lease.Owner;
            FdoRendezvousDirectiveSet directives = ReadAdmittedRendezvous(credential, rendezvous);
            FdoDeviceRendezvousResult redirect = await LookupAsync(
                directives, credential, input, rendezvous, ct).ConfigureAwait(false);
            if (redirect.ProtocolVersion != 101 ||
                !redirect.CandidateAddresses.Any(candidate => Matches(owner, candidate)))
            {
                throw new InvalidOperationException("The FDO 1.1 redirect does not contain the admitted Owner.");
            }
            // The Owner signature on this exact TO1 result is checked against the voucher during TO2,
            // before Device proof or the DCA enrollment module runs.
            FdoDeviceEnrollmentHandler handler = await beginEnrollment(ByteString.From(credential.DeviceGuid.Span), ct)
                .ConfigureAwait(false);
            var enrollment = new Fdo11DeviceEnrollment(
                credential, redirect, input.AttestationKey, metadata, csr, handler);
            return owner.Address.HostNameType == UriHostNameType.Dns
                ? await enrollment.RunAsync(owner.Address, owner.IpAddress, owner.PrivateTrust, ct)
                    .ConfigureAwait(false)
                : await enrollment.RunAsync(owner.Address, owner.PrivateTrust, ct).ConfigureAwait(false);
        }

        private static FdoRendezvousDirectiveSet ReadAdmittedRendezvous(
            FdoDeviceInitializeCredential credential, Fdo11OnboardingEndpoint rendezvous)
        {
            FdoRendezvousDirectiveSet directives = FdoRendezvousInfo.ParseFdo11Directives(
                credential.EncodedRendezvousInfo, FdoRendezvousProtocol.DeviceLookup);
            if (!directives.Directives.SelectMany(directive => directive.Candidates)
                .Any(candidate => candidate.BaseAddress == rendezvous.Address))
            {
                throw new InvalidOperationException(
                    "The admitted Rendezvous authority is absent from the installed record.");
            }
            return rendezvous.Address.HostNameType == UriHostNameType.Dns
                ? directives.BindDeviceDnsAddresses(uri => uri == rendezvous.Address
                    ? [rendezvous.IpAddress]
                    : throw new NotSupportedException(
                        "A DNS Rendezvous plan with additional unbound authorities requires a host transport."))
                : directives;
        }

        private static async ValueTask<FdoDeviceRendezvousResult> LookupAsync(
            FdoRendezvousDirectiveSet directives, FdoDeviceInitializeCredential credential,
            Fdo11InitialDeviceCredentialOptions input, Fdo11OnboardingEndpoint rendezvous, CancellationToken ct)
        {
            var plan = new FdoRendezvousAttemptPlan(directives, new FdoRendezvousAttemptPlanOptions
            {
                MaxAttempts = directives.Directives.Sum(directive => directive.Candidates.Count),
                Deadline = DateTimeOffset.UtcNow.AddMinutes(2)
            });
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                FdoRendezvousStepResult<FdoDeviceRendezvousResult> result =
                    await FdoHttp.RunDeviceRendezvousStepAsync(
                        plan, () => new FdoDeviceRendezvousSession(new FdoDeviceRendezvousOptions
                        {
                            ProtocolVersion = 101,
                            DeviceGuid = credential.DeviceGuid,
                            AttestationKey = input.AttestationKey,
                            MaxMessageSize = MaxMessageSize,
                            UseProvisionalPairedProfile = false
                        }),
                        attempt => attempt.Candidate.BaseAddress == rendezvous.Address &&
                            (rendezvous.Address.HostNameType != UriHostNameType.Dns ||
                                rendezvous.IpAddress.Equals(attempt.Candidate.ResolvedAddress)),
                        MaxMessageSize, ct, rendezvous.PrivateTrust).ConfigureAwait(false);
                if (result.HasValue)
                {
                    return result.Value!;
                }
                if (result.Error != null)
                {
                    throw new InvalidOperationException(
                        "The admitted FDO 1.1 Rendezvous exchange failed.", result.Error);
                }
                if (result.Reported == FdoRendezvousAttemptResult.Declined)
                {
                    continue;
                }
                if (result.Step.Kind == FdoRendezvousPlanStepKind.Wait &&
                    result.Step.NotBefore is { } notBefore)
                {
                    TimeSpan delay = notBefore - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }
                    continue;
                }
                throw new InvalidOperationException("No admitted FDO 1.1 Rendezvous attempt completed.");
            }
        }

        private static bool Matches(Fdo11OnboardingEndpoint owner, FdoRendezvousAddress candidate)
        {
            FdoRendezvousTransportProtocol protocol = owner.Address.Scheme == Uri.UriSchemeHttps
                ? FdoRendezvousTransportProtocol.Https : FdoRendezvousTransportProtocol.Http;
            if (protocol != candidate.Protocol ||
                owner.Address.Port != candidate.Port ||
                (candidate.IpAddress is { } ip && !owner.IpAddress.Equals(new IPAddress(ip.Span))))
            {
                return false;
            }
            return candidate.DnsName == null
                ? owner.Address.HostNameType != UriHostNameType.Dns && candidate.IpAddress.HasValue
                : owner.Address.HostNameType == UriHostNameType.Dns &&
                    string.Equals(owner.Address.IdnHost, candidate.DnsName, StringComparison.OrdinalIgnoreCase);
        }

        private const ushort MaxMessageSize = 8192;
        private readonly IFdo11InitialProvisioningProvider m_provisioning;
    }
}
