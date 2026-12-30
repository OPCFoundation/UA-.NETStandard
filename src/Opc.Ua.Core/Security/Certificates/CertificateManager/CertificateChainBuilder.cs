// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography.X509Certificates;
#if NETFRAMEWORK
using System.Runtime.InteropServices;
using System.Security.Cryptography;
#endif

namespace Opc.Ua
{
    /// <summary>
    /// Builds platform certificate chains the same way on every target framework:
    /// the chain engine only uses certificates that are available locally unless
    /// the caller allows certificate downloads.
    /// </summary>
    internal static class CertificateChainBuilder
    {
        /// <summary>
        /// Builds the chain of <paramref name="certificate"/>.
        /// </summary>
        /// <param name="certificate">The certificate to build the chain for.</param>
        /// <param name="policy">
        /// The policy to apply. Its revocation mode must be
        /// <see cref="X509RevocationMode.NoCheck"/>.
        /// </param>
        /// <param name="allowDownload">
        /// Whether the chain engine may download missing issuer certificates.
        /// </param>
        /// <param name="isValid">
        /// The result of <see cref="X509Chain.Build(X509Certificate2)"/>.
        /// </param>
        /// <returns>The chain, which the caller disposes.</returns>
        /// <exception cref="ArgumentException">
        /// <paramref name="policy"/> asks for a revocation check.
        /// </exception>
        public static X509Chain Build(
            X509Certificate2 certificate,
            X509ChainPolicy policy,
            bool allowDownload,
            out bool isValid)
        {
            if (policy.RevocationMode != X509RevocationMode.NoCheck)
            {
                throw new ArgumentException("The chain is built without a revocation check.", nameof(policy));
            }
#if NETFRAMEWORK
            // X509ChainPolicy of .NET Framework has no DisableCertificateDownloads.
            // Mono has its own chain engine, which does not download certificates.
            if (!allowDownload && !Utils.IsRunningOnMono())
            {
                return BuildOffline(certificate, policy, out isValid);
            }
#else
            policy.DisableCertificateDownloads = !allowDownload;
#endif
            var chain = new X509Chain();
            try
            {
                chain.ChainPolicy = policy;
                isValid = chain.Build(certificate);
                return chain;
            }
            catch
            {
                chain.Dispose();
                throw;
            }
        }

#if NETFRAMEWORK
        /// <summary>
        /// Calls the chain engine with the parameters that
        /// <see cref="X509Chain.Build(X509Certificate2)"/> of .NET Framework uses, plus
        /// the flags that .NET sets for DisableCertificateDownloads.
        /// </summary>
        /// <remarks>
        /// The native calls only see copies of the certificates. The raw handle of a
        /// certificate of the caller would become invalid when it is disposed meanwhile.
        /// </remarks>
        private static X509Chain BuildOffline(
            X509Certificate2 certificate,
            X509ChainPolicy policy,
            out bool isValid)
        {
            using X509Certificate2 leaf = X509CertificateLoader.LoadCertificate(
                GetEncoded(certificate, nameof(certificate)));

            var usages = new IntPtr[policy.ApplicationPolicy.Count];
            GCHandle usagesHandle = default;
            IntPtr store = IntPtr.Zero;
            IntPtr context = IntPtr.Zero;
            try
            {
                var parameters = new CERT_CHAIN_PARA
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(CERT_CHAIN_PARA)),
                    dwUrlRetrievalTimeout = (uint)Math.Floor(policy.UrlRetrievalTimeout.TotalMilliseconds)
                };
                if (usages.Length > 0)
                {
                    for (int ii = 0; ii < usages.Length; ii++)
                    {
                        usages[ii] = Marshal.StringToHGlobalAnsi(policy.ApplicationPolicy[ii].Value);
                    }
                    usagesHandle = GCHandle.Alloc(usages, GCHandleType.Pinned);
                    // dwType 0 is USAGE_MATCH_TYPE_AND
                    parameters.RequestedUsage.Usage.cUsageIdentifier = (uint)usages.Length;
                    parameters.RequestedUsage.Usage.rgpszUsageIdentifier = usagesHandle.AddrOfPinnedObject();
                }

                if (policy.ExtraStore.Count > 0)
                {
                    store = CertOpenStore(
                        (IntPtr)kCertStoreProvMemory,
                        kX509AsnEncoding | kPkcs7AsnEncoding,
                        IntPtr.Zero,
                        kCertStoreEnumArchived | kCertStoreCreateNew,
                        IntPtr.Zero);
                    if (store == IntPtr.Zero)
                    {
                        throw new CryptographicException(Marshal.GetHRForLastWin32Error());
                    }
                    foreach (X509Certificate2 extra in policy.ExtraStore)
                    {
                        byte[] encoded = GetEncoded(extra, nameof(policy));
                        if (!CertAddEncodedCertificateToStore(
                            store,
                            kX509AsnEncoding | kPkcs7AsnEncoding,
                            encoded,
                            (uint)encoded.Length,
                            kCertStoreAddAlways,
                            IntPtr.Zero))
                        {
                            throw new CryptographicException(Marshal.GetHRForLastWin32Error());
                        }
                    }
                }

                long time = policy.VerificationTime.ToFileTime();
                if (!CertGetCertificateChain(
                    IntPtr.Zero,
                    leaf.Handle,
                    ref time,
                    store,
                    ref parameters,
                    kCacheOnlyUrlRetrieval | kDisableAuthRootAutoUpdate | kDisableAia,
                    IntPtr.Zero,
                    out context))
                {
                    throw new CryptographicException(Marshal.GetHRForLastWin32Error());
                }
                GC.KeepAlive(leaf);

                var policyParameters = new CERT_CHAIN_POLICY_PARA
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(CERT_CHAIN_POLICY_PARA)),
                    // X509VerificationFlags has the values of the native policy flags.
                    dwFlags = (uint)policy.VerificationFlags
                };
                var policyStatus = new CERT_CHAIN_POLICY_STATUS
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(CERT_CHAIN_POLICY_STATUS))
                };
                if (!CertVerifyCertificateChainPolicy(
                    (IntPtr)kCertChainPolicyBase, context, ref policyParameters, ref policyStatus))
                {
                    throw new CryptographicException(Marshal.GetHRForLastWin32Error());
                }
                isValid = policyStatus.dwError == 0;

                // duplicates the context
                return new X509Chain(context) { ChainPolicy = policy };
            }
            finally
            {
                if (context != IntPtr.Zero)
                {
                    CertFreeCertificateChain(context);
                }
                if (store != IntPtr.Zero)
                {
                    CertCloseStore(store, 0);
                }
                if (usagesHandle.IsAllocated)
                {
                    usagesHandle.Free();
                }
                foreach (IntPtr usage in usages)
                {
                    Marshal.FreeHGlobal(usage);
                }
            }
        }

        /// <summary>
        /// Returns the encoded certificate, which is read through its safe handle.
        /// </summary>
        /// <exception cref="ArgumentException">The certificate is disposed.</exception>
        private static byte[] GetEncoded(X509Certificate2 certificate, string parameterName)
        {
            try
            {
                return certificate.RawData;
            }
            // RawData of .NET Framework dereferences a cached array that Dispose clears, so a
            // certificate that is disposed meanwhile can also end in a NullReferenceException.
            catch (Exception ex) when (ex is CryptographicException or ObjectDisposedException
                or NullReferenceException)
            {
                throw new ArgumentException("A certificate context is invalid.", parameterName, ex);
            }
        }

        private const int kCertStoreProvMemory = 2;
        private const int kCertChainPolicyBase = 1;
        private const uint kX509AsnEncoding = 0x00000001;
        private const uint kPkcs7AsnEncoding = 0x00010000;
        private const uint kCertStoreEnumArchived = 0x00000200;
        private const uint kCertStoreCreateNew = 0x00002000;
        private const uint kCertStoreAddAlways = 4;
        private const uint kCacheOnlyUrlRetrieval = 0x00000004;
        private const uint kDisableAuthRootAutoUpdate = 0x00000100;
        private const uint kDisableAia = 0x00002000;

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_ENHKEY_USAGE
        {
            public uint cUsageIdentifier;
            public IntPtr rgpszUsageIdentifier;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_USAGE_MATCH
        {
            public uint dwType;
            public CERT_ENHKEY_USAGE Usage;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_PARA
        {
            public uint cbSize;
            public CERT_USAGE_MATCH RequestedUsage;
            public CERT_USAGE_MATCH RequestedIssuancePolicy;
            public uint dwUrlRetrievalTimeout;
            public int fCheckRevocationFreshnessTime;
            public uint dwRevocationFreshnessTime;
            public IntPtr pftCacheResync;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_POLICY_PARA
        {
            public uint cbSize;
            public uint dwFlags;
            public IntPtr pvExtraPolicyPara;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CERT_CHAIN_POLICY_STATUS
        {
            public uint cbSize;
            public uint dwError;
            public int lChainIndex;
            public int lElementIndex;
            public IntPtr pvExtraPolicyStatus;
        }

        [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CertOpenStore(
            IntPtr lpszStoreProvider,
            uint dwEncodingType,
            IntPtr hCryptProv,
            uint dwFlags,
            IntPtr pvPara);

        [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertAddEncodedCertificateToStore(
            IntPtr hCertStore,
            uint dwCertEncodingType,
            byte[] pbCertEncoded,
            uint cbCertEncoded,
            uint dwAddDisposition,
            IntPtr ppCertContext);

        [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertGetCertificateChain(
            IntPtr hChainEngine,
            IntPtr pCertContext,
            ref long pTime,
            IntPtr hAdditionalStore,
            ref CERT_CHAIN_PARA pChainPara,
            uint dwFlags,
            IntPtr pvReserved,
            out IntPtr ppChainContext);

        [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertVerifyCertificateChainPolicy(
            IntPtr pszPolicyOID,
            IntPtr pChainContext,
            ref CERT_CHAIN_POLICY_PARA pPolicyPara,
            ref CERT_CHAIN_POLICY_STATUS pPolicyStatus);

        [DllImport("crypt32.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern void CertFreeCertificateChain(IntPtr pChainContext);

        [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CertCloseStore(IntPtr hCertStore, uint dwFlags);
#endif
    }
}
