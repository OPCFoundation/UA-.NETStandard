# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT
<#
.SYNOPSIS
    Runs every scenario of scenarios.txt against every version build, interleaved.

.DESCRIPTION
    Each round runs each scenario once per version, with the version order rotated from round
    to round, so slow drift of the machine spreads over all versions instead of landing on one.
    The server child is pinned to -ServerAffinity and sized for its processors
    (DOTNET_PROCESSOR_COUNT), the client to -ClientAffinity; both use Server GC.

    During every run the CPU time of foreign processes (test hosts, builds, other harnesses)
    is summed. A run during which they used more than -MaxForeignCores is discarded and
    repeated (up to -Attempts times); the last attempt is kept and flagged.

.EXAMPLE
    & ./run.ps1 -Bins @{ '1.5.378' = 'C:\uavc\bin\1.5.378.196'; '2.0.4' = 'C:\uavc\bin\2.0.4' } -Out C:\uavc\results.jsonl
#>
param(
    [Parameter(Mandatory)] [hashtable] $Bins,
    [Parameter(Mandatory)] [string] $Out,
    [string] $Scenarios = (Join-Path $PSScriptRoot 'scenarios.txt'),
    [string[]] $Only = @(),
    [int] $Rounds = 3,
    [int] $Warmup = 5,
    [int] $Duration = 10,
    [string] $ServerAffinity = 'FF',
    [int] $ServerProcessors = 8,
    [string] $ClientAffinity = 'FFFF00',
    [int] $ClientProcessors = 16,
    [double] $MaxForeignCores = 1.5,
    [int] $Attempts = 3,
    [string] $Pki = (Join-Path ([IO.Path]::GetTempPath()) 'uavc-pki')
)
$ErrorActionPreference = 'Stop'

$list = Get-Content $Scenarios | Where-Object { $_ -and -not $_.StartsWith('#') } | ForEach-Object {
    $name, $arguments = $_.Split('|', 2)
    [pscustomobject]@{ Name = $name.Trim(); Args = $arguments.Trim() -split '\s+' }
} | Where-Object { $Only.Count -eq 0 -or $Only -contains $_.Name }
$versions = @($Bins.Keys | Sort-Object)
$foreignNames = 'testhost', 'testhost.x86', 'testhost.net48', 'ServerLoadHarness', 'dotnet', 'MSBuild', 'VBCSCompiler', 'cl', 'link', 'zig'

function Get-ForeignCpu {
    $total = 0.0
    foreach ($p in Get-Process -Name $foreignNames -ErrorAction SilentlyContinue) {
        try { $total += $p.TotalProcessorTime.TotalSeconds } catch { }
    }
    return $total
}

$env:DOTNET_gcServer = '1'
$env:SERVER_DOTNET_gcServer = '1'
$env:DOTNET_PROCESSOR_COUNT = "$ClientProcessors"
$env:SERVER_DOTNET_PROCESSOR_COUNT = "$ServerProcessors"
$env:DOTNET_TieredPGO = '1'

$port = 62700
for ($round = 1; $round -le $Rounds; $round++) {
    foreach ($scenario in $list) {
        # rotate the version order every round
        $order = for ($i = 0; $i -lt $versions.Count; $i++) { $versions[($i + $round - 1) % $versions.Count] }
        foreach ($version in $order) {
            $exe = Join-Path $Bins[$version] 'VersionCompare.exe'
            for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
                $port++
                $tmp = [IO.Path]::GetTempFileName()
                $cpu0 = Get-ForeignCpu
                $sw = [Diagnostics.Stopwatch]::StartNew()
                $arguments = @('run') + $scenario.Args + @(
                    '--name', $scenario.Name, '--label', $version, '--port', "$port",
                    '--warmup', "$Warmup", '--duration', "$Duration",
                    '--server-affinity', $ServerAffinity, '--client-affinity', $ClientAffinity,
                    '--pki', (Join-Path $Pki $version), '--out', $tmp)
                $output = & $exe @arguments 2>&1
                $wall = $sw.Elapsed.TotalSeconds
                # a foreign process that exits during the run takes its CPU time with it
                $foreign = [math]::Max(0, [math]::Round(((Get-ForeignCpu) - $cpu0) / $wall, 2))
                $line = Get-Content $tmp -ErrorAction SilentlyContinue | Select-Object -Last 1
                Remove-Item $tmp -ErrorAction SilentlyContinue
                if (-not $line) {
                    Write-Host "round $round $($scenario.Name) $version attempt ${attempt}: no result"
                    $output | Select-Object -Last 5 | ForEach-Object { Write-Host "  $_" }
                    continue
                }
                $result = $line | ConvertFrom-Json
                $result | Add-Member round $round
                $result | Add-Member attempt $attempt
                $result | Add-Member foreignCores $foreign
                $discard = $foreign -gt $MaxForeignCores -and $attempt -lt $Attempts
                $result | Add-Member discarded $discard
                ($result | ConvertTo-Json -Compress) | Add-Content $Out
                Write-Host ("round {0} {1,-12} {2,-8} {3,10:N0}/s srv {4,8:N1} us {5,8:N0} B  foreign {6}{7}" -f `
                    $round, $scenario.Name, $version, $result.opsPerSec, $result.serverCpuUsPerOp,
                    $result.serverBytesPerOp, $foreign, $(if ($discard) { ' DISCARDED' } else { '' }))
                if (-not $discard) { break }
                Start-Sleep -Seconds 30
            }
        }
    }
}
