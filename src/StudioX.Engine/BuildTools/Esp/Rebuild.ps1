param([Parameter(Mandatory)][string]$Compiler)
$ErrorActionPreference = 'Stop'
$program = (Resolve-Path -LiteralPath $Compiler).Path
$oldPath = $env:PATH
try {
    $env:PATH = [IO.Path]::GetDirectoryName($program) + ';' + $oldPath
    & $program -std=c++17 -municode -Os -s -static -Wall -Wextra -Werror '-Wl,--no-insert-timestamp' `
        "$PSScriptRoot/gcc-guard.cpp" -ladvapi32 -lws2_32 -o "$PSScriptRoot/gcc-guard.exe"
    if ($LASTEXITCODE) { throw "GCC guard build failed ($LASTEXITCODE)" }
    Get-FileHash -LiteralPath "$PSScriptRoot/gcc-guard.exe"
} finally {
    $env:PATH = $oldPath
}
