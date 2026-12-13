Add-Type -AssemblyName System.Drawing

function Create-AppIcon {
    param(
        [string]$BasePath = "$PSScriptRoot\src\RemoteAppManager.Web\wwwroot"
    )

    # Pure Google Monochrome vector icon
    $svgContent = @'
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32" width="32" height="32">
  <rect width="32" height="32" rx="7" fill="#1f2023" stroke="#3c4043" stroke-width="1.5"/>
  <rect x="5.5" y="6.5" width="21" height="13.5" rx="2.5" fill="none" stroke="#e8eaed" stroke-width="1.8"/>
  <line x1="11.5" y1="20" x2="20.5" y2="20" stroke="#e8eaed" stroke-width="1.8"/>
  <line x1="16" y1="20" x2="16" y2="24.5" stroke="#bdc1c6" stroke-width="1.8"/>
  <line x1="11" y1="24.5" x2="21" y2="24.5" stroke="#bdc1c6" stroke-width="1.8" stroke-linecap="round"/>
</svg>
'@

    [System.IO.File]::WriteAllText("$BasePath\favicon.svg", $svgContent, [System.Text.Encoding]::UTF8)
    [System.IO.File]::WriteAllText("$BasePath\icon.svg", $svgContent, [System.Text.Encoding]::UTF8)

    # Render PNG 64x64 and 32x32 in Google Monochrome palette
    $bmp64 = New-Object System.Drawing.Bitmap 64, 64
    $g = [System.Drawing.Graphics]::FromImage($bmp64)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    # Google monochrome dark palette
    $bgBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 31, 32, 35))
    $borderPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 60, 64, 67), 2.5)
    $screenPen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 232, 234, 237), 3.0)

    # Draw rounded rectangle background
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $arcW = 14
    $path.AddArc(2, 2, $arcW, $arcW, 180, 90)
    $path.AddArc(62 - $arcW, 2, $arcW, $arcW, 270, 90)
    $path.AddArc(62 - $arcW, 62 - $arcW, $arcW, $arcW, 0, 90)
    $path.AddArc(2, 62 - $arcW, $arcW, $arcW, 90, 90)
    $path.CloseFigure()

    $g.FillPath($bgBrush, $path)
    $g.DrawPath($borderPen, $path)

    # Draw monitor screen
    $screenPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $sArc = 6
    $screenPath.AddArc(11, 13, $sArc, $sArc, 180, 90)
    $screenPath.AddArc(53 - $sArc, 13, $sArc, $sArc, 270, 90)
    $screenPath.AddArc(53 - $sArc, 40 - $sArc, $sArc, $sArc, 0, 90)
    $screenPath.AddArc(11, 40 - $sArc, $sArc, $sArc, 90, 90)
    $screenPath.CloseFigure()
    $g.DrawPath($screenPen, $screenPath)

    # Stand and base
    $g.DrawLine($screenPen, 32, 40, 32, 49)
    $basePen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(255, 189, 193, 198), 3.5)
    $basePen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
    $basePen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
    $g.DrawLine($basePen, 22, 49, 42, 49)

    $bmp64.Save("$BasePath\icon-64.png", [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp64.Save("$BasePath\icon.png", [System.Drawing.Imaging.ImageFormat]::Png)

    # Generate 32x32 and 16x16
    $bmp32 = New-Object System.Drawing.Bitmap $bmp64, 32, 32
    $bmp32.Save("$BasePath\icon-32.png", [System.Drawing.Imaging.ImageFormat]::Png)

    $bmp16 = New-Object System.Drawing.Bitmap $bmp64, 16, 16
    $bmp16.Save("$BasePath\icon-16.png", [System.Drawing.Imaging.ImageFormat]::Png)

    # Save proper ICO containing 32x32 and 16x16
    $ms = New-Object System.IO.MemoryStream
    $bw = New-Object System.IO.BinaryWriter $ms
    $bw.Write([uint16]0) # Reserved
    $bw.Write([uint16]1) # ICO type
    $bw.Write([uint16]1) # 1 image

    $pngMs = New-Object System.IO.MemoryStream
    $bmp32.Save($pngMs, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBytes = $pngMs.ToArray()

    $bw.Write([byte]32) # Width
    $bw.Write([byte]32) # Height
    $bw.Write([byte]0)  # Colors
    $bw.Write([byte]0)  # Reserved
    $bw.Write([uint16]1) # Planes
    $bw.Write([uint16]32) # Bit count
    $bw.Write([uint32]$pngBytes.Length) # Bytes size
    $bw.Write([uint32]22) # Offset (6 header + 16 dir entry)
    $bw.Write($pngBytes)

    [System.IO.File]::WriteAllBytes("$BasePath\favicon.ico", $ms.ToArray())
    [System.IO.File]::WriteAllBytes("$BasePath\icon.ico", $ms.ToArray())

    # Copy to project root and web project root as well
    Copy-Item "$BasePath\favicon.ico" "$PSScriptRoot\icon.ico" -Force
    Copy-Item "$BasePath\favicon.ico" "$PSScriptRoot\src\RemoteAppManager.Web\icon.ico" -Force

    Write-Host "Monochrome Icons successfully generated at $BasePath" -ForegroundColor Green
}

Create-AppIcon
