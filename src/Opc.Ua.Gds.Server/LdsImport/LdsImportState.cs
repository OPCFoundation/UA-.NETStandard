// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Opc.Ua.Gds.Server
{
    /// <summary>
    /// The decisions of the import that outlive a restart.
    /// </summary>
    internal sealed class LdsImportState
    {
        /// <summary>
        /// The records that were imported and not registered or updated by
        /// anybody else since.
        /// </summary>
        [JsonRequired]
        public List<ImportedRecord> Imported { get; set; } = [];

        /// <summary>
        /// The registrations an administrator rejected.
        /// </summary>
        [JsonRequired]
        public List<RejectedRegistration> Rejected { get; set; } = [];

        /// <summary>
        /// Loads the state; a missing file yields an empty one.
        /// </summary>
        /// <remarks>
        /// Any other file without a complete state is an error: the records
        /// nobody approved would otherwise count as approved.
        /// </remarks>
        /// <exception cref="InvalidDataException">The file is not a valid state file.</exception>
        public static LdsImportState Load(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return new LdsImportState();
            }
            string json;
            try
            {
                json = File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new LdsImportState();
            }
            LdsImportState? state;
            try
            {
                state = JsonSerializer.Deserialize(json, LdsImportStateJsonContext.Default.LdsImportState);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"The LDS import state '{path}' is not valid.", ex);
            }
            if (state?.Imported == null ||
                state.Rejected == null ||
                !state.Imported.TrueForAll(i =>
                    !string.IsNullOrWhiteSpace(i?.ApplicationUri) &&
                    !string.IsNullOrWhiteSpace(i!.DiscoveryServer) &&
                    !string.IsNullOrWhiteSpace(i.RecordFingerprint)) ||
                !state.Rejected.TrueForAll(r =>
                    !string.IsNullOrWhiteSpace(r?.ApplicationUri) &&
                    !string.IsNullOrWhiteSpace(r!.Fingerprint)))
            {
                throw new InvalidDataException($"The LDS import state '{path}' is not complete.");
            }
            foreach (RejectedRegistration rejected in state.Rejected)
            {
                rejected.DiscoveryServers ??= [];
            }
            return state;
        }

        /// <summary>
        /// Writes the state to a temporary file that then replaces the state file.
        /// </summary>
        public void Save(string? path)
        {
            if (!string.IsNullOrEmpty(path))
            {
                ReplacedFile.WriteAllText(
                    path!,
                    JsonSerializer.Serialize(this, LdsImportStateJsonContext.Default.LdsImportState));
            }
        }

        /// <summary>
        /// A record that was imported.
        /// </summary>
        internal sealed class ImportedRecord
        {
            /// <summary>
            /// The ApplicationUri of the record.
            /// </summary>
            public string ApplicationUri { get; set; } = string.Empty;

            /// <summary>
            /// The LocalDiscoveryServer the record came from.
            /// </summary>
            public string DiscoveryServer { get; set; } = string.Empty;

            /// <summary>
            /// Whether an administrator approved the content. The GDS never
            /// connects to the DiscoveryUrls of a record nobody approved.
            /// </summary>
            [JsonRequired]
            public bool Reviewed { get; set; }

            /// <summary>
            /// Whether an import without approval may not have finished to write
            /// the record. Its content is then unknown and never counts as a
            /// change by somebody else.
            /// </summary>
            [JsonRequired]
            public bool Interrupted { get; set; }

            /// <summary>
            /// The <see cref="LdsRegistration.ComputeFingerprint(ApplicationRecordDataType)"/>
            /// of the record the import wrote. A record with other content was
            /// changed by somebody else, even if that could not be saved here.
            /// </summary>
            public string RecordFingerprint { get; set; } = string.Empty;
        }

        /// <summary>
        /// A registration that is not offered for approval.
        /// </summary>
        internal sealed class RejectedRegistration
        {
            /// <summary>
            /// The ApplicationUri of the Server.
            /// </summary>
            public string ApplicationUri { get; set; } = string.Empty;

            /// <summary>
            /// The <see cref="LdsRegistration.Fingerprint"/> that was rejected.
            /// </summary>
            public string Fingerprint { get; set; } = string.Empty;

            /// <summary>
            /// The LocalDiscoveryServers that report the registration, as far
            /// as they could be read. The rejection ends when none is left.
            /// </summary>
            public List<string> DiscoveryServers { get; set; } = [];
        }
    }

    [JsonSerializable(typeof(LdsImportState))]
    [JsonSourceGenerationOptions(WriteIndented = true)]
    internal sealed partial class LdsImportStateJsonContext : JsonSerializerContext;
}
