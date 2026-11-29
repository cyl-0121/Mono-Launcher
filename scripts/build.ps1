#requires -Version 5.1
<#
.SYNOPSIS
  MonoLauncher 可复现构建脚本。

.DESCRIPTION
  还原依赖、编译、运行测试，并按需发布 self-contained 单文件 EXE。

.PARAMETER Publish
  发布 Release 单文件版本到 publish/win-x64。

.PARAMETER SkipTests
  跳过单元测试。

.EXAMPLE
  ./scripts/build.ps1
  ./scripts/build.ps1 -Publish
#>
param(
    [switch]$Publish,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

Write-Host "== MonoLauncher build ==" -ForegroundColor Cyan
Write-Host "root: $root"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "未找到 dotnet。请安装 .NET SDK 10.0，或把 SDK 目录加入 PATH。"
}

$sdk = (dotnet --version)
Write-Host "SDK: $sdk"

Write-Host "`n-- restore --" -ForegroundColor Yellow
dotnet restore MonoLauncher.slnx
if ($LASTEXITCODE -ne 0) { throw "restore 失败" }

Write-Host "`n-- build --" -ForegroundColor Yellow
dotnet build MonoLauncher.slnx -c Debug --no-restore
if ($LASTEXITCODE -ne 0) { throw "build 失败" }

if (-not $SkipTests) {
    Write-Host "`n-- test --" -ForegroundColor Yellow
    dotnet test tests/MonoLauncher.Tests/MonoLauncher.Tests.csproj --no-build -v q
    if ($LASTEXITCODE -ne 0) { throw "测试失败" }
}

if ($Publish) {
    Write-Host "`n-- publish (win-x64 single file) --" -ForegroundColor Yellow
    $out = Join-Path $root 'publish/win-x64'
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    dotnet publish src/MonoLauncher.App/MonoLauncher.App.csproj `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -o $out
    if ($LASTEXITCODE -ne 0) { throw "publish 失败" }

    # LLamaSharp resolves llama.dll through runtimes/<rid>/native/<avx-variant> next to the exe.
    # Single-file publishing folds the native files into the bundle and drops those variant
    # sub-directories, so the local AI model fails with "type initializer for NativeApi threw".
    # Keep a real copy of runtimes beside the exe; the bundle stays for Skia/Avalonia.
    Write-Host "`n-- native sidecar (LLamaSharp) --" -ForegroundColor Yellow
    $sidecar = Join-Path $root 'publish/_sidecar'
    if (Test-Path $sidecar) { Remove-Item $sidecar -Recurse -Force }
    dotnet publish src/MonoLauncher.App/MonoLauncher.App.csproj `
        -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=false `
        -p:DebugType=None `
        -o $sidecar
    if ($LASTEXITCODE -ne 0) { throw "sidecar publish 失败" }

    $srcRt = Join-Path $sidecar 'runtimes'
    if (-not (Test-Path $srcRt)) { throw "sidecar 输出里没有 runtimes 目录" }
    $dstRt = Join-Path $out 'runtimes'
    if (Test-Path $dstRt) { Remove-Item $dstRt -Recurse -Force }
    New-Item -ItemType Directory -Path $dstRt | Out-Null
    Copy-Item (Join-Path $srcRt 'win-x64') (Join-Path $dstRt 'win-x64') -Recurse -Force
    Remove-Item $sidecar -Recurse -Force
    Write-Host "已旁置 runtimes/win-x64（本地 AI 推理需要）" -ForegroundColor Green

    # 符号文件不分发：SkiaSharp / HarfBuzz 的 pdb 有几 MB，对用户没用
    Get-ChildItem $out -Filter *.pdb -File -ErrorAction SilentlyContinue | Remove-Item -Force

    $exe = Join-Path $out 'MonoLauncher.exe'
    Write-Host "`n产物: $exe" -ForegroundColor Green
    Write-Host ("大小: {0:N1} MB" -f ((Get-Item $exe).Length / 1MB))
}

Write-Host "`n完成。" -ForegroundColor Green
