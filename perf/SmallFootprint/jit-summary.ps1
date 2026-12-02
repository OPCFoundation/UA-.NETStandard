# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

# Lists the methods the JIT compiles while the .NET probe server starts and serves its
# first session (DOTNET_JitDisasmSummary), grouped by namespace / type.
# Usage: pwsh jit-summary.ps1 -Server C:\smallfp\netsrv\SmallServer.exe -Out C:\smallfp\runs\jit-net.txt
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Out,
    [string]$Probe = 'C:\smallfp\o6\small_client.exe',
    [int]$Port = 4841,
    [string]$Client = ''
)
$ErrorActionPreference = 'Stop'
$env:DOTNET_JitStdOutFile = $Out
$env:DOTNET_JitDisasmSummary = '1'
try {
    if ($Client) {
        # Client mode: the server is already running; summarise the client's JIT work.
        & $Client --url "opc.tcp://localhost:$Port" --pki (Join-Path (Split-Path $Out) 'jit-cpki') --items 10 | Out-Null
    }
    else {
        $psi = [Diagnostics.ProcessStartInfo]::new($Server)
        foreach ($a in '--port', "$Port", '--pki', (Join-Path (Split-Path $Out) 'jit-spki')) { $psi.ArgumentList.Add($a) }
        $psi.RedirectStandardOutput = $true; $psi.RedirectStandardInput = $true; $psi.UseShellExecute = $false
        $p = [Diagnostics.Process]::Start($psi)
        Remove-Item env:DOTNET_JitStdOutFile, env:DOTNET_JitDisasmSummary
        $props = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties()
        while (-not ($props.GetActiveTcpListeners() | Where-Object Port -eq $Port)) { Start-Sleep -Milliseconds 5 }
        do { & $Probe --url "opc.tcp://localhost:$Port" --items 0 | Out-Null } while ($LASTEXITCODE -ne 0)
        Start-Sleep -Milliseconds 500
        $p.Kill(); $p.WaitForExit()
    }
}
finally {
    Remove-Item env:DOTNET_JitStdOutFile, env:DOTNET_JitDisasmSummary -ErrorAction SilentlyContinue
}

# Lines look like: "   1: JIT compiled Ns.Type:Method(args) [Tier0, IL size=12, code size=40]"
$methods = Get-Content $Out | Where-Object { $_ -match 'JIT compiled (\S+?):' } | ForEach-Object {
    $full = ($_ -replace '^.*JIT compiled ', '')
    $type = ($full -split ':')[0]
    $tier = if ($_ -match '\[([^,\]]+)') { $Matches[1] } else { '?' }
    [pscustomobject]@{ Type = $type; Ns = (($type -replace '\[.*', '') -split '\.')[0..2] -join '.'; Tier = $tier; Line = $full }
}
"methods: $($methods.Count)"
'--- by tier'; $methods | Group-Object Tier | Sort-Object Count -Descending | ForEach-Object { '{0,7} {1}' -f $_.Count, $_.Name }
'--- by namespace (3 parts)'; $methods | Group-Object Ns | Sort-Object Count -Descending | Select-Object -First 25 | ForEach-Object { '{0,7} {1}' -f $_.Count, $_.Name }
'--- by type'; $methods | Group-Object Type | Sort-Object Count -Descending | Select-Object -First 40 | ForEach-Object { '{0,7} {1}' -f $_.Count, $_.Name }
