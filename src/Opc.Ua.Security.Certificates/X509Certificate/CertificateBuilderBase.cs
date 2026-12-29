// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Opc.Ua.Security.Certificates
{
    /// <summary>
    /// Builds a Certificate.
    /// </summary>
    public abstract class CertificateBuilderBase :
        IX509Certificate,
        ICertificateBuilder,
        ICertificateBuilderIssuer,
        ICertificateBuilderCreateForRSAAny,
        ICertificateBuilderCreateForECDsa,
        ICertificateBuilderCreateForECDsaAny,
        ICertificateBuilderCreateForMLDsaAny
    {
        /// <summary>
        /// Initialize a Certificate builder.
        /// </summary>
        protected CertificateBuilderBase(X500DistinguishedName subjectName)
        {
            IssuerName = SubjectName = subjectName;
            Initialize();
        }

        /// <summary>
        /// Initialize a Certificate builder.
        /// </summary>
        protected CertificateBuilderBase(string subjectName)
        {
            IssuerName = SubjectName = new X500DistinguishedName(subjectName);
            Initialize();
        }

        /// <summary>
        /// Default constructor.
        /// </summary>
        protected virtual void Initialize()
        {
            NotBefore = DateTime.UtcNow.AddDays(-1).Date;
            NotAfter = NotBefore.AddMonths(X509Defaults.LifeTime);
            HashAlgorithmName = X509Defaults.HashAlgorithmName;
            m_serialNumberLength = X509Defaults.SerialNumberLengthMin;
            m_extensions = [];
        }

        /// <inheritdoc/>
        public X500DistinguishedName SubjectName { get; }

        /// <inheritdoc/>
        public X500DistinguishedName IssuerName { get; private set; }

        /// <inheritdoc/>
        public DateTime NotBefore { get; private set; }

        /// <inheritdoc/>
        public DateTime NotAfter { get; private set; }

        /// <inheritdoc/>
        public string SerialNumber => m_serialNumber.ToHexString(true);

        /// <inheritdoc/>
        public byte[] GetSerialNumber()
        {
            return m_serialNumber ?? [];
        }

        /// <inheritdoc/>
        public HashAlgorithmName HashAlgorithmName { get; private set; }

        /// <inheritdoc/>
        public X509ExtensionCollection Extensions => m_extensions;

        /// <inheritdoc/>
        public abstract Certificate CreateForRSA();

        /// <inheritdoc/>
        public abstract Certificate CreateForRSA(X509SignatureGenerator generator);

        /// <inheritdoc/>
        public abstract Certificate CreateForECDsa();

        /// <inheritdoc/>
        public abstract Certificate CreateForECDsa(X509SignatureGenerator generator);

        /// <inheritdoc/>
        /// <remarks>
        /// The base implementation does not support ML-DSA.
        /// </remarks>
        public virtual Certificate CreateForMLDsa()
        {
            throw new NotSupportedException("The certificate builder does not support ML-DSA.");
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The base implementation does not support ML-DSA.
        /// </remarks>
        public virtual Certificate CreateForMLDsa(X509SignatureGenerator generator)
        {
            throw new NotSupportedException("The certificate builder does not support ML-DSA.");
        }

        /// <inheritdoc/>
        public ICertificateBuilder SetSerialNumberLength(int length)
        {
            if (length > X509Defaults.SerialNumberLengthMax || length == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(length),
                    "SerialNumber length out of Range");
            }
            m_serialNumberLength = length;
            m_presetSerial = false;
            return this;
        }

        /// <inheritdoc/>
        public ICertificateBuilder SetSerialNumber(byte[] serialNumber)
        {
            if (serialNumber.Length > X509Defaults.SerialNumberLengthMax ||
                serialNumber.Length == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(serialNumber),
                    "SerialNumber array exceeds supported length.");
            }
            m_serialNumberLength = serialNumber.Length;
            m_serialNumber = new byte[serialNumber.Length];
            Array.Copy(serialNumber, m_serialNumber, serialNumber.Length);
            m_serialNumber[m_serialNumberLength - 1] &= 0x7f;
            m_presetSerial = true;
            return this;
        }

        /// <inheritdoc/>
        public ICertificateBuilder CreateSerialNumber()
        {
            NewSerialNumber();
            m_presetSerial = true;
            return this;
        }

        /// <inheritdoc/>
        public ICertificateBuilder SetNotBefore(DateTime notBefore)
        {
            NotBefore = notBefore;
            return this;
        }

        /// <inheritdoc/>
        public ICertificateBuilder SetNotAfter(DateTime notAfter)
        {
            NotAfter = notAfter;
            return this;
        }

        /// <inheritdoc/>
        public ICertificateBuilder SetLifeTime(TimeSpan lifeTime)
        {
            NotAfter = NotBefore.Add(lifeTime);
            return this;
        }

        /// <inheritdoc/>
        public ICertificateBuilder SetLifeTime(ushort months)
        {
            NotAfter = NotBefore.AddMonths(months == 0 ? X509Defaults.LifeTime : months);
            return this;
        }

        /// <inheritdoc/>
        public ICertificateBuilder SetHashAlgorithm(HashAlgorithmName hashAlgorithmName)
        {
            HashAlgorithmName = hashAlgorithmName;
            return this;
        }

        /// <inheritdoc/>
        public ICertificateBuilder SetCAConstraint(int pathLengthConstraint = -1)
        {
            m_isCA = true;
            m_pathLengthConstraint = pathLengthConstraint;
            m_serialNumberLength = X509Defaults.SerialNumberLengthMax;
            return this;
        }

        /// <inheritdoc/>
        public virtual ICertificateBuilderCreateForRSAAny SetRSAKeySize(ushort keySize)
        {
            if (keySize == 0)
            {
                keySize = X509Defaults.RSAKeySize;
            }

            if (keySize % 1024 != 0 ||
                keySize < X509Defaults.RSAKeySizeMin ||
                keySize > X509Defaults.RSAKeySizeMax)
            {
                throw new ArgumentException(
                    "KeySize must be a multiple of 1024 or is not in the allowed range.",
                    nameof(keySize));
            }

            m_keySize = keySize;
            return this;
        }

        /// <inheritdoc/>
        public virtual ICertificateBuilder AddExtension(X509Extension extension)
        {
            if (extension == null)
            {
                throw new ArgumentNullException(nameof(extension));
            }

            m_extensions.Add(extension);
            return this;
        }

        /// <inheritdoc/>
        public virtual ICertificateBuilderCreateForECDsaAny SetECCurve(ECCurve curve)
        {
            m_curve = curve;

            // HashAlgorithmName.SHA256 is the default value
            if (HashAlgorithmName == X509Defaults.HashAlgorithmName)
            {
                SetHashAlgorithmSize(curve);
            }
            return this;
        }

        /// <inheritdoc/>
        public abstract ICertificateBuilderCreateForECDsaAny SetECDsaPublicKey(byte[] publicKey);

        /// <inheritdoc/>
        public virtual ICertificateBuilderCreateForECDsaAny SetECDsaPublicKey(ECDsa publicKey)
        {
            m_ecdsaPublicKey = publicKey ?? throw new ArgumentNullException(nameof(publicKey));
            return this;
        }

        /// <inheritdoc/>
        public virtual ICertificateBuilderCreateForMLDsaAny SetMLDsaParameterSet(MLDsaParameterSet parameterSet)
        {
            // validates the parameter set.
            _ = MLDsaUtils.GetOid(parameterSet);
            m_mldsaParameterSet = parameterSet;
            return this;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// The base implementation does not support ML-DSA.
        /// </remarks>
        public virtual ICertificateBuilderCreateForMLDsaAny SetMLDsaPublicKey(byte[] publicKey)
        {
            throw new NotSupportedException("The certificate builder does not support ML-DSA.");
        }

        /// <inheritdoc/>
        public abstract ICertificateBuilderCreateForRSAAny SetRSAPublicKey(byte[] publicKey);

        /// <inheritdoc/>
        public virtual ICertificateBuilderCreateForRSAAny SetRSAPublicKey(RSA publicKey)
        {
            m_rsaPublicKey = publicKey ?? throw new ArgumentNullException(nameof(publicKey));
            return this;
        }

        /// <inheritdoc/>
        public virtual ICertificateBuilderIssuer SetIssuer(Certificate issuerCertificate)
        {
            IssuerCAKeyCert = issuerCertificate ??
                throw new ArgumentNullException(nameof(issuerCertificate));
            IssuerName = issuerCertificate.SubjectName;
            return this;
        }

        /// <summary>
        /// Set the hash algorithm depending on the curve size
        /// </summary>
        private void SetHashAlgorithmSize(ECCurve curve)
        {
            if (curve.Oid?.FriendlyName != null &&
                (curve.Oid.FriendlyName
                    .Equals(ECCurve.NamedCurves.nistP384.Oid.FriendlyName, StringComparison.Ordinal) ||
                    curve.Oid.FriendlyName
                        .Equals(ECCurve.NamedCurves.brainpoolP384r1.Oid.FriendlyName, StringComparison.Ordinal) ||
                    // special case for linux where friendly name could be ECDSA_P384 instead of nistP384
                    (curve.Oid.Value != null &&
                        curve.Oid.Value.Equals(ECCurve.NamedCurves.nistP384.Oid.Value, StringComparison.Ordinal))))
            {
                SetHashAlgorithm(HashAlgorithmName.SHA384);
            }
            if (curve.Oid?.FriendlyName != null &&
                (curve.Oid.FriendlyName
                    .Equals(ECCurve.NamedCurves.nistP521.Oid.FriendlyName, StringComparison.Ordinal) ||
                    curve.Oid.FriendlyName
                        .Equals(ECCurve.NamedCurves.brainpoolP512r1.Oid.FriendlyName, StringComparison.Ordinal)))
            {
                SetHashAlgorithm(HashAlgorithmName.SHA512);
            }
        }

        /// <summary>
        /// The issuer CA certificate.
        /// </summary>
        protected Certificate? IssuerCAKeyCert { get; private set; }

        /// <summary>
        /// Validate and adjust settings to avoid creation of invalid certificates.
        /// </summary>
        protected void ValidateSettings()
        {
            // lifetime must be in range of issuer
            if (IssuerCAKeyCert != null)
            {
                if (NotAfter.ToUniversalTime() > IssuerCAKeyCert.NotAfter.ToUniversalTime())
                {
                    NotAfter = IssuerCAKeyCert.NotAfter.ToUniversalTime();
                }
                if (NotBefore.ToUniversalTime() < IssuerCAKeyCert.NotBefore.ToUniversalTime())
                {
                    NotBefore = IssuerCAKeyCert.NotBefore.ToUniversalTime();
                }
            }
        }

        /// <summary>
        /// Create a new cryptographic random serial number.
        /// </summary>
        protected virtual void NewSerialNumber()
        {
            // new serial number
            using (var rnd = RandomNumberGenerator.Create())
            {
                m_serialNumber = new byte[m_serialNumberLength];
                rnd.GetBytes(m_serialNumber);
            }
            // A compliant certificate uses a positive serial number.
            m_serialNumber[m_serialNumberLength - 1] &= 0x7F;
        }

        /// <summary>
        /// If the certificate is a CA.
        /// </summary>
        private protected bool m_isCA;

        /// <summary>
        /// The path length constraint to sue for a CA.
        /// </summary>
        private protected int m_pathLengthConstraint;

        /// <summary>
        /// The serial number length in octets.
        /// </summary>
        private protected int m_serialNumberLength;

        /// <summary>
        /// If the serial number is preset by the user.
        /// </summary>
        private protected bool m_presetSerial;

        /// <summary>
        /// The serial number as a little endian byte array.
        /// </summary>
        private protected byte[]? m_serialNumber;

        /// <summary>
        /// The collection of X509Extension to add to the certificate.
        /// </summary>
        private protected X509ExtensionCollection m_extensions = null!;

        /// <summary>
        /// The RSA public to use when if a certificate is signed.
        /// </summary>
        private protected RSA? m_rsaPublicKey;

        /// <summary>
        /// The size of a RSA key pair to create.
        /// </summary>
        private protected int m_keySize;

        /// <summary>
        /// The ECDsa public to use when if a certificate is signed.
        /// </summary>
        private protected ECDsa? m_ecdsaPublicKey;

        /// <summary>
        /// The ECCurve to use.
        /// </summary>
        private protected ECCurve? m_curve;

        /// <summary>
        /// The ML-DSA parameter set of the key pair to create.
        /// </summary>
        private protected MLDsaParameterSet? m_mldsaParameterSet;

        /// <summary>
        /// The ML-DSA public key, as encoded SubjectPublicKeyInfo, to use if a certificate is signed.
        /// </summary>
        private protected byte[]? m_mldsaPublicKey;
    }
}
