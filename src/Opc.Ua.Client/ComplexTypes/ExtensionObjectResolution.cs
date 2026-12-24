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
        /// Prevents typed read helpers from treating captured values as missing data.
        /// </summary>
        internal static void RequireTypedValue(Variant value)
        {
            if ((value.TryGetValue(out ExtensionObject scalar) && scalar.CapturePolicy != null) ||
                (value.TryGetValue(out ArrayOf<ExtensionObject> items) &&
                items.Contains(static item => item.CapturePolicy != null)))
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "Read the ExtensionObject and call ResolveAsync to request a typed value in Explicit mode.");
            }
        }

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
            if (body.CapturePolicy is not ComplexValueOrigin origin)
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "The encoded value was not received with a bound complex type policy.");
            }
            return origin.GetOwner().ResolveAsync(body, ct);
        }
    }
}
