#!/usr/bin/env pwsh
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-DotNet {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    Write-Host "dotnet $($Arguments -join ' ')"
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE"
    }
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$artifactsDir = Join-Path $repoRoot 'artifacts'
$stagingDir = Join-Path $artifactsDir 'staging'

if (Test-Path $artifactsDir) {
    Remove-Item -LiteralPath $artifactsDir -Recurse -Force
}

New-Item -ItemType Directory -Path $artifactsDir -Force | Out-Null
New-Item -ItemType Directory -Path $stagingDir -Force | Out-Null

$rids = @('win-x64', 'osx-x64', 'osx-arm64', 'linux-x64', 'linux-arm64')

foreach ($rid in $rids) {
    Invoke-DotNet @('publish', '-c', 'Release', '-r', $rid, (Join-Path $repoRoot 'Shark.Server'))
    Invoke-DotNet @('publish', '-c', 'Release', '-r', $rid, (Join-Path $repoRoot 'Shark.Client'))
}

$plugins = @('Shark.SimpleAuth', 'Shark.Quic')
foreach ($plugin in $plugins) {
    $pluginStageDir = Join-Path $stagingDir $plugin
    Invoke-DotNet @('publish', '-c', 'Release', '-o', $pluginStageDir, (Join-Path $repoRoot $plugin))
}

Invoke-DotNet @('pack', '-c', 'Release', '-o', $artifactsDir, (Join-Path $repoRoot 'Shark.Client.Tool'))
Invoke-DotNet @('pack', '-c', 'Release', '-o', $artifactsDir, (Join-Path $repoRoot 'Shark.Server.Tool'))
Invoke-DotNet @('pack', '-c', 'Release', '-o', $artifactsDir, (Join-Path $repoRoot 'Shark.Commons'))

Add-Type -AssemblyName System.IO.Compression.FileSystem

# Plugin archives include their top-level <PluginName>/ directory so extracting into plugins/ works directly.
foreach ($plugin in $plugins) {
    $pluginStageDir = Join-Path $stagingDir $plugin
    $pluginOutPath = Join-Path $artifactsDir "$plugin.zip"
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $pluginStageDir,
        $pluginOutPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true
    )
}

foreach ($rid in $rids) {
    $serverPublishDir = Join-Path $repoRoot "Shark.Server/bin/Release/net10.0/$rid/publish"
    $serverZipPath = Join-Path $artifactsDir "shark-server-$rid.zip"
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $serverPublishDir,
        $serverZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )

    $clientPublishDir = Join-Path $repoRoot "Shark.Client/bin/Release/net10.0/$rid/publish"
    $clientZipPath = Join-Path $artifactsDir "shark-$rid.zip"
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $clientPublishDir,
        $clientZipPath,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $false
    )
}

Remove-Item -LiteralPath $stagingDir -Recurse -Force
Write-Host "Packaging complete. Artifacts written to $artifactsDir"
