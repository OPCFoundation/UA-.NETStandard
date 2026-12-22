# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][string]$Metaverse,
    [Parameter(Mandatory)][string]$CloudHandoff,
    [ValidateSet('net48', 'net10.0', 'net11.0')][string[]]$Framework = @('net10.0'),
    [switch]$DisableNuGetAudit
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$relative = [IO.Path]::GetRelativePath($repo, $destinationPath)
if ($relative -eq '.' -or ($relative -ne '..' -and
        !$relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar) -and
        ![IO.Path]::IsPathRooted($relative))) {
    throw 'Stage member-source inputs and build outputs outside the SDK worktree.'
}
if (Test-Path -LiteralPath $destinationPath) {
    throw "Handoff destination must not already exist: $destinationPath"
}

$lock = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'provenance.json') -Raw | ConvertFrom-Json -AsHashtable
$inputs = Join-Path $destinationPath 'inputs'
$cloudRoot = (Resolve-Path -LiteralPath $CloudHandoff).Path
$cloudTargets = (Resolve-Path -LiteralPath (Join-Path $cloudRoot 'evidence\C01b.ModelOverride.targets')).Path
$aiTargets = Join-Path $PSScriptRoot 'Ai.ModelOverride.targets'

function Assert-Hash([string]$Path, [string]$Expected) {
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne $Expected) {
        throw "${Path}: expected SHA-256 $Expected, got $actual"
    }
}

$files = foreach ($group in @(
        @{ Root = $Metaverse; Folder = 'metaverse'; Files = $lock.metaverseFiles },
        @{ Root = $cloudRoot; Folder = 'target'; Files = $lock.independentCloudTargetFiles }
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

$aiPath = 'model/Opc.Ua.AiModelManagement.NodeSet2.xml'
$aiModel = Join-Path $inputs 'metaverse' $aiPath
$probe = Join-Path $PSScriptRoot 'Opc.Ua.AI.ModelHandoff.csproj'
$originalModelDirectory = $env:OPCUA_AI_C1_MODEL_DIRECTORY
try {
    $env:OPCUA_AI_C1_MODEL_DIRECTORY = Join-Path $inputs 'metaverse\model'
    foreach ($tfm in $Framework) {
        $dotnetArgs = @(
            'test', $probe, '-f', $tfm, '-m:2', '--nologo',
            '--artifacts-path', (Join-Path $destinationPath 'build' $tfm),
            '--results-directory', $destinationPath, '--logger', "trx;LogFileName=ai-c1-$tfm.trx",
            "-p:CustomTestTarget=$tfm",
            "-p:CustomAfterMicrosoftCommonTargets=$aiTargets",
            "-p:AiC1NodeSet=$aiModel",
            "-p:AiC1CloudOverride=$cloudTargets",
            "-p:XRegistryC01bRoot=$cloudRoot",
            "-bl:$(Join-Path $destinationPath "ai-c1-$tfm.binlog")"
        )
        if ($DisableNuGetAudit) {
            $dotnetArgs += '-p:NuGetAudit=false'
        }
        & dotnet @dotnetArgs
        if ($LASTEXITCODE -ne 0) {
            throw "AI staged model probe failed on $tfm (exit $LASTEXITCODE)."
        }
    }
}
finally {
    $env:OPCUA_AI_C1_MODEL_DIRECTORY = $originalModelDirectory
}
