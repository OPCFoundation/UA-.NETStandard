// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Opc.Ua.AI.Server
{
    /// <summary>
    /// Application grant to publish a bounded immutable report against the exact local Dataset and primary Model.
    /// </summary>
    /// <remarks>
    /// Register alongside AddAI with the same Dataset singleton. The grant is for its existing owner only.
    /// The application attests to the measurements and to the identity of the local model artifact in the report.
    /// The server verifies the report bytes and publishes their thresholded measurements, not the report itself.
    /// </remarks>
    public sealed class AILocalEvaluationPublication
    {
        /// <summary>
        /// Copies a UTF-8 JSON evaluation report (at most 128 KiB) and its expected SHA-256.
        /// </summary>
        public AILocalEvaluationPublication(
            AILocalDatasetPublication dataset,
            string ownerUserName,
            ByteString report,
            ByteString expectedSha256)
        {
            m_dataset = dataset ?? throw new ArgumentNullException(nameof(dataset));
            m_ownerUserName = ownerUserName ?? throw new ArgumentNullException(nameof(ownerUserName));
            if (report.Length is 0 or > 128 * 1024)
            {
                throw new ArgumentException("The evaluation report must contain 1 to 131072 bytes.", nameof(report));
            }
            if (expectedSha256.Length != 32)
            {
                throw new ArgumentException("The expected SHA-256 must contain 32 bytes.", nameof(expectedSha256));
            }

            m_report = report.Memory.Span.ToArray();
            m_expectedSha256 = expectedSha256.Memory.Span.ToArray();
        }

        /// <summary>
        /// Admits only an exact report for the local Dataset, its owner, and the configured primary Model.
        /// </summary>
        internal ArrayOf<Run> ReadRuns(
            AILocalDatasetPublication? dataset,
            string? modelId,
            string? modelVersion,
            ByteString modelDigest)
        {
            if (!ReferenceEquals(dataset, m_dataset) ||
                !string.Equals(m_ownerUserName, m_dataset.OwnerUserName, StringComparison.Ordinal))
            {
                throw Invalid("The evaluation grant does not match the registered local Dataset and its owner.");
            }
            if (!SHA256.HashData(m_report).AsSpan().SequenceEqual(m_expectedSha256))
            {
                throw Invalid("The local evaluation report does not match the expected SHA-256.");
            }

            try
            {
                _ = s_strictUtf8.GetCharCount(m_report);
                using var document = JsonDocument.Parse(m_report, new JsonDocumentOptions { MaxDepth = 8 });
                JsonElement root = document.RootElement;
                ValidateObject(root, "model", "dataset", "runs");
                if (!MatchesSelection(root.GetProperty("model"), modelId, modelVersion, modelDigest))
                {
                    throw Invalid("The evaluation report does not match the configured primary Model.");
                }
                if (!MatchesSelection(root.GetProperty("dataset"),
                        m_dataset.DatasetId, m_dataset.Version, m_dataset.CopyDigest()))
                {
                    throw Invalid("The evaluation report does not match the registered local Dataset.");
                }

                JsonElement runs = root.GetProperty("runs");
                if (runs.ValueKind != JsonValueKind.Array || runs.GetArrayLength() is < 1 or > 16)
                {
                    throw Invalid("The evaluation report must contain 1 to 16 runs.");
                }
                var seenIds = new HashSet<string>(StringComparer.Ordinal);
                var results = new List<Run>(runs.GetArrayLength());
                foreach (JsonElement run in runs.EnumerateArray())
                {
                    Run result = ReadRun(run);
                    if (!seenIds.Add(result.Id))
                    {
                        throw Invalid("The evaluation report contains a duplicate run ID.");
                    }
                    results.Add(result);
                }
                return results.ToArrayOf();
            }
            catch (JsonException)
            {
                throw Invalid("The evaluation report is not valid UTF-8 JSON.");
            }
            catch (DecoderFallbackException)
            {
                throw Invalid("The evaluation report is not valid UTF-8 JSON.");
            }
        }

        /// <summary>
        /// A verified run ready to populate the declared properties on its UA instance.
        /// </summary>
        internal sealed record Run(
            string Id, DateTimeUtc CompletedAt, ArrayOf<EvaluationMetricDataType> Metrics, bool Passed);

        private static Run ReadRun(JsonElement run)
        {
            ValidateObject(run, "id", "completedAt", "measurements");
            string id = ReadText(run.GetProperty("id"));
            JsonElement completed = run.GetProperty("completedAt");
            if (completed.ValueKind != JsonValueKind.String ||
                !completed.TryGetDateTimeOffset(out DateTimeOffset completedAt) ||
                completedAt.Offset != TimeSpan.Zero ||
                !completed.GetString()!.EndsWith('Z', StringComparison.Ordinal) ||
                completedAt.UtcDateTime <= DateTime.FromFileTimeUtc(0))
            {
                throw Invalid("An evaluation run must give its completion time in UTC with a Z suffix.");
            }

            JsonElement measurements = run.GetProperty("measurements");
            if (measurements.ValueKind != JsonValueKind.Array || measurements.GetArrayLength() > 64)
            {
                throw Invalid("An evaluation run may contain at most 64 measurements.");
            }
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            var metrics = new List<EvaluationMetricDataType>();
            bool allPassed = true;
            foreach (JsonElement measurement in measurements.EnumerateArray())
            {
                if (measurement.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid("Each evaluation measurement must be a JSON object.");
                }
                bool thresholded = measurement.TryGetProperty("threshold", out JsonElement threshold);
                if (thresholded)
                {
                    ValidateObject(measurement, "name", "value", "unit", "threshold", "comparison");
                }
                else
                {
                    ValidateObject(measurement, "name", "value", "unit");
                }
                string name = ReadText(measurement.GetProperty("name"));
                string unit = ReadText(measurement.GetProperty("unit"), allowEmpty: true);
                double value = ReadNumber(measurement.GetProperty("value"));
                if (!seenNames.Add(name))
                {
                    throw Invalid("An evaluation run contains a duplicate measurement name.");
                }
                if (!thresholded)
                {
                    continue;
                }

                double limit = ReadNumber(threshold);
                string comparison = ReadText(measurement.GetProperty("comparison"));
                bool passed = comparison switch
                {
                    ">=" => value >= limit,
                    "<=" => value <= limit,
                    ">" => value > limit,
                    "<" => value < limit,
                    "==" => value == limit,
                    _ => throw Invalid("An evaluation measurement has an unsupported comparison.")
                };
                allPassed &= passed;
                metrics.Add(new EvaluationMetricDataType
                {
                    Name = name,
                    Unit = unit,
                    Value = value,
                    Threshold = limit,
                    Comparison = comparison,
                    Passed = passed
                });
            }
            ArrayOf<EvaluationMetricDataType> published = metrics.Count == 0
                ? ArrayOf<EvaluationMetricDataType>.Empty
                : metrics.ToArrayOf();
            return new Run(id, new DateTimeUtc(completedAt), published, metrics.Count != 0 && allPassed);
        }

        private static bool MatchesSelection(JsonElement selection, string? id, string? version, ByteString digest)
        {
            ValidateObject(selection, "id", "version", "sha256");
            return string.Equals(ReadText(selection.GetProperty("id")), id, StringComparison.Ordinal) &&
                string.Equals(ReadText(selection.GetProperty("version")), version, StringComparison.Ordinal) &&
                string.Equals(ReadText(selection.GetProperty("sha256")), CoreUtils.ToHexString(digest.Memory.Span),
                    StringComparison.OrdinalIgnoreCase);
        }

        private static void ValidateObject(JsonElement element, params string[] fields)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("The evaluation report has an invalid object.");
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (Array.IndexOf(fields, property.Name) < 0 || !seen.Add(property.Name))
                {
                    throw Invalid("The evaluation report contains an unknown or duplicate field.");
                }
            }
            if (seen.Count != fields.Length)
            {
                throw Invalid("The evaluation report is missing a required field.");
            }
        }

        private static string ReadText(JsonElement element, bool allowEmpty = false)
        {
            if (element.ValueKind != JsonValueKind.String ||
                element.GetString() is not { } value ||
                value.Length > 256 ||
                (!allowEmpty && value.Length == 0) ||
                !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            {
                throw Invalid("The evaluation report contains invalid text.");
            }
            return value;
        }

        private static double ReadNumber(JsonElement element)
        {
            if (element.ValueKind != JsonValueKind.Number ||
                !element.TryGetDouble(out double value) ||
                double.IsNaN(value) ||
                double.IsInfinity(value))
            {
                throw Invalid("Evaluation measurements and thresholds must be finite numbers.");
            }
            return value;
        }

        private static ServiceResultException Invalid(string message)
        {
            return new(StatusCodes.BadConfigurationError, message);
        }

        private static readonly UTF8Encoding s_strictUtf8 = new(false, true);
        private readonly AILocalDatasetPublication m_dataset;
        private readonly string m_ownerUserName;
        private readonly byte[] m_report;
        private readonly byte[] m_expectedSha256;
    }
}
