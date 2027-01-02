#requires -Version 7.2
<#
.SYNOPSIS
从本地 Git 提交的固定输入构建更新用的三个程序宿主，不接受开发目录或已安装程序作为发布源。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$SourceCommit
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '更新包构建需要 Windows x64。' }
$repo = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Release-Version.ps1')
$source = & git --no-replace-objects -C $repo rev-parse --verify "$SourceCommit^{commit}"
if ($LASTEXITCODE -ne 0 -or $source -cne $SourceCommit) {throw '不能确认发布提交。'}
$dir = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $dir) {throw '请使用尚不存在的构建目录。'}
$code = Join-Path $dir 'source'
$archive = Join-Path $dir 'source.zip'
$payload = Join-Path $dir 'core'
$empty = Join-Path $dir 'empty'
$inputs = @('Directory.Build.props','Directory.Build.targets','Directory.Packages.props','global.json','README.md',
    'src','licenses','runtime/THIRD-PARTY-NOTICES.txt','tools/StudioX.Ai8051Isp',
    'examples/ag32-soft-ip','examples/packs/agm.ag32vf303-preview/debug/ag32vf303.cfg')
$entries = & git --no-replace-objects -C $repo ls-tree -r $source -- @inputs
if ($LASTEXITCODE -ne 0 -or !$entries -or ($entries -notmatch '^100(644|755) blob ')) {throw '提交含有链接、子模块或未知输入。'}
[void][IO.Directory]::CreateDirectory($empty)
# 只取跟踪的源码和编译必需资源。工作树中的个人目录、安装快照、历史发布和工程文件没有复制入口。
& git --no-replace-objects -C $repo archive --format=zip "--output=$archive" $source -- @inputs
if ($LASTEXITCODE) {throw '无法导出源码。'}
[IO.Compression.ZipFile]::ExtractToDirectory($archive,$code)
$identity = Assert-StudioXSourceReleaseIdentity $code
$props = @('-c','Release','-r','win-x64','--self-contained','true','--nologo',
    '--artifacts-path',(Join-Path $dir 'build'),"-p:StudioXRuntimeAssetsDirectory=$empty",
    '-p:StudioXDistributionProfile=light',"-p:Version=$($identity.FileVersion)","-p:ProductVersion=$($identity.ProductVersion)",
    '-p:DebugType=None','-p:DebugSymbols=false','-p:IncludeSourceRevisionInInformationalVersion=false',
    '-p:EnableSourceControlManagerQueries=false','-p:EnableSourceLink=false','-p:Deterministic=true',
    "-p:PathMap=$dir=/_/StudioX","-p:SourceRevisionId=$source")
$targets = [ordered]@{ 'StudioX.Desktop'=$payload; 'StudioX.Cli'=(Join-Path $payload 'runtime/mcp-host')
    'StudioX.PluginHost'=(Join-Path $payload 'runtime/plugin-host') }
Push-Location -LiteralPath $code
try {
    foreach ($name in $targets.Keys) {
        $project = Join-Path $code "src/$name/$name.csproj"
        & dotnet publish $project @props -o $targets[$name]
        if ($LASTEXITCODE) {throw "发布失败。$name"}
    }
} finally { Pop-Location }
$null = Assert-StudioXSourceReleaseIdentity $code (Join-Path $payload 'MCU StudioX.dll')
[ordered]@{commit=$source;version=$identity.ProductVersion;sourceZipSha256=(Get-FileHash -LiteralPath $archive).Hash
    sdk=(& dotnet --version);files=$entries.Count} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dir 'source.json') -Encoding utf8
Write-Host "程序构建完成。$payload"
