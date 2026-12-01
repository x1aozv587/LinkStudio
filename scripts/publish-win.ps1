param(
    [string]$Runtime = "win-x64",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $repoRoot "Directory.Build.props"
$projPath = Join-Path $repoRoot "src\LinkStudio.Desktop.Win\LinkStudio.Desktop.Win.csproj"

[xml]$propsXml = Get-Content -Path $propsPath -Encoding UTF8
$version = $propsXml.Project.PropertyGroup.Version.Trim()
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "无法从 Directory.Build.props 读取版本号。"
}

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
$suffix = if ($FrameworkDependent) { "$Runtime-fx" } else { $Runtime }
$packageName = "LinkStudio-v$version-$suffix"
$publishRoot = Join-Path $repoRoot "publish"
$outDir = Join-Path $publishRoot $packageName
$zipPath = Join-Path $publishRoot "$packageName.zip"

Write-Host "=== LinkStudio Windows 打包开始 ===" -ForegroundColor Cyan
Write-Host "版本号: v$version"
Write-Host "目标平台: $Runtime (SelfContained=$selfContained)"
Write-Host "输出目录: $outDir"

if (Test-Path $outDir) {
    Remove-Item -Path $outDir -Recurse -Force
}
if (Test-Path $zipPath) {
    Remove-Item -Path $zipPath -Force
}

New-Item -ItemType Directory -Force -Path $outDir | Out-Null

# 使用 Release 发布并剔除 PDB 调试符号，减小分发包体积。
dotnet publish $projPath `
    -c Release `
    -r $Runtime `
    --self-contained $selfContained `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $outDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish 失败，退出码: $LASTEXITCODE"
}

# 关键产物完整性校验，防止打包漏文件或误打入跨平台占位串口 DLL。
$exePath = Join-Path $outDir "LinkStudio.exe"
if (-not (Test-Path $exePath)) {
    throw "未找到主程序 $exePath"
}

$indexPath = Join-Path $outDir "wwwroot\index.html"
if (-not (Test-Path $indexPath)) {
    throw "未找到静态入口 $indexPath"
}

$serialDll = Join-Path $outDir "System.IO.Ports.dll"
if (-not (Test-Path $serialDll)) {
    throw "未找到 $serialDll"
}

$serialSizeKb = [Math]::Round((Get-Item $serialDll).Length / 1KB, 1)
if ($serialSizeKb -lt 60) {
    throw "检测到 System.IO.Ports.dll 体积异常 ($serialSizeKb KB)，可能被跨平台占位版覆盖！"
}

Write-Host "产物校验通过: LinkStudio.exe, wwwroot/index.html, System.IO.Ports.dll ($serialSizeKb KB)" -ForegroundColor Green

Write-Host "正在压缩分发包..." -ForegroundColor Cyan
Compress-Archive -Path $outDir -DestinationPath $zipPath -CompressionLevel Optimal

$zipSizeMb = [Math]::Round((Get-Item $zipPath).Length / 1MB, 2)
Write-Host "=== 打包完成 ===" -ForegroundColor Green
Write-Host "免安装目录: $outDir"
Write-Host "分发压缩包: $zipPath ($zipSizeMb MB)"
