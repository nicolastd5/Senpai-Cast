Add-Type -AssemblyName System.Drawing

function Draw([int]$s) {
  $bmp = New-Object System.Drawing.Bitmap $s, $s
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
  $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
  # fundo escuro arredondado
  $bg = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(16, 21, 28))
  $g.FillRectangle($bg, 0, 0, $s, $s)
  $card = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(26, 34, 45))
  $r = [Math]::Max(2, [int]($s * 0.18))
  $path = New-Object System.Drawing.Drawing2D.GraphicsPath
  $d = $r * 2
  $path.AddArc(0, 0, $d, $d, 180, 90)
  $path.AddArc($s - $d, 0, $d, $d, 270, 90)
  $path.AddArc($s - $d, $s - $d, $d, $d, 0, 90)
  $path.AddArc(0, $s - $d, $d, $d, 90, 90)
  $path.CloseFigure()
  $g.FillPath($card, $path)
  # triângulo de play âmbar
  $amber = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 185, 56))
  $p1 = New-Object System.Drawing.PointF ($s * 0.36), ($s * 0.26)
  $p2 = New-Object System.Drawing.PointF ($s * 0.76), ($s * 0.50)
  $p3 = New-Object System.Drawing.PointF ($s * 0.36), ($s * 0.74)
  $g.FillPolygon($amber, @($p1, $p2, $p3))
  $g.Dispose()
  return $bmp
}

$sizes = @(256, 48, 32, 16)
$pngs = @()
foreach ($s in $sizes) {
  $b = Draw $s
  $ms = New-Object System.IO.MemoryStream
  $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
  $pngs += ,@($s, $ms.ToArray())
  $b.Dispose(); $ms.Dispose()
}

$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $out
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
foreach ($p in $pngs) {
  $s = $p[0]; $data = $p[1]
  $wh = if ($s -ge 256) { 0 } else { $s }
  $bw.Write([byte]$wh); $bw.Write([byte]$wh); $bw.Write([byte]0); $bw.Write([byte]0)
  $bw.Write([UInt16]1); $bw.Write([UInt16]32)
  $bw.Write([UInt32]$data.Length); $bw.Write([UInt32]$offset)
  $offset += $data.Length
}
foreach ($p in $pngs) { $bw.Write($p[1]) }
$bw.Flush()
[System.IO.File]::WriteAllBytes("D:\MIDIATV\app\app.ico", $out.ToArray())
$bw.Dispose(); $out.Dispose()
Write-Host "app.ico gerado:" (Get-Item "D:\MIDIATV\app\app.ico").Length "bytes"