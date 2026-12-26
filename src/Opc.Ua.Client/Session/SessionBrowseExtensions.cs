// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Opc.Ua.Client
{
    /// <summary>
    /// Streams browse pages without retaining the complete result or leaking abandoned continuation points.
    /// </summary>
    public static class SessionBrowseExtensions
    {
        /// <summary>
        /// Enumerates references in server order and releases the current continuation point on every early exit.
        /// Empty continuation pages are followed, but a server that repeatedly makes no progress is rejected.
        /// </summary>
        /// <exception cref="ArgumentNullException">The session is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The requested page size is outside 1..1000.</exception>
        /// <exception cref="ServiceResultException">Browsing fails or repeatedly makes no progress.</exception>
        public static IAsyncEnumerable<ReferenceDescription> EnumerateReferencesAsync(
            this ISessionClient session,
            NodeId nodeId,
            NodeId referenceTypeId,
            BrowseDirection direction = BrowseDirection.Forward,
            bool includeSubtypes = true,
            uint nodeClassMask = 0,
            uint pageSize = 100,
            CancellationToken ct = default)
        {
            if (session is null)
            {
                throw new ArgumentNullException(nameof(session));
            }
            if (pageSize is 0 or > 1000)
            {
                throw new ArgumentOutOfRangeException(nameof(pageSize));
            }
            return EnumerateCoreAsync(session, nodeId, referenceTypeId, direction, includeSubtypes,
                nodeClassMask, pageSize, ct);
        }

        /// <summary>
        /// Takes ownership of a point until BrowseNext succeeds. After a received response the
        /// delivery adapter already owns any revised point, even if the server reused the token.
        /// </summary>
        internal static async ValueTask<(ResponseHeader, ByteString, ArrayOf<ReferenceDescription>)>
            AdvanceBrowseAsync(this ISessionClient session, ByteString point, ILogger logger, CancellationToken ct)
        {
            try
            {
                return await session.BrowseNextAsync(null, false, point, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not ComplexTypeDeliveryException { AnsweredBrowsePoints: > 0 })
            {
                await session.ReleaseContinuationPointAsync(point, logger).ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>
        /// Enumerates an existing first page and owns its continuation points until enumeration stops.
        /// </summary>
        /// <exception cref="ServiceResultException"></exception>
        internal static async IAsyncEnumerable<ReferenceDescription> EnumerateReferencesAsync(
            this ISessionClient session,
            ArrayOf<ReferenceDescription> references,
            ByteString continuation,
            [EnumeratorCancellation] CancellationToken ct)
        {
            ILogger logger = session.MessageContext.Telemetry.CreateLogger(nameof(SessionBrowseExtensions));
            int emptyPages = 0;
            try
            {
                while (true)
                {
                    for (int index = 0; index < references.Count; index++)
                    {
                        ct.ThrowIfCancellationRequested();
                        yield return references[index];
                    }
                    if (continuation.IsEmpty)
                    {
                        yield break;
                    }
                    emptyPages = references.IsEmpty ? emptyPages + 1 : 0;
                    if (emptyPages >= 16)
                    {
                        throw new ServiceResultException(StatusCodes.BadNoData,
                            "The server repeatedly returned empty browse pages with a continuation point.");
                    }
                    ct.ThrowIfCancellationRequested();
                    ByteString current = continuation;
                    continuation = default;
                    (_, continuation, references) = await session.AdvanceBrowseAsync(current, logger, ct)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                await session.ReleaseContinuationPointAsync(continuation, logger).ConfigureAwait(false);
            }
        }

        private static async IAsyncEnumerable<ReferenceDescription> EnumerateCoreAsync(
            ISessionClient session,
            NodeId nodeId,
            NodeId referenceTypeId,
            BrowseDirection direction,
            bool includeSubtypes,
            uint nodeClassMask,
            uint pageSize,
            [EnumeratorCancellation] CancellationToken ct)
        {
            (_, ByteString continuation, ArrayOf<ReferenceDescription> references) = await session.BrowseAsync(
                null, null, nodeId, pageSize, direction, referenceTypeId, includeSubtypes, nodeClassMask, ct)
                .ConfigureAwait(false);
            await foreach (ReferenceDescription reference in session
                .EnumerateReferencesAsync(references, continuation, ct).ConfigureAwait(false))
            {
                yield return reference;
            }
        }
    }
}
