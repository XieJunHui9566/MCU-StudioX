param(
    [Parameter(Mandatory = $true)][string]$CubeF1Directory,
    [Parameter(Mandatory = $true)][string]$CubeF4Directory,
    [Parameter(Mandatory = $true)][string]$SourceDirectory,
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [switch]$AggregateForValidation,
    [Parameter(Mandatory = $true)][string]$PythonExecutable,
    [string]$CliExecutable
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Invoke-StudioXPrivateTool.ps1')
$root = Split-Path -Parent $PSScriptRoot
$python = (Resolve-Path -LiteralPath $PythonExecutable).Path
if (!$CliExecutable)
{
    $CliExecutable = Join-Path $root 'src/StudioX.Cli/bin/Debug/net10.0/StudioX.Cli.exe'
}
$cli = (Resolve-Path -LiteralPath $CliExecutable).Path
$CubeF1Directory = (Resolve-Path -LiteralPath $CubeF1Directory).Path
$CubeF4Directory = (Resolve-Path -LiteralPath $CubeF4Directory).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($output) | Out-Null
$source = [IO.Path]::GetFullPath($SourceDirectory)
$rtos = Join-Path $CubeF4Directory 'Middlewares/Third_Party/FreeRTOS/Source'
foreach ($family in @('f1', 'f4'))
{
    $cube = if ($family -eq 'f1')
    {
        $CubeF1Directory
    }
    else
    {
        $CubeF4Directory
    }
    $spl = if ($family -eq 'f1')
    {
        Join-Path $source 'f1-dfp/Device'
    }
    else
    {
        Join-Path $source 'f4-spl/STM32F4xx_DSP_StdPeriph_Lib_V1.8.0/Libraries'
    }
    $pdsc = if ($family -eq 'f1')
    {
        Join-Path $source 'f1-dfp/Keil.STM32F1xx_DFP.pdsc'
    }
    else
    {
        Join-Path $source 'Keil.STM32F4xx_DFP.pdsc'
    }
    $destination = if ($AggregateForValidation)
    {
        Join-Path $output "studiox.stm32$family-0.1.1.mcupack"
    }
    else
    {
        $output
    }
    [string[]]$modeArguments = if ($AggregateForValidation)
    {
        @()
    }
    else
    {
        @('--split')
    }
    $recipe = @('-s', '-B', (Join-Path $PSScriptRoot 'New-Stm32SeriesPack.py'), '--cli', $cli, '--series', $family,
        '--cube', $cube, '--spl', $spl, '--pdsc', $pdsc, '--provenance', (Join-Path $root "examples/packs/st.stm32-series/$family-provenance.json"),
        '--rtos', $rtos, '--output', $destination) + $modeArguments
    Invoke-StudioXPrivateTool -Program $python -ToolArguments $recipe -TimeoutMilliseconds 1800000
}
if (!$AggregateForValidation)
{
    Invoke-StudioXPrivateTool -Program $python -ToolArguments @('-s', '-B', (Join-Path $PSScriptRoot 'Index-Stm32Packs.py'), $output)
}
