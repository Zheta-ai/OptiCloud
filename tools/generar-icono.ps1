# Genera assets\opticloud.ico (16-256 px) desde assets\icono-original.jpg.
# Tamaños grandes: imagen completa. Tamaños chicos: recorte de la cara para que se distinga en la bandeja.
param(
    [string]$Source = 'C:\Centinela\assets\icono-original.jpg',
    [string]$Out = 'C:\Centinela\assets\opticloud.ico',
    [int[]]$FaceCrop = @(250, 150, 360),   # x, y, lado del recorte de la cara (en px del original 736x736)
    [string]$Preview = ''
)
Add-Type -AssemblyName System.Drawing
$src = [Drawing.Bitmap]::FromFile($Source)

function New-Frame([int]$size, [Drawing.Rectangle]$crop) {
    $bmp = New-Object Drawing.Bitmap $size, $size, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
    # Esquinas redondeadas para que se vea como ícono de app.
    $r = [Math]::Max(2, [int]($size * 0.18))
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    $path.AddArc(0, 0, $r * 2, $r * 2, 180, 90); $path.AddArc($size - $r * 2 - 1, 0, $r * 2, $r * 2, 270, 90)
    $path.AddArc($size - $r * 2 - 1, $size - $r * 2 - 1, $r * 2, $r * 2, 0, 90); $path.AddArc(0, $size - $r * 2 - 1, $r * 2, $r * 2, 90, 90)
    $path.CloseFigure()
    $g.SetClip($path)
    $g.DrawImage($src, (New-Object Drawing.Rectangle 0, 0, $size, $size), $crop, [Drawing.GraphicsUnit]::Pixel)
    $g.Dispose()
    return $bmp
}

$full = New-Object Drawing.Rectangle 0, 0, $src.Width, $src.Height
$face = New-Object Drawing.Rectangle $FaceCrop[0], $FaceCrop[1], $FaceCrop[2], $FaceCrop[2]
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @()
foreach ($s in $sizes) {
    $frame = New-Frame $s $(if ($s -le 48) { $face } else { $full })
    $ms = New-Object IO.MemoryStream
    $frame.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    $pngs += , $ms.ToArray()
    $frame.Dispose()
}

# Formato ICO con entradas PNG (soportado desde Windows Vista).
$fs = [IO.File]::Create($Out)
$bw = New-Object IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $bw.Write([byte]$(if ($s -ge 256) { 0 } else { $s })); $bw.Write([byte]$(if ($s -ge 256) { 0 } else { $s }))
    $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$pngs[$i].Length); $bw.Write([UInt32]$offset)
    $offset += $pngs[$i].Length
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()

if ($Preview) {
    # Tira de vista previa: cada tamaño a escala 1:1 y ampliado x4 (para ver qué se distingue).
    [int]$w = 20 + ($sizes | Where-Object { $_ -le 64 } | ForEach-Object { $_ * 4 + 20 } | Measure-Object -Sum).Sum
    $sheet = New-Object Drawing.Bitmap ([int]$w), ([int]300)
    $g = [Drawing.Graphics]::FromImage($sheet); $g.Clear([Drawing.Color]::FromArgb(32, 32, 36))
    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::NearestNeighbor
    $x = 20
    foreach ($s in ($sizes | Where-Object { $_ -le 64 })) {
        $f = New-Frame $s $(if ($s -le 48) { $face } else { $full })
        $g.DrawImage($f, $x, 10, $s, $s)
        $g.DrawImage($f, $x, 80, $s * 4, $s * 4)
        $f.Dispose(); $x += $s * 4 + 20
    }
    $g.Dispose(); $sheet.Save($Preview, [Drawing.Imaging.ImageFormat]::Png); $sheet.Dispose()
}
$src.Dispose()
"OK: $Out ($((Get-Item $Out).Length) bytes, tamaños: $($sizes -join ', '))"
