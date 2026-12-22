# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][string]$Metaverse,
    [Parameter(Mandatory)][string]$ReciprocalMetaverse,
    [Parameter(Mandatory)][string]$CloudHandoff,
    [ValidateSet('net48', 'net10.0', 'net11.0')][string[]]$Framework = @('net10.0')
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$relative = [IO.Path]::GetRelativePath($repo, $destinationPath)
if ($relative -eq '.' -or ($relative -ne '..' -and
        !$relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar) -and
        ![IO.Path]::IsPathRooted($relative))) {
    throw 'Stage private model inputs and build outputs outside the SDK worktree.'
}
if (Test-Path -LiteralPath $destinationPath) {
    throw "Handoff destination must not already exist: $destinationPath"
}

$lock = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'provenance.json') -Raw | ConvertFrom-Json -AsHashtable
$inputs = Join-Path $destinationPath 'inputs'
$metaverseInputs = Join-Path $inputs 'metaverse'

function Assert-Hash([string]$Path, [string]$Expected) {
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne $Expected) {
        throw "${Path}: expected SHA-256 $Expected, got $actual"
    }
}

$files = foreach ($group in @(
        @{ Root = $Metaverse; Folder = 'metaverse'; Files = $lock.metaverseFiles },
        @{ Root = $ReciprocalMetaverse; Folder = 'reciprocal'; Files = $lock.reciprocalFiles },
        @{ Root = $CloudHandoff; Folder = 'target'; Files = $lock.independentCloudTargetFiles },
        @{ Root = $CloudHandoff; Folder = 'target'; Files = $lock.cloudProbeFiles }
    )) {
    foreach ($path in $group.Files.Keys) {
        $source = Join-Path $group.Root $path
        Assert-Hash $source $group.Files[$path]
        @{
            Source = $source
            Destination = Join-Path $inputs $group.Folder $path
            Hash = $group.Files[$path]
        }
    }
}
foreach ($file in $files) {
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $file.Destination))
    Copy-Item -LiteralPath $file.Source -Destination $file.Destination
    Assert-Hash $file.Destination $file.Hash
}

$cloudTargets = Join-Path $inputs 'target\evidence\C01b.ModelOverride.targets'
$cloudRoot = Join-Path $inputs 'target'
$probe = Join-Path $PSScriptRoot 'Opc.Ua.OpenUsd.ModelHandoff.csproj'
$targets = Join-Path $PSScriptRoot 'OpenUsdModelHandoff.targets'
$originalInputDirectory = $env:OPCUA_OPENUSD_BW1_INPUT_DIRECTORY
try {
    $env:OPCUA_OPENUSD_BW1_INPUT_DIRECTORY = $inputs
    foreach ($tfm in $Framework) {
        $result = "openusd-bw1-$tfm.trx"
        $dotnetArgs = @(
            'test', $probe, '-f', $tfm, '-m:2', '--nologo',
            '-nodeReuse:false',
            '--artifacts-path', (Join-Path $destinationPath "build\$tfm"),
            '--results-directory', $destinationPath, '--logger', "trx;LogFileName=$result",
            "-p:CustomTestTarget=$tfm",
            "-p:CustomAfterMicrosoftCommonTargets=$targets",
            "-p:OpenUsdModelInputs=$metaverseInputs",
            "-p:C01bTargets=$cloudTargets",
            "-p:XRegistryC01bRoot=$cloudRoot",
            '-p:UseSharedCompilation=false',
            '-p:NuGetAudit=true',
            '-p:NuGetAuditMode=all',
            '-p:NuGetAuditLevel=low',
            '-p:WarningsAsErrors=NU1900%3BNU1901%3BNU1902%3BNU1903%3BNU1904%3BNU1905',
            "-bl:$(Join-Path $destinationPath "openusd-bw1-$tfm.binlog")"
        )
        & dotnet @dotnetArgs
        if ($LASTEXITCODE -ne 0) {
            throw "OpenUSD staged model probe failed on $tfm (exit $LASTEXITCODE)."
        }
        [xml]$trx = Get-Content -LiteralPath (Join-Path $destinationPath $result) -Raw
        $counters = $trx.TestRun.ResultSummary.Counters
        if ([int]$counters.passed -eq 0 -or [int]$counters.passed -ne [int]$counters.total) {
            throw "OpenUSD staged model probe did not execute and pass every discovered test on $tfm."
        }
    }
}
finally {
    $env:OPCUA_OPENUSD_BW1_INPUT_DIRECTORY = $originalInputDirectory
}
