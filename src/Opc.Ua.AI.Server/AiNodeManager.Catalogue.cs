// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Opc.Ua;
using Opc.Ua.AI;
using Opc.Ua.AI.Inference;
using Opc.Ua.Wot;
using BrowseNames = Opc.Ua.AI.BrowseNames;

namespace Opc.Ua.AI.Server
{
    public sealed partial class AINodeManager
    {
        /// <summary>
        /// Publishes the configured inference endpoint independently of any catalog import.
        /// </summary>
        private void BuildCatalogue()
        {
            InferenceBackendOptions options = m_definition.Primary.Options;
            m_source = new ModelSourceState(null);
            SystemContext.CreateInstance(
                m_source,
                new QualifiedName("ModelSource", NamespaceIndex),
                new LocalizedText(options.EndpointUri));

            Child<PropertyState<string>>(m_source, BrowseNames.SourceId).Value =
                m_options.SourceId;
            Child<PropertyState<string>>(m_source, BrowseNames.EndpointUri).Value =
                options.EndpointUri;
            Child<PropertyState<ApiDialectEnum>>(m_source, BrowseNames.ApiDialect).Value =
                ApiDialectEnum.RestChatCompletions;
            Child<PropertyState<AuthenticationKindEnum>>(
                m_source, BrowseNames.AuthenticationKind).Value =
                ToAuthenticationKind(options.Authentication);
            Child<PropertyState<ReachabilityEnum>>(m_source, BrowseNames.Reachability).Value =
                ReachabilityEnum.Unknown;

            // The reference, never the secret. A client is entitled to know which
            // credential a Server uses so it can tell whether the right one is
            // configured; it is not entitled to the credential, and an address space
            // that carried one would hand it to everyone who could browse.
            if (!string.IsNullOrEmpty(options.CredentialReference))
            {
                Child<PropertyState<string>>(m_source, BrowseNames.CredentialReference).Value =
                    options.CredentialReference;
            }

            Child<TestConnectionMethodState>(m_source, BrowseNames.TestConnection).OnCall =
                (context, method, objectId) => TestConnectionAsync(context.CancellationToken);

            Child<ListModelsMethodState>(m_source, BrowseNames.ListModels).OnCall =
                (context, method, objectId, filter, maxResults, continuationPoint) =>
                    ListModelsAsync(filter, maxResults, continuationPoint, context.CancellationToken);

            // A discovery endpoint is not an exact catalog Version and cannot be an ImportedFrom target.
            Child<FolderState>(m_root!, BrowseNames.Sources).AddChild(m_source);
        }

        /// <summary>
        /// Probes the source and records what it found.
        /// </summary>
        private async ValueTask<TestConnectionMethodStateResult> TestConnectionAsync(
            CancellationToken ct)
        {
            BackendProbe probe = await m_definition.Primary.Provider.ProbeAsync(ct).ConfigureAwait(false);

            lock (m_sync)
            {
                if (m_source is not null)
                {
                    Child<PropertyState<ReachabilityEnum>>(m_source, BrowseNames.Reachability)
                        .Value = probe.Reachable
                            ? ReachabilityEnum.Reachable
                            : ReachabilityEnum.Unreachable;

                    if (probe.Reachable)
                    {
                        Child<PropertyState<DateTimeUtc>>(m_source, BrowseNames.LastSuccessAt)
                            .Value = DateTime.UtcNow;
                        Child<PropertyState<uint>>(
                            m_source, BrowseNames.ConsecutiveFailures).Value = 0;
                    }
                    else
                    {
                        PropertyState<uint> failures = Child<PropertyState<uint>>(
                            m_source, BrowseNames.ConsecutiveFailures);
                        failures.Value++;
                    }

                    m_source.ClearChangeMasks(SystemContext, true);
                }
            }

            return new TestConnectionMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Reachable = probe.Reachable,
                Detail = new LocalizedText(probe.Detail ?? string.Empty)
            };
        }

        /// <summary>
        /// Lists what the source offers.
        /// </summary>
        /// <remarks>
        /// Answered from the source itself rather than from what this Server has
        /// already imported. The question is what could be deployed, and answering
        /// it from local state would only ever return what already had been.
        /// </remarks>
        private async ValueTask<ListModelsMethodStateResult> ListModelsAsync(
            string filter,
            uint maxResults,
            ByteString continuationPoint,
            CancellationToken ct)
        {
            int offset = 0;
            if (continuationPoint.Length != 0)
            {
                if (continuationPoint.Length != sizeof(int) + SHA256.HashSizeInBytes ||
                    (offset = BinaryPrimitives.ReadInt32LittleEndian(continuationPoint.Memory.Span)) <= 0)
                {
                    return InvalidPoint();
                }
            }

            // Provider filters may differ in case sensitivity or search additional fields.
            IReadOnlyList<BackendModel> inventory = await m_definition.Primary.Provider
                .ListModelsAsync(null, 0, ct).ConfigureAwait(false);
            filter ??= string.Empty;
            WotCodePointComparer order = WotCodePointComparer.Instance;
            BackendModel[] ordered = [.. inventory.OrderBy(m => m.Publisher, order)
                .ThenBy(m => m.Name, order).ThenBy(m => m.Version, order)];
            BackendModel[] models = filter.Length == 0
                ? ordered
                : [.. ordered.Where(m => m.Name.Contains(filter, StringComparison.Ordinal))];
            if (offset != 0 &&
                (offset >= models.Length ||
                    !CryptographicOperations.FixedTimeEquals(continuationPoint.Memory.Span,
                        CreateCataloguePoint(ordered, filter, offset).Memory.Span)))
            {
                return InvalidPoint();
            }

            int remaining = models.Length - offset;
            int take = maxResults == 0 ? remaining : (int)Math.Min(maxResults, (uint)remaining);
            var references = new ModelReferenceDataType[take];

            for (int index = 0; index < take; index++)
            {
                BackendModel model = models[offset + index];
                references[index] = new ModelReferenceDataType
                {
                    Publisher = model.Publisher,
                    Name = model.Name,
                    Version = model.Version
                };
            }

            int next = offset + take;
            return new ListModelsMethodStateResult
            {
                ServiceResult = ServiceResult.Good,
                Models = new ArrayOf<ModelReferenceDataType>(references),
                NextContinuationPoint = next < models.Length
                    ? CreateCataloguePoint(ordered, filter, next)
                    : ByteString.Empty
            };

            static ListModelsMethodStateResult InvalidPoint()
            {
                return new ListModelsMethodStateResult { ServiceResult = StatusCodes.BadContinuationPointInvalid };
            }
        }

        /// <summary>
        /// Binds the offset to this source, filter and complete ordered identity list without retaining pages.
        /// </summary>
        private ByteString CreateCataloguePoint(BackendModel[] inventory, string filter, int offset)
        {
            using var hash = new HMACSHA256(m_cataloguePointKey);
            using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(offset);
                writer.Write(filter);
                foreach (BackendModel model in inventory)
                {
                    writer.Write(model.Publisher);
                    writer.Write(model.Name);
                    writer.Write(model.Version);
                }
            }
            stream.FlushFinalBlock();
            byte[] point = new byte[sizeof(int) + SHA256.HashSizeInBytes];
            BinaryPrimitives.WriteInt32LittleEndian(point, offset);
            hash.Hash!.CopyTo(point, sizeof(int));
            return ByteString.From(point);
        }

        private static AuthenticationKindEnum ToAuthenticationKind(
            BackendAuthentication authentication)
        {
            return authentication switch
            {
                BackendAuthentication.ApiKey => AuthenticationKindEnum.ApiKey,
                BackendAuthentication.BearerToken => AuthenticationKindEnum.BearerToken,
                BackendAuthentication.WorkloadIdentity =>
                    AuthenticationKindEnum.WorkloadIdentity,
                _ => AuthenticationKindEnum.Anonymous
            };
        }

        private readonly byte[] m_cataloguePointKey = RandomNumberGenerator.GetBytes(SHA256.HashSizeInBytes);
        private ModelSourceState? m_source;
    }
}
