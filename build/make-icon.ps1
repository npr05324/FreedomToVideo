#requires -Version 5.1
<#
    Generates the application icon without any external dependency.
    Output: src/FreedomToVideo.App/Assets/app.ico (PNG-compressed 256x256 ICO)
#>
[CmdletBinding()]
param(
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $PSScriptRoot '..\src\FreedomToVideo.App\Assets\app.ico'
}
Add-Type -AssemblyName System.Drawing

$size = 256
$bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
$g.Clear([System.Drawing.Color]::Transparent)

$navy = [System.Drawing.ColorTranslator]::FromHtml('#0054a6')
$darkNavy = [System.Drawing.ColorTranslator]::FromHtml('#003a73')
$gold = [System.Drawing.ColorTranslator]::FromHtml('#ffcb05')
$red = [System.Drawing.ColorTranslator]::FromHtml('#ed1b2f')
$white = [System.Drawing.Color]::White

# rounded square background
$bgPath = New-Object System.Drawing.Drawing2D.GraphicsPath
$r = 44
$bgPath.AddArc(8, 8, $r, $r, 180, 90)
$bgPath.AddArc($size - 8 - $r, 8, $r, $r, 270, 90)
$bgPath.AddArc($size - 8 - $r, $size - 8 - $r, $r, $r, 0, 90)
$bgPath.AddArc(8, $size - 8 - $r, $r, $r, 90, 90)
$bgPath.CloseFigure()
$bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
    (New-Object System.Drawing.Point(0, 0)),
    (New-Object System.Drawing.Point($size, $size)),
    $navy, $darkNavy)
$g.FillPath($bgBrush, $bgPath)

# shield
$shield = New-Object System.Drawing.Drawing2D.GraphicsPath
$shield.AddLines(@(
    (New-Object System.Drawing.PointF(128, 30)),
    (New-Object System.Drawing.PointF(208, 62)),
    (New-Object System.Drawing.PointF(208, 132)),
    (New-Object System.Drawing.PointF(128, 224)),
    (New-Object System.Drawing.PointF(48, 132)),
    (New-Object System.Drawing.PointF(48, 62))
))
$shield.CloseFigure()
$goldPen = New-Object System.Drawing.Pen($gold, 10)
$goldPen.LineJoin = [System.Drawing.Drawing2D.LineJoin]::Round
$g.DrawPath($goldPen, $shield)

# play triangle
$play = New-Object System.Drawing.Drawing2D.GraphicsPath
$play.AddPolygon(@(
    (New-Object System.Drawing.PointF(108, 88)),
    (New-Object System.Drawing.PointF(178, 128)),
    (New-Object System.Drawing.PointF(108, 168))
))
$g.FillPath((New-Object System.Drawing.SolidBrush($gold)), $play)

# crimson recording dot
$g.FillEllipse((New-Object System.Drawing.SolidBrush($red)), 176, 176, 34, 34)
$g.DrawEllipse((New-Object System.Drawing.Pen($white, 5)), 176, 176, 34, 34)

$g.Dispose()

$pngStream = New-Object System.IO.MemoryStream
$bmp.Save($pngStream, [System.Drawing.Imaging.ImageFormat]::Png)
$pngBytes = $pngStream.ToArray()
$bmp.Dispose()
$pngStream.Dispose()

$dir = Split-Path -Parent $OutputPath
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }

$fs = [System.IO.File]::Create($OutputPath)
$bw = New-Object System.IO.BinaryWriter($fs)
$bw.Write([UInt16]0)                 # reserved
$bw.Write([UInt16]1)                 # icon
$bw.Write([UInt16]1)                 # one image
$bw.Write([Byte]0)                   # width 256
$bw.Write([Byte]0)                   # height 256
$bw.Write([Byte]0)                   # palette
$bw.Write([Byte]0)                   # reserved
$bw.Write([UInt16]1)                 # planes
$bw.Write([UInt16]32)                # bpp
$bw.Write([UInt32]$pngBytes.Length)
$bw.Write([UInt32]22)                # offset
$bw.Write($pngBytes)
$bw.Dispose()
$fs.Dispose()

Write-Host "Icon generated: $OutputPath ($($pngBytes.Length) bytes PNG payload)"
