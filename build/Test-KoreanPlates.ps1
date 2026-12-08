#requires -Version 5.1
<#
.SYNOPSIS
    Runs the offline Korean license plate detection, enhancement, and OCR benchmark
    against the public government specimen or a local, labeled dataset.
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'x86')]
    [string]$Arch = 'x64',
    [string]$OutputDir = '',
    [string]$DatasetDir = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$runnerDir = Join-Path $root 'tests\korean_plates\Runner'
$runnerProj = Join-Path $runnerDir 'KoreanPlateBenchmark.csproj'
$nugetSource = Join-Path $root 'third_party\nuget'
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root ".scratch\korean_plate_bench_$Arch"
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

Write-Host "[KoreanPlateBench] Restoring & building Runner ($Arch Release, offline NuGet)..." -ForegroundColor Cyan
dotnet restore $runnerProj -p:Platform=$Arch --source $nugetSource
if ($LASTEXITCODE -ne 0) { throw "Runner restore failed ($LASTEXITCODE)" }

dotnet build $runnerProj -p:Platform=$Arch -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "Runner build failed ($LASTEXITCODE)" }

$exe = Join-Path $runnerDir "bin\$Arch\Release\net10.0-windows\KoreanPlateBenchmark.exe"
if (-not (Test-Path $exe)) { throw "Benchmark executable missing: $exe" }

$runnerArgs = @($OutputDir)
if (-not [string]::IsNullOrWhiteSpace($DatasetDir)) {
    $runnerArgs += (Resolve-Path -LiteralPath $DatasetDir).Path
}
Write-Host "[KoreanPlateBench] Running benchmark..." -ForegroundColor Cyan
& $exe @runnerArgs
if ($LASTEXITCODE -ne 0) { throw "Benchmark failed with exit code $LASTEXITCODE" }
