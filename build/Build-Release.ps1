#requires -Version 5.1
<#
.SYNOPSIS
    One-command release build for 영상에 자유를 (Freedom to Video).

.DESCRIPTION
    Produces (64-bit x64 distribution):
      artifacts/publish/x64                 x64 application + x64 natives
      artifacts/sbom/sbom.json              CycloneDX 1.5 JSON (NuGet + native)
      artifacts/sbom/sbom.xml               CycloneDX 1.5 XML
      artifacts/sbom/sbom-x64.{json,xml,pdf}
      artifacts/sbom/SBOM_Report_영상에자유를.pdf
      artifacts/installer/FreedomToVideo_Setup.exe
      artifacts/installer/FreedomToVideo_Test_x64.exe
      artifacts/SHA256SUMS.txt

    The setup embeds the self-contained .NET Desktop Runtime for x64
    and the offline VC++ x64 redistributable. No network access is required on the target PC.

.PARAMETER Offline
    Never download anything. Uses third_party/native, third_party/nuget and
    third_party/installer only. Fails early if a payload is missing.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Version = '1.0.0',
    [switch]$Offline,
    [switch]$SkipInstaller,
    [switch]$SkipSbom,
    [switch]$Clean
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$publishRoot = Join-Path $artifacts 'publish'
$sbomDir = Join-Path $artifacts 'sbom'
$installerOut = Join-Path $artifacts 'installer'
$nugetOffline = Join-Path $root 'third_party\nuget'
$sbomPdfAsciiAbs = Join-Path $sbomDir 'SBOM_Report_FreedomToVideo.pdf'
$sbomPdfKoreanAbs = Join-Path $sbomDir 'SBOM_Report_영상에자유를.pdf'

# Use relative paths for every external process argument. Windows PowerShell 5.1
# converts absolute Korean paths to the OEM code page when starting some native
# tools (dotnet/ISCC); relative ASCII arguments avoid that failure mode.
$solutionRel = 'FreedomToVideo.sln'
$appProjectRel = 'src\FreedomToVideo.App\FreedomToVideo.App.csproj'
$sbomProjectRel = 'src\FreedomToVideo.SbomTool\FreedomToVideo.SbomTool.csproj'
$assetsRel = 'src\FreedomToVideo.App\obj\project.assets.json'
$nativeManifestRel = 'build\native-dependencies.json'
$issRel = 'build\Installer.iss'

function Write-Step([string]$message) { Write-Host "`n==> $message" -ForegroundColor Cyan }
function Write-Warn([string]$message) { Write-Host "[warn] $message" -ForegroundColor Yellow }

function Get-DotNet {
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }
    $candidates = @(
        (Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'dotnet\dotnet.exe')
    )
    foreach ($candidate in $candidates) { if ($candidate -and (Test-Path $candidate)) { return $candidate } }
    throw 'The .NET SDK (dotnet.exe) was not found.'
}

$dotnet = Get-DotNet
Push-Location $root
try {
    Write-Host @"
============================================================
 영상에 자유를 / Freedom to Video - Release Build
 Version    : $Version
 Offline    : $Offline
 Dotnet     : $dotnet
============================================================
"@ -ForegroundColor Green

    if ($Clean -and (Test-Path $artifacts)) {
        Write-Step 'Cleaning artifacts'
        Remove-Item $artifacts -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $publishRoot, $sbomDir, $installerOut | Out-Null

    Write-Step 'Verifying native payloads (offline installers included)'
    & (Join-Path $PSScriptRoot 'Prepare-Native.ps1') -Offline:$Offline

    if ($Offline -and -not (Test-Path (Join-Path $nugetOffline 'flyleaflib.3.11.13.nupkg'))) {
        throw "Offline NuGet bundle not found: $nugetOffline"
    }

    Write-Step 'Restoring solution'
    $restoreArgs = @($solutionRel, '-p:SelfContained=true', '--nologo')
    if ($Offline) { $restoreArgs += @('--configfile', 'build\NuGet.Offline.config') }
    & $dotnet restore @restoreArgs
    if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed.' }

    Write-Step 'Building SBOM generator'
    $sbomArgs = @($sbomProjectRel, '-c', 'Release', '--nologo')
    if ($Offline) { $sbomArgs += '--no-restore' }
    & $dotnet build @sbomArgs
    if ($LASTEXITCODE -ne 0) { throw 'SBOM tool build failed.' }

    $staleX86Publish = Join-Path $publishRoot 'x86'
    if (Test-Path $staleX86Publish) { Remove-Item $staleX86Publish -Recurse -Force }
    Get-ChildItem $sbomDir -Filter 'sbom-x86.*' -File -ErrorAction SilentlyContinue | Remove-Item -Force

    foreach ($arch in @('x64')) {
        Write-Step "Publishing $arch application"
        $rid = 'win-x64'
        $outDirAbs = Join-Path $publishRoot $arch
        $outDirRel = "artifacts\publish\$arch"
        if (Test-Path $outDirAbs) { Remove-Item $outDirAbs -Recurse -Force }

        $publishArgs = @(
            'publish', $appProjectRel,
            '-c', $Configuration,
            "-p:Platform=$arch",
            '-r', $rid,
            '--self-contained', 'true',
            '--no-restore',
            "-p:Version=$Version",
            "-p:FileVersion=$Version.0",
            "-p:AssemblyVersion=$Version.0",
            '-p:DebugType=none',
            '-p:DebugSymbols=false',
            '-p:AllowedReferenceRelatedFileExtensions=none',
            '-p:PublishSingleFile=false',
            '-p:PublishTrimmed=false',
            '-p:PublishReadyToRun=false',
            '-o', $outDirRel,
            '--nologo'
        )
        & $dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish $arch failed." }

        # Remove duplicate root-level MediaInfo natives (loaded cleanly from runtime/native/$arch/mediainfo/)
        Get-ChildItem $outDirAbs -File -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -match '^(libmediainfo|libcrypto|libssl|libcurl|libssh2|brotli).*\.dll$'
        } | Remove-Item -Force

        # Remove symbols, doc XMLs, unused import .lib files, and non-app satellite locale folders
        Get-ChildItem $outDirAbs -Include '*.pdb','*.xml','*.lib' -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force
        # Ensure proprietary DirectML.dll is never redistributed in packaged output (use Windows OS System32 inbox DirectML.dll)
        $localDml = Join-Path $outDirAbs 'DirectML.dll'
        if (Test-Path $localDml) { Remove-Item -Force $localDml }
        $keepDirs = @('Assets', 'licenses', 'logs', 'runtime', 'ko-KR', 'ko', 'en-US', 'en')
        Get-ChildItem $outDirAbs -Directory -ErrorAction SilentlyContinue | Where-Object {
            $_.Name -notin $keepDirs
        } | Remove-Item -Recurse -Force

        # Strictly reject any test datasets / fixtures accidentally landing in the packaged app
        $forbiddenTestFiles = Get-ChildItem $outDirAbs -Recurse -File -ErrorAction SilentlyContinue | Where-Object {
            $_.FullName -match '\\(tests|samples|\.scratch)\\' -or
            $_.Name -match '^(synth_face|anonymized-road\.png|reflective-specimen\.png|manifest\.json|\d{2}_(closeup|scene|degraded)_)'
        }
        if ($forbiddenTestFiles) {
            $names = ($forbiddenTestFiles | Select-Object -First 5 -ExpandProperty FullName) -join '; '
            throw "Package cleanliness check failed: test dataset found in $outDirAbs -> $names"
        }

        if (-not (Test-Path (Join-Path $outDirAbs 'FreedomToVideo.exe'))) { throw "Missing FreedomToVideo.exe in $outDirAbs" }
        foreach ($runtimeFile in @('coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'PresentationFramework.dll')) {
            if (-not (Test-Path (Join-Path $outDirAbs $runtimeFile))) { throw "Missing bundled .NET file $runtimeFile in $outDirAbs" }
        }
        if (-not (Test-Path (Join-Path $outDirAbs "runtime\native\$arch\ffmpeg\ffprobe.exe"))) { throw "Missing bundled FFmpeg in $outDirAbs" }
        if (-not (Test-Path (Join-Path $outDirAbs "runtime\native\$arch\libvlc\libvlc.dll"))) { throw "Missing bundled LibVLC in $outDirAbs" }
        if (-not (Test-Path (Join-Path $outDirAbs "runtime\native\$arch\mediainfo\libmediainfo.dll"))) { throw "Missing bundled MediaInfo in $outDirAbs" }
        if (-not (Test-Path (Join-Path $outDirAbs 'onnxruntime.dll'))) { throw "Missing onnxruntime.dll in $outDirAbs" }
        if (Test-Path (Join-Path $outDirAbs 'DirectML.dll')) { throw "License policy violation: bundled DirectML.dll must not be shipped in $outDirAbs" }
        foreach ($mdl in @('yolo-v9-t-512-license-plates-end2end.onnx','realesr_general_x4v3.onnx','korean_ppocrv5_mobile_rec.onnx','korean_ppocrv5_dict.txt','yolox_nano.onnx','face_detection_yunet_2023mar.onnx')) {
            if (-not (Test-Path (Join-Path $outDirAbs "runtime\models\$mdl"))) { throw "Missing bundled AI model $mdl in $outDirAbs" }
        }
        $bundledKrModels = 0
        foreach ($mdl in @('ftv_kr_road.onnx','ftv_kr_road_scene.onnx','ftv_kr_road_debris.onnx','ftv_kr_road_landmark.onnx','ftv_kr_cargo_hazard.onnx')) {
            $srcKr = Join-Path $root "third_party\native\models\$mdl"
            if (Test-Path $srcKr) {
                if (-not (Test-Path (Join-Path $outDirAbs "runtime\models\$mdl"))) { throw "Missing bundled Korean road AI model $mdl in $outDirAbs" }
                $bundledKrModels++
            }
        }
        Write-Step "Verified $bundledKrModels Korean traffic-violation AI model(s) in $outDirAbs\runtime\models"
    }

    if (-not $SkipSbom) {
        Write-Step 'Generating CycloneDX SBOM and PDF report'

        # Optional upstream CycloneDX CLI. The built-in generator is authoritative for
        # native components and works completely offline.
        $cliJsonRel = $null
        try {
            $localCli = Join-Path $root '.tools\cyclonedx\dotnet-CycloneDX.exe'
            if (-not $Offline -and (Test-Path $localCli)) {
                # The CLI starts dotnet.exe itself; it is not on PATH on a clean build PC.
                $env:PATH = (Join-Path $env:ProgramFiles 'dotnet') + ';' + $env:PATH
                New-Item -ItemType Directory -Force -Path (Join-Path $sbomDir 'cyclonedx-cli') | Out-Null
                & $localCli $solutionRel -o 'artifacts\sbom\cyclonedx-cli' -fn 'bom.json' -F Json -spv 1.5 -sv $Version -dpr
                if ($LASTEXITCODE -eq 0 -and (Test-Path (Join-Path $sbomDir 'cyclonedx-cli\bom.json'))) {
                    $cliJsonRel = 'artifacts\sbom\cyclonedx-cli\bom.json'
                }
            } elseif (-not $Offline) {
                & $dotnet tool restore --tool-manifest '.config\dotnet-tools.json' 2>$null | Out-Null
                if ($LASTEXITCODE -eq 0) {
                    New-Item -ItemType Directory -Force -Path (Join-Path $sbomDir 'cyclonedx-cli') | Out-Null
                    & $dotnet tool run cyclonedx -- $solutionRel -o 'artifacts\sbom\cyclonedx-cli' -j -x 2>$null | Out-Null
                    if (Test-Path (Join-Path $sbomDir 'cyclonedx-cli\bom.json')) {
                        $cliJsonRel = 'artifacts\sbom\cyclonedx-cli\bom.json'
                    }
                }
            }
        } catch {
            Write-Warn 'CycloneDX CLI unavailable; using the built-in offline generator.'
        }

        if (-not (Test-Path $assetsRel)) { throw "project.assets.json not found: $assetsRel" }
        $sbomArgs = @(
            'run', '--project', $sbomProjectRel, '-c', 'Release', '--no-build', '--',
            '--assets', $assetsRel,
            '--native', $nativeManifestRel,
            '--json', 'artifacts\sbom\sbom.json',
            '--xml', 'artifacts\sbom\sbom.xml',
            '--output', 'artifacts\sbom\SBOM_Report_FreedomToVideo.pdf',
            '--version', $Version
        )
        if ($cliJsonRel) {
            $sbomArgs += @('--input', $cliJsonRel)
            Write-Step "Merging CycloneDX CLI output: $cliJsonRel"
        }
        & $dotnet @sbomArgs
        if ($LASTEXITCODE -ne 0) { throw 'SBOM generation failed.' }

        if (Test-Path $sbomPdfAsciiAbs) { Move-Item $sbomPdfAsciiAbs $sbomPdfKoreanAbs -Force }
        if (-not (Test-Path $sbomPdfKoreanAbs)) { throw "SBOM PDF not found: $sbomPdfKoreanAbs" }

        foreach ($arch in @('x64')) {
            & $dotnet run --project $sbomProjectRel -c Release --no-build -- `
                --assets $assetsRel --native $nativeManifestRel --version $Version --architecture $arch `
                --json "artifacts/sbom/sbom-$arch.json" --xml "artifacts/sbom/sbom-$arch.xml" `
                --output "artifacts/sbom/sbom-$arch.pdf"
            if ($LASTEXITCODE -ne 0) { throw "SBOM generation failed for $arch." }

            Copy-Item (Join-Path $sbomDir 'sbom.json') (Join-Path $publishRoot "$arch\sbom.json") -Force
            Copy-Item (Join-Path $sbomDir 'sbom.xml') (Join-Path $publishRoot "$arch\sbom.xml") -Force
            Copy-Item $sbomPdfKoreanAbs (Join-Path $publishRoot "$arch\SBOM_Report_영상에자유를.pdf") -Force
        }
    }

    if (-not $SkipInstaller) {
        Write-Step 'Building x64 release and test offline installers'

        $isccCandidates = @()
        $isccCommand = Get-Command iscc -ErrorAction SilentlyContinue
        if ($isccCommand) { $isccCandidates += $isccCommand.Source }
        $isccCandidates += @(
            (Join-Path $root '.tools\InnoSetup6\ISCC.exe'),
            $(if ($env:INNO_SETUP_HOME) { Join-Path $env:INNO_SETUP_HOME 'ISCC.exe' } else { $null }),
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
            (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 5\ISCC.exe')
        )

        $iscc = $null
        foreach ($candidate in $isccCandidates) {
            if ($candidate -and (Test-Path $candidate)) { $iscc = $candidate; break }
        }

        if ($null -eq $iscc) {
            Write-Warn 'Inno Setup 6 (ISCC.exe) was not found. The application and SBOM are ready, but no setup EXE was produced.'
            Write-Warn 'Install Inno Setup 6 and rerun the script to produce FreedomToVideo_Setup.exe.'
        } else {
            $isccArgs = @(
                '/DSourceRoot=..\artifacts\publish',
                '/DOutputDir=..\artifacts\installer',
                '/DRedistDir=..\third_party\installer',
                '/DLicenseFile=..\src\FreedomToVideo.App\licenses\GPL-3.0.txt',
                '/DIconFile=..\src\FreedomToVideo.App\Assets\app.ico',
                "/DAppVersion=$Version"
            )
            & $iscc @isccArgs $issRel
            if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }

            & $iscc @isccArgs '/DTestBuild=1' $issRel
            if ($LASTEXITCODE -ne 0) { throw 'Test installer compilation failed.' }

            foreach ($installerName in @('FreedomToVideo_Setup.exe', 'FreedomToVideo_Test_x64.exe')) {
                if (-not (Test-Path -LiteralPath (Join-Path $installerOut $installerName) -PathType Leaf)) {
                    throw "Installer was not produced: $installerName"
                }
            }
            $staleDup = Join-Path $artifacts 'FreedomToVideo_Setup.exe'
            if (Test-Path $staleDup) { Remove-Item $staleDup -Force }
        }
    }

    Write-Step 'Writing SHA-256 checksums'
    $checksumFile = Join-Path $artifacts 'SHA256SUMS.txt'
    $lines = New-Object System.Collections.Generic.List[string]
    Get-ChildItem $artifacts -Recurse -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' -and $_.FullName -notmatch '\\tools\\' } | ForEach-Object {
        $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $relative = $_.FullName.Substring($artifacts.Length).TrimStart('\')
        $lines.Add("$hash  $relative")
    }
    # UTF-8 without BOM so Korean file names (e.g. SBOM_Report_영상에자유를.pdf) are not lost as '?'.
    [System.IO.File]::WriteAllLines($checksumFile, $lines, (New-Object System.Text.UTF8Encoding($false)))

    Write-Host @"

============================================================
 BUILD COMPLETE
 Publish : $publishRoot\x64
 SBOM    : $sbomPdfKoreanAbs
 Setup   : $installerOut\FreedomToVideo_Setup.exe
 Test    : $installerOut\FreedomToVideo_Test_x64.exe
 Offline : $Offline
============================================================
"@ -ForegroundColor Green
}
finally {
    Pop-Location
}
