#requires -Version 7.2
<#
.SYNOPSIS
只生成待发布的签名目录及经过核对的在线包。此命令不会上传文件。
#>
[CmdletBinding(DefaultParameterSetName='Packages')]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [Parameter(Mandatory)][string]$EncryptedKeyFile,
    [Parameter(Mandatory)][ValidateRange(1,[long]::MaxValue)][long]$Sequence,
    [ValidateRange(1,45)][int]$ValidDays = 30,
    [Parameter(Mandatory,ParameterSetName='Empty')][switch]$Empty,
    [Parameter(Mandatory,ParameterSetName='Packages')][string]$Updater,
    [Parameter(Mandatory,ParameterSetName='Packages')][string]$ReviewFile
)
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '签发需要当前 Windows 用户的离线密钥。' }
$repo = Split-Path -Parent $PSScriptRoot
$key = (Resolve-Path -LiteralPath $EncryptedKeyFile).ProviderPath
if ($key.StartsWith($repo + '\', [StringComparison]::OrdinalIgnoreCase)) { throw '签发密钥必须保存在仓库外。' }
$dest = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $dest) {throw '请指定尚不存在的输出目录。'}
$items = @()
$seen = [Collections.Generic.HashSet[string]]::new()
[void][IO.Directory]::CreateDirectory($dest)
if ($PSCmdlet.ParameterSetName -eq 'Packages') {
    $reviews = @(Get-Content -LiteralPath $ReviewFile -Raw -Encoding utf8 | ConvertFrom-Json -Depth 6)
    if ($reviews.Count -notin 1..256) {throw '每份目录需要 1 到 256 条审核记录。'}
    foreach ($record in $reviews) {
        $file = (Resolve-Path -LiteralPath $record.package).ProviderPath
        $notes = [string]$record.notes
        if ($notes.Length -gt 4096 -or $notes -match '[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]') {throw '更新说明无效。'}
        $review = & $Updater inspect-online --install $record.baseline --package $file
        if ($LASTEXITCODE) {throw '未通过程序基线核对。'}
        $item = $review | ConvertFrom-Json -AsHashtable
        if ($record.PSObject.Properties.Name -notcontains 'sourceCommit' -or $record.sourceCommit -cnotmatch '^[a-f0-9]{40}$' -or
            $item.sourceCommit -cne $record.sourceCommit) {
            throw '审核记录须绑定已核对的发布源码提交。'
        }
        # 发布目录仅投影协议字段，绝不序列化本机验收记录或审核工具的额外诊断。
        $item = [ordered]@{version=$item.version;platform=$item.platform;revision=$item.revision;baseHash=$item.baseHash
            targetHash=$item.targetHash;sha256=$item.sha256;size=$item.size}
        if ($record.sha256 -cne $item.sha256 -or !$seen.Add($item.baseHash)) {throw '与审核摘要不符或基线重复。'}
        $path = Join-Path $dest ($item.sha256 + '.mcupdate')
        [IO.File]::Copy($file,$path)
        if ((Get-FileHash -LiteralPath $path).Hash -ne $item.sha256) {throw '复制期间补丁发生变化。'}
        $item.notes = $notes
        $items += $item
    }
} elseif (!$Empty) { throw '空目录必须显式指定 -Empty。' }
$now = [DateTimeOffset]::UtcNow.AddMinutes(-1)
$payload = [ordered]@{ format=1; channel='preview'; sequence=$Sequence; issuedAt=$now.ToString('O')
    expiresAt=$now.AddDays($ValidDays).ToString('O'); items=$items }
$bytes = [Text.Encoding]::UTF8.GetBytes(($payload | ConvertTo-Json -Depth 8 -Compress))
$prefix = [Text.Encoding]::UTF8.GetBytes("MCU-StudioX/online-feed/v1" + [char]10)
[byte[]]$data = $prefix + $bytes
$rsa = [Security.Cryptography.RSA]::Create()
$expected = [Security.Cryptography.RSA]::Create()
try {
    $expected.ImportFromPem([IO.File]::ReadAllText((Join-Path $repo 'src/StudioX.Application/Distribution/publisher.pem')))
    $plain = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($key), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    try { $used=0; $rsa.ImportPkcs8PrivateKey($plain, [ref]$used) }
    finally { [Security.Cryptography.CryptographicOperations]::ZeroMemory($plain) }
    if ($rsa.ExportSubjectPublicKeyInfoPem() -cne $expected.ExportSubjectPublicKeyInfoPem()) {throw '密钥不匹配内置发行公钥。'}
    $hash = [Security.Cryptography.HashAlgorithmName]::SHA256
    $padding = [Security.Cryptography.RSASignaturePadding]::Pss
    $signature = $rsa.SignData($data,$hash,$padding)
    if (!$expected.VerifyData($data,$signature,$hash,$padding)) {throw '签名自检失败。'}
    $envelope = [ordered]@{payload=[Convert]::ToBase64String($bytes);signature=[Convert]::ToBase64String($signature)}
    $json = $envelope | ConvertTo-Json -Compress
    if ($json.Length -gt 1MB) {throw '更新目录超过 1 MiB。'}
    $file = Join-Path $dest 'preview.json'
    [IO.File]::WriteAllText($file, $json, [Text.UTF8Encoding]::new($false))
    Write-Host "签名完成，序号 $Sequence，共 $($items.Count) 项，截止 $($payload.expiresAt)。"
} finally { $rsa.Dispose(); $expected.Dispose() }
