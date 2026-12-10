#requires -Version 5.1
<#
.SYNOPSIS
    Downloads every external binary (DLL/EXE/ONNX/NuGet) that is not stored in the Git repository
    and checks it against build/dependencies.lock.json.

.DESCRIPTION
    The public repository contains source code only. Run this script once after cloning:

      powershell -ExecutionPolicy Bypass -File .\build\Get-Dependencies.ps1

    It fills third_party/ with:
      native/x64/ffmpeg         FFmpeg n9.0.2 GPL shared build (ffmpeg.exe, ffprobe.exe, av*.dll)
      native/x64/libvlc         LibVLC 3.0.24 (from the VideoLAN NuGet package, pruned)
      native/x64/mediainfo      MediaInfoLib 26.10 (from the MediaInfo NuGet package)
      native/models             ONNX models (plates, OCR, super-resolution, road objects, faces, Korean road)
      installer                 VC++ x64 redistributable bundled into the setup EXE
      nuget                     (-IncludeNuGet only) NuGet packages for air-gapped builds

    Every downloaded file is hashed (SHA-256) and compared with the lock file.
      - "pinned" entries come from fixed sources (nuget.org, dated FFmpeg builds, model release assets):
        a mismatch is an error.
      - "rolling" entries come from the aka.ms VC++ links, which Microsoft updates over time:
        a mismatch is only a warning.

.PARAMETER IncludeNuGet
    Also download the NuGet packages into third_party/nuget so that
    Build-Release.ps1 -Offline works on a machine without internet access.

.PARAMETER VerifyOnly
    Do not download anything; only check what is already in third_party/.

.PARAMETER Force
    Re-download payloads even when they are already present.

.PARAMETER AllowHashMismatch
    Turn pinned hash mismatches into warnings (use only if you trust the new upstream file).

.PARAMETER UpdateLock
    Maintainers only: rewrite build/dependencies.lock.json from the files currently in third_party/.
#>
[CmdletBinding()]
param(
    [switch]$IncludeNuGet,
    [switch]$VerifyOnly,
    [switch]$Force,
    [switch]$AllowHashMismatch,
    [switch]$UpdateLock
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
$thirdParty = Join-Path $root 'third_party'
$nugetDir = Join-Path $thirdParty 'nuget'
$lockPath = Join-Path $PSScriptRoot 'dependencies.lock.json'

function Write-Step([string]$message) { Write-Host "[deps] $message" -ForegroundColor Cyan }
function Write-Warn([string]$message) { Write-Host "[deps] WARNING: $message" -ForegroundColor Yellow }
function Write-Ok([string]$message) { Write-Host "[deps] $message" -ForegroundColor Green }

function Get-RelativePath([string]$fullPath) {
    return $fullPath.Substring($root.Length + 1).Replace('\', '/')
}

function Get-Sha256([string]$path) {
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

# "sharpgen.runtime.com.2.4.2-beta.nupkg" -> id "sharpgen.runtime.com", version "2.4.2-beta"
function Split-NupkgName([string]$fileName) {
    $parts = [IO.Path]::GetFileNameWithoutExtension($fileName).Split('.')
    for ($i = 1; $i -lt $parts.Length; $i++) {
        if ($parts[$i] -match '^\d') {
            return @{ Id = ($parts[0..($i - 1)] -join '.'); Version = ($parts[$i..($parts.Length - 1)] -join '.') }
        }
    }
    throw "Cannot parse NuGet package file name: $fileName"
}

# Files that are tracked in the lock file. LibVLC plugins (~250 files) are covered by the
# pinned NuGet source package, so only the two core LibVLC DLLs are listed individually.
function Get-TrackedNativeFiles {
    $files = @()
    foreach ($arch in @('x64')) {
        foreach ($sub in 'ffmpeg', 'mediainfo') {
            $dir = Join-Path $thirdParty "native\$arch\$sub"
            if (Test-Path $dir) { $files += Get-ChildItem $dir -File }
        }
        foreach ($name in 'libvlc.dll', 'libvlccore.dll') {
            $p = Join-Path $thirdParty "native\$arch\libvlc\$name"
            if (Test-Path $p) { $files += Get-Item $p }
        }
    }
    $modelsDir = Join-Path $thirdParty 'native\models'
    if (Test-Path $modelsDir) { $files += Get-ChildItem $modelsDir -File }
    $vcX64 = Join-Path $thirdParty 'installer\VC_redist.x64.exe'
    if (Test-Path $vcX64) { $files += Get-Item $vcX64 }
    return $files
}

function Get-SourceKind([string]$relativePath) {
    # Rolling source: the aka.ms VC++ redistributable links always serve the newest build.
    if ($relativePath -match '/installer/') { return 'rolling' }
    # Locally trained Korean traffic-violation ONNX models (not hosted on external upstreams).
    if ($relativePath -match '/native/models/ftv_kr_.*\.onnx$') { return 'local' }
    return 'pinned'
}

# ---------------------------------------------------------------- maintainer: rewrite lock
if ($UpdateLock) {
    $native = foreach ($f in Get-TrackedNativeFiles) {
        $rel = Get-RelativePath $f.FullName
        [ordered]@{ path = $rel; size = $f.Length; sha256 = (Get-Sha256 $f.FullName); source = (Get-SourceKind $rel) }
    }
    $packages = foreach ($f in Get-ChildItem $nugetDir -Filter '*.nupkg' -File | Sort-Object Name) {
        $n = Split-NupkgName $f.Name
        [ordered]@{ id = $n.Id; version = $n.Version; size = $f.Length; sha256 = (Get-Sha256 $f.FullName) }
    }
    $lock = [ordered]@{
        schema   = 'FreedomToVideo-dependency-lock/1'
        note     = 'Generated by build/Get-Dependencies.ps1 -UpdateLock. Do not edit by hand.'
        native   = @($native)
        nuget    = @($packages)
    }
    $json = $lock | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText($lockPath, $json + "`n", (New-Object Text.UTF8Encoding($false)))
    Write-Ok "Lock file written: $(@($native).Count) native files, $(@($packages).Count) NuGet packages -> $lockPath"
    return
}

if (-not (Test-Path $lockPath)) { throw "Lock file not found: $lockPath" }
$lock = Get-Content $lockPath -Raw -Encoding UTF8 | ConvertFrom-Json

# ---------------------------------------------------------------- 1. native payloads
if (-not $VerifyOnly) {
    Write-Step 'Downloading native payloads (FFmpeg, LibVLC, MediaInfo, ONNX models, VC++)'
    & (Join-Path $PSScriptRoot 'Prepare-Native.ps1') -Force:$Force
}

# ---------------------------------------------------------------- 2. NuGet packages (optional)
if ($IncludeNuGet -and -not $VerifyOnly) {
    New-Item -ItemType Directory -Force -Path $nugetDir | Out-Null
    foreach ($pkg in $lock.nuget) {
        $id = $pkg.id.ToLowerInvariant()
        $version = $pkg.version.ToLowerInvariant()
        $dest = Join-Path $nugetDir "$id.$version.nupkg"
        if (-not $Force -and (Test-Path $dest) -and ((Get-Item $dest).Length -eq $pkg.size)) { continue }
        $url = "https://api.nuget.org/v3-flatcontainer/$id/$version/$id.$version.nupkg"
        Write-Step "NuGet $id $version"
        $tmp = "$dest.download"
        Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing -TimeoutSec 900
        Move-Item $tmp $dest -Force
    }
}

# ---------------------------------------------------------------- 3. verification
Write-Step 'Verifying SHA-256 hashes against build/dependencies.lock.json'
$errors = New-Object System.Collections.Generic.List[string]
$warnings = 0
$verified = 0

foreach ($entry in $lock.native) {
    $path = Join-Path $root ($entry.path.Replace('/', '\'))
    if (-not (Test-Path $path)) {
        if ($entry.source -eq 'rolling') {
            Write-Warn "Not present (rolling source): $($entry.path)"
            $warnings++
        } elseif ($entry.source -eq 'local') {
            Write-Warn "Not present (local trained model): $($entry.path)"
            $warnings++
        } else {
            $errors.Add("Missing: $($entry.path)")
        }
        continue
    }
    $actual = Get-Sha256 $path
    if ($actual -eq $entry.sha256) { $verified++; continue }
    if ($entry.source -eq 'rolling') {
        Write-Warn "Hash differs (newer upstream VC++ build, still compatible): $($entry.path)"
        $warnings++
    } else {
        $errors.Add("Hash mismatch: $($entry.path)`n        expected $($entry.sha256)`n        actual   $actual")
    }
}

if ($IncludeNuGet -or ($VerifyOnly -and (Test-Path $nugetDir) -and (Get-ChildItem $nugetDir -Filter '*.nupkg' -File -ErrorAction SilentlyContinue))) {
    foreach ($pkg in $lock.nuget) {
        $path = Join-Path $nugetDir ("{0}.{1}.nupkg" -f $pkg.id.ToLowerInvariant(), $pkg.version.ToLowerInvariant())
        if (-not (Test-Path $path)) { $errors.Add("Missing NuGet package: $($pkg.id) $($pkg.version)"); continue }
        $actual = Get-Sha256 $path
        if ($actual -eq $pkg.sha256) { $verified++ } else { $errors.Add("Hash mismatch: NuGet $($pkg.id) $($pkg.version)") }
    }
}

if ($errors.Count -gt 0) {
    foreach ($e in $errors) { Write-Host "[deps] ERROR: $e" -ForegroundColor Red }
    if ($AllowHashMismatch -and -not ($errors | Where-Object { $_ -like 'Missing*' })) {
        Write-Warn "$($errors.Count) pinned mismatch(es) accepted because -AllowHashMismatch was given."
    } else {
        throw "[deps] $($errors.Count) dependency problem(s). See the errors above."
    }
}

Write-Ok "Done: $verified file(s) verified, $warnings warning(s)."
if ($warnings -gt 0) {
    Write-Host "[deps] Microsoft updates the VC++ redistributable behind its aka.ms links; newer builds are backward compatible." -ForegroundColor DarkGray
}
