# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

<#
.SYNOPSIS
    Creates the test certificates and certificate stores of the PQC samples.

.DESCRIPTION
    Runs the PqcCertificateTool (dotnet run) once per PKI variant. The tool creates the
    certificates with the certificate builder of the OPC UA stack and writes them as
    OPC UA directory certificate stores to <OutputPath>/<variant>/server and
    <OutputPath>/<variant>/client, cross-trusted so that the PqcServer and the PqcClient
    trust each other without accepting untrusted certificates automatically.

    The certificates are for testing only. The private keys are not password protected.

.PARAMETER Variant
    The PKI variant to create:
      self-signed  self-signed application and user certificates
      ca1          root CA -> application and user certificates
      ca2          root CA -> intermediate CA -> application and user certificates
      all          all of the above (default)

.PARAMETER Algorithm
    The key algorithms of the certificates, e.g. nistP384. Default: the algorithms of all
    security profiles of the samples.

.PARAMETER OutputPath
    The directory that receives the PKI variants. Default: the pki directory next to this script.

.PARAMETER Framework
    The target framework to run the tool with. Default: net10.0.

.PARAMETER Configuration
    The build configuration of the tool. Default: Debug.

.PARAMETER Force
    Replace a PKI variant that exists already. Without it an existing variant is an error.

.EXAMPLE
    powershell.exe -ExecutionPolicy Bypass -File .\New-PqcCertificates.ps1

.EXAMPLE
    powershell.exe -ExecutionPolicy Bypass -File .\New-PqcCertificates.ps1 -Variant ca2 -Force
#>
[CmdletBinding()]
param(
    [ValidateSet('self-signed', 'ca1', 'ca2', 'all')]
    [string] $Variant = 'all',

    [string[]] $Algorithm = @(),

    [string] $OutputPath = '',

    [string] $Framework = 'net10.0',

    [string] $Configuration = 'Debug',

    [switch] $Force
)

$ErrorActionPreference = 'Stop'

# $PSScriptRoot is not set yet when Windows PowerShell 5.1 binds the parameter defaults.
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrEmpty($OutputPath)) {
    $OutputPath = Join-Path $scriptRoot 'pki'
}

$project = Join-Path $scriptRoot 'PqcCertificateTool\PqcCertificateTool.csproj'

if ($Variant -eq 'all') {
    $variants = @('self-signed', 'ca1', 'ca2')
}
else {
    $variants = @($Variant)
}

Write-Host "Building $project ($Configuration, $Framework)"
& dotnet build $project -c $Configuration -f $Framework --nologo -v quiet
if ($LASTEXITCODE -ne 0) {
    throw "The build of the PqcCertificateTool failed with exit code $LASTEXITCODE."
}

foreach ($name in $variants) {
    $toolArguments = @('--output', $OutputPath, '--variant', $name)
    if ($Algorithm.Count -gt 0) {
        $toolArguments += @('--algorithm', ($Algorithm -join ','))
    }
    if ($Force) {
        $toolArguments += '--force'
    }

    & dotnet run --project $project -c $Configuration -f $Framework --no-build -- @toolArguments
    if ($LASTEXITCODE -ne 0) {
        throw "The PqcCertificateTool failed for variant '$name' with exit code $LASTEXITCODE."
    }
}

Write-Host "Done. Certificate stores are in $OutputPath"
