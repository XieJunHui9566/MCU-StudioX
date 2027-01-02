#requires -Version 7.2
<#
使用本地 pc.mingw、arm.gnu 工具集及上游源码重建两个 AppContainer 辅助程序。
输出放在全新目录中，不替换已安装工具或项目资源。下载仅在显式指定 -Download 时进行。
#>
[CmdletBinding(DefaultParameterSetName = 'Offline')]
param(
    [Parameter(Mandatory)][string] $Toolsets,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Offline')][string] $SourceArchives,
    [Parameter(Mandatory, ParameterSetName = 'Download')][switch] $Download
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '需要 Windows x64。' }
$versions = [ordered]@{
    '1.10.2' = 'CE35865411F0490368A8FC383F29071DE6690CBADC27704734978221F25E2BED'
    '1.12.1' = '821BDFF48A3F683BC4BB3B6F0B5FE7B2D647CF65D52AEB63328C91A6C6DF285A'
}
$git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
$root = (Resolve-Path -LiteralPath $Toolsets).ProviderPath
$bin = Join-Path $root 'pc.mingw/1.0.0/gcc/bin'
$cmake = Join-Path $root 'arm.gnu/1.0.0/cmake/bin/cmake.exe'
$ninja = Join-Path $root 'arm.gnu/1.0.0/ninja/ninja.exe'
$out = (New-Item -Path $OutputDirectory -ItemType Directory).FullName
$patch = Join-Path $PSScriptRoot 'appcontainer.patch'
$originalPath = $env:PATH
$originalCeiling = $env:GIT_CEILING_DIRECTORIES
try {
    $env:PATH = $bin + ';' + [Environment]::SystemDirectory
    $env:GIT_CEILING_DIRECTORIES = $out
    foreach ($v in $versions.Keys) {
        $file = "ninja-$v.tar.gz"
        if ($Download) {
            $archive = Join-Path $out $file
            Invoke-WebRequest "https://codeload.github.com/ninja-build/ninja/tar.gz/refs/tags/v$v" -OutFile $archive
        } else {
            $archive = (Resolve-Path -LiteralPath (Join-Path $SourceArchives $file)).ProviderPath
        }
        if ((Get-FileHash -LiteralPath $archive).Hash -ne $versions[$v]) { throw "源码哈希不匹配 $file" }
        & tar.exe -xf $archive -C $out
        if ($LASTEXITCODE) { throw "源码解包失败 $v" }
        $source = Join-Path $out "ninja-$v"
        $build = Join-Path $out "build-$v"
        & $git -C $source -c core.autocrlf=false apply $patch
        if ($LASTEXITCODE -or (Get-FileHash -LiteralPath "$source/src/subprocess-win32.cc").Hash -ne
            'BEFD1BFD35BC7B3C5440BB8A74045112DBF348777F64C6E0267B32C8C58C8CB4') { throw "补丁校验失败 $v" }
        Copy-Item -LiteralPath "$PSScriptRoot/studiox_cmake.h" -Destination "$source/src"
        if ($v -eq '1.10.2') {
            & $git -C $source -c core.autocrlf=false apply "$PSScriptRoot/depfile-1.10.2.patch"
            if ($LASTEXITCODE) { throw '依赖记录补丁应用失败。' }
            Copy-Item -LiteralPath "$PSScriptRoot/studiox_depfile.h" -Destination "$source/src"
        } else {
            # 上游提供 UTF-8 清单。MinGW 必须通过 windres 将它显式链接进程序。
            '1 24 "ninja.manifest"' | Set-Content -LiteralPath "$source/windows/studiox.rc" -Encoding ascii
            @'

if(MINGW)
    enable_language(RC)
    target_sources(ninja PRIVATE windows/studiox.rc)
endif()
'@ | Add-Content -LiteralPath "$source/CMakeLists.txt"
        }
        & $cmake -S $source -B $build -G Ninja "-DCMAKE_MAKE_PROGRAM=$ninja" "-DCMAKE_C_COMPILER=$bin/gcc.exe" `
            "-DCMAKE_CXX_COMPILER=$bin/g++.exe" '-DCMAKE_BUILD_TYPE=Release' `
            '-DCMAKE_EXE_LINKER_FLAGS=-static -s -Wl,--no-insert-timestamp' '-DBUILD_TESTING=OFF' '-DCMAKE_POLICY_VERSION_MINIMUM=3.5'
        if ($LASTEXITCODE) { throw "CMake 配置失败 $v" }
        & $ninja -C $build -j 8 ninja
        if ($LASTEXITCODE) { throw "编译失败 $v" }
        $program = Join-Path $out "ninja-$v.exe"
        Copy-Item -LiteralPath "$build/ninja.exe" -Destination $program
        if ((& $program --version) -ne $v -or $LASTEXITCODE) { throw "版本不匹配 $v" }
        if ((Get-FileHash -LiteralPath $program).Hash -ne (Get-FileHash -LiteralPath "$PSScriptRoot/ninja-$v.exe").Hash) {
            throw "重建的 Ninja $v 与资源不一致，请检查工具链和源码版本。"
        }
        Get-FileHash -LiteralPath $program
    }
} finally {
    $env:PATH = $originalPath
    $env:GIT_CEILING_DIRECTORIES = $originalCeiling
}
