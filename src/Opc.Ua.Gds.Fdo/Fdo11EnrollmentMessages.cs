// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Formats.Cbor;
using global::Fdo.ServiceInfo;

namespace Opc.Ua.Gds.Fdo
{
    /// <summary>
    /// Values of the paired OPC UA enrollment module for FDO 1.1.
    /// </summary>
    internal static class Fdo11EnrollmentMessages
    {
        /// <summary>The module name; distinct from the version-200 fdo.csr module.</summary>
        internal const string Module = "opcua.dca";

        /// <summary>The maximum DER payload, sized to fit one preview ServiceInfo value.</summary>
        internal const int MaxDerSize = 1200;

        /// <summary>
        /// Makes a flag message with a canonical CBOR true value.
        /// </summary>
        internal static Fdo11ServiceInfoValue Flag(string name)
        {
            return new(name, new byte[] { 0xf5 });
        }

        /// <summary>
        /// Checks a canonical flag or activation value.
        /// </summary>
        internal static bool IsFlag(Fdo11ServiceInfoValue value)
        {
            return value.EncodedValue.Span is [0xf5];
        }

        /// <summary>
        /// Encodes one bounded DER payload as a CBOR byte string.
        /// </summary>
        internal static Fdo11ServiceInfoValue EncodeDer(string name, ByteString value)
        {
            if (value.IsEmpty || value.Length > MaxDerSize)
            {
                throw new ServiceResultException(StatusCodes.BadEncodingLimitsExceeded,
                    "The DCA CSR or certificate exceeds the FDO 1.1 module limit.");
            }
            var writer = new CborWriter(CborConformanceMode.Canonical);
            writer.WriteByteString(value.Span);
            return new Fdo11ServiceInfoValue(name, writer.Encode());
        }

        /// <summary>
        /// Copies one bounded DER payload out of the library's transient input.
        /// </summary>
        internal static ByteString ReadDer(Fdo11ServiceInfoValue value)
        {
            if (value.EncodedValue.Length <= MaxDerSize + 3)
            {
                var reader = new CborReader(value.EncodedValue, CborConformanceMode.Canonical);
                ReadOnlyMemory<byte> der = reader.ReadDefiniteLengthByteString();
                if (!der.IsEmpty && der.Length <= MaxDerSize && reader.BytesRemaining == 0)
                {
                    return ByteString.From(der.Span);
                }
            }
            throw Unexpected();
        }

        /// <summary>
        /// Reports an invalid module message or transition.
        /// </summary>
        internal static ServiceResultException Unexpected()
        {
            return new(StatusCodes.BadSecurityChecksFailed, "Unexpected FDO 1.1 DCA enrollment message or state.");
        }
    }
}
