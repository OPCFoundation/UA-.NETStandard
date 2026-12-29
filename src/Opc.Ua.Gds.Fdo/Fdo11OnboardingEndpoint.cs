// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using global::Fdo.Transport.Http;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Binds an admitted FDO HTTP authority to one host-approved network address.
    /// </summary>
    public sealed class Fdo11OnboardingEndpoint
    {
        /// <summary>
        /// Creates an HTTPS destination or an explicitly admitted loopback HTTP demonstration destination.
        /// For DNS, supply the approved IP address without changing the TLS server name.
        /// </summary>
        public Fdo11OnboardingEndpoint(Uri address, IPAddress ipAddress, FdoHttpPrivateTrust? privateTrust = null)
        {
            ArgumentNullException.ThrowIfNull(address);
            ArgumentNullException.ThrowIfNull(ipAddress);
            if (!address.IsAbsoluteUri ||
                address.AbsolutePath != "/" ||
                address.UserInfo.Length != 0 ||
                address.Query.Length != 0 ||
                address.Fragment.Length != 0 ||
                address.Port == 0 ||
                (address.Scheme != Uri.UriSchemeHttps &&
                    (address.Scheme != Uri.UriSchemeHttp ||
                        !address.IsLoopback ||
                    !IPAddress.IsLoopback(ipAddress) ||
                    privateTrust != null)) ||
                (address.HostNameType != UriHostNameType.Dns &&
                    (!IPAddress.TryParse(address.IdnHost, out IPAddress? literal) || !literal.Equals(ipAddress))))
            {
                throw new ArgumentException("An admitted root HTTPS or loopback HTTP authority is required.",
                    nameof(address));
            }
            Address = address;
            PrivateTrust = privateTrust;
            m_ipAddress = Copy(ipAddress);
        }

        /// <summary>
        /// Gets the original HTTP authority and TLS server name.
        /// </summary>
        public Uri Address { get; }

        /// <summary>
        /// Gets the admitted network address.
        /// </summary>
        public IPAddress IpAddress => Copy(m_ipAddress);

        /// <summary>
        /// Gets optional private TLS trust for this role.
        /// </summary>
        public FdoHttpPrivateTrust? PrivateTrust { get; }

        private static IPAddress Copy(IPAddress address)
        {
            return address.AddressFamily ==
            System.Net.Sockets.AddressFamily.InterNetworkV6
                ? new IPAddress(address.GetAddressBytes(), address.ScopeId)
                : new IPAddress(address.GetAddressBytes());
        }

        private readonly IPAddress m_ipAddress;
    }
}
