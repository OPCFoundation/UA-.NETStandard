// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System.Threading;
using System.Threading.Tasks;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Resolves retained application values using the generation in which they were received.
    /// </summary>
    public static class ExtensionObjectResolution
    {
        /// <summary>
        /// Returns a typed copy, leaving the original envelope unchanged. Already decoded and
        /// bodyless values pass through. No service operation is repeated to retrieve the value.
        /// </summary>
        /// <exception cref="ServiceResultException">
        /// The body has no origin, its session has retired or its type or data cannot be decoded.
        /// </exception>
        public static ValueTask<ExtensionObject> ResolveAsync(
            this ExtensionObject body,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (body.Encoding is ExtensionObjectEncoding.None or ExtensionObjectEncoding.EncodeableObject)
            {
                return new ValueTask<ExtensionObject>(body);
            }
            if (body.RetentionPolicy is not ComplexValueOrigin origin)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "The encoded value was not received with a bound complex type policy.");
            }
            return origin.GetOwner().ResolveAsync(body, ct);
        }
    }
}
