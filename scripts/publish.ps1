# QuickCut 发布脚本（Windows x64 自包含）
# 用法：
#   powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -SkipTests
#   powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -FfmpegDir "D:\tools\ffmpeg\bin"
#   powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -YtDlpExe "D:\tools\yt-dlp.exe"
#
# 说明：未指定 -YtDlpExe 时依次尝试本机 PATH / 常见位置 / GitHub 官方最新版；
# 产物：artifacts\publish\win-x64\  （双击其中的 QuickCut.exe 即可运行，无需安装 .NET）
param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$OutputDir = "",
    [string]$FfmpegDir = "C:\githubapp\ffmpeg\bin",
    [string]$YtDlpExe = "",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $root "artifacts\publish\$Runtime"
}

# 本机 .NET 10 SDK 可能安装在用户目录，若 dotnet 不在 PATH 则补上
$localDotnet = Join-Path $env:USERPROFILE ".dotnet"
if (Test-Path (Join-Path $localDotnet "dotnet.exe")) {
    # 优先使用用户目录下的 .NET 10 SDK（系统自带 dotnet 可能版本过旧）
    $env:DOTNET_ROOT = $localDotnet
    $env:PATH = "$localDotnet;$env:PATH"
}

Write-Host "==> 工作目录：$root"
Write-Host "==> 输出目录：$OutputDir"

if (-not $SkipTests) {
    Write-Host "==> 运行单元测试"
    & dotnet test (Join-Path $root "tests\QuickCut.Tests\QuickCut.Tests.csproj") -c $Configuration -v q
    if ($LASTEXITCODE -ne 0) { throw "单元测试失败，停止发布。" }
}

if (Test-Path $OutputDir) { Remove-Item $OutputDir -Recurse -Force }
New-Item -ItemType Directory -Path $OutputDir | Out-Null

Write-Host "==> 发布 QuickCut（$Configuration / $Runtime / 自包含）"
$appProj = Join-Path $root "src\QuickCut.App\QuickCut.App.csproj"
& dotnet publish $appProj -c $Configuration -r $Runtime --self-contained true -o $OutputDir `
    -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败。" }

$exe = Join-Path $OutputDir "QuickCut.exe"
if (-not (Test-Path $exe)) { throw "发布产物缺少 QuickCut.exe：$exe" }
if (-not (Test-Path (Join-Path $OutputDir "libvlc\win-x64\libvlc.dll"))) {
    throw "发布产物缺少 libvlc\win-x64\libvlc.dll（LibVLC 运行库未随包复制）。"
}

# 随包携带 FFmpeg / FFprobe（放到发布目录的 tools\ffmpeg\bin，程序启动时优先从这里解析）
$ffTarget = Join-Path $OutputDir "tools\ffmpeg\bin"
Write-Host "==> 复制 FFmpeg 依赖：$FfmpegDir -> $ffTarget"
if (-not (Test-Path (Join-Path $FfmpegDir "ffmpeg.exe")) -or -not (Test-Path (Join-Path $FfmpegDir "ffprobe.exe"))) {
    Write-Warning "在 $FfmpegDir 未找到 ffmpeg.exe / ffprobe.exe，跳过随包携带（需在软件「设置」中手动指定路径）。"
} else {
    New-Item -ItemType Directory -Path $ffTarget -Force | Out-Null
    Get-ChildItem -Path $FfmpegDir -File | Where-Object { $_.Extension -in ".exe", ".dll" -and $_.Name -ne "ffplay.exe" } |
        ForEach-Object { Copy-Item $_.FullName -Destination $ffTarget -Force }
    $ffVer = & (Join-Path $ffTarget "ffmpeg.exe") -version 2>$null | Select-Object -First 1
    Write-Host "    已随包携带：$( $ffVer )"
}

# 随包携带 yt-dlp（在线视频解析/下载引擎，独立于主程序，可单独升级）
# 注意：pip 安装生成的 Scripts\yt-dlp.exe 只有约 100 KB，是依赖本机 Python 的启动器，不能单独分发；
# 这里只接受独立可执行版（官方 standalone 约 23 MB），找不到就下载 GitHub 官方最新版。
$ytTargetDir = Join-Path $OutputDir "tools\yt-dlp"
$ytSource = $YtDlpExe
if (-not [string]::IsNullOrWhiteSpace($ytSource) -and -not (Test-Path $ytSource)) {
    throw "指定的 yt-dlp 不存在：$ytSource"
}
if (-not $ytSource) {
    $candidates = @()
    $cmd = Get-Command yt-dlp.exe -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    $candidates += (Join-Path $env:USERPROFILE ".workbuddy\binaries\python\envs\default\Scripts\yt-dlp.exe")
    $ytSource = $candidates | Where-Object { $_ -and (Test-Path $_) -and ((Get-Item $_).Length -ge 5MB) } | Select-Object -First 1
}
if (-not $ytSource) {
    # 本机没有时尝试从 GitHub 下载官方最新版
    $tmpYt = Join-Path $env:TEMP "yt-dlp-$(Get-Random).exe"
    try {
        Write-Host "==> 下载 yt-dlp：https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe"
        Invoke-WebRequest -Uri "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe" -OutFile $tmpYt -UseBasicParsing
        $ytSource = $tmpYt
    } catch {
        Write-Warning "未能获取 yt-dlp.exe，发布包将不包含在线视频解析引擎（本地粗剪不受影响；可在软件「设置」中指定 yt-dlp 路径）。"
    }
}
if ($ytSource -and (Test-Path $ytSource)) {
    New-Item -ItemType Directory -Path $ytTargetDir -Force | Out-Null
    Copy-Item $ytSource -Destination (Join-Path $ytTargetDir "yt-dlp.exe") -Force
    $ytVer = & (Join-Path $ytTargetDir "yt-dlp.exe") --version 2>$null | Select-Object -First 1
    Write-Host "    已随包携带：yt-dlp $ytVer"
}

# 附带说明文档
$docs = @("README.md", "docs\使用说明.md", "docs\在线视频说明.md", "docs\FFmpeg依赖说明.md")
foreach ($d in $docs) {
    $src = Join-Path $root $d
    if (Test-Path $src) {
        $name = Split-Path -Leaf $src
        Copy-Item $src -Destination (Join-Path $OutputDir $name) -Force
    }
}

$size = (Get-ChildItem $OutputDir -Recurse -File | Measure-Object -Property Length -Sum).Sum
$count = (Get-ChildItem $OutputDir -Recurse -File | Measure-Object).Count
Write-Host ""
Write-Host "发布完成：$OutputDir"
Write-Host ("文件数：{0}，总大小：{1:N1} MB" -f $count, ($size / 1MB))
Write-Host "启动方式：双击 $exe"
