<#
.SYNOPSIS
    Generates custom KryonDesk application icons (appicon.png and multi-size icon.ico)
    featuring an original geometric "K" monogram in Antigravity Dark OLED style.
#>
param(
    [string]$OutputDir = (Join-Path $PSScriptRoot '..\src\KryonDesk.App\Assets')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

function New-RoundedRectPath {
    param(
        [float]$X,
        [float]$Y,
        [float]$Width,
        [float]$Height,
        [float]$Radius
    )
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [float]($Radius * 2.0)
    $path.AddArc($X, $Y, $d, $d, 180, 90)
    $path.AddArc([float]($X + $Width - $d), $Y, $d, $d, 270, 90)
    $path.AddArc([float]($X + $Width - $d), [float]($Y + $Height - $d), $d, $d, 0, 90)
    $path.AddArc($X, [float]($Y + $Height - $d), $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-KryonDeskBitmap {
    param([int]$Size)

    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$Size
    $pad = $s * 0.04
    $w = $s - ($pad * 2.0)
    $radius = $s * 0.22

    # Base OLED rounded square
    $bgPath = New-RoundedRectPath -X $pad -Y $pad -Width $w -Height $w -Radius $radius
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new(0, 0),
        [System.Drawing.PointF]::new(0, $s),
        [System.Drawing.Color]::FromArgb(255, 20, 22, 30),
        [System.Drawing.Color]::FromArgb(255, 6, 7, 10)
    )
    $g.FillPath($bgBrush, $bgPath)

    # Subtle electric-blue radial ambient glow behind the "K"
    $glowPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $glowRect = [System.Drawing.RectangleF]::new($s * 0.14, $s * 0.14, $s * 0.72, $s * 0.72)
    $glowPath.AddEllipse($glowRect)
    $glowBrush = New-Object System.Drawing.Drawing2D.PathGradientBrush($glowPath)
    $glowBrush.CenterColor = [System.Drawing.Color]::FromArgb(52, 59, 130, 246)
    $glowBrush.SurroundColors = @([System.Drawing.Color]::FromArgb(0, 59, 130, 246))
    $g.FillPath($glowBrush, $glowPath)

    # Crisp outer border
    $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 44, 48, 64), [Math]::Max(1.0, $s * 0.02))
    $g.DrawPath($borderPen, $bgPath)

    # Geometric "K" left vertical pillar (crisp silver-white gradient)
    $pillarRect = New-RoundedRectPath -X ($s * 0.25) -Y ($s * 0.22) -Width ($s * 0.135) -Height ($s * 0.56) -Radius ($s * 0.032)
    $pillarBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($s * 0.25, $s * 0.22),
        [System.Drawing.PointF]::new($s * 0.25, $s * 0.78),
        [System.Drawing.Color]::FromArgb(255, 248, 250, 252),
        [System.Drawing.Color]::FromArgb(255, 203, 213, 225)
    )
    $g.FillPath($pillarBrush, $pillarRect)

    # Geometric "K" upper diagonal wing (silver-white into bright sky blue)
    $upperWing = New-Object System.Drawing.Drawing2D.GraphicsPath
    $upperWing.AddPolygon(@(
        [System.Drawing.PointF]::new($s * 0.41, $s * 0.50),
        [System.Drawing.PointF]::new($s * 0.62, $s * 0.22),
        [System.Drawing.PointF]::new($s * 0.77, $s * 0.22),
        [System.Drawing.PointF]::new($s * 0.535, $s * 0.50)
    ))
    $upperBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($s * 0.41, $s * 0.50),
        [System.Drawing.PointF]::new($s * 0.77, $s * 0.22),
        [System.Drawing.Color]::FromArgb(255, 191, 219, 254),
        [System.Drawing.Color]::FromArgb(255, 96, 165, 250)
    )
    $g.FillPath($upperBrush, $upperWing)

    # Geometric "K" lower diagonal leg (electric blue gradient)
    $lowerLeg = New-Object System.Drawing.Drawing2D.GraphicsPath
    $lowerLeg.AddPolygon(@(
        [System.Drawing.PointF]::new($s * 0.41, $s * 0.50),
        [System.Drawing.PointF]::new($s * 0.535, $s * 0.50),
        [System.Drawing.PointF]::new($s * 0.77, $s * 0.78),
        [System.Drawing.PointF]::new($s * 0.615, $s * 0.78)
    ))
    $lowerBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        [System.Drawing.PointF]::new($s * 0.41, $s * 0.50),
        [System.Drawing.PointF]::new($s * 0.77, $s * 0.78),
        [System.Drawing.Color]::FromArgb(255, 96, 165, 250),
        [System.Drawing.Color]::FromArgb(255, 37, 99, 235)
    )
    $g.FillPath($lowerBrush, $lowerLeg)

    # Sharp diamond notch accent connecting pillar and wings
    $accentBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 248, 250, 252))
    $notchPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $notchPath.AddPolygon(@(
        [System.Drawing.PointF]::new($s * 0.395, $s * 0.50),
        [System.Drawing.PointF]::new($s * 0.465, $s * 0.445),
        [System.Drawing.PointF]::new($s * 0.535, $s * 0.50),
        [System.Drawing.PointF]::new($s * 0.465, $s * 0.555)
    ))
    $g.FillPath($accentBrush, $notchPath)

    $notchPath.Dispose()
    $accentBrush.Dispose()
    $lowerBrush.Dispose()
    $lowerLeg.Dispose()
    $upperBrush.Dispose()
    $upperWing.Dispose()
    $pillarBrush.Dispose()
    $pillarRect.Dispose()
    $borderPen.Dispose()
    $glowBrush.Dispose()
    $glowPath.Dispose()
    $bgBrush.Dispose()
    $bgPath.Dispose()
    $g.Dispose()

    return $bmp
}

function Save-MultiSizeIco {
    param(
        [int[]]$Sizes,
        [string]$OutputPath
    )

    $pngEntries = New-Object System.Collections.Generic.List[byte[]]
    foreach ($sz in $Sizes) {
        $bmp = New-KryonDeskBitmap -Size $sz
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $pngEntries.Add($ms.ToArray())
        $ms.Dispose()
        $bmp.Dispose()
    }

    $fs = [System.IO.File]::Create($OutputPath)
    $bw = New-Object System.IO.BinaryWriter($fs)

    $bw.Write([UInt16]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]$Sizes.Count)

    $offset = 6 + (16 * $Sizes.Count)
    for ($i = 0; $i -lt $Sizes.Count; $i++) {
        $sz = $Sizes[$i]
        $data = $pngEntries[$i]
        $dim = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
        $bw.Write($dim)
        $bw.Write($dim)
        $bw.Write([byte]0)
        $bw.Write([byte]0)
        $bw.Write([UInt16]1)
        $bw.Write([UInt16]32)
        $bw.Write([UInt32]$data.Length)
        $bw.Write([UInt32]$offset)
        $offset += $data.Length
    }

    for ($i = 0; $i -lt $Sizes.Count; $i++) {
        $bw.Write($pngEntries[$i])
    }

    $bw.Flush()
    $bw.Dispose()
    $fs.Dispose()
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$pngPath = Join-Path $OutputDir 'appicon.png'
$icoPath = Join-Path $OutputDir 'icon.ico'

$mainBmp = New-KryonDeskBitmap -Size 256
$mainBmp.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
$mainBmp.Dispose()

Save-MultiSizeIco -Sizes @(16, 24, 32, 48, 64, 128, 256) -OutputPath $icoPath

Write-Host "Generated K monogram icons:"
Write-Host "  PNG: $pngPath"
Write-Host "  ICO: $icoPath"
