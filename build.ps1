# 生成程序图标、编译 TarkovMap.exe（本地服务也在里面，不需要 Node.js）、创建桌面快捷方式。
# 用法: powershell -ExecutionPolicy Bypass -File build.ps1 [-NoShortcut]
param([switch]$NoShortcut)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
Add-Type -AssemblyName System.Drawing

# ---------- 1. 图标：深色圆角底 + 金色定位针 ----------
function New-IconPng([int]$s) {
  $bmp = New-Object Drawing.Bitmap $s, $s
  $g = [Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = "AntiAlias"
  $r = [Math]::Max(2, [int]($s * 0.22))
  $path = New-Object Drawing.Drawing2D.GraphicsPath
  $path.AddArc(0, 0, $r * 2, $r * 2, 180, 90); $path.AddArc($s - $r * 2 - 1, 0, $r * 2, $r * 2, 270, 90)
  $path.AddArc($s - $r * 2 - 1, $s - $r * 2 - 1, $r * 2, $r * 2, 0, 90); $path.AddArc(0, $s - $r * 2 - 1, $r * 2, $r * 2, 90, 90)
  $path.CloseFigure()
  $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 28, 34, 40))), $path)
  # 地图网格线
  $grid = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(70, 120, 150, 140)), ([Math]::Max(1, $s / 40))
  foreach ($k in 1..3) { $v = $s * $k / 4; $g.DrawLine($grid, $v, $s * 0.1, $v, $s * 0.9); $g.DrawLine($grid, $s * 0.1, $v, $s * 0.9, $v) }
  # 定位针
  $gold = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 214, 178, 94))
  $cx = $s / 2; $cy = $s * 0.42; $pr = $s * 0.24
  $pin = New-Object Drawing.Drawing2D.GraphicsPath
  $pin.AddArc($cx - $pr, $cy - $pr, $pr * 2, $pr * 2, 150, 240)
  $pin.AddLine($cx + $pr * 0.866, $cy + $pr * 0.5, $cx, $s * 0.86)
  $pin.CloseFigure()
  $g.FillPath($gold, $pin)
  $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(255, 28, 34, 40))), $cx - $pr * 0.42, $cy - $pr * 0.42, $pr * 0.84, $pr * 0.84)
  $g.Dispose()
  $ms = New-Object IO.MemoryStream
  if ($s -ge 256) {
    $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png)   # 大图用 PNG
  } else {
    # 小图用传统的 32 位 DIB（兼容性最好）：BITMAPINFOHEADER + 自下而上的 BGRA 像素 + AND 掩码
    $w = New-Object IO.BinaryWriter $ms
    $w.Write([UInt32]40); $w.Write([Int32]$s); $w.Write([Int32]($s * 2)); $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]0); $w.Write([UInt32]0); $w.Write([Int32]0); $w.Write([Int32]0); $w.Write([UInt32]0); $w.Write([UInt32]0)
    for ($y = $s - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $s; $x++) { $c = $bmp.GetPixel($x, $y); $w.Write([byte]$c.B); $w.Write([byte]$c.G); $w.Write([byte]$c.R); $w.Write([byte]$c.A) } }
    $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskRow * $s)))
    $w.Flush()
  }
  if ($s -eq 256) { $bmp.Save((Join-Path $Root "src\icon-preview.png"), [Drawing.Imaging.ImageFormat]::Png) }
  $bmp.Dispose()
  return ,$ms.ToArray()
}
$sizes = 16, 24, 32, 48, 64, 256
$pngs = foreach ($s in $sizes) { ,(New-IconPng $s) }
$icoPath = Join-Path $Root "src\app.ico"
$fs = [IO.File]::Create($icoPath)
$bw = New-Object IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $s = $sizes[$i]; $len = $pngs[$i].Length
  $bw.Write([byte]($s % 256)); $bw.Write([byte]($s % 256)); $bw.Write([byte]0); $bw.Write([byte]0)
  $bw.Write([UInt16]1); $bw.Write([UInt16]32); $bw.Write([UInt32]$len); $bw.Write([UInt32]$offset)
  $offset += $len
}
foreach ($p in $pngs) { $bw.Write($p) }
$bw.Close()
"图标: $icoPath"

# ---------- 2. 编译 ----------
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { $csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
$exe = Join-Path $Root "TarkovMap.exe"
# 界面用 WebView2（微软官方组件，dll 在 lib 文件夹里，来自 NuGet 包 Microsoft.Web.WebView2）
$lib = Join-Path $Root "lib"
& $csc /nologo /codepage:65001 /target:winexe /optimize+ /platform:x64 "/out:$exe" "/win32icon:$icoPath" `
  /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Core.dll /r:System.Web.Extensions.dll /r:Microsoft.VisualBasic.dll `
  "/r:$lib\Microsoft.Web.WebView2.Core.dll" "/r:$lib\Microsoft.Web.WebView2.WinForms.dll" `
  (Join-Path $Root "src\launcher.cs") (Join-Path $Root "src\server.cs")
if ($LASTEXITCODE -ne 0) { throw "编译失败" }
"程序: $exe"

# ---------- 3. 桌面快捷方式 ----------
if (-not $NoShortcut) {
  $desktop = [Environment]::GetFolderPath("Desktop")
  $lnk = Join-Path $desktop "塔科夫地图.lnk"
  $tmp = Join-Path $desktop "TarkovMap-shortcut-tmp.lnk"
  $sh = New-Object -ComObject WScript.Shell
  $sc = $sh.CreateShortcut($tmp)   # WScript.Shell 存不了中文文件名，先用英文名保存再改名
  $sc.TargetPath = $exe
  $sc.WorkingDirectory = $Root
  $sc.IconLocation = "$exe,0"
  $sc.Description = "Tarkov screenshot map"
  $sc.Save()
  if (Test-Path -LiteralPath $lnk) { Remove-Item -LiteralPath $lnk }
  [IO.File]::Move($tmp, $lnk)
  "快捷方式: $lnk"
}
