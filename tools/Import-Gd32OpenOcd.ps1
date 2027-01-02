#Requires -Version 7.0
<#
.SYNOPSIS
从用户已安装的 GD32 Embedded Builder 1.5.13 导入专用 OpenOCD，无需改动 ARM 工具集或 PATH。
.EXAMPLE
pwsh -File tools/Import-Gd32OpenOcd.ps1 -BuilderDirectory 'D:\Tools\GD32EB'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BuilderDirectory,
    [string]$DataDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'MCUStudioX')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$component = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../src/StudioX.Engine/Resources/gd32-openocd.json') -Raw |
    ConvertFrom-Json -AsHashtable
$version = $component.version
$source = Join-Path (Resolve-Path -LiteralPath $BuilderDirectory).Path "plugins/com.gd.tools.openocd_$version/Tools/OpenOCD"
function Assert-Gd32PlainPath([string]$Path) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "驱动目录和文件不能使用链接 $Path"
    }
}
function Assert-Gd32Files([string]$Directory) {
    $bin = Join-Path $Directory 'bin'
    Assert-Gd32PlainPath $bin
    if (@(Get-ChildItem -LiteralPath $bin -Force).Count -ne $component.files.Count) { throw "驱动目录包含缺失或多余文件 $bin" }
    foreach ($entry in $component.files.GetEnumerator()) {
        $file = Join-Path $bin $entry.Key
        Assert-Gd32PlainPath $file
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "文件与 $($component.source) 内置清单不一致 $file"
        }
    }
    foreach ($entry in $component.notices.GetEnumerator()) {
        $path = $Directory
        foreach ($segment in $entry.Key.Split('/')) {
            $path = Join-Path $path $segment
            Assert-Gd32PlainPath $path
        }
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "驱动授权声明与清单不符 $path"
        }
    }
}
Assert-Gd32PlainPath $source
Assert-Gd32Files $source
$root = [IO.Path]::GetFullPath($DataDirectory)
foreach ($part in @('', 'vendor-tools', 'gd32-openocd')) {
    if ($part) { $root = Join-Path $root $part }
    [void][IO.Directory]::CreateDirectory($root)
    Assert-Gd32PlainPath $root
}
$destination = Join-Path $root $version
if (Test-Path -LiteralPath $destination) {
    Assert-Gd32PlainPath $destination
    Assert-Gd32Files $destination
    Write-Output "已安装并校验 $destination"
    return
}
# 先生成隔离副本再原子发布。仅供本机使用，不将厂商二进制纳入源码或分发安装包。
$staging = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.staging')
[void](New-Item -ItemType Directory -Path $staging)
[void](New-Item -ItemType Directory -Path (Join-Path $staging 'bin'))
foreach ($file in $component.files.Keys) {
    Copy-Item -LiteralPath (Join-Path $source "bin/$file") -Destination (Join-Path $staging 'bin')
}
foreach ($file in $component.notices.Keys) {
    $notice = Join-Path $staging $file
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($notice))
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination $notice
}
Assert-Gd32Files $staging
[IO.Directory]::Move($staging, $destination)
Write-Output "已导入并校验 $destination"
