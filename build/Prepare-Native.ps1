#requires -Version 5.1
<#
.SYNOPSIS
    Populates third_party/native with the exact native payloads used by every build.

.DESCRIPTION
    Offline-first: when the payload already exists it is verified and never downloaded.
    Use -Offline on an air-gapped build machine to make any download attempt a hard error.

    Layout:
      third_party/native/x64/ffmpeg     (FFmpeg 9 shared, x64)
      third_party/native/x64/libvlc     (LibVLC 3.0.24, pruned desktop playback plugins)
      third_party/native/x64/mediainfo
      third_party/installer             (VC++ x64 offline installer)
#>
[CmdletBinding()]
param(
    [switch]$Offline,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
$native = Join-Path $root 'third_party\native'
$installer = Join-Path $root 'third_party\installer'
$cache = Join-Path $root '.scratch\prepare'
New-Item -ItemType Directory -Force -Path $native, $installer, $cache | Out-Null

function Write-Step([string]$message) { Write-Host "[native] $message" -ForegroundColor Cyan }
function Fail([string]$message) { throw "[native] $message" }

function Download([string]$url, [string]$destination) {
    if ($Offline) { Fail "Offline mode: missing '$destination' and downloads are forbidden. Copy the payload from the offline bundle." }
    Write-Step "Downloading $url"
    Invoke-WebRequest -Uri $url -OutFile $destination -UseBasicParsing -TimeoutSec 900
}

function Ensure-Ffmpeg([string]$arch) {
    $dir = Join-Path $native "$arch\ffmpeg"
    $expected = if ($arch -eq 'x64') { 'avcodec-63.dll' } else { 'avcodec-60.dll' }
    if (-not $Force -and (Test-Path (Join-Path $dir 'ffmpeg.exe')) -and (Test-Path (Join-Path $dir 'ffprobe.exe')) -and (Test-Path (Join-Path $dir $expected))) {
        Write-Step "FFmpeg $arch already present"
        return
    }

    # x64 is pinned to a month-end BtbN autobuild (those are kept long-term; "latest" moves to new
    # FFmpeg versions and would break the avcodec-63 ABI FlyleafLib needs).
    # x86 "latest" has been frozen at n6.0-22-g549430e14d (2023-05-29) since that build.
    $url = if ($arch -eq 'x64') {
        'https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-10-31-12-59/ffmpeg-n9.0.2-39-g7adfbe40dc-win64-gpl-shared-9.0.zip'
    } else {
        'https://github.com/sudo-nautilus/FFmpeg-Builds-Win32/releases/download/latest/ffmpeg-n6.0-latest-win32-gpl-shared-6.0.zip'
    }
    $zip = Join-Path $cache "ffmpeg-$arch.zip"
    Download $url $zip
    $extract = Join-Path $cache "ffmpeg-$arch"
    if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
    Expand-Archive -LiteralPath $zip -DestinationPath $extract -Force
    $bin = Get-ChildItem $extract -Recurse -Directory | Where-Object { $_.Name -eq 'bin' } | Select-Object -First 1
    if ($null -eq $bin) { Fail "FFmpeg archive did not contain a bin directory." }
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Copy-Item (Join-Path $bin.FullName '*') $dir -Force
    # ffplay (SDL player) is never used by the app; keep the payload lean.
    Remove-Item (Join-Path $dir 'ffplay.exe') -Force -ErrorAction SilentlyContinue
    $license = Get-ChildItem $extract -Recurse -Filter 'LICENSE.txt' | Select-Object -First 1
    if ($license) { Copy-Item $license.FullName (Join-Path $dir 'FFMPEG-LICENSE.txt') -Force }
    Remove-Item $bin.FullName -Recurse -Force -ErrorAction SilentlyContinue
    Write-Step "FFmpeg $arch installed"
}

function Optimize-VlcPayload([string]$dir) {
    if (-not (Test-Path $dir)) { return }
    foreach ($relDir in @(
        'include', 'lua', 'hrtfs',
        'plugins\access_output', 'plugins\stream_out', 'plugins\mux',
        'plugins\visualization', 'plugins\services_discovery', 'plugins\video_splitter',
        'plugins\keystore', 'plugins\lua'
    )) {
        $p = Join-Path $dir $relDir
        if (Test-Path $p) { Remove-Item $p -Recurse -Force }
    }
    Get-ChildItem $dir -Filter '*.lib' -File -ErrorAction SilentlyContinue | Remove-Item -Force
    foreach ($jar in Get-ChildItem (Join-Path $dir 'plugins') -Filter '*.jar' -Recurse -File -ErrorAction SilentlyContinue) {
        Remove-Item $jar.FullName -Force
    }
    $unusedPlugins = @(
        'access\libaccess_srt_plugin.dll', 'access\librist_plugin.dll', 'access\libdcp_plugin.dll',
        'access\liblibbluray_plugin.dll', 'access\libsftp_plugin.dll', 'access\libcdda_plugin.dll',
        'access\libdtv_plugin.dll', 'access\librtp_plugin.dll', 'access\liblive555_plugin.dll',
        'access\libdvdnav_plugin.dll', 'access\libdvdread_plugin.dll', 'access\libnfs_plugin.dll',
        'access\libsmb_plugin.dll', 'access\libftp_plugin.dll', 'access\libhttp_plugin.dll',
        'access\libhttps_plugin.dll', 'access\libvnc_plugin.dll', 'access\libaccess_mms_plugin.dll',
        'access\libvcd_plugin.dll', 'access\librtsp_plugin.dll',
        'misc\libgnutls_plugin.dll',
        'demux\libadaptive_plugin.dll', 'demux\libgme_plugin.dll', 'demux\libmod_plugin.dll',
        'demux\libmpc_plugin.dll', 'demux\libsid_plugin.dll',
        'meta_engine\libtaglib_plugin.dll',
        'audio_filter\libspatialaudio_plugin.dll',
        'stream_extractor\libarchive_plugin.dll',
        'video_output\libcaca_plugin.dll', 'video_output\libglwin32_plugin.dll', 'video_output\libgl_plugin.dll',
        'video_output\libwgl_plugin.dll', 'video_output\libglinterop_dxva2_plugin.dll', 'video_output\libdirect3d9_plugin.dll',
        'video_output\libdirectdraw_plugin.dll', 'video_output\libwingdi_plugin.dll', 'video_output\libflaschen_plugin.dll',
        'spu\libremoteosd_plugin.dll', 'spu\librss_plugin.dll', 'spu\libmosaic_plugin.dll',
        'spu\libaudiobargraph_v_plugin.dll', 'spu\liblogo_plugin.dll', 'spu\libmarq_plugin.dll',
        'video_filter\libanaglyph_plugin.dll', 'video_filter\libball_plugin.dll', 'video_filter\libbluescreen_plugin.dll',
        'video_filter\liboldmovie_plugin.dll', 'video_filter\libpsychedelic_plugin.dll', 'video_filter\libpuzzle_plugin.dll',
        'video_filter\libripple_plugin.dll', 'video_filter\libvhs_plugin.dll', 'video_filter\libwave_plugin.dll',
        'codec\libx264_plugin.dll', 'codec\libx26410b_plugin.dll', 'codec\libx265_plugin.dll',
        'codec\libaom_plugin.dll', 'codec\liblibass_plugin.dll', 'codec\libzvbi_plugin.dll',
        'codec\libschroedinger_plugin.dll', 'codec\libtheora_plugin.dll',
        'codec\libtwolame_plugin.dll', 'codec\libshine_plugin.dll', 'codec\libkate_plugin.dll',
        'codec\libfluidsynth_plugin.dll'
    )
    foreach ($rel in $unusedPlugins) {
        $fp = Join-Path (Join-Path $dir 'plugins') $rel
        if (Test-Path $fp) { Remove-Item $fp -Force }
    }
}

function Optimize-MediaInfoPayload([string]$dir) {
    if (-not (Test-Path $dir)) { return }
    # libcrypto statically imports brotli*.dll on x64; keep libmediainfo + libcrypto + brotli and drop network-only curl/ssl/ssh2.
    Get-ChildItem $dir -File -ErrorAction SilentlyContinue | Where-Object {
        $_.Name -match '^(libcurl|libssl|libssh2).*\.dll$'
    } | Remove-Item -Force
}

function Ensure-Vlc([string]$arch) {
    $dir = Join-Path $native "$arch\libvlc"
    if (-not $Force -and (Test-Path (Join-Path $dir 'libvlc.dll')) -and (Test-Path (Join-Path $dir 'plugins'))) {
        Optimize-VlcPayload $dir
        Write-Step "LibVLC $arch already present (pruned)"
        return
    }

    $pkgRoot = Join-Path $env:USERPROFILE ".nuget\packages\videolan.libvlc.windows\3.0.24"
    $source = Join-Path $pkgRoot "build\$arch"
    if (-not (Test-Path $source)) {
        $nupkg = Join-Path $cache 'videolan.libvlc.windows.3.0.24.nupkg'
        if (-not (Test-Path $nupkg)) { Download 'https://api.nuget.org/v3-flatcontainer/videolan.libvlc.windows/3.0.24/videolan.libvlc.windows.3.0.24.nupkg' $nupkg }
        $zip = Join-Path $cache 'vlc.zip'
        Copy-Item $nupkg $zip -Force
        $extract = Join-Path $cache 'vlc'
        if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
        Expand-Archive -LiteralPath $zip -DestinationPath $extract -Force
        $source = Join-Path $extract "build\$arch"
    }
    if (-not (Test-Path $source)) { Fail "LibVLC $arch payload was not found. Check the NuGet cache or the offline bundle." }
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    Copy-Item $source $dir -Recurse -Force
    Optimize-VlcPayload $dir
    Write-Step "LibVLC $arch installed"
}

function Ensure-MediaInfo([string]$arch) {
    $dir = Join-Path $native "$arch\mediainfo"
    if (-not $Force -and (Test-Path (Join-Path $dir 'libmediainfo.dll'))) {
        Optimize-MediaInfoPayload $dir
        Write-Step "MediaInfo $arch already present (pruned)"
        return
    }

    $source = Join-Path $env:USERPROFILE ".nuget\packages\mediainfo.core.native\26.10.0\runtimes\win-$arch\native"
    if (-not (Test-Path $source)) {
        $nupkg = Join-Path $cache 'mediainfo.core.native.26.10.0.nupkg'
        if (-not (Test-Path $nupkg)) { Download 'https://api.nuget.org/v3-flatcontainer/mediainfo.core.native/26.10.0/mediainfo.core.native.26.10.0.nupkg' $nupkg }
        $zip = Join-Path $cache 'mediainfo.zip'
        Copy-Item $nupkg $zip -Force
        $extract = Join-Path $cache 'mediainfo'
        if (Test-Path $extract) { Remove-Item $extract -Recurse -Force }
        Expand-Archive -LiteralPath $zip -DestinationPath $extract -Force
        $source = Join-Path $extract "runtimes\win-$arch\native"
    }
    if (-not (Test-Path $source)) { Fail "MediaInfo $arch payload was not found. Check the NuGet cache or the offline bundle." }
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    Copy-Item $source $dir -Recurse -Force
    Optimize-MediaInfoPayload $dir
    Write-Step "MediaInfo $arch installed"
}

function Ensure-Redist([string]$name, [string]$url) {
    $path = Join-Path $installer $name
    if (-not $Force -and (Test-Path $path) -and ((Get-Item $path).Length -gt 1MB)) {
        Write-Step "$name already present"
        return
    }
    Download $url $path
    Write-Step "$name downloaded"
}

function Ensure-AiModels {
    $dir = Join-Path $native 'models'
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $models = @(
        @{ File = 'yolo-v9-t-512-license-plates-end2end.onnx'; Url = 'https://github.com/ankandrew/open-image-models/releases/download/assets/yolo-v9-t-512-license-plates-end2end.onnx'; MinBytes = 100KB },
        @{ File = 'realesr_general_x4v3.onnx'; Url = 'https://huggingface.co/openpixels-app/browser-models/resolve/main/realesr_general_x4v3.onnx'; MinBytes = 100KB },
        @{ File = 'korean_ppocrv5_mobile_rec.onnx'; Url = 'https://huggingface.co/monkt/paddleocr-onnx/resolve/main/languages/korean/rec.onnx'; MinBytes = 1MB },
        @{ File = 'korean_ppocrv5_dict.txt'; Url = 'https://huggingface.co/monkt/paddleocr-onnx/resolve/main/languages/korean/dict.txt'; MinBytes = 10KB },
        @{ File = 'yolox_nano.onnx'; Url = 'https://github.com/Megvii-BaseDetection/YOLOX/releases/download/0.1.1rc0/yolox_nano.onnx'; MinBytes = 1MB },
        @{ File = 'face_detection_yunet_2023mar.onnx'; Url = 'https://media.githubusercontent.com/media/opencv/opencv_zoo/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx'; MinBytes = 150KB },
        @{ File = 'ftv_kr_road.onnx'; Url = 'https://github.com/npr05324/FreedomToVideo/releases/download/models-v3/ftv_kr_road.onnx'; MinBytes = 5MB },
        @{ File = 'ftv_kr_road_scene.onnx'; Url = 'https://github.com/npr05324/FreedomToVideo/releases/download/models-v6/ftv_kr_road_scene.onnx'; MinBytes = 1MB },
        @{ File = 'ftv_kr_road_scene_int8.onnx'; Url = 'https://github.com/npr05324/FreedomToVideo/releases/download/models-v6/ftv_kr_road_scene_int8.onnx'; MinBytes = 1MB },
        @{ File = 'ftv_kr_road_debris.onnx'; Url = 'https://github.com/npr05324/FreedomToVideo/releases/download/models-v3/ftv_kr_road_debris.onnx'; MinBytes = 5MB },
        @{ File = 'ftv_kr_road_landmark.onnx'; Url = 'https://github.com/npr05324/FreedomToVideo/releases/download/models-v3/ftv_kr_road_landmark.onnx'; MinBytes = 5MB },
        @{ File = 'ftv_kr_cargo_hazard.onnx'; Url = 'https://github.com/npr05324/FreedomToVideo/releases/download/models-v3/ftv_kr_cargo_hazard.onnx'; MinBytes = 5MB }
    )
    foreach ($m in $models) {
        $dest = Join-Path $dir $m.File
        if (-not $Force -and (Test-Path $dest) -and ((Get-Item $dest).Length -gt $m.MinBytes)) {
            Write-Step "AI model $($m.File) already present"
            continue
        }
        Download $m.Url $dest
        Write-Step "AI model $($m.File) installed"
    }
}

Ensure-Ffmpeg 'x64'
Ensure-Vlc 'x64'
Ensure-MediaInfo 'x64'
Ensure-AiModels

Ensure-Redist 'VC_redist.x64.exe' 'https://aka.ms/vs/17/release/vc_redist.x64.exe'

# Integrity checks: fail early rather than producing a broken installer.
$required = @(
    'x64\ffmpeg\ffmpeg.exe',
    'x64\ffmpeg\ffprobe.exe',
    'x64\ffmpeg\avcodec-63.dll',
    'x64\libvlc\libvlc.dll',
    'x64\mediainfo\libmediainfo.dll',
    'models\yolo-v9-t-512-license-plates-end2end.onnx',
    'models\realesr_general_x4v3.onnx',
    'models\korean_ppocrv5_mobile_rec.onnx',
    'models\korean_ppocrv5_dict.txt',
    'models\yolox_nano.onnx',
    'models\face_detection_yunet_2023mar.onnx',
    'models\ftv_kr_road.onnx',
    'models\ftv_kr_road_scene.onnx',
    'models\ftv_kr_road_scene_int8.onnx',
    'models\ftv_kr_road_debris.onnx',
    'models\ftv_kr_road_landmark.onnx',
    'models\ftv_kr_cargo_hazard.onnx',
    '..\installer\VC_redist.x64.exe'
)
foreach ($relative in $required) {
    $path = Join-Path $native $relative
    if (-not (Test-Path $path)) { Fail "Required native payload missing: $path" }
}

Write-Step "All native payloads verified under $native"
