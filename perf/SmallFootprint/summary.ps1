# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

# Medians and ranges of run.ps1 result files, grouped by record type and key fields.
param([Parameter(Mandatory)][string[]]$Files)
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture

function Get-Median([double[]]$v) {
    $s = $v | Sort-Object
    if ($s.Count -eq 0) { return $null }
    if ($s.Count % 2) { return $s[[int][math]::Floor($s.Count / 2)] }
    return ($s[$s.Count / 2 - 1] + $s[$s.Count / 2]) / 2
}

$rows = foreach ($f in $Files) {
    foreach ($line in Get-Content $f) {
        if ($line -notmatch '^(server|client) ') { continue }
        $m = [ordered]@{ type = $Matches[1] }
        foreach ($kv in ($line -split ' ')) { if ($kv -match '^([\w.]+)=(\S+)$') { $m[$Matches[1]] = $Matches[2] } }
        if ($m.Contains('exit') -and $m.exit -ne '0') { continue }
        [pscustomobject]$m
    }
}

function Show([object[]]$set, [string]$label, [hashtable]$metrics) {
    $parts = foreach ($k in $metrics.Keys) {
        $vals = @($set | ForEach-Object { & $metrics[$k] $_ } | Where-Object { $_ -ne $null })
        if ($vals.Count) { '{0}={1:F1} [{2:F1}..{3:F1}]' -f $k, (Get-Median $vals), ($vals | Measure-Object -Minimum).Minimum, ($vals | Measure-Object -Maximum).Maximum }
    }
    '{0,-34} n={1,-3} {2}' -f $label, $set.Count, ($parts -join '  ')
}

$rows | Where-Object type -eq 'server' | Group-Object kind, mode | ForEach-Object {
    Show $_.Group "server $($_.Name)" ([ordered]@{
        firstSessionMs = { param($r) [double]$r.firstSessionMs }
        listenMs = { param($r) if ($r.listenMs) { [double]$r.listenMs } }
        probe1ConnectMs = { param($r) [double]$r.probe1Connect }
        probe2ConnectMs = { param($r) [double]$r.probe2Connect }
        wsMB = { param($r) [double]$r.wsKB / 1024 }
        privMB = { param($r) [double]$r.privKB / 1024 }
        cpuMs = { param($r) [double]$r.cpuMs }
    })
}
$rows | Where-Object type -eq 'client' | Group-Object kind, server, secure, mode | ForEach-Object {
    Show $_.Group "client $($_.Name)" ([ordered]@{
        main = { param($r) [double]$r.main }
        built = { param($r) [double]$r.built }
        connect = { param($r) [double]$r.connected - [double]$r.built }
        read1 = { param($r) [double]$r.read - [double]$r.connected }
        read2 = { param($r) [double]$r.read2 - [double]$r.read }
        wall = { param($r) [double]$r.wall }
        peakWsMB = { param($r) [double]$r.peakWsKB / 1024 }
        privMB = { param($r) [double]$r.privKB / 1024 }
        cpuMs = { param($r) [double]$r.cpuMs }
        jitMs = { param($r) if ($r.jitMs) { [double]$r.jitMs } }
    })
}
