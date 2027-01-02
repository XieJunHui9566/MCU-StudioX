#requires -Version 7.2
<#
以已安装的 pc.mingw 组件离线重建 XC8 响应文件适配器。
输出目录必须为新目录；不覆盖仓库资源或组件文件。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Toolsets,
    [Parameter(Mandatory)][string] $OutputDirectory
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '需要 Windows x64。' }
$bin = Join-Path (Resolve-Path -LiteralPath $Toolsets).ProviderPath 'pc.mingw/1.0.0/gcc/bin'
$directory = (New-Item -ItemType Directory -Path $OutputDirectory).FullName
$source = Join-Path $PSScriptRoot 'PicXc8Args.c'
$reference = Join-Path $PSScriptRoot '../../Resources/Pic/PicXc8Args.exe'
$target = Join-Path $directory 'PicXc8Args.exe'
$originalPath = $env:PATH
$originalTemp = $env:TEMP
$originalTmp = $env:TMP
try {
    $env:PATH = $bin + ';' + [Environment]::SystemDirectory
    $env:TEMP = $env:TMP = $directory
    & (Join-Path $bin 'gcc.exe') -std=c11 -Os -Wall -Wextra -Werror -municode -static '-Wl,--no-insert-timestamp' -s $source -o $target
    if ($LASTEXITCODE) { throw "编译失败 $LASTEXITCODE" }
    $digest = (Get-FileHash -LiteralPath $target).Hash
    if ($digest -ne (Get-FileHash -LiteralPath $reference).Hash) { throw "与内置适配器不一致 $digest" }
    Write-Host "PASS PicXc8Args.exe SHA-256 $digest"
}
finally {
    $env:PATH = $originalPath
    $env:TEMP = $originalTemp
    $env:TMP = $originalTmp
}
