// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics.CodeAnalysis;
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
        /// Reads a registered protocol structure carried in a Variant without starting discovery or
        /// changing how the original envelope is exposed to an Explicit caller.
        /// </summary>
        /// <typeparam name="T">The protocol structure expected by the control operation.</typeparam>
        internal static bool TryGetControlValue<T>(this ExtensionObject body, [NotNullWhen(true)] out T? value)
            where T : class, IEncodeable
        {
            if (body.CapturePolicy is not ComplexValueOrigin origin)
            {
                return body.TryGetValue(out value);
            }
            ComplexTypeCoordinator owner = origin.GetOwner();
            IServiceMessageContext context = body.Encoding == ExtensionObjectEncoding.Json
                ? origin.Create(owner.Source) : owner.Source;
            if (!body.TryDecodeRetained(context, out IEncodeable? decoded) || decoded is not T typed)
            {
                throw new ServiceResultException(StatusCodes.BadDecodingError,
                    $"Expected a registered {typeof(T).Name} control value.");
            }
            value = typed;
            return true;
        }

        /// <summary>
        /// Prevents typed read helpers from treating captured values as missing data.
        /// </summary>
        public static void RequireTypedValue(Variant value)
        {
            if ((value.TryGetValue(out ExtensionObject scalar) && scalar.CapturePolicy != null) ||
                (value.TryGetValue(out ArrayOf<ExtensionObject> items) && ContainsCaptured(items.Span)) ||
                (value.TryGetValue(out MatrixOf<ExtensionObject> matrix) && ContainsCaptured(matrix.Span)))
            {
                throw new ServiceResultException(StatusCodes.BadNotSupported,
                    "Read the ExtensionObject and call ResolveAsync to request a typed value in Explicit mode.");
            }

            static bool ContainsCaptured(ReadOnlySpan<ExtensionObject> bodies)
            {
                foreach (ExtensionObject body in bodies)
                {
                    if (body.CapturePolicy != null)
                    {
                        return true;
                    }
                }
                return false;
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
