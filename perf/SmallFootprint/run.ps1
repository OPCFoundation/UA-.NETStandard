# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

# Small-application comparison: server startup, time to first session, memory and idle CPU
# of the .NET probes (SmallServer/SmallClient) against equivalent open62541 probes.
# Usage: pwsh run.ps1 -Root C:\smallfp -Reps 10 [-Affinity 0x3] [-Out results.txt]
param(
    [string]$Root = 'C:\smallfp',
    [int]$Reps = 5,
    [string]$Affinity = '',
    [string]$Out = '',
    [string[]]$Kinds = @('net', 'o6'),
    [string[]]$Parts = @('server', 'client', 'memory'),
    # Alternative .NET builds, e.g. '-r2r' runs netsrv-r2r\SmallServer.exe and netcli-r2r\SmallClient.exe.
    [string]$NetSuffix = ''
)
$ErrorActionPreference = 'Stop'
[Threading.Thread]::CurrentThread.CurrentCulture = [Globalization.CultureInfo]::InvariantCulture
if (-not $Out) { $Out = Join-Path $Root ("runs\result-{0:yyyyMMdd-HHmmss}.txt" -f (Get-Date)) }
$runDir = Join-Path $Root ("runs\r{0:HHmmssfff}" -f (Get-Date))
New-Item -ItemType Directory -Force $runDir | Out-Null

$exe = @{
    'net-server' = Join-Path $Root "netsrv$NetSuffix\SmallServer.exe"
    'net-client' = Join-Path $Root "netcli$NetSuffix\SmallClient.exe"
    'o6-server'  = Join-Path $Root 'o6\small_server.exe'
    'o6-client'  = Join-Path $Root 'o6\small_client.exe'
}
$port = @{ 'net' = 4841; 'o6' = 4842 }

function Write-Result([string]$line) {
    Add-Content -Path $Out -Value $line
    Write-Host $line
}

function Get-ForeignCpu {
    # Busy percentage of the whole machine over ~0.5 s, as a load indicator.
    $s = Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'"
    return [int]$s.PercentProcessorTime
}

function Start-Probe([string]$kind, [string]$role, [string[]]$arguments, [string]$log) {
    $psi = [Diagnostics.ProcessStartInfo]::new($exe["$kind-$role"])
    foreach ($a in $arguments) { $psi.ArgumentList.Add($a) }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.RedirectStandardInput = $true
    $psi.UseShellExecute = $false
    $psi.WorkingDirectory = Split-Path $exe["$kind-$role"]
    $p = [Diagnostics.Process]::Start($psi)
    if ($Affinity) { try { $p.ProcessorAffinity = [IntPtr][Convert]::ToInt64($Affinity, 16) } catch { } }
    return $p
}

function Read-ProbeLine([Diagnostics.Process]$p, [int]$timeoutMs = 60000) {
    # Bounded ReadLine: a probe that hangs or never prints must not stall the run.
    $task = $p.StandardOutput.ReadLineAsync()
    if (-not $task.Wait($timeoutMs)) { throw "no output from $($p.ProcessName) within $timeoutMs ms" }
    return $task.Result
}

function Stop-Probe([Diagnostics.Process]$p) {
    if ($p -and -not $p.HasExited) { try { $p.Kill() } catch { } }
    if ($p) { $p.WaitForExit() }
}

function Wait-Started([Diagnostics.Process]$sp) {
    while (($line = Read-ProbeLine $sp) -ne $null) {
        if ($line.StartsWith('phase started')) { return }
    }
    throw "server exited: $($sp.StandardError.ReadToEnd())"
}

function Get-ServerStats([Diagnostics.Process]$sp, [string]$kind, [string]$command = 'stats') {
    # The .NET probe prints runtime counters on request; open62541 has none.
    if ($kind -ne 'net') { return '' }
    $sp.StandardInput.WriteLine($command)
    while (($line = Read-ProbeLine $sp) -ne $null) {
        if ($line.StartsWith('stats ')) { return ($line.Substring(6) -replace '(\S+) (\S+)', 's.$1=$2') }
    }
    return ''
}

function Wait-Listener([int]$p, [Diagnostics.Stopwatch]$sw, [Diagnostics.Process]$sp = $null, [int]$timeoutMs = 60000) {
    $props = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        foreach ($ep in $props.GetActiveTcpListeners()) { if ($ep.Port -eq $p) { return $sw.Elapsed.TotalMilliseconds } }
        if ($sp -and $sp.HasExited) { throw "server exited ($($sp.ExitCode)) before port $p listened" }
        Start-Sleep -Milliseconds 2
    }
    throw "port $p never listened"
}

# Runs one client probe to completion (killed after $timeoutMs). Phase values are ms since the probe
# process started; t0 is the runner stopwatch ($clock) at probe start, so t0 + phase is on the runner's timeline.
function Invoke-Client([string]$kind, [string]$url, [bool]$secure, [string]$pki, [int]$items = 0,
    [Diagnostics.Stopwatch]$clock = $null, [int]$timeoutMs = 60000) {
    $a = @('--url', $url, '--pki', $pki, '--items', "$items")
    if ($secure) { $a += '--secure' }
    $t0 = if ($clock) { $clock.Elapsed.TotalMilliseconds } else { 0 }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Probe $kind 'client' $a ''
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    $timedOut = -not $p.WaitForExit($timeoutMs)
    if ($timedOut) { Stop-Probe $p }
    $p.WaitForExit()
    $outText = $outTask.Result
    $errText = $errTask.Result
    $wall = $sw.Elapsed.TotalMilliseconds
    $r = [ordered]@{ wall = [math]::Round($wall, 1); exit = $(if ($timedOut) { 'timeout' } else { $p.ExitCode }); t0 = [math]::Round($t0, 1) }
    foreach ($l in ($outText -split "`n")) {
        $t = $l.Trim() -split ' '
        if ($t[0] -eq 'phase') { $r[$t[1]] = [double]$t[2] }
        elseif ($t[0] -eq 'stats') { for ($i = 1; $i -lt $t.Count; $i += 2) { $r[$t[$i]] = $t[$i + 1] } }
    }
    if ($p.ExitCode -ne 0) { $r['err'] = ($outText + $errText).Replace("`n", ' | ').Substring(0, [math]::Min(300, ($outText + $errText).Length)) }
    return $r
}

function Format-Map($m) { ($m.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ' ' }

function Get-ProcMem([Diagnostics.Process]$p) {
    $p.Refresh()
    return [ordered]@{
        wsKB = [int]($p.WorkingSet64 / 1KB); privKB = [int]($p.PrivateMemorySize64 / 1KB)
        threads = $p.Threads.Count; handles = $p.HandleCount; cpuMs = [int]$p.TotalProcessorTime.TotalMilliseconds
    }
}

$dotnetEnv = (Get-ChildItem env: | Where-Object Name -like 'DOTNET_*' | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ','
Write-Result ("# smallfp {0:s} affinity={1} reps={2} kinds={3} parts={4} net={5} env={6}" -f (Get-Date), $Affinity, $Reps, ($Kinds -join ','), ($Parts -join ','), "netsrv$NetSuffix", $dotnetEnv)

for ($rep = 1; $rep -le $Reps; $rep++) {
    foreach ($kind in $Kinds) {
        $u = "opc.tcp://localhost:$($port[$kind])"
        $tag = "$kind-$rep"
        if ($Parts -contains 'server') {
            # Cold (new PKI: certificate created) then warm (PKI reused) server starts.
            $pki = Join-Path $runDir "$tag-spki"
            foreach ($mode in 'cold', 'warm') {
                $load = Get-ForeignCpu
                $sw = [Diagnostics.Stopwatch]::StartNew()
                $sp = Start-Probe $kind 'server' @('--port', "$($port[$kind])", '--pki', $pki) ''
                try {
                    $phases = @{}
                    while (($line = Read-ProbeLine $sp) -ne $null) {
                        $t = $line.Trim() -split ' '
                        if ($t[0] -eq 'phase') { $phases[$t[1]] = $t[2] }
                        if ($t[0] -eq 'phase' -and $t[1] -eq 'started') { break }
                    }
                    if (-not $phases.ContainsKey('started')) { throw "server exited before started: $($sp.StandardError.ReadToEnd())" }
                    $started = $sw.Elapsed.TotalMilliseconds
                    # The .NET host reports started before the listener is bound; wait for the socket
                    # (a refused loopback connect costs ~2 s on Windows), then retry the probe until
                    # a session succeeds.
                    $listen = Wait-Listener $port[$kind] $sw $sp
                    $attempts = 0
                    do {
                        $attempts++
                        $c1 = Invoke-Client 'o6' $u $false (Join-Path $runDir "$tag-probe") 0 $sw
                    } while ($c1.exit -ne 0 -and -not $sp.HasExited -and $sw.ElapsedMilliseconds -lt 60000)
                    # First session = the moment the probe's session was activated, on the runner's
                    # timeline (probe start + its 'connected' phase); probeDoneMs includes probe shutdown.
                    $firstSession = $c1.t0 + $c1.connected
                    $probeDone = $sw.Elapsed.TotalMilliseconds
                    $c2 = Invoke-Client 'o6' $u $false (Join-Path $runDir "$tag-probe") 0 $sw
                    # A sample counts only if both probe sessions succeeded; summary.ps1 drops exit != 0.
                    $exit = if ($c1.exit -eq 0 -and $c2.exit -eq 0) { 0 } else { "probe1:$($c1.exit),probe2:$($c2.exit)" }
                    $m = Get-ProcMem $sp
                    $m['rt'] = Get-ServerStats $sp $kind
                    Write-Result ("server kind={0} rep={1} mode={2} load={3} exit={14} startedMs={4:F1} listenMs={12:F1} attempts={13} startedPhase={5} firstSessionMs={6:F1} probeDoneMs={15:F1} probe1Connect={7} probe2Connect={8} probe1Read={9} probe2Read={10} {11}" -f `
                        $kind, $rep, $mode, $load, $started, $phases['started'], $firstSession, `
                        [math]::Round($c1.connected - $c1.built, 1), [math]::Round($c2.connected - $c2.built, 1), [math]::Round($c1.read - $c1.connected, 1), [math]::Round($c2.read - $c2.connected, 1), (Format-Map $m), $listen, $attempts, $exit, $probeDone)
                }
                catch {
                    Write-Result ("server kind={0} rep={1} mode={2} exit=error err={3}" -f $kind, $rep, $mode, ($_.Exception.Message -replace '\s+', '_'))
                }
                finally {
                    Stop-Probe $sp
                }
                Start-Sleep -Milliseconds 300
            }
        }
    }
    if ($Parts -contains 'client') {
        # Every client kind against every (already warm) server kind, None and Basic256Sha256.
        foreach ($skind in $Kinds) {
            $u = "opc.tcp://localhost:$($port[$skind])"
            $sp = Start-Probe $skind 'server' @('--port', "$($port[$skind])", '--pki', (Join-Path $runDir "srv-$skind")) ''
            try {
                Wait-Started $sp
                Wait-Listener $port[$skind] ([Diagnostics.Stopwatch]::StartNew()) $sp | Out-Null
                Invoke-Client 'o6' $u $false (Join-Path $runDir 'warmup') 0 | Out-Null
                Invoke-Client 'o6' $u $false (Join-Path $runDir 'warmup') 0 | Out-Null
                foreach ($ckind in $Kinds) {
                    foreach ($sec in $false, $true) {
                        # One PKI per client kind, server kind, rep and policy, so every cold pass creates certificates.
                        $cpki = Join-Path $runDir "$ckind-$skind-cpki-$rep-$sec"
                        foreach ($mode in 'cold', 'warm') {
                            $load = Get-ForeignCpu
                            $r = Invoke-Client $ckind $u $sec $cpki 10
                            Write-Result ("client kind={0} server={1} rep={2} secure={3} mode={4} load={5} {6}" -f $ckind, $skind, $rep, $sec, $mode, $load, (Format-Map $r))
                        }
                    }
                }
            }
            finally {
                Stop-Probe $sp
            }
        }
    }
    if ($Parts -contains 'memory') {
        foreach ($kind in $Kinds) {
            # Server idle, with one session + 10-item subscription (1 s), and idle CPU over 20 s each.
            $u = "opc.tcp://localhost:$($port[$kind])"
            $sp = Start-Probe $kind 'server' @('--port', "$($port[$kind])", '--pki', (Join-Path $runDir "mem-$kind-$rep")) ''
            $cp = $null
            try {
                Wait-Started $sp
                Wait-Listener $port[$kind] ([Diagnostics.Stopwatch]::StartNew()) $sp | Out-Null
                Start-Sleep -Seconds 3
                $m0 = Get-ProcMem $sp
                Start-Sleep -Seconds 20
                $m1 = Get-ProcMem $sp
                $cp = Start-Probe $kind 'client' @('--url', $u, '--pki', (Join-Path $runDir "memc-$kind-$rep"), '--items', '10', '--stay', '40') ''
                $ready = $false
                while (($line = Read-ProbeLine $cp) -ne $null) { if ($line -eq 'ready') { $ready = $true; break } }
                if (-not $ready) { throw "memory client exited before ready ($($cp.ExitCode))" }
                Start-Sleep -Seconds 5
                $m2 = Get-ProcMem $sp
                $c2 = Get-ProcMem $cp
                Start-Sleep -Seconds 20
                $m3 = Get-ProcMem $sp
                $c3 = Get-ProcMem $cp
                $rt = Get-ServerStats $sp $kind 'stats'
                $rtgc = Get-ServerStats $sp $kind 'gc'
                $m4 = Get-ProcMem $sp
            }
            finally {
                Stop-Probe $cp
                Stop-Probe $sp
            }
            Write-Result ("memory kind={0} rep={1} idle: {2} | idleCpuMsPer20s={3} | 1session: {4} | sessCpuMsPer20s={5} | client: {6} clientCpuMsPer20s={7} | rt: {8} | afterGC: {9} wsAfterGcKB={10}" -f `
                $kind, $rep, (Format-Map $m0), ($m1.cpuMs - $m0.cpuMs), (Format-Map $m2), ($m3.cpuMs - $m2.cpuMs), (Format-Map $c2), ($c3.cpuMs - $c2.cpuMs), $rt, $rtgc, $m4.wsKB)
        }
    }
}
