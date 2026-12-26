# Riftgate.exe（自分用）と RiftgateClient.exe（友達用）をビルドする（どちらも Xray を同梱した 1 ファイルの exe を dist\ に出す）
# 必要なもの：.NET SDK（6 以降）。出来上がる exe は .NET Framework 4.8（Windows 10/11 に標準）で動く
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

$root    = $PSScriptRoot
# Linux 版の版と SHA256 は src\Vps.cs の CloudInit と合わせること
$version = 'v26.11.9'
$zipName = 'Xray-windows-64.zip'
$zipSha  = '1262522266337b824f07beb8e1375786b437683b3890105469088f8e17e0a69d'
$vendor  = Join-Path $root 'vendor'
$zip     = Join-Path $vendor $zipName
$xrayDir = Join-Path $vendor 'xray'

New-Item -ItemType Directory -Force -Path $vendor | Out-Null
if (-not (Test-Path $zip)) {
    Write-Host "Downloading Xray $version ..."
    Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/XTLS/Xray-core/releases/download/$version/$zipName" -OutFile $zip
}
$hash = (Get-FileHash -Algorithm SHA256 $zip).Hash.ToLower()
if ($hash -ne $zipSha) { Remove-Item $zip; throw "SHA256 mismatch: $hash" }

if (Test-Path $xrayDir) { Remove-Item -Recurse -Force $xrayDir }
Expand-Archive -Path $zip -DestinationPath $xrayDir

# 利用者用の exe には圧縮して入れる（起動したときに広げる。client\Core.cs の Xray.Ensure）。sha256.txt は広げた後の中身を確かめるためのもの
$sums = foreach ($n in 'xray.exe', 'geoip.dat', 'geosite.dat', 'wintun.dll') {
    $bytes = [IO.File]::ReadAllBytes((Join-Path $xrayDir $n))
    $out = [IO.File]::Create((Join-Path $xrayDir "$n.gz"))
    $gz = New-Object IO.Compression.GZipStream($out, [IO.Compression.CompressionLevel]::Optimal)
    $gz.Write($bytes, 0, $bytes.Length)
    $gz.Dispose(); $out.Dispose()
    $sha = [Security.Cryptography.SHA256]::Create()
    "$n " + [Convert]::ToBase64String($sha.ComputeHash($bytes))
    $sha.Dispose()
}
[IO.File]::WriteAllLines((Join-Path $xrayDir 'sha256.txt'), [string[]]$sums)

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
# 自分用（Riftgate）と友達用（RiftgateClient）の 2 つを作る
# Android の友達用アプリ（android\build.ps1 -Release で作る）も自分用の exe に入れる。無ければ入れずに作る（サーバーには前の版が残る）
if (-not (Test-Path (Join-Path $root 'android\app\build\riftgate-release\Riftgate.apk'))) { Write-Warning 'Android APK not found (run android\build.ps1 -Release first); Riftgate.exe will not include it' }
# 友達用を先に作る（自分用の exe に入れて、サーバー経由で配るため）
foreach ($p in @(@('client', 'RiftgateClient.exe'), @('src', 'Riftgate.exe'))) {
    dotnet build (Join-Path $root $p[0]) -c Release -nologo
    if ($LASTEXITCODE -ne 0) { throw "build failed: $($p[0])" }
    Copy-Item (Join-Path $root "$($p[0])\bin\Release\net48\$($p[1])") $dist -Force
    Write-Host "OK: $dist\$($p[1])"
}
