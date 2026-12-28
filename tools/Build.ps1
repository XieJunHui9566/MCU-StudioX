param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug', [string]$BuildArtifactsDirectory)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$buildArguments = @()
if ($BuildArtifactsDirectory)
{
    # 隔离构建目录避免验证时覆盖正在运行的工作台程序集。
    $buildArguments = @('--artifacts-path', [IO.Path]::GetFullPath($BuildArtifactsDirectory))
}
# 源码开发需要 .NET SDK。关闭首次运行的持久副作用，并归还调用者原有的进程环境。
$before = @{}
try
{
    foreach ($key in 'DOTNET_ADD_GLOBAL_TOOLS_TO_PATH', 'DOTNET_GENERATE_ASPNET_CERTIFICATE', 'DOTNET_CLI_TELEMETRY_OPTOUT')
    {
        $before[$key] = [Environment]::GetEnvironmentVariable($key)
    }
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    & dotnet build (Join-Path $projectRoot 'StudioX.slnx') --configuration $Configuration --nologo @buildArguments
    if ($LASTEXITCODE -ne 0)
    {
        throw 'StudioX build failed.'
    }
}
finally
{
    foreach ($key in $before.Keys)
    {
        if ($null -eq $before[$key])
        {
            Remove-Item -LiteralPath "Env:$key" -ErrorAction SilentlyContinue
        }
        else
        {
            [Environment]::SetEnvironmentVariable($key, $before[$key], 'Process')
        }
    }
}
