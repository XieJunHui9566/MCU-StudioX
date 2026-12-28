# 制作与离线验证发生在 IDE 编译之前，使用与 ToolProcessEnvironment 相同的空环境启动原则。
function Invoke-StudioXPrivateTool
{
    param(
        [Parameter(Mandatory)][string]$Program,
        [string[]]$ToolArguments = @(),
        [string]$WorkingDirectory,
        [string[]]$ToolDirectories = @(),
        [string]$InputText,
        [string]$Log,
        [int]$TimeoutMilliseconds = 60000,
        [switch]$AllowNonzeroExit
    )
    if (![IO.Path]::IsPathFullyQualified($Program) -or !(Test-Path -LiteralPath $Program -PathType Leaf))
    {
        throw "Missing explicit tool executable: $Program"
    }
    $system = [Environment]::GetFolderPath('System')
    $search = @([IO.Path]::GetDirectoryName($Program)) + $ToolDirectories + @($system)
    foreach ($entry in $search)
    {
        if (![IO.Path]::IsPathFullyQualified($entry) -or $entry.Contains([IO.Path]::PathSeparator))
        {
            throw "Invalid tool directory: $entry"
        }
    }
    $root = [IO.Directory]::CreateDirectory((Join-Path (Split-Path -Parent $PSScriptRoot) '.artifacts'))
    if ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)
    {
        throw 'Private tool root cannot be a link.'
    }
    $id = 'stage-tool-' + [Guid]::NewGuid().ToString('N')
    $work = [IO.Directory]::CreateDirectory((Join-Path $root.FullName $id))
    $process = [Diagnostics.Process]::new()
    try
    {
        $start = $process.StartInfo
        $start.FileName = $Program
        $start.WorkingDirectory = if ($WorkingDirectory) { [IO.Path]::GetFullPath($WorkingDirectory) } else { $work.FullName }
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.Environment.Clear()
        $start.Environment['PATH'] = $search -join [IO.Path]::PathSeparator
        $start.Environment['SystemRoot'] = $start.Environment['WINDIR'] = [Environment]::GetFolderPath('Windows')
        $start.Environment['COMSPEC'] = Join-Path $system 'cmd.exe'
        $start.Environment['PATHEXT'] = '.COM;.EXE;.BAT;.CMD'
        $start.Environment['OS'] = 'Windows_NT'
        $start.Environment['PROCESSOR_ARCHITECTURE'] = if ([Environment]::Is64BitOperatingSystem) { 'AMD64' } else { 'x86' }
        foreach ($key in 'HOME','USERPROFILE','TEMP','TMP','TMPDIR','APPDATA','LOCALAPPDATA','DOTNET_CLI_HOME')
        {
            $start.Environment[$key] = $work.FullName
        }
        $start.Environment['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = '0'
        $start.Environment['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
        $start.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
        $start.Environment['GIT_CONFIG_NOSYSTEM'] = '1'
        $start.Environment['GIT_CONFIG_GLOBAL'] = Join-Path $work.FullName '.gitconfig'
        $start.Environment['PYTHONDONTWRITEBYTECODE'] = '1'
        $start.Environment['PYTHONNOUSERSITE'] = '1'
        $start.Environment['PYTHONUTF8'] = '1'
        foreach ($argument in $ToolArguments)
        {
            $start.ArgumentList.Add($argument)
        }
        if (!$process.Start())
        {
            throw "Unable to start $Program"
        }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if ($InputText)
        {
            $process.StandardInput.Write($InputText)
        }
        $process.StandardInput.Close()
        if (!$process.WaitForExit($TimeoutMilliseconds))
        {
            $process.Kill($true)
            $process.WaitForExit()
            throw "Tool timed out: $Program"
        }
        $text = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        if ($Log)
        {
            [IO.File]::WriteAllText($Log, $text)
        }
        if ($process.ExitCode -ne 0 -and !$AllowNonzeroExit)
        {
            throw "$Program exited with $($process.ExitCode). $text"
        }
        return $text
    }
    finally
    {
        $process.Dispose()
        $root.Refresh()
        $work.Refresh()
        if ($work.Exists -and $work.FullName -eq (Join-Path $root.FullName $id) -and
            !(($root.Attributes -bor $work.Attributes) -band [IO.FileAttributes]::ReparsePoint))
        {
            [IO.Directory]::Delete($work.FullName, $true)
        }
    }
}
