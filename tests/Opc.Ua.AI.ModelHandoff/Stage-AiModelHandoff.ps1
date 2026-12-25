# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Destination,
    [Parameter(Mandatory)][string]$Metaverse,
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

function Assert-Hash([string]$Path, [string]$Expected) {
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ne $Expected) {
        throw "${Path}: expected SHA-256 $Expected, got $actual"
    }
}

Assert-Hash (Join-Path $repo 'src\Opc.Ua.AI\Model\Opc.Ua.AI.NodeSet2.xml') `
    $lock.metaverseFiles['model/Opc.Ua.AiModelManagement.NodeSet2.xml']
foreach ($path in $lock.metaverseFiles.Keys.Where({ $_ -like 'model/Opc.Ua.AiModelManagement.*' })) {
    $source = Join-Path $Metaverse $path
    Assert-Hash $source $lock.metaverseFiles[$path]
    $target = Join-Path $inputs 'metaverse' $path
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Copy-Item -LiteralPath $source -Destination $target
    Assert-Hash $target $lock.metaverseFiles[$path]
}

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
            "-bl:$(Join-Path $destinationPath "ai-c1-$tfm.binlog")"
        )
        if ($DisableNuGetAudit) {
            $dotnetArgs += '-p:NuGetAudit=false'
        }
        & dotnet @dotnetArgs
        if ($LASTEXITCODE -ne 0) {
            throw "AI generated model probe failed on $tfm (exit $LASTEXITCODE)."
        }
    }
}
finally {
    $env:OPCUA_AI_C1_MODEL_DIRECTORY = $originalModelDirectory
}
