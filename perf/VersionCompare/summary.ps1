# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT
<#
.SYNOPSIS
    Summarizes run.ps1 results: the median over rounds per scenario and version.

.DESCRIPTION
    Writes one Markdown table per scenario (and one for startup and footprint) to standard
    output, and the medians and min/max ranges as JSON to -Json when given.
#>
param(
    [Parameter(Mandatory)] [string] $In,
    [string] $Json,
    [string] $Baseline = '1.5.378.196'
)
$ErrorActionPreference = 'Stop'
$inv = [Globalization.CultureInfo]::InvariantCulture

$rows = Get-Content $In | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { -not $_.discarded }

function Median([double[]] $values) {
    $sorted = @($values | Sort-Object)
    if ($sorted.Count -eq 0) { return [double]::NaN }
    $mid = [math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { return $sorted[$mid] }
    return ($sorted[$mid - 1] + $sorted[$mid]) / 2
}

function Fmt([double] $value, [string] $format = 'N0') {
    if ([double]::IsNaN($value)) { return '—' }
    return $value.ToString($format, $inv)
}

$metrics = 'opsPerSec', 'p50Ms', 'p99Ms', 'serverCpuUsPerOp', 'serverBytesPerOp', 'serverCores',
    'serverGcPausePct', 'serverWsMB', 'clientCpuUsPerOp', 'clientBytesPerOp', 'offeredPerSec', 'changesPerSec',
    'serverStartupMs', 'serverReadyWsMB', 'serverReadyPrivateMB', 'firstConnectMs', 'errors', 'foreignCores'

$summary = [ordered]@{}
foreach ($group in $rows | Group-Object scenario) {
    $byVersion = [ordered]@{}
    foreach ($versionGroup in $group.Group | Group-Object label | Sort-Object Name) {
        $entry = [ordered]@{ runs = $versionGroup.Count }
        foreach ($metric in $metrics) {
            $values = @($versionGroup.Group | ForEach-Object { [double]$_.$metric })
            $entry[$metric] = Median $values
            $entry[$metric + 'Min'] = ($values | Measure-Object -Minimum).Minimum
            $entry[$metric + 'Max'] = ($values | Measure-Object -Maximum).Maximum
        }
        $byVersion[$versionGroup.Name] = $entry
    }
    $summary[$group.Name] = $byVersion
}

foreach ($scenario in $summary.Keys) {
    $byVersion = $summary[$scenario]
    $base = $byVersion[$Baseline]
    $isSub = $scenario -like 'sub*' -or $scenario -like 'sample*'
    "### $scenario"
    ''
    if ($isSub) {
        '| Version | Delivered/s | vs base | Offered/s | Value changes/s | Server µs/notification | Server B/notification | Server cores | Client µs/notification | Client B/notification |'
        '|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|'
    } else {
        '| Version | Ops/s | vs base | p50 ms | p99 ms | Server µs/op | Server B/op | Server cores | Client µs/op | Client B/op |'
        '|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|'
    }
    foreach ($version in $byVersion.Keys) {
        $e = $byVersion[$version]
        $ratio = if ($base) { (Fmt ($e.opsPerSec / $base.opsPerSec) 'N2') + '×' } else { '—' }
        if ($isSub) {
            "| $version | $(Fmt $e.opsPerSec) | $ratio | $(Fmt $e.offeredPerSec) | $(Fmt $e.changesPerSec) | $(Fmt $e.serverCpuUsPerOp 'N2') | $(Fmt $e.serverBytesPerOp) | $(Fmt $e.serverCores 'N2') | $(Fmt $e.clientCpuUsPerOp 'N2') | $(Fmt $e.clientBytesPerOp) |"
        } else {
            "| $version | $(Fmt $e.opsPerSec) | $ratio | $(Fmt $e.p50Ms 'N2') | $(Fmt $e.p99Ms 'N2') | $(Fmt $e.serverCpuUsPerOp 'N1') | $(Fmt $e.serverBytesPerOp) | $(Fmt $e.serverCores 'N1') | $(Fmt $e.clientCpuUsPerOp 'N1') | $(Fmt $e.clientBytesPerOp) |"
        }
    }
    ''
}

# startup and footprint: the medians over every run of a version
'### Startup and footprint'
''
'| Version | Server ready ms | Server working set at ready MB | Server private bytes at ready MB | First session ms |'
'|---|--:|--:|--:|--:|'
$footprint = [ordered]@{}
foreach ($versionGroup in $rows | Group-Object label | Sort-Object Name) {
    $g = $versionGroup.Group
    $f = [ordered]@{
        serverStartupMs = Median @($g | ForEach-Object { [double]$_.serverStartupMs })
        serverReadyWsMB = Median @($g | ForEach-Object { [double]$_.serverReadyWsMB })
        serverReadyPrivateMB = Median @($g | ForEach-Object { [double]$_.serverReadyPrivateMB })
        firstConnectMs = Median @($g | Where-Object { $_.security -eq 'none' } | ForEach-Object { [double]$_.firstConnectMs })
    }
    $footprint[$versionGroup.Name] = $f
    "| $($versionGroup.Name) | $(Fmt $f.serverStartupMs) | $(Fmt $f.serverReadyWsMB 'N0') | $(Fmt $f.serverReadyPrivateMB 'N0') | $(Fmt $f.firstConnectMs) |"
}
''
$discarded = @(Get-Content $In | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $_.discarded }).Count
"Runs: $($rows.Count) kept, $discarded discarded for foreign load."

if ($Json) {
    [ordered]@{ scenarios = $summary; footprint = $footprint } | ConvertTo-Json -Depth 6 | Set-Content $Json -Encoding utf8
}
