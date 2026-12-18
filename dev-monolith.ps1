<#
.SYNOPSIS
  MonolithEngine 本机联调：拷贝 DLL 到指定目录，并以带「Rust 调试」页的构建启动桌面 UI。

.DESCRIPTION
  「Rust 调试」页由 LeagueBackupper.UI.csproj 的 MonolithDebug 编译条件控制，
  本脚本负责传齐 PaidDll / PaidTerms / MonolithDebug 参数，无需手动敲 MSBuild 属性。

.EXAMPLE
  .\dev-monolith.ps1                       # 用现有 DLL 直接启动调试 UI
  .\dev-monolith.ps1 -Rebuild              # 先重新编译 Rust，再启动
  .\dev-monolith.ps1 -NoRun                # 只拷贝 DLL 和协议，不启动 UI
  .\dev-monolith.ps1 -TargetDir D:\tmp\lb  # 拷到自定义目录
#>
param(
    [string]$RustRoot = 'D:\wsp\MonolithEngine',
    [string]$TargetDir = (Join-Path $PSScriptRoot '.monolith-dev'),
    [switch]$Rebuild,
    [switch]$NoRun,
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release'
)
$ErrorActionPreference = 'Stop'

function Assert-Exit([string]$step) {
    if ($LASTEXITCODE -ne 0) { throw "$step 失败，退出码 $LASTEXITCODE。" }
}

$manifest = Join-Path $RustRoot 'Cargo.toml'
if (-not (Test-Path -LiteralPath $manifest)) {
    throw "找不到 Rust 项目：$manifest（请用 -RustRoot 指定正确路径）。"
}

if ($Rebuild) {
    Write-Host "正在编译 Rust（release lib）…"
    & cargo build --locked --release --lib --manifest-path $manifest
    Assert-Exit 'cargo build'
}

$sourceDll = Join-Path $RustRoot 'target\release\MonolithEngine.dll'
$sourceTerms = Join-Path $RustRoot 'terms.dev.txt'
foreach ($file in @($sourceDll, $sourceTerms)) {
    if (-not (Test-Path -LiteralPath $file)) {
        throw "缺少 $([IO.Path]::GetFileName($file))：$file。可先运行 .\dev-monolith.ps1 -Rebuild。"
    }
}

$target = [IO.Path]::GetFullPath($TargetDir)
New-Item -ItemType Directory -Force -Path $target | Out-Null
$dll = Join-Path $target 'MonolithEngine.dll'
$terms = Join-Path $target 'terms.dev.txt'
Copy-Item -LiteralPath $sourceDll -Destination $dll -Force
Copy-Item -LiteralPath $sourceTerms -Destination $terms -Force
Write-Host "已拷贝 DLL 与协议到：$target"

if ($NoRun) { return }

$ui = Join-Path $PSScriptRoot 'LeagueBackupper.UI\LeagueBackupper.UI.csproj'
$artifacts = Join-Path $target "artifacts-$Configuration"
$props = @(
    '-p:MonolithDebug=true',
    "-p:PaidDll=$dll",
    "-p:PaidTerms=$terms"
)
Write-Host "正在启动 UI（$Configuration，含 Rust 调试页）…"
& dotnet run --project $ui -c $Configuration --artifacts-path $artifacts @props
Assert-Exit 'dotnet run'
