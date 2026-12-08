#requires -Version 5.1
<#
.SYNOPSIS
    Runs end-to-end empirical profiling & verification on real dashcam videos.
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'x86')]
    [string]$Arch = 'x64',
    [string]$SamplesDir = '',
    [string]$OutputJson = '',
    [switch]$Downscale4k,
    [switch]$AllowFailures
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($SamplesDir)) {
    $SamplesDir = Join-Path $root '.scratch\dashcam_samples'
}
if ([string]::IsNullOrWhiteSpace($OutputJson)) {
    $OutputJson = Join-Path $root ".scratch\profile_$Arch.json"
}

$runnerDir = Join-Path $root 'tests\profiling\Runner'
$runnerProj = Join-Path $runnerDir 'DashcamProfileRunner.csproj'
$nugetSource = Join-Path $root 'third_party\nuget'

Write-Host "[DashcamProfile] Restoring & building Runner ($Arch Release, offline NuGet)..." -ForegroundColor Cyan
dotnet restore $runnerProj -p:Platform=$Arch --source $nugetSource
if ($LASTEXITCODE -ne 0) { throw "Runner restore failed ($LASTEXITCODE)" }

dotnet build $runnerProj -p:Platform=$Arch -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "Runner build failed ($LASTEXITCODE)" }

$exe = Join-Path $runnerDir "bin\$Arch\Release\net10.0-windows\DashcamProfileRunner.exe"
if (-not (Test-Path $exe)) { throw "Profiler executable missing: $exe" }

$runnerArgs = @($SamplesDir, $OutputJson)
if ($Downscale4k) { $runnerArgs += '--downscale-4k' }

& $exe @runnerArgs
$code = $LASTEXITCODE
if (-not $AllowFailures -and $code -ne 0) {
    throw "DashcamProfile failed with exit code $code"
}
exit 0
