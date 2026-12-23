// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Opc.Ua.Gds.Server.Database.Linq
{
    /// <summary>
    /// A GDS database with JSON storage.
    /// </summary>
    /// <remarks>
    /// This db is good for testing but not for production use.
    /// </remarks>
    public class JsonApplicationsDatabase : LinqApplicationsDatabase
    {
        /// <summary>
        /// Create a JSON database.
        /// </summary>
        public JsonApplicationsDatabase(string fileName)
        {
            FileName = fileName;
        }

        /// <summary>
        /// Load the JSON application database.
        /// </summary>
        /// <remarks>
        /// A missing or empty file yields an empty database. A file that
        /// cannot be read or parsed is reported instead of being replaced by
        /// an empty database on the next save.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="fileName"/> is <c>null</c>.</exception>
        /// <exception cref="IOException">The file exists but cannot be read.</exception>
        /// <exception cref="InvalidDataException">The file does not contain a valid database.</exception>
        public static JsonApplicationsDatabase Load(string fileName)
        {
            if (fileName == null)
            {
                throw new ArgumentNullException(nameof(fileName));
            }

            if (!File.Exists(fileName))
            {
                return new JsonApplicationsDatabase(fileName);
            }

            string json = File.ReadAllText(fileName);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new JsonApplicationsDatabase(fileName);
            }

            JsonApplicationsDatabase? db;
            try
            {
                db = JsonSerializer.Deserialize(json, GdsApplicationsDatabaseJsonContext.Default.JsonApplicationsDatabase);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException(
                    $"The GDS applications database '{fileName}' is not valid JSON.", ex);
            }

            if (db == null)
            {
                throw new InvalidDataException(
                    $"The GDS applications database '{fileName}' does not contain a database.");
            }

            db.FileName = fileName;
            db.MigrateServerEndpointIds();
            return db;
        }

        /// <summary>
        /// Save the complete database.
        /// </summary>
        /// <remarks>
        /// The database is written to a temporary file which then replaces
        /// the database file, so a crash during the write does not leave a
        /// truncated database behind. A symbolic link is followed so its
        /// target is updated, the file mode of the database file is kept on
        /// Unix, and a database file that cannot be replaced (e.g. a
        /// single-file bind mount) is written in place instead.
        /// </remarks>
        public override void Save()
        {
            base.Save();
        }

        /// <summary>
        /// Serializes and writes the database while the base persistence operation excludes record changes.
        /// </summary>
        protected override void SaveCore()
        {
            string json = JsonSerializer.Serialize(
                this, GdsApplicationsDatabaseJsonContext.Default.JsonApplicationsDatabase);
            ReplacedFile.WriteAllText(FileName, json);
        }

        /// <summary>
        /// Get or set the filename.
        /// </summary>
        [JsonIgnore]
        public string FileName { get; private set; }
    }

    [JsonSerializable(typeof(JsonApplicationsDatabase))]
    [JsonSourceGenerationOptions(
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        IncludeFields = false)]
    internal partial class GdsApplicationsDatabaseJsonContext : JsonSerializerContext;
}
