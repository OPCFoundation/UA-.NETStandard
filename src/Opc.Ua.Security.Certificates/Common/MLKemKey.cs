// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Security.Cryptography;
#if NETFRAMEWORK
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
#endif

namespace Opc.Ua.Security.Certificates
{
    /// <summary>
    /// The ML-KEM parameter sets defined by FIPS 203.
    /// </summary>
    internal enum MLKemParameterSet
    {
        /// <summary>
        /// ML-KEM-768 (NIST category 3).
        /// </summary>
        MLKem768,

        /// <summary>
        /// ML-KEM-1024 (NIST category 5).
        /// </summary>
        MLKem1024
    }

    /// <summary>
    /// A ML-KEM (FIPS 203) key used for the ephemeral key encapsulation of the
    /// post-quantum security policies.
    /// </summary>
    /// <remarks>
    /// The platform implementation is used on .NET 10 and later; .NET
    /// Framework uses the managed BouncyCastle implementation. Both perform
    /// the encapsulation key check (FIPS 203 7.2) when an encapsulation key is
    /// imported and the ciphertext type check (FIPS 203 7.3) when a ciphertext
    /// is decapsulated, and report a failure as a
    /// <see cref="CryptographicException"/>.
    /// </remarks>
    internal sealed class MLKemKey : IDisposable
    {
        /// <summary>
        /// The length in bytes of the shared secret of every parameter set.
        /// </summary>
        public const int SharedSecretLength = 32;

        /// <summary>
        /// Whether ML-KEM is available on this platform.
        /// </summary>
        public static bool IsSupported
        {
            get
            {
#if NETFRAMEWORK
                return true;
#else
                return MLKem.IsSupported;
#endif
            }
        }

        /// <summary>
        /// The length in bytes of an encoded encapsulation key.
        /// </summary>
        public static int GetEncapsulationKeyLength(MLKemParameterSet parameterSet)
        {
            return parameterSet switch
            {
                MLKemParameterSet.MLKem768 => 1184,
                MLKemParameterSet.MLKem1024 => 1568,
                _ => throw new ArgumentOutOfRangeException(nameof(parameterSet))
            };
        }

        /// <summary>
        /// The length in bytes of a ciphertext.
        /// </summary>
        public static int GetCiphertextLength(MLKemParameterSet parameterSet)
        {
            return parameterSet switch
            {
                MLKemParameterSet.MLKem768 => 1088,
                MLKemParameterSet.MLKem1024 => 1568,
                _ => throw new ArgumentOutOfRangeException(nameof(parameterSet))
            };
        }

        /// <summary>
        /// Generates a new key pair (ML-KEM.KeyGen).
        /// </summary>
        public static MLKemKey Generate(MLKemParameterSet parameterSet)
        {
#if NETFRAMEWORK
            MLKemParameters parameters = GetParameters(parameterSet);
            var generator = new MLKemKeyPairGenerator();
            generator.Init(new MLKemKeyGenerationParameters(new SecureRandom(), parameters));
            AsymmetricCipherKeyPair pair = generator.GenerateKeyPair();
            return new MLKemKey(
                parameterSet,
                (MLKemPublicKeyParameters)pair.Public,
                (MLKemPrivateKeyParameters)pair.Private);
#else
            return new MLKemKey(parameterSet, MLKem.GenerateKey(GetAlgorithm(parameterSet)));
#endif
        }

        /// <summary>
        /// Imports the encapsulation key of a peer and performs the
        /// encapsulation key check.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="encapsulationKey"/> is <c>null</c>.</exception>
        /// <exception cref="CryptographicException">The key has the wrong length or fails the check.</exception>
        public static MLKemKey ImportEncapsulationKey(
            MLKemParameterSet parameterSet,
            byte[] encapsulationKey)
        {
            if (encapsulationKey == null)
            {
                throw new ArgumentNullException(nameof(encapsulationKey));
            }

            if (encapsulationKey.Length != GetEncapsulationKeyLength(parameterSet))
            {
                throw new CryptographicException("The ML-KEM encapsulation key has an invalid length.");
            }

#if NETFRAMEWORK
            try
            {
                var publicKey = MLKemPublicKeyParameters.FromEncoding(
                    GetParameters(parameterSet),
                    encapsulationKey);
                return new MLKemKey(parameterSet, publicKey, null);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                throw new CryptographicException("The ML-KEM encapsulation key is not valid.", e);
            }
#else
            return new MLKemKey(
                parameterSet,
                MLKem.ImportEncapsulationKey(GetAlgorithm(parameterSet), encapsulationKey));
#endif
        }

        /// <summary>
        /// The parameter set of the key.
        /// </summary>
        public MLKemParameterSet ParameterSet { get; }

        /// <summary>
        /// Returns the encoded encapsulation key (<c>ek</c>).
        /// </summary>
        public byte[] ExportEncapsulationKey()
        {
#if NETFRAMEWORK
            return m_publicKey.GetEncoded();
#else
            return m_key.ExportEncapsulationKey();
#endif
        }

        /// <summary>
        /// Creates a shared secret and the ciphertext that carries it to the
        /// owner of the key (ML-KEM.Encaps).
        /// </summary>
        public void Encapsulate(out byte[] ciphertext, out byte[] sharedSecret)
        {
#if NETFRAMEWORK
            try
            {
                var encapsulator = new MLKemEncapsulator(GetParameters(ParameterSet));
                encapsulator.Init(new ParametersWithRandom(m_publicKey, new SecureRandom()));
                ciphertext = new byte[encapsulator.EncapsulationLength];
                sharedSecret = new byte[encapsulator.SecretLength];
                encapsulator.Encapsulate(
                    ciphertext, 0, ciphertext.Length,
                    sharedSecret, 0, sharedSecret.Length);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                throw new CryptographicException("The ML-KEM encapsulation failed.", e);
            }
#else
            m_key.Encapsulate(out ciphertext, out sharedSecret);
#endif
        }

        /// <summary>
        /// Recovers the shared secret from a ciphertext (ML-KEM.Decaps).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="ciphertext"/> is <c>null</c>.</exception>
        /// <exception cref="CryptographicException">
        /// The ciphertext has the wrong length or the key has no decapsulation key.
        /// </exception>
        public byte[] Decapsulate(byte[] ciphertext)
        {
            if (ciphertext == null)
            {
                throw new ArgumentNullException(nameof(ciphertext));
            }

            if (ciphertext.Length != GetCiphertextLength(ParameterSet))
            {
                throw new CryptographicException("The ML-KEM ciphertext has an invalid length.");
            }

#if NETFRAMEWORK
            if (m_privateKey == null)
            {
                throw new CryptographicException("The ML-KEM key has no decapsulation key.");
            }

            try
            {
                var decapsulator = new MLKemDecapsulator(GetParameters(ParameterSet));
                decapsulator.Init(m_privateKey);
                byte[] sharedSecret = new byte[decapsulator.SecretLength];
                decapsulator.Decapsulate(
                    ciphertext, 0, ciphertext.Length,
                    sharedSecret, 0, sharedSecret.Length);
                return sharedSecret;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                throw new CryptographicException("The ML-KEM decapsulation failed.", e);
            }
#else
            return m_key.Decapsulate(ciphertext);
#endif
        }

        /// <inheritdoc/>
        public void Dispose()
        {
#if !NETFRAMEWORK
            m_key.Dispose();
#endif
        }

#if NETFRAMEWORK
        private MLKemKey(
            MLKemParameterSet parameterSet,
            MLKemPublicKeyParameters publicKey,
            MLKemPrivateKeyParameters? privateKey)
        {
            ParameterSet = parameterSet;
            m_publicKey = publicKey;
            m_privateKey = privateKey;
        }

        private static MLKemParameters GetParameters(MLKemParameterSet parameterSet)
        {
            return parameterSet switch
            {
                MLKemParameterSet.MLKem768 => MLKemParameters.ml_kem_768,
                MLKemParameterSet.MLKem1024 => MLKemParameters.ml_kem_1024,
                _ => throw new ArgumentOutOfRangeException(nameof(parameterSet))
            };
        }

        private readonly MLKemPublicKeyParameters m_publicKey;
        private readonly MLKemPrivateKeyParameters? m_privateKey;
#else
        private MLKemKey(MLKemParameterSet parameterSet, MLKem key)
        {
            ParameterSet = parameterSet;
            m_key = key;
        }

        private static MLKemAlgorithm GetAlgorithm(MLKemParameterSet parameterSet)
        {
            return parameterSet switch
            {
                MLKemParameterSet.MLKem768 => MLKemAlgorithm.MLKem768,
                MLKemParameterSet.MLKem1024 => MLKemAlgorithm.MLKem1024,
                _ => throw new ArgumentOutOfRangeException(nameof(parameterSet))
            };
        }

        private readonly MLKem m_key;
#endif
    }
}
