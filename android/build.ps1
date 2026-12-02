# Android 用の友達アプリ（APK）をビルドする
# 必要なもの（場所は環境変数で変えられる）：
#   RIFTGATE_DEVTOOLS（既定 C:\Users\<ユーザー>\devtools）の中に go・jdk21・android-sdk（platforms/android-36・build-tools・ndk/29.0.14206865）
# 使い方：  .\build.ps1            デバッグ版（app\build\outputs\apk\debug）
#          .\build.ps1 -Release   配る版（署名する。鍵は devtools\riftgate-release の android-release.p12 と、
#                                 その合言葉を DPAPI で守った android-release.dpapi。make-android-key.ps1 で作る）
param([switch]$Release)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$tools = if ($env:RIFTGATE_DEVTOOLS) { $env:RIFTGATE_DEVTOOLS } else { Join-Path $env:USERPROFILE 'devtools' }
$env:JAVA_HOME = Join-Path $tools 'jdk21'
$env:ANDROID_HOME = Join-Path $tools 'android-sdk'
$env:ANDROID_NDK_HOME = Join-Path $env:ANDROID_HOME 'ndk\29.0.14206865'
$env:GOROOT = Join-Path $tools 'go'
$env:GOPATH = Join-Path $tools 'gopath'
$env:GOCACHE = Join-Path $tools 'gocache'   # AppData に置かない
$env:GOFLAGS = '-mod=mod'
$env:Path = "$env:JAVA_HOME\bin;$env:GOROOT\bin;$env:GOPATH\bin;$env:Path"

# 1) Xray（Windows 版と同じ v26.11.9。go.mod でコミットを固定）を Android 用の .aar にする
$aar = Join-Path $root 'app\libs\xraylib.aar'
if (-not (Test-Path $aar)) {
    New-Item -ItemType Directory -Force (Split-Path $aar) | Out-Null
    Push-Location (Join-Path $root 'xraylib')
    try {
        if (-not (Get-Command gomobile -ErrorAction SilentlyContinue)) {
            $mv = (Select-String -Path go.mod -Pattern '^\s*golang.org/x/mobile (\S+)').Matches[0].Groups[1].Value
            go install "golang.org/x/mobile/cmd/gomobile@$mv" "golang.org/x/mobile/cmd/gobind@$mv"
            gomobile init
        }
        # -checklinkname=0：Xray が Android で使う部品（anet）が Go の中の関数を直接呼ぶため
        gomobile bind -target=android/arm64 -androidapi 24 -trimpath -ldflags="-s -w -buildid= -checklinkname=0" -o $aar .
        if ($LASTEXITCODE -ne 0) { throw 'gomobile bind failed' }
    } finally { Pop-Location }
}

# 2) 地図データ（Windows 版のビルドで vendor\xray に入るもの）
$assets = Join-Path $root 'app\src\main\assets'
New-Item -ItemType Directory -Force $assets | Out-Null
foreach ($n in 'geoip.dat', 'geosite.dat') { Copy-Item (Join-Path $root "..\vendor\xray\$n") $assets -Force }

# 3) APK
if (-not (Test-Path (Join-Path $root 'local.properties'))) {
    # / で書く（\ は properties ではエスケープの記号になる）
    "sdk.dir=" + ($env:ANDROID_HOME -replace '\\', '/') | Set-Content (Join-Path $root 'local.properties') -Encoding ascii
}
if ($Release) {
    Add-Type -AssemblyName System.Security
    $rel = Join-Path $tools 'riftgate-release'
    $ks = Join-Path $rel 'android-release.p12'
    $enc = Join-Path $rel 'android-release.dpapi'
    if (-not (Test-Path $ks) -or -not (Test-Path $enc)) { throw "signing key not found in $rel (run make-android-key.ps1 once)" }
    $env:RIFTGATE_KS_FILE = $ks
    $env:RIFTGATE_KS_PASS = [Text.Encoding]::UTF8.GetString([System.Security.Cryptography.ProtectedData]::Unprotect(
        [IO.File]::ReadAllBytes($enc), [Text.Encoding]::UTF8.GetBytes('riftgate-android-release'), 'CurrentUser'))
}
Push-Location $root
try {
    & .\gradlew.bat ($(if ($Release) { 'assembleRelease' } else { 'assembleDebug' })) --console=plain
    if ($LASTEXITCODE -ne 0) { throw 'gradle build failed' }
} finally {
    Pop-Location
    Remove-Item Env:RIFTGATE_KS_PASS, Env:RIFTGATE_KS_FILE -ErrorAction SilentlyContinue
}
if ($Release) {
    # 署名を確かめて、配る名前で dist に置く
    $apk = Join-Path $root 'app\build\outputs\apk\release\app-release.apk'
    $bt = Get-ChildItem (Join-Path $env:ANDROID_HOME 'build-tools') | Sort-Object Name | Select-Object -Last 1
    & (Join-Path $bt.FullName 'apksigner.bat') verify --print-certs $apk
    if ($LASTEXITCODE -ne 0) { throw 'apksigner verify failed' }
    $ver = (Select-String -Path (Join-Path $root 'app\build.gradle.kts') -Pattern 'versionName = "([^"]+)"').Matches[0].Groups[1].Value
    $dist = Join-Path $root '..\dist'
    New-Item -ItemType Directory -Force $dist | Out-Null
    Copy-Item $apk (Join-Path $dist "Riftgate-android-$ver.apk") -Force
    # ホストの Riftgate.exe に入れる分（サーバーに置いて、友達のアプリの「アップデート」で配る）。中身は「versionCode versionName」
    $code = (Select-String -Path (Join-Path $root 'app\build.gradle.kts') -Pattern 'versionCode = (\d+)').Matches[0].Groups[1].Value
    $host_ = Join-Path $root 'app\build\riftgate-release'
    New-Item -ItemType Directory -Force $host_ | Out-Null
    Copy-Item $apk (Join-Path $host_ 'Riftgate.apk') -Force
    [IO.File]::WriteAllText((Join-Path $host_ 'version.txt'), "$code $ver")
    "-> dist\Riftgate-android-$ver.apk  sha256=" + (Get-FileHash -Algorithm SHA256 (Join-Path $dist "Riftgate-android-$ver.apk")).Hash.ToLowerInvariant()
}
