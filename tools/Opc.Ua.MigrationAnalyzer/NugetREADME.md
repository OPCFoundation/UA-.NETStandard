<!--
SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
SPDX-License-Identifier: MIT
-->

# OPC UA migration analyzers and code fixers

`OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer` ships Roslyn analyzers and
code fixes that help move an application between OPC UA .NET Standard versions.

## Versions

| Package version | Migrates | Contents |
| --- | --- | --- |
| 2.1.x | 2.0 to 2.1 | Analyzer and code-fix assemblies. 2.0 to 2.1 rules are added here as they are written; the removed 2.0 APIs and their replacements are listed in the [migration guide](https://github.com/OPCFoundation/UA-.NETStandard/blob/master/docs/MigrationGuide.md#migrating-from-20-to-21). |
| 2.0.x | 1.5.378 to 2.0 | Rules `UA0001` to `UA0030`, code fixes, the `<Type>Collection` source generator and the 1.5.378 compatibility shim. See the [2.0 package readme](https://github.com/OPCFoundation/UA-.NETStandard/blob/release/2.0/tools/Opc.Ua.MigrationAnalyzer/NugetREADME.md). |

To migrate from 1.5.378, first move to the latest 2.0.x with the 2.0.x
version of this package, then to 2.1.

## Usage

```xml
<PackageReference Include="OPCFoundation.NetStandard.Opc.Ua.MigrationAnalyzer" Version="2.1.*" PrivateAssets="all" />
```

The package is a development dependency: it adds analyzers to the build and no
runtime assemblies. Remove it once the project builds without migration
diagnostics.

## Diagnostic IDs

`UA0001` to `UA0031` are retired and are not reused. New rules start at
`UA0032`. Each diagnostic links to the matching section of the migration guide.
Severities can be changed in `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.UA0032.severity = warning
```
