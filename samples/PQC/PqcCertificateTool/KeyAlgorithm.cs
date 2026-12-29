// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Opc.Ua.Security.Certificates;

namespace Pqc.Samples
{
    /// <summary>
    /// A key algorithm the tool can create certificates and CRLs for.
    /// </summary>
    internal sealed class KeyAlgorithm
    {
        private KeyAlgorithm(
            string name,
            Func<ICertificateBuilderParameter, Certificate> createCertificate,
            Func<CrlBuilder, Certificate, IX509CRL> createCrl)
        {
            Name = name;
            m_createCertificate = createCertificate;
            m_createCrl = createCrl;
        }

        /// <summary>
        /// The algorithms the tool supports. Add a line for a new algorithm.
        /// </summary>
        public static IReadOnlyList<KeyAlgorithm> All { get; } =
        [
            new KeyAlgorithm(
                "nistP256",
                builder => builder.SetECCurve(ECCurve.NamedCurves.nistP256).CreateForECDsa(),
                (builder, issuer) => builder.CreateForECDsa(issuer)),
            new KeyAlgorithm(
                "brainpoolP256r1",
                builder => builder.SetECCurve(ECCurve.NamedCurves.brainpoolP256r1).CreateForECDsa(),
                (builder, issuer) => builder.CreateForECDsa(issuer)),
            new KeyAlgorithm(
                "brainpoolP384r1",
                builder => builder.SetECCurve(ECCurve.NamedCurves.brainpoolP384r1).CreateForECDsa(),
                (builder, issuer) => builder.CreateForECDsa(issuer)),
            new KeyAlgorithm(
                "nistP384",
                builder => builder.SetECCurve(ECCurve.NamedCurves.nistP384).CreateForECDsa(),
                (builder, issuer) => builder.CreateForECDsa(issuer)),
            new KeyAlgorithm(
                "MLDsa65",
                builder => builder.SetMLDsaParameterSet(MLDsaParameterSet.MLDsa65).CreateForMLDsa(),
                (builder, issuer) => builder.CreateForMLDsa(issuer))
        ];

        /// <summary>
        /// The name of the algorithm as used on the command line and in the certificate subjects.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Returns the algorithm with the name, or null if the tool does not support it.
        /// </summary>
        public static KeyAlgorithm? Find(string name)
        {
            foreach (KeyAlgorithm algorithm in All)
            {
                if (string.Equals(algorithm.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return algorithm;
                }
            }
            return null;
        }

        /// <summary>
        /// Creates a new key pair and the certificate for it. The certificate is
        /// signed by the issuer, or self-signed without one.
        /// </summary>
        /// <param name="builder">The builder with the subject, lifetime and extensions.</param>
        /// <param name="issuer">The issuer certificate with its private key, or null.</param>
        public Certificate CreateCertificate(ICertificateBuilder builder, Certificate? issuer)
        {
            return m_createCertificate(issuer != null ? builder.SetIssuer(issuer) : builder);
        }

        /// <summary>
        /// Signs a CRL with the private key of the issuer.
        /// </summary>
        public X509CRL CreateCrl(CrlBuilder builder, Certificate issuer)
        {
            return new X509CRL(m_createCrl(builder, issuer));
        }

        private readonly Func<ICertificateBuilderParameter, Certificate> m_createCertificate;
        private readonly Func<CrlBuilder, Certificate, IX509CRL> m_createCrl;
    }
}
