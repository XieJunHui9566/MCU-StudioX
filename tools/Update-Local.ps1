#requires -Version 7.2
<#
.SYNOPSIS
为本机已安装的同版本 StudioX 创建增量更新。默认只预览，-Apply 或 -ApplyPrepared 执行更新。
.EXAMPLE
pwsh -NoProfile -File tools/Update-Local.ps1
.EXAMPLE
pwsh -NoProfile -File tools/Update-Local.ps1 -ApplyPrepared
.EXAMPLE
pwsh -NoProfile -File tools/Update-Local.ps1 -Apply -InstallDirectory "$env:LOCALAPPDATA\Programs\MCU StudioX"
.EXAMPLE
pwsh -NoProfile -File tools/Update-Local.ps1 -Recover
#>
[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [string]$InstallDirectory,
    [Parameter(ParameterSetName = 'Build')][switch]$Apply,
    [Parameter(ParameterSetName = 'Ready', Mandatory)][switch]$ApplyPrepared,
    [Parameter(ParameterSetName = 'Recover', Mandatory)][switch]$Recover
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '本机增量更新仅支持 Windows。' }
$repo = Split-Path -Parent $PSScriptRoot
if (!$PSBoundParameters.ContainsKey('InstallDirectory')) {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{B8050FBC-2DE2-43F4-B839-F0E90522E671}_is1'
    $InstallDirectory = Get-ItemPropertyValue -LiteralPath $key -Name InstallLocation -ErrorAction SilentlyContinue
}
if ([string]::IsNullOrWhiteSpace($InstallDirectory) -or !(Test-Path -LiteralPath $InstallDirectory -PathType Container)) {
    throw '未找到本机安装。请用 -InstallDirectory 指定现有 MCU StudioX 安装目录。'
}
$install = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $InstallDirectory).ProviderPath)
$state = Join-Path $repo '.artifacts/local-update'
$pending = Join-Path $install '.studiox-update/pending.json'
$current = Join-Path $state 'current'
$previous = Join-Path $state 'previous'
$work = Join-Path $state 'work'

function Assert-LocalUpdatePath([string]$Path) {
    for ($part = $Path; $part; $part = [IO.Path]::GetDirectoryName($part)) {
        if ((Test-Path -LiteralPath $part) -and ((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "更新路径包含链接，已停止。$part"
        }
    }
}

function Assert-LocalUpdateStage([string]$Path) {
    # 只允许操作这次开发脚本管理的三个固定目录。不能把其他版本、用户工程或目录链接当作缓存。
    if ($Path -cnotin @($current, $previous, $work) -or (Resolve-Path -LiteralPath $Path).ProviderPath -cne $Path) {
        throw "更新工作区越界。$Path"
    }
    Assert-LocalUpdatePath $Path
    $marker = Join-Path $Path '.studiox-local-stage'
    Assert-LocalUpdatePath $marker
    if (!(Test-Path -LiteralPath $marker -PathType Leaf) -or
        (Get-Content -LiteralPath $marker -Raw -Encoding utf8) -cnotmatch '^[a-f0-9]{40}$') {
        throw "已有目录不属于本机更新脚本。$Path"
    }
    foreach ($entry in Get-ChildItem -LiteralPath $Path -Force -Recurse) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $entry.Name -in '.git', '.studiox') {
            throw "更新工作区含有链接或工程文件。$($entry.FullName)"
        }
    }
}

function Remove-LocalUpdateStage([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        Assert-LocalUpdateStage $Path
        Remove-Item -LiteralPath $Path -Recurse -Force
    }
}

function Invoke-LocalUpdater([string]$Executable, [string[]]$Arguments) {
    $command = (@($Executable) + $Arguments | ForEach-Object { "'" + $_.Replace("'", "''") + "'" }) -join ' '
    Write-Host "& $command"
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "StudioX.Updater $($Arguments[0]) 失败，退出码 $LASTEXITCODE。" }
}

function Get-LocalUpdateSource {
    $head = & git --no-optional-locks -C $repo rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0 -or $head -cnotmatch '^[a-f0-9]{40}$') { throw '无法确定当前源码提交。' }
    # 只统计本机发布输入。单独存放在源码树中的交接和输出目录不应让干净的源码标成有改动。
    $inputs = @('src','docs','tools/Update-Local.ps1','tools/Release-Version.ps1','Directory.Build.props',
        'Directory.Build.targets','Directory.Packages.props','global.json','StudioX.slnx')
    $changed = @(& git --no-optional-locks -C $repo status --porcelain=v1 --untracked-files=normal -- @inputs)
    if ($LASTEXITCODE -ne 0) { throw '无法读取源码状态。' }
    return @{ sourceCommit = $head; sourceDirty = ($changed.Count -gt 0); changes = [string]::Join(" ", $changed) }
}

Assert-LocalUpdatePath $install
Assert-LocalUpdatePath $state
if (($state + '\').StartsWith($install + '\', [StringComparison]::OrdinalIgnoreCase) -or
    ($install + '\').StartsWith($state + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw '构建输出和安装目录不得重叠。'
}
foreach ($folder in @($repo, (Split-Path -Parent $state), $state, $install)) {
    if (Test-Path -LiteralPath (Join-Path $folder '.studiox/project.json')) { throw "不能使用用户工程目录。$folder" }
}

# 预览不隐式恢复未完成的事务。恢复只依赖留存的独立更新器，即使原安装的入口或清单损坏也能启动。
if (!$Apply -and !$ApplyPrepared -and !$Recover -and (Test-Path -LiteralPath $pending)) {
    throw '上次更新尚未完成。请先运行 tools/Update-Local.ps1 -Recover。'
}
[void][IO.Directory]::CreateDirectory($state)
$lockFile = Join-Path $state 'update.lock'
Assert-LocalUpdatePath $lockFile
$lease = [IO.File]::Open($lockFile, 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if ($Recover -or (Test-Path -LiteralPath $pending)) {
        if (!$Apply -and !$ApplyPrepared -and !$Recover) { throw '请先运行 tools/Update-Local.ps1 -Recover。' }
        $saved = if (Test-Path -LiteralPath $current) { $current } else { $previous }
        if (!(Test-Path -LiteralPath $saved)) { throw '找不到留存的独立更新器，请使用生成此补丁的源码工作区进行恢复。' }
        Assert-LocalUpdateStage $saved
        Invoke-LocalUpdater (Join-Path $saved 'updater/StudioX.Updater.exe') @('recover', '--install', $install)
        if (Test-Path -LiteralPath $pending) { throw '恢复未完成，保留上次更新器和补丁。' }
        if ($Recover) { return }
    }

    if ($ApplyPrepared) {
        if (!(Test-Path -LiteralPath $current)) { throw '没有已生成的补丁，请先运行 tools/Update-Local.ps1。' }
        Assert-LocalUpdateStage $current
        $ready = @(Get-ChildItem -LiteralPath $current -File -Filter '*.mcupdate')
        if ($ready.Count -ne 1) { throw '应当恰好存在一份待应用补丁，请重新生成。' }
        Invoke-LocalUpdater (Join-Path $current 'updater/StudioX.Updater.exe') @('apply','--install',$install,'--package',$ready[0].FullName)
        return
    }

    . (Join-Path $PSScriptRoot 'Release-Version.ps1')
    $identity = Assert-StudioXSourceReleaseIdentity $repo
    $version = $identity.ProductVersion
    $release = Get-Content -LiteralPath (Join-Path $install 'release.json') -Raw -Encoding utf8 | ConvertFrom-Json
    if ($release.product -cne 'MCU StudioX' -or $release.platform -cne 'win-x64' -or $release.version -cne $version) {
        throw "目标必须是同版本的 MCU StudioX $version win-x64。"
    }
    $source = Get-LocalUpdateSource
    Write-Host "目标 $install · $version · HEAD $($source.sourceCommit) · 工作树有改动 $($source.sourceDirty)"

    # 每次在空发布目录组装，不混用旧资源。开发工具、器件包和插件沿用已安装版本。
    Remove-LocalUpdateStage $work
    [void][IO.Directory]::CreateDirectory($work)
    [IO.File]::WriteAllText((Join-Path $work '.studiox-local-stage'), $source.sourceCommit)
    try {
        $core = Join-Path $work 'core'
        $assets = [IO.Directory]::CreateDirectory((Join-Path $work 'empty')).FullName
        # light 仍附带 Git、语言服务和开发器件包。仅在本次构建中排除这些安装资产。
        $filter = Join-Path $assets 'LocalUpdate.targets'
        @'
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)' == 'StudioX.Desktop'">
    <Content Remove="../../artifacts/git-runtime/git/**/*;../../artifacts/language-runtime/clangd/**/*;../../artifacts/language-runtime/sysroots/**/*;../../artifacts/device-packs-development/**/*" />
  </ItemGroup>
</Project>
'@ | Set-Content -LiteralPath $filter -Encoding utf8
        $options = @('-c','Release','-r','win-x64','--self-contained','true','--nologo',
            '--artifacts-path', (Join-Path $work 'build'), "-p:StudioXRuntimeAssetsDirectory=$assets",
            "-p:CustomAfterMicrosoftCommonTargets=$filter",
            '-p:StudioXDistributionProfile=light', "-p:Version=$($identity.FileVersion)", "-p:ProductVersion=$version",
            '-p:DebugType=None','-p:DebugSymbols=false','-p:IncludeSourceRevisionInInformationalVersion=false')
        $targets = [ordered]@{
            'StudioX.Desktop' = 'core'
            'StudioX.Cli' = 'core/runtime/mcp-host'
            'StudioX.PluginHost' = 'core/runtime/plugin-host'
            'StudioX.Updater' = 'updater'
        }
        foreach ($name in $targets.Keys) {
            $outDir = Join-Path $work $targets[$name]
            $project = Join-Path $repo "src/$name/$name.csproj"
            & dotnet publish $project @options -o $outDir
            if ($LASTEXITCODE -ne 0) { throw "$name 发布失败，退出码 $LASTEXITCODE。" }
        }
        $after = Get-LocalUpdateSource
        if ($source.sourceCommit -cne $after.sourceCommit -or $source.changes -cne $after.changes) {
            throw '发布期间源码状态已变化，请重新生成。'
        }
        $package = "MCU-StudioX-$version-$([guid]::NewGuid().ToString('N')).mcupdate"
        $create = @('create','--install',$install,'--publish',$core,'--output',(Join-Path $work $package),
            '--source',$source.sourceCommit,'--docs',(Join-Path $repo 'docs'))
        if ($source.sourceDirty) { $create += '--dirty' }
        Invoke-LocalUpdater (Join-Path $work 'updater/StudioX.Updater.exe') $create
        if (!(Test-Path -LiteralPath (Join-Path $work $package) -PathType Leaf)) {
            Write-Host '本机核心程序已是当前版本，无需更新。'
            return
        }
        if (Test-Path -LiteralPath $pending) { throw '检测到未完成的更新，已保留原有更新器。' }

        # 生成成功后才轮换目录，保留当前和上一版，失败不会覆盖上次的恢复入口。
        Assert-LocalUpdateStage $work
        foreach ($part in 'core','build','empty') {
            $path = Join-Path $work $part
            if ((Resolve-Path -LiteralPath $path).ProviderPath -cne $path) { throw $path }
            Remove-Item -LiteralPath $path -Recurse -Force
        }
        if (Test-Path -LiteralPath $current) {
            Assert-LocalUpdateStage $current
            Remove-LocalUpdateStage $previous
            Move-Item -LiteralPath $current -Destination $previous
        }
        Move-Item -LiteralPath $work -Destination $current
    }
    finally {
        Remove-LocalUpdateStage $work
    }
    $updater = Join-Path $current 'updater/StudioX.Updater.exe'
    $patch = Join-Path $current $package
    Write-Host "补丁 $patch"
    if ($Apply) {
        Invoke-LocalUpdater $updater @('apply','--install',$install,'--package',$patch)
    } else {
        Write-Host ("关闭 IDE 后执行  pwsh -NoProfile -File '{0}' -ApplyPrepared -InstallDirectory '{1}'" -f $PSCommandPath.Replace("'","''"), $install.Replace("'","''"))
    }
}
finally {
    $lease.Dispose()
}
