# アプリのアイコン（.ico）を作る。出力：src\app.ico（Riftgate）、client\app.ico（RiftgateClient）と、README 用の docs\icon.png・docs\icon-client.png
# 形：角丸の四角＋白い門（アーチ）＋門の中の光る裂け目。自分用（Riftgate）は濃い紫、友達用（Riftgate Client）は濃い青緑
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot

function Draw-Icon([int]$s, [Drawing.Color]$bg, [bool]$twoWay) {
    $bmp = New-Object Drawing.Bitmap $s, $s, ([Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.Clear([Drawing.Color]::Transparent)

    # 角丸の四角
    [single]$d = [Math]::Max(4, $s * 0.44)
    $path = New-Object Drawing.Drawing2D.GraphicsPath
    [single]$w = $s - 1
    [single]$z = 0
    $path.AddArc($z, $z, $d, $d, [single]180, [single]90)
    $path.AddArc([single]($w - $d), $z, $d, $d, [single]270, [single]90)
    $path.AddArc([single]($w - $d), [single]($w - $d), $d, $d, [single]0, [single]90)
    $path.AddArc($z, [single]($w - $d), $d, $d, [single]90, [single]90)
    $path.CloseFigure()
    $g.FillPath((New-Object Drawing.SolidBrush $bg), $path)

    function P([double]$x, [double]$y) { New-Object Drawing.PointF ([single]($s * $x)), ([single]($s * $y)) }

    # 門（白いアーチ）：左右の柱と、上の半円
    $gate = New-Object Drawing.Drawing2D.GraphicsPath
    [single]$gl = $s * 0.24; [single]$gr = $s * 0.76; [single]$gt = $s * 0.16; [single]$gb = $s * 0.84
    [single]$gw = $gr - $gl
    $gate.AddArc($gl, $gt, $gw, $gw, [single]180, [single]180)
    $gate.AddLine($gr, [single]($gt + $gw / 2), $gr, $gb)
    $gate.AddLine($gr, $gb, $gl, $gb)
    $gate.CloseFigure()
    $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0x0C, 0x08, 0x1C))), $gate)   # 門の中は暗い
    $pen = New-Object Drawing.Pen ([Drawing.Color]::White), ([Math]::Max(1.2, $s * 0.075))
    $pen.LineJoin = 'Round'
    $g.DrawPath($pen, $gate)

    # 門の中の裂け目（光るギザギザ）。青白〜紫のグラデーション
    $rift = [Drawing.PointF[]]@(
        (P 0.50 0.27), (P 0.565 0.42), (P 0.515 0.47), (P 0.60 0.66), (P 0.50 0.79),
        (P 0.47 0.64), (P 0.405 0.60), (P 0.485 0.47), (P 0.43 0.40))
    $grad = New-Object Drawing.Drawing2D.LinearGradientBrush (P 0.5 0.25), (P 0.5 0.80), $accentTop, $accentBottom
    if ($s -ge 32) {
        # 大きいサイズは光のにじみ
        $glow = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(90, $accentTop)), ([single]($s * 0.07))
        $glow.LineJoin = 'Round'
        $g.DrawPolygon($glow, $rift)
    }
    $g.FillPolygon($grad, $rift)
    $g.Dispose()
    return $bmp
}

function Write-Ico([string]$file, [Drawing.Color]$bg, [bool]$twoWay, [string]$previewPng) {
    $sizes = 16, 24, 32, 48, 64, 128, 256
    # 256 は PNG、それより小さいものは昔ながらの BMP 形式（古い読み込み方でも崩れないように）
    $pngs = foreach ($s in $sizes) {
        $b = Draw-Icon $s $bg $twoWay
        if ($s -eq 256 -and $previewPng) { $b.Save($previewPng) }
        $ms = New-Object IO.MemoryStream
        if ($s -ge 256) { $b.Save($ms, [Drawing.Imaging.ImageFormat]::Png) }
        else {
            $w = New-Object IO.BinaryWriter $ms
            $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
            $w.Write([UInt32]40); $w.Write([Int32]$s); $w.Write([Int32]($s * 2)); $w.Write([UInt16]1); $w.Write([UInt16]32)
            $w.Write([UInt32]0); $w.Write([UInt32]($s * $s * 4 + $maskRow * $s)); $w.Write([Int32]0); $w.Write([Int32]0); $w.Write([UInt32]0); $w.Write([UInt32]0)
            for ($y = $s - 1; $y -ge 0; $y--) {          # 下の行から
                for ($x = 0; $x -lt $s; $x++) { $c = $b.GetPixel($x, $y); $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A) }
            }
            $w.Write((New-Object byte[] ($maskRow * $s)))   # 透明度は上のアルファで表すので、マスクは全部 0
            $w.Flush()
        }
        $b.Dispose()
        ,$ms.ToArray()
    }
    $out = New-Object IO.MemoryStream
    $bw = New-Object IO.BinaryWriter $out
    $bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $s = $sizes[$i]; $len = $pngs[$i].Length
        $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s }))); $bw.Write([byte]($(if ($s -ge 256) { 0 } else { $s })))
        $bw.Write([byte]0); $bw.Write([byte]0); $bw.Write([UInt16]1); $bw.Write([UInt16]32)
        $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
        $offset += $len
    }
    foreach ($p in $pngs) { $bw.Write($p) }
    $bw.Flush()
    [IO.File]::WriteAllBytes($file, $out.ToArray())
    "wrote $file"
}

$accentTop = [Drawing.Color]::FromArgb(0x5C, 0xEB, 0xFF)      # 裂け目の上：青白い光
$accentBottom = [Drawing.Color]::FromArgb(0xC0, 0x6C, 0xFF)   # 裂け目の下：紫の光
# README 用の画像（docs\icon.png・docs\icon-client.png）も一緒に作る（別の場所に出したいときは引数で指定）
$pv0 = if ($args.Count -gt 0 -and $args[0]) { $args[0] } else { Join-Path $root 'docs\icon.png' }
$pv1 = if ($args.Count -gt 1 -and $args[1]) { $args[1] } else { Join-Path $root 'docs\icon-client.png' }
Write-Ico (Join-Path $root 'src\app.ico')    ([Drawing.Color]::FromArgb(0x2B, 0x17, 0x5E)) $true  $pv0
Write-Ico (Join-Path $root 'client\app.ico') ([Drawing.Color]::FromArgb(0x0E, 0x4A, 0x58)) $false $pv1
