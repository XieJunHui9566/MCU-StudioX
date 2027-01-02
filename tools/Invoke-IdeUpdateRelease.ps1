#requires -Version 7.6
<#
.SYNOPSIS
从指定的本地提交生成三宿主增量包，独立核对、签发并隔离验收。只有 -Publish 会发布到 GitHub。
.DESCRIPTION
默认执行到预演。-Resume 对已生成的签名目录复验，沿用已有签名和基线，可安全重试发布或接续在线验收。
#>
[CmdletBinding(DefaultParameterSetName='New')]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(ParameterSetName='New')][string[]]$BaselineDirectory,
    [Parameter(ParameterSetName='New')][string]$SourceCommit,
    [Parameter(ParameterSetName='New')][string[]]$Module,
    [Parameter(ParameterSetName='New')][string]$ExpectedHead,
    [Parameter(ParameterSetName='New')][string]$EncryptedKeyFile,
    [Parameter(ParameterSetName='New')][ValidateRange(1,45)][int]$ValidDays = 30,
    [Parameter(Mandatory,ParameterSetName='Existing')][switch]$Resume,
    [switch]$Publish
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows) { throw '需要 Windows x64 和 .NET 10 SDK。' }
$repo = Split-Path -Parent $PSScriptRoot
$dest = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputDirectory))
$public = Join-Path $dest 'catalog'
$record = Join-Path $dest 'release-job.json'
$runId = [guid]::NewGuid().ToString('N')
$run = Join-Path $dest "audit-$runId"
foreach ($folder in @($dest,$public)) {
    for ($part = $folder; $part; $part = [IO.Path]::GetDirectoryName($part)) {
        if (!(Test-Path -LiteralPath $part)) {continue}
        if (((Get-Item -LiteralPath $part -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Test-Path -LiteralPath (Join-Path $part '.studiox/project.json')) -or
            (Test-Path -LiteralPath (Join-Path $part 'release-files.sha256.json'))) {
            throw "不能在工程、安装目录或链接下签发。$part"
        }
    }
}
function Resolve-ReleaseCommit([string]$Name) {
    if ($Name -cnotmatch '^(HEAD|refs/remotes/origin/main|[a-f0-9]{40})$') {throw '请输入完整的提交号。'}
    $sha = & git --no-replace-objects -C $repo rev-parse --verify "$Name^{commit}"
    if ($LASTEXITCODE -or $sha -cnotmatch '^[a-f0-9]{40}$') {throw "无法读取提交。$Name"}
    return $sha
}
function Invoke-ReleaseStep([string]$Label,[string]$Command,[string[]]$Argv) {
    $log = Join-Path $run "$Label.log"
    Write-Host "正在执行 $Label"
    & $Command @Argv 2>&1 | Tee-Object -FilePath $log
    if ($LASTEXITCODE -ne 0) {throw "$Label 未通过。请查看 $log"}
}
function Get-SignedHistory([string]$Head) {
    $json = & git --no-replace-objects -C $repo show "$($Head):updates/preview.json"
    if ($LASTEXITCODE) {throw '找不到已签发的初始目录，请先核对远端基线。'}
    $envelope = $json | ConvertFrom-Json
    $payload = [Convert]::FromBase64String($envelope.payload)
    $signature = [Convert]::FromBase64String($envelope.signature)
    $rsa = [Security.Cryptography.RSA]::Create()
    try {
        $rsa.ImportFromPem([IO.File]::ReadAllText((Join-Path $repo 'src/StudioX.Application/Distribution/publisher.pem')))
        [byte[]]$bytes = [Text.Encoding]::UTF8.GetBytes("MCU-StudioX/online-feed/v1"+[char]10) + $payload
        if (!$rsa.VerifyData($bytes,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)) {throw '旧目录签名无效。'}
    } finally { $rsa.Dispose() }
    $history = [Text.Encoding]::UTF8.GetString($payload) | ConvertFrom-Json
    if ($history.channel -cne 'preview' -or $history.format -ne 1 -or $history.sequence -lt 1) {throw '旧目录不匹配。'}
    return $history
}
function Assert-ReleaseContent([string]$Package,[string]$Code,[string]$Source) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Package)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry('plan.json').Open())
        try { $plan = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
        if ($plan.sourceCommit -cne $Source -or $plan.format -ne 2 -or $plan.personal -or $plan.profile -cne 'core') {throw '不是可发布的程序补丁。'}
        foreach ($file in $plan.files) {
            if ($file.path -cnotmatch '^(?:runtime/(?:mcp-host|plugin-host)/)?(?:MCU StudioX|StudioX\.(?:Cli|PluginHost|Foundation|Application|Packages|Engine|Devices|Extensions(?:\.Abstractions)?))\.dll$') {
                throw "越界文件。$($file.path)"
            }
            if ((Get-FileHash -LiteralPath (Join-Path $Code $file.path)).Hash -ne $file.after) {throw '补丁内容与提交构建产物不一致。'}
        }
    } finally { $archive.Dispose() }
}
if (!$Resume -and (Test-Path -LiteralPath $dest)) {throw '请使用新建目录，或使用 -Resume 继续已签发的任务。'}
if ($Resume -and !(Test-Path -LiteralPath $record -PathType Leaf)) {throw '找不到已签发的任务记录。'}
[void][IO.Directory]::CreateDirectory($run)
$updater = Join-Path $run 'updater/StudioX.Updater.exe'
$validator = Join-Path $run 'validation/StudioX.OnlineUpdateValidation.exe'
$common = @('-c','Release','-r','win-x64','--self-contained','true','--nologo','--artifacts-path',(Join-Path $run 'build'),
    '-p:DebugType=None','-p:DebugSymbols=false','-p:IncludeSourceRevisionInInformationalVersion=false')
if ($Resume) {
    $job = Get-Content -LiteralPath $record -Raw | ConvertFrom-Json
    $ExpectedHead = Resolve-ReleaseCommit $job.parent
    $SourceCommit = Resolve-ReleaseCommit $job.source
    if ((Get-FileHash -LiteralPath (Join-Path $public 'preview.json')).Hash -ne $job.catalog) {throw '本机签发目录已变动。'}
} else {
    $ExpectedHead = Resolve-ReleaseCommit ($ExpectedHead ? $ExpectedHead : 'refs/remotes/origin/main')
    $SourceCommit = Resolve-ReleaseCommit ($SourceCommit ? $SourceCommit : 'HEAD')
    $old = Get-SignedHistory $ExpectedHead
    if (!$EncryptedKeyFile) {throw '请提供仓库外的加密发行密钥文件。'}
    if (!$BaselineDirectory) {
        $reg='HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{B8050FBC-2DE2-43F4-B839-F0E90522E671}_is1'
        $BaselineDirectory = @((Get-ItemPropertyValue -LiteralPath $reg -Name InstallLocation))
    }
    $sequence = [long]$old.sequence + 1
    $revision = 1L
    foreach ($entry in $old.items) { $revision = [Math]::Max($revision,[long]$entry.revision + 1L) }
    $baselines = @(foreach ($directory in $BaselineDirectory) {
        $baseline = [IO.Path]::TrimEndingDirectorySeparator((Resolve-Path -LiteralPath $directory).ProviderPath)
        $meta = Get-Content -LiteralPath (Join-Path $baseline 'release.json') -Raw | ConvertFrom-Json -AsHashtable
        if ($meta.product -cne 'MCU StudioX' -or $meta.channel -cne 'preview') {throw '基线不是受支持的预览版。'}
        $revision = [Math]::Max($revision, [long]$meta['onlineRevision'] + 1L)
        $baseline
    })
    if (!$baselines.Count) { throw '缺少发布基线。' }
    Invoke-ReleaseStep 'publish-core' 'pwsh' @('-NoProfile','-File',(Join-Path $PSScriptRoot 'Build-IdeUpdateCore.ps1'),
        '-SourceCommit',$SourceCommit,'-OutputDirectory',(Join-Path $dest 'committed'))
}
Invoke-ReleaseStep 'publish-tools' 'dotnet' (@('publish',(Join-Path $repo 'src/StudioX.Updater/StudioX.Updater.csproj')) + $common + @('-o',(Split-Path $updater)))
Invoke-ReleaseStep 'publish-tests' 'dotnet' (@('publish',(Join-Path $repo 'tools/StudioX.OnlineUpdateValidation/StudioX.OnlineUpdateValidation.csproj')) + $common + @('-o',(Split-Path $validator)))
$core = Join-Path $dest 'committed/core'
if (!$Resume) {
    $entries = @()
    $seen = @{}
    $idx = 0
    foreach ($baseline in $baselines) {
        $idx++
        $package = Join-Path $run "program-$idx.mcupdate"
        $creation = @('create-online','--install',$baseline,'--publish',$core,'--output',$package,'--source',$SourceCommit,'--revision',"$revision")
        if ($Module) { $creation += @('--modules', ($Module -join ',')) }
        Invoke-ReleaseStep "generate-$idx" $updater $creation
        $inspection = & $updater inspect-online --install $baseline --package $package
        if ($LASTEXITCODE) {throw '未通过内容审核。'}
        $item = $inspection | ConvertFrom-Json
        Assert-ReleaseContent $package $core $SourceCommit
        if ($seen.ContainsKey($item.baseHash)) {
            if ($seen[$item.baseHash] -cne $item.sha256) {throw '相同程序基线产生了不同的补丁。'}
            continue
        }
        $seen[$item.baseHash] = $item.sha256
        $entries += [ordered]@{baseline=$baseline;package=$package;sha256=$item.sha256;sourceCommit=$SourceCommit;
            notes="MCU StudioX $($item.version) 程序更新，在线修订 $revision。"}
    }
    $review = Join-Path $run 'review.json'
    ConvertTo-Json -InputObject $entries -Depth 4 | Set-Content -LiteralPath $review -Encoding utf8
    Invoke-ReleaseStep 'sign' 'pwsh' @('-NoProfile','-File',(Join-Path $PSScriptRoot 'New-IdeUpdateCatalog.ps1'),'-Updater',$updater,
        '-ReviewFile',$review,'-OutputDirectory',$public,'-Sequence',"$sequence",'-ValidDays',"$ValidDays",'-EncryptedKeyFile',$EncryptedKeyFile)
    $job = [ordered]@{parent=$ExpectedHead;source=$SourceCommit;entries=$entries;sequence=$sequence;revision=$revision;
        catalog=(Get-FileHash -LiteralPath (Join-Path $public 'preview.json')).Hash}
    $job | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $record -Encoding utf8
}
$push = Join-Path $PSScriptRoot 'Publish-IdeUpdate.ps1'
$params = @{CatalogDirectory=$public;ExpectedHead=$ExpectedHead;ExpectedCatalogHash=$job.catalog}
& $push @params -EvidenceDirectory (Join-Path $run 'preview')
$plan = Get-Content -LiteralPath (Join-Path $run 'preview/plan.json') -Raw | ConvertFrom-Json
if (!$plan.packages.Count -or $plan.sequence -ne $job.sequence -or
    $plan.packages.Count -ne $job.entries.Count) {throw '审核任务与签发目录中的补丁数量或序号不符。'}
$pending = @{}
foreach ($item in $plan.packages) {
    if ($item.source -cne $SourceCommit -or $item.revision -ne $job.revision) {throw '签发目录与任务来源或修订号不符。'}
    $pending.Add($item.sha256,$item)
}
function Confirm-Download([string]$Directory,[string]$Hash) {
    $download = Get-Content -LiteralPath (Join-Path $Directory 'download.json') -Raw | ConvertFrom-Json
    if ($download.Sha256 -cne $Hash -or $download.Sequence -ne $job.sequence -or $download.Revision -ne $job.revision) {
        throw '实际下载的目录或补丁不属于本次签发任务。'
    }
}
$idx = 0
foreach ($entry in $job.entries) {
    $idx++
    if (!$pending.ContainsKey($entry.sha256)) {throw '审核条目重复或与签发目录不符。'}
    $pending.Remove($entry.sha256)
    $package = Join-Path $public ($entry.sha256 + '.mcupdate')
    if ($entry.sha256 -cnotmatch '^[0-9a-f]{64}$' -or (Get-FileHash -LiteralPath $package).Hash -ne $entry.sha256) {throw '待发布补丁已发生变化。'}
    Invoke-ReleaseStep "inspect-$idx" $updater @('inspect-online','--install',$entry.baseline,'--package',$package)
    Assert-ReleaseContent $package $core $SourceCommit
    Invoke-ReleaseStep "check-$idx" $validator @('--live-preview',$entry.baseline,(Join-Path $run "preview-test-$idx"),$public)
    Confirm-Download (Join-Path $run "preview-test-$idx") $entry.sha256
}
if (!$Publish) {
    Write-Host '预发布验证通过，尚未上传。使用 -Resume -Publish 可继续发布本次签名结果。'
    return
}
& $push @params -EvidenceDirectory (Join-Path $run 'publish') -Publish
$idx=0
foreach ($entry in $job.entries) {
    $idx++
    Invoke-ReleaseStep "online-$idx" $validator @('--live',$entry.baseline,(Join-Path $run "online-test-$idx"))
    Confirm-Download (Join-Path $run "online-test-$idx") $entry.sha256
}
Write-Host "已发布并验证在线目录 $($job.sequence)，程序修订 $($job.revision)。"
