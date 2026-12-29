// SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Pqc.Samples;

const string usage = """
    PqcCertificateTool - creates the test certificates of the PQC samples.

    Usage: PqcCertificateTool --output <pki directory> [options]

      --output <dir>       The directory that receives one sub directory per PKI variant.
      --variant <name>     self-signed (default), ca1 (root CA) or ca2 (root CA and
                           intermediate CA).
      --algorithm <names>  The key algorithms, comma separated. Default: the algorithms
                           of all security profiles of the samples.
      --force              Replace the PKI variant if it exists.
    """;

try
{
    string? output = null;
    string variant = PqcSampleDefaults.SelfSignedVariant;
    string? algorithmNames = null;
    bool force = false;

    for (int ii = 0; ii < args.Length; ii++)
    {
        switch (args[ii])
        {
            case "--output":
                output = NextValue(args, ref ii);
                break;
            case "--variant":
                variant = NextValue(args, ref ii);
                break;
            case "--algorithm":
                algorithmNames = NextValue(args, ref ii);
                break;
            case "--force":
                force = true;
                break;
            case "--help":
            case "-h":
            case "-?":
                Console.WriteLine(usage);
                return 0;
            default:
                throw new ArgumentException($"Unknown argument '{args[ii]}'.");
        }
    }

    if (string.IsNullOrWhiteSpace(output))
    {
        throw new ArgumentException("The --output directory is required.");
    }

    int authorityLevels = variant switch
    {
        PqcSampleDefaults.SelfSignedVariant => 0,
        PqcSampleDefaults.OneLevelCaVariant => 1,
        PqcSampleDefaults.TwoLevelCaVariant => 2,
        _ => throw new ArgumentException(
            $"Unknown variant '{variant}'. Use one of: {string.Join(", ", PqcSampleDefaults.Variants)}.")
    };

    IEnumerable<string> names = algorithmNames != null
        ? algorithmNames.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : PqcSampleDefaults.Profiles.Select(profile => profile.CertificateAlgorithm);
    var algorithms = new List<KeyAlgorithm>();
    foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase))
    {
        algorithms.Add(KeyAlgorithm.Find(name) ?? throw new ArgumentException(
            $"Unsupported algorithm '{name}'. Supported: " +
            $"{string.Join(", ", KeyAlgorithm.All.Select(algorithm => algorithm.Name))}."));
    }
    if (algorithms.Count == 0)
    {
        throw new ArgumentException("At least one --algorithm is required.");
    }

    string variantRoot = Path.GetFullPath(Path.Combine(output, variant));
    if (Directory.Exists(variantRoot))
    {
        if (!force)
        {
            throw new InvalidOperationException(
                $"The PKI variant already exists: {variantRoot}. Use --force to replace it.");
        }
        Directory.Delete(variantRoot, recursive: true);
    }

    ITelemetryContext telemetry = DefaultTelemetry.Create(
        logging => logging.AddConsole().SetMinimumLevel(LogLevel.Warning));
    try
    {
        var generator = new PkiGenerator(telemetry, Console.Out);
        await generator
            .GenerateAsync(output, variant, authorityLevels, algorithms, CancellationToken.None)
            .ConfigureAwait(false);
    }
    finally
    {
        (telemetry as IDisposable)?.Dispose();
    }
    return 0;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"ERROR: {ex.Message}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(usage);
    return 2;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"ERROR: {ex.Message}");
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

static string NextValue(string[] arguments, ref int index)
{
    if (index + 1 >= arguments.Length)
    {
        throw new ArgumentException($"The option '{arguments[index]}' needs a value.");
    }
    return arguments[++index];
}
