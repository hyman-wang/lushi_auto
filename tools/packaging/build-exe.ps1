# 打包 HSArriver-Turbo 为单文件 exe（负载分段布局 HSATZIP3）。
#
# 负载拆成**两段独立 zip**，由启动器按需解压到不同目录：
#   python 段 → D:\HSArriverTurbo\python-<指纹>   （跨版本复用；--home / HSARRIVER_HOME 可改）
#       独立 CPython 3.12 + 项目依赖（从 .venv 复制，不依赖目标机 Python）。
#       目录名用**内容指纹**（对 staged 文件树逐文件哈希）而不是版本号：
#       依赖没变 → 指纹不变 → 升级新 exe 不再重解压这 ~600MB（旧布局每次
#       换版本都全量重解压，实测 97% 的字节与上一版完全相同）。
#       压缩结果按指纹缓存（build\payload-python-<指纹>.zip）：staging 之后
#       依赖没变就连 zip 也不用重打，整个构建快很多。
#   app 段    → D:\HSArriverTurbo\app-<版本>       （每版重解，仅 ~20MB）
#       项目源码 + web/ + assets/ + cards.json + OCR 模型。
#       **不含 ui_config.json**：用户昵称/日志路径是隐私，便携模式也不读它
#       （配置走固定数据目录），打进 exe 只会白白泄露。
# 用户数据（ui_config.json）不在 exe 里管：启动器设 HSARRIVER_DATA 指向固定
# 数据目录，Python 端（config.py）自己读写/迁移，升级不丢设置。
#
# exe 布局：launcher.exe + python.zip + app.zip + 56 字节页脚
#   [pyOffset:8][pyLen:8][指纹:16 ASCII][appOffset:8][appLen:8]["HSATZIP3"]
# 页脚固定 56 字节，从尾部扫描（Authenticode 签名会追加在页脚之后）。
#
# 产物：dist\HSArriver-Turbo-<版本>.exe（启动器 + 两段 zip 负载）

param(
    [switch]$SkipStaging
)

$ErrorActionPreference = "Stop"
# 本脚本在 tools\packaging\：仓库根 = 上两级，构建产物仍放 build\（已被 .gitignore 忽略）。
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$build = Join-Path $root "build"
$versionSource = Join-Path $root "version.py"
if (-not (Test-Path $versionSource)) { throw "找不到 version.py：$versionSource" }
$versionText = Get-Content $versionSource -Raw -Encoding UTF8
# 版本号两种写法都认：VERSION = "1.3.25"（本分支）或 __version__ = "1.3.25"（旧格式）。
if ($versionText -match '(?m)^\s*VERSION\s*=\s*"([^"]+)"') {
    $appVersion = $Matches[1]
} elseif ($versionText -match '__version__\s*=\s*"([^"]+)"') {
    $appVersion = $Matches[1]
} else {
    throw 'version.py 里找不到 VERSION = "x.y.z"'
}
Write-Host "版本：$appVersion"
$pyStage = Join-Path $build "payload-python"
$appStage = Join-Path $build "payload-app"
$basePy = ((Get-Content (Join-Path $root ".venv\pyvenv.cfg")) |
    Where-Object { $_ -match '^home\s*=' } |
    ForEach-Object { ($_ -replace '^home\s*=\s*', '').Trim() })
$venvSite = Join-Path $root ".venv\Lib\site-packages"

if (-not $SkipStaging -and -not (Test-Path $basePy)) { throw "找不到 .venv 的基础解释器：$basePy" }
if (-not $SkipStaging -and -not (Test-Path $venvSite)) { throw "找不到 .venv 的 site-packages：$venvSite" }

function Invoke-Robocopy {
    param([string]$Source, [string]$Destination, [string[]]$Options)
    & robocopy $Source $Destination @Options | Out-Null
    $code = $LASTEXITCODE
    if ($code -ge 8) { throw "robocopy 失败（exit $code）：$Source -> $Destination" }
}

function Format-Size {
    param([long]$Bytes)
    return "{0:N0} MB" -f ($Bytes / 1MB)
}

function Get-TreeFingerprint {
    # 对目录树算内容指纹：SHA256( 每个文件 "相对路径\0大小\0文件SHA256\n" 的有序拼接 )，
    # 取前 16 个十六进制字符。只看内容（路径/大小/字节），与文件时间戳无关 ——
    # 同样的依赖无论何时重打，指纹都相同，解压端就能跨版本复用。
    param([string]$Dir)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    $manifest = New-Object System.Text.StringBuilder
    $rootPath = (Get-Item $Dir).FullName
    $files = Get-ChildItem $Dir -Recurse -File | Sort-Object FullName
    foreach ($f in $files) {
        $rel = $f.FullName.Substring($rootPath.Length + 1)
        $h = [System.BitConverter]::ToString($sha.ComputeHash([System.IO.File]::ReadAllBytes($f.FullName))) -replace '-', ''
        [void]$manifest.Append("$rel`0$($f.Length)`0$h`n")
    }
    $fpBytes = $sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($manifest.ToString()))
    $sha.Dispose()
    return ([System.BitConverter]::ToString($fpBytes) -replace '-', '').Substring(0, 16).ToLowerInvariant()
}

if (-not $SkipStaging) {
    Write-Host "[1/5] 准备负载目录..."
    foreach ($d in @($pyStage, $appStage)) {
        if (Test-Path $d) { Remove-Item $d -Recurse -Force }
    }
    New-Item -ItemType Directory -Force (Join-Path $pyStage "python"), (Join-Path $appStage "app") | Out-Null

    $common = @("/E", "/NFL", "/NDL", "/NJH", "/NJS", "/NP", "/R:1", "/W:1", "/XF", "*.pyc")

    Write-Host "      复制 Python 运行时..."
    Invoke-Robocopy -Source $basePy -Destination (Join-Path $pyStage "python") -Options ($common + @(
        "/XD", (Join-Path $basePy "Lib\test"), (Join-Path $basePy "Lib\idlelib"),
        (Join-Path $basePy "Lib\turtledemo"), (Join-Path $basePy "include"),
        (Join-Path $basePy "libs"), "__pycache__"))

    # 基础解释器自带的 pip 与 .venv 的版本不同，先清空再整体覆盖，避免混装。
    $targetSite = Join-Path $pyStage "python\Lib\site-packages"
    if (Test-Path $targetSite) { Remove-Item $targetSite -Recurse -Force }
    Write-Host "      复制项目依赖（约 830 MB，需要一会儿）..."
    Invoke-Robocopy -Source $venvSite -Destination $targetSite -Options ($common + @("/XD", "__pycache__"))

    Write-Host "      复制项目源码与资源..."
    $app = Join-Path $appStage "app"
    Copy-Item (Join-Path $root "*.py") $app -Force
    foreach ($name in @("cards.json", "requirements.txt", "README.md",
                        "LICENSE", "CHANGELOG.md", "env.example.json")) {
        $source = Join-Path $root $name
        if (Test-Path $source) { Copy-Item $source $app -Force }
    }
    foreach ($name in @("src", "web", "assets", "constants", "docs", "tools")) {
        Invoke-Robocopy -Source (Join-Path $root $name) -Destination (Join-Path $app $name) -Options $common
    }

    Write-Host ("      负载大小：python {0} + app {1}" -f
        (Format-Size (Get-ChildItem $pyStage -Recurse -File | Measure-Object Length -Sum).Sum),
        (Format-Size (Get-ChildItem $appStage -Recurse -File | Measure-Object Length -Sum).Sum))
}

if (-not (Test-Path $pyStage)) { throw "找不到 python 负载目录（先别用 -SkipStaging）：$pyStage" }
if (-not (Test-Path $appStage)) { throw "找不到 app 负载目录（先别用 -SkipStaging）：$appStage" }

Write-Host "[2/5] 计算 python 段内容指纹（逐文件哈希，约需一两分钟）..."
$fingerprint = Get-TreeFingerprint -Dir $pyStage
Write-Host "      指纹：$fingerprint"

$pyZip = Join-Path $build "payload-python-$fingerprint.zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue
Write-Host "[3/5] 压缩负载..."
if (Test-Path $pyZip) {
    Write-Host "      python 段命中缓存：$(Split-Path $pyZip -Leaf)（依赖未变，跳过压缩）"
} else {
    Write-Host "      压缩 python 段（Deflate，速度优先）..."
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $pyStage, $pyZip, [System.IO.Compression.CompressionLevel]::Fastest, $false)
    # 只保留最新一份 python 段缓存：不同指纹各 ~250MB，攒着纯属浪费磁盘。
    Get-ChildItem $build -Filter "payload-python-*.zip" |
        Where-Object { $_.Name -ne (Split-Path $pyZip -Leaf) } |
        ForEach-Object { Remove-Item $_.FullName -Force }
}
# 旧的单段布局（HSATZIP1/2）残留，顺手清掉，避免新旧混淆。
foreach ($legacy in @((Join-Path $build "payload"), (Join-Path $build "payload.zip"))) {
    if (Test-Path $legacy) { Remove-Item $legacy -Recurse -Force }
}
$appZip = Join-Path $build "payload-app.zip"
if (Test-Path $appZip) { Remove-Item $appZip -Force }
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $appStage, $appZip, [System.IO.Compression.CompressionLevel]::Fastest, $false)
Write-Host ("      压缩包：python {0} + app {1}" -f
    (Format-Size (Get-Item $pyZip).Length), (Format-Size (Get-Item $appZip).Length))

Write-Host "[4/5] 编译启动器..."
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "找不到 .NET Framework 编译器：$csc" }
$launcher = Join-Path $build "launcher.exe"
$manifest = Join-Path $PSScriptRoot "app.manifest"
$source = Join-Path $PSScriptRoot "Launcher.cs"
$versionInfo = Join-Path $build "VersionInfo.cs"
$versionClass = @"
namespace HSArriverTurbo
{
    internal static class BuildInfo
    {
        public const string Version = "$appVersion";
        public const string PythonFingerprint = "$fingerprint";
    }
}
"@
Set-Content -Path $versionInfo -Value $versionClass -Encoding UTF8
& $csc /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
    /out:$launcher "/win32manifest:$manifest" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
    $source $versionInfo
if ($LASTEXITCODE -ne 0) { throw "启动器编译失败（csc exit $LASTEXITCODE）" }

Write-Host "[5/5] 合并为单文件 exe..."
$dist = Join-Path $root "dist"
New-Item -ItemType Directory -Force $dist | Out-Null
$out = Join-Path $dist "HSArriver-Turbo-$appVersion.exe"
Copy-Item $launcher $out -Force
$pyOffset = (Get-Item $out).Length
$pyLen = (Get-Item $pyZip).Length
$appOffset = $pyOffset + $pyLen
$appLen = (Get-Item $appZip).Length

$outStream = [System.IO.File]::Open($out, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write)
try {
    foreach ($z in @($pyZip, $appZip)) {
        $zipStream = [System.IO.File]::OpenRead($z)
        try { $zipStream.CopyTo($outStream) } finally { $zipStream.Dispose() }
    }
    # 页脚（56 字节）：[pyOffset:8][pyLen:8][指纹:16][appOffset:8][appLen:8]["HSATZIP3"]
    $footer = New-Object byte[] 56
    [Array]::Copy([BitConverter]::GetBytes([int64]$pyOffset), 0, $footer, 0, 8)
    [Array]::Copy([BitConverter]::GetBytes([int64]$pyLen), 0, $footer, 8, 8)
    [Array]::Copy([Text.Encoding]::ASCII.GetBytes($fingerprint), 0, $footer, 16, 16)
    [Array]::Copy([BitConverter]::GetBytes([int64]$appOffset), 0, $footer, 32, 8)
    [Array]::Copy([BitConverter]::GetBytes([int64]$appLen), 0, $footer, 40, 8)
    [Array]::Copy([Text.Encoding]::ASCII.GetBytes("HSATZIP3"), 0, $footer, 48, 8)
    $outStream.Write($footer, 0, $footer.Length)
}
finally { $outStream.Dispose() }

# 不使用本机自签名证书：项目要公开到 GitHub，正式发布应使用 CA 代码签名证书
# （或 Microsoft Trusted Signing）；本机自签名只对当前机器有效，且私钥不应随项目分发。

# 本机自签名（可选）：证书存在 CurrentUser\My，私钥 NonExportable，**绝不入库**。
# 作用仅限本机 —— UAC 会显示"已验证的发布者: <CN>"而不是黄色的"发布者: 未知"。
# 换机器/公开分发仍需 CA 签发证书（OV/EV）。
$signSubject = "CN=HSArriverTurbo Local"
$signCert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
    Where-Object { $_.Subject -eq $signSubject } | Select-Object -First 1
if ($signCert) {
    $sig = Set-AuthenticodeSignature -FilePath $out -Certificate $signCert -HashAlgorithm SHA256
    Write-Host "已签名：$signSubject（$($sig.Status)）"
} else {
    Write-Host "未找到本机签名证书（跳过签名；UAC 会显示「发布者未知」）"
}

$finalSize = (Get-Item $out).Length
$hash = (Get-FileHash $out -Algorithm SHA256).Hash
Write-Host ""
Write-Host "完成：$out"
Write-Host "版本：$appVersion ｜ python 段指纹：$fingerprint"
Write-Host "大小：$(Format-Size $finalSize)"
Write-Host "SHA256：$hash"
Set-Content -Path (Join-Path $dist "HSArriver-Turbo-$appVersion.exe.sha256") -Value "$hash  HSArriver-Turbo-$appVersion.exe" -Encoding ASCII
