#requires -Version 5.1
<#
.SYNOPSIS
    Runs automated verification for all 11 video forensics & academic reference modules
    (turn-signal FFT, lane crossing, red-light sync, homography 54 km/h, lens undistortion,
    multi-frame stacking, Wiener deblurring, audio shock/horn peaks, temporal integrity,
    privacy redaction PNG/MP4, reference PDF export, and academic citation catalog).
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'x86')]
    [string]$Arch = 'x64'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$runnerDir = Join-Path $root 'tests\forensics\Runner'
$runnerProj = Join-Path $runnerDir 'ForensicSuiteRunner.csproj'
$nugetSource = Join-Path $root 'third_party\nuget'

Write-Host "[ForensicSuite] Restoring & building Runner ($Arch Release, offline NuGet)..." -ForegroundColor Cyan
dotnet restore $runnerProj -p:Platform=$Arch --source $nugetSource
if ($LASTEXITCODE -ne 0) { throw "Runner restore failed ($LASTEXITCODE)" }

dotnet build $runnerProj -p:Platform=$Arch -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw "Runner build failed ($LASTEXITCODE)" }

$exe = Join-Path $runnerDir "bin\$Arch\Release\net10.0-windows\ForensicSuiteRunner.exe"
if (-not (Test-Path $exe)) { throw "Benchmark executable missing: $exe" }

& $exe
if ($LASTEXITCODE -ne 0) { throw "ForensicSuite failed with exit code $LASTEXITCODE" }
