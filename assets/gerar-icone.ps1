# Gera src\app.ico com o mesmo desenho de src\wwwroot\logo.svg
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot '..\src\app.ico'
$images = foreach ($s in 256, 128, 64, 48, 32, 16) {
    $bmp = [Drawing.Bitmap]::new($s, $s); $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.ScaleTransform($s / 256, $s / 256)
    function New-Pen($color, $w) { $p = [Drawing.Pen]::new($color, $w); $p.StartCap = 'Round'; $p.EndCap = 'Round'; $p.LineJoin = 'Round'; $p }
    $g.FillEllipse([Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#0B0F1C')), 8, 8, 240, 240)
    $g.DrawEllipse((New-Pen ([Drawing.ColorTranslator]::FromHtml('#1C2540')) 16), 24, 24, 208, 208)
    $grad = [Drawing.Drawing2D.LinearGradientBrush]::new([Drawing.Point]::new(0, 0), [Drawing.Point]::new(256, 256),
        [Drawing.ColorTranslator]::FromHtml('#19E3FF'), [Drawing.ColorTranslator]::FromHtml('#8A5CFF'))
    $g.DrawArc((New-Pen $grad 16), 24, 24, 208, 208, 135, 270)
    $pulse = 40,132, 88,132, 104,92, 128,172, 148,112, 158,132, 216,132
    $pts = for ($i = 0; $i -lt $pulse.Count; $i += 2) { [Drawing.PointF]::new($pulse[$i], $pulse[$i + 1]) }
    $w = if ($s -le 32) { 20 } else { 14 }
    $g.DrawLines((New-Pen ([Drawing.ColorTranslator]::FromHtml('#F2F7FF')) $w), [Drawing.PointF[]]$pts)
    $g.Dispose(); $ms = [IO.MemoryStream]::new(); $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    [pscustomobject]@{ Size = $s; Data = $ms.ToArray() }
}
$fs = [IO.File]::Create($out); $bw = [IO.BinaryWriter]::new($fs)
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($i in $images) {
    $bw.Write([byte]($i.Size % 256)); $bw.Write([byte]($i.Size % 256)); $bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]32)
    $bw.Write([uint32]$i.Data.Length); $bw.Write([uint32]$offset); $offset += $i.Data.Length
}
foreach ($i in $images) { $bw.Write([byte[]]$i.Data) }
$bw.Dispose()
