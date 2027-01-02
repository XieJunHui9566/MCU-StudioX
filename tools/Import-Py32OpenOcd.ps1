#Requires -Version 7.0
<#
.SYNOPSIS
从普冉 PY32_GCC_DFP_V1.0.2.zip 中的 openocd.zip 导入专用驱动与许可证，不安装系统组件。
https://www.puyasemi.com/en/gongjuyuruanjian.html?keywords=GCC
.EXAMPLE
pwsh -File tools/Import-Py32OpenOcd.ps1 -OpenOcdArchive 'D:\Tools\PY32_GCC_DFP_V1.0.2\openocd.zip'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OpenOcdArchive,
    [string]$DataDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'MCUStudioX')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$component = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../src/StudioX.Engine/Resources/py32-openocd.json') -Raw |
    ConvertFrom-Json -AsHashtable
function Assert-Py32PlainPath([string]$Path) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "驱动目录和文件不能使用链接 $Path"
    }
}
function Assert-Py32Files([string]$Directory) {
    Assert-Py32PlainPath $Directory
    $bin = Join-Path $Directory 'bin'
    Assert-Py32PlainPath $bin
    if (@(Get-ChildItem -LiteralPath $bin -Force).Count -ne $component.files.Count) { throw "驱动目录文件数异常 $bin" }
    foreach ($entry in $component.files.GetEnumerator()) {
        $file = Join-Path $bin $entry.Key
        Assert-Py32PlainPath $file
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "文件与 $($component.source) 的内置清单不一致 $file"
        }
    }
}
$root = [IO.Path]::GetFullPath($DataDirectory)
foreach ($part in @('', 'vendor-tools', 'py32-openocd')) {
    if ($part) { $root = Join-Path $root $part }
    [void][IO.Directory]::CreateDirectory($root)
    Assert-Py32PlainPath $root
}
$destination = Join-Path $root $component.version
if (Test-Path -LiteralPath $destination) {
    Assert-Py32Files $destination
    Write-Output "已安装并校验 $destination"
    return
}

# 整包先验哈希。保持原句柄读取，且只释放清单内的 EXE、DLL 和随附许可，避免载入外来的 Tcl。
Assert-Py32PlainPath $OpenOcdArchive
$stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $OpenOcdArchive).Path)
try {
    if ($stream.Length -ne 10318352 -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) -ne $component.archive) {
        throw '请选择普冉 PY32_GCC_DFP_V1.0.2.zip 内原始的 openocd.zip。'
    }
    $stream.Position = 0
    $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
    try {
        $staging = Join-Path $root ([Guid]::NewGuid().ToString('N') + '.staging')
        [void](New-Item -ItemType Directory -Path $staging)
        [void](New-Item -ItemType Directory -Path (Join-Path $staging 'bin'))
        foreach ($file in $component.files.Keys) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry("openocd/bin/$file"), (Join-Path $staging "bin/$file"))
        }
        foreach ($license in @('hidapi', 'libftdi', 'libusb-win32', 'libusb', 'openocd')) {
            $file = "license-$license.txt"
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry("openocd/$file"), (Join-Path $staging $file))
        }
        Assert-Py32Files $staging
        [IO.Directory]::Move($staging, $destination)
    }
    finally { $zip.Dispose() }
}
finally { $stream.Dispose() }
Write-Output "已导入并校验 $destination"
