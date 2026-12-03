# 生成给别人用的精简版：只放运行需要的文件，打成 zip。
# 用法: powershell -ExecutionPolicy Bypass -File make-dist.ps1
# 输出: dist\TarkovMap\（文件夹）和 dist\塔科夫地图.zip
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Dist = Join-Path $Root "dist"
$Out = Join-Path $Dist "TarkovMap"

if (Test-Path $Out) { Remove-Item -LiteralPath $Out -Recurse -Force }
New-Item -ItemType Directory -Force $Out | Out-Null

# 运行需要的文件（源代码、编译脚本、数据更新脚本、开发配置都不带）
$files = @(
  "TarkovMap.exe", "index.html", "maps-config.js", "extracts.js", "exit-zones.js", "tasks.js", "places.js", "team.js",
  "使用说明.txt", "vendor\leaflet.js", "vendor\leaflet.css",
  "lib\Microsoft.Web.WebView2.Core.dll", "lib\Microsoft.Web.WebView2.WinForms.dll", "lib\WebView2Loader.dll"
)
foreach ($f in $files) {
  $src = Join-Path $Root $f
  if (-not (Test-Path -LiteralPath $src)) { throw "缺少文件: $f" }
  $dst = Join-Path $Out $f
  New-Item -ItemType Directory -Force (Split-Path $dst) | Out-Null
  Copy-Item -LiteralPath $src $dst
}
# 只带矢量地图缓存（很小，没网也能看地图）；卫星图瓦片很大，用到时再下载
$svg = Join-Path $Root "cache\maps\svg"
if (Test-Path $svg) {
  New-Item -ItemType Directory -Force (Join-Path $Out "cache\maps") | Out-Null
  Copy-Item -LiteralPath $svg (Join-Path $Out "cache\maps\svg") -Recurse
}

$zip = Join-Path $Dist "塔科夫地图.zip"
if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($Out, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)

$folderMB = [math]::Round(((Get-ChildItem $Out -Recurse -File | Measure-Object Length -Sum).Sum) / 1MB, 1)
$zipMB = [math]::Round((Get-Item -LiteralPath $zip).Length / 1MB, 1)
"精简版文件夹: $Out  ($folderMB MB)"
"压缩包: $zip  ($zipMB MB)"
