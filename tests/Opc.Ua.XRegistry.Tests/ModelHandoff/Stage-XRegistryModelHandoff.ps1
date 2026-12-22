# SPDX-FileCopyrightText: Copyright (c) 2005-2026, OPC Federation AISBL
# SPDX-License-Identifier: MIT

#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Destination
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($Destination)
$repositoryRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\..'))
$separator = [IO.Path]::DirectorySeparatorChar
if ($root.TrimEnd($separator).Equals($repositoryRoot, [StringComparison]::OrdinalIgnoreCase) -or
    $root.StartsWith("$repositoryRoot$separator", [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Stage member specification artifacts outside the source checkout.'
}

[xml] $manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'provenance.xml') -Raw
foreach ($source in $manifest.ModelHandoff.Source) {
    foreach ($file in $source.File) {
        $relativePath = $file.Path.Replace('/', $separator)
        $path = Join-Path (Join-Path $root $source.Directory) $relativePath
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            $endpoint = "repos/$($source.Repository)/contents/$($file.Path)?ref=$($source.Revision)"
            $response = gh api $endpoint | ConvertFrom-Json
            if ($LASTEXITCODE -ne 0 -or $response.sha -ne $file.Blob -or $response.encoding -ne 'base64') {
                throw "Pinned artifact unavailable or changed: $endpoint"
            }
            $bytes = [Convert]::FromBase64String($response.content)
            [IO.Directory]::CreateDirectory((Split-Path -Parent $path)) | Out-Null
            $stream = [IO.File]::Open($path, [IO.FileMode]::CreateNew)
            try {
                $stream.Write($bytes)
            }
            finally {
                $stream.Dispose()
            }
        }

        $blob = git hash-object --no-filters -- $path
        if ($LASTEXITCODE -ne 0 -or $blob -ne $file.Blob) {
            throw "Git blob mismatch: $path"
        }
        if ($file.Sha256 -and (Get-FileHash -LiteralPath $path).Hash -ne $file.Sha256) {
            throw "SHA-256 mismatch: $path"
        }
        Write-Output $path
    }
}
