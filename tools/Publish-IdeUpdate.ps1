#requires -Version 7.6
<#
.SYNOPSIS
离线审查已签发的 IDE 在线目录。仅 -Publish 会访问 GitHub，先核对补丁的公开内容再发布目录。
.DESCRIPTION
ExpectedHead 是已审核的 GitHub main 提交号。重试时使用同一份目录、相同提交号与新的证据目录。
若确需撤下支持，-AllowDropBaseline 必须逐项列出要撤下的旧基线 SHA-256。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CatalogDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{40}$')][string]$ExpectedHead,
    [Parameter(Mandatory)][string]$EvidenceDirectory,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedCatalogHash,
    [string[]]$AllowDropBaseline = @(),
    [switch]$Publish
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = Split-Path -Parent $PSScriptRoot
$expected = $ExpectedHead.ToLowerInvariant()
$url = 'https://github.com/XieJunHui9566/MCU-StudioX.git'
$raw = 'https://raw.githubusercontent.com/XieJunHui9566/MCU-StudioX/main/updates/'
$git = (Get-Command git -CommandType Application | Select-Object -First 1).Source

# 独立校验签名和归档，不运行待发布的程序，也不从提交或目录加载脚本、密钥配置。
Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

public static class StudioXPublishAudit
{
    public record Item(string Version, string Platform, long Revision, string BaseHash, string TargetHash,
        string Sha256, long Size, string Notes);
    public record Catalog(int Format, string Channel, long Sequence, string IssuedAt, string ExpiresAt, Item[] Items);
    record Envelope(byte[] Payload, byte[] Signature);
    record Change(string Path, string Before, string After);
    record Plan(int Format, string BaseHash, string TargetHash, string Version, string Profile, bool Personal,
        long Revision, Change[] Files, string SourceCommit, long? OnlineRevision);
    static readonly JsonSerializerOptions Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 6, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    static void Require(bool ok, string label)
    {
        if (!ok) throw new InvalidDataException("发布审查失败。" + label);
    }
    static bool Digest(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigitLower);
    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static DateTimeOffset Timestamp(string value)
    {
        Require(Regex.IsMatch(value, @"(Z|[+-]\d\d:\d\d)\z"), "时间必须带时区。");
        return JsonSerializer.SerializeToElement(value).GetDateTimeOffset();
    }
    public static Catalog Verify(byte[] bytes, string pem, bool current)
    {
        Require(bytes.Length is > 0 and <= 1048576, "目录大小超限。");
        var env = JsonSerializer.Deserialize<Envelope>(bytes, Json);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        Require(Hash(rsa.ExportSubjectPublicKeyInfo()) ==
            "02f415bbe0abdf7ffaf456731187354593de93663a66f3dc4b48bf1be3e7e594", "发行公钥指纹不匹配。"); // gitleaks:allow
        byte[] signed = [.. "MCU-StudioX/online-feed/v1\n"u8, .. env.Payload];
        Require(rsa.VerifyData(signed, env.Signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss), "目录签名无效。");
        var list = JsonSerializer.Deserialize<Catalog>(env.Payload, Json);
        var start = Timestamp(list.IssuedAt);
        var end = Timestamp(list.ExpiresAt);
        var now = DateTimeOffset.UtcNow;
        // 旧目录即使过期也必须验签并保留其防回退序号，以便正常续签。
        Require(list.Format == 1 && list.Channel == "preview" && list.Sequence >= 1 && list.Items.Length <= 256
            && start <= now && end > start && end - start <= TimeSpan.FromDays(45)
            && (!current || end > now), "目录格式、频道、序号或有效期不符。");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list.Items)
        {
            Require(item != null && Version.TryParse(item.Version, out var v) && v.Revision >= 0 && v.ToString() == item.Version
                && item.Platform == "win-x64" && item.Revision > 0 && item.Size is > 0 and <= 104857600
                && Digest(item.BaseHash) && Digest(item.TargetHash) && Digest(item.Sha256) && item.BaseHash != item.TargetHash
                && seen.Add(item.BaseHash) && item.Notes.Length <= 4096
                && !item.Notes.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')), "目录条目无效、基线重复或超过 GitHub 文件上限。");
            Require(!Regex.IsMatch(item.Notes, @"(?i)(?:[A-Z]:[\\/]|\\\\|file:|-----BEGIN .*PRIVATE KEY|github_pat_|gh[pousr]_[a-z0-9]{20,}|(?:password|token|api[_-]?key)\s*[:=])"),
                "更新说明可能含本机路径或凭据。");
        }
        return list;
    }
    static byte[] Read(ZipArchiveEntry entry, int limit)
    {
        var mode = entry.ExternalAttributes >> 16 & 0xf000;
        Require(entry.Length > 0 && entry.Length <= limit && entry.Comment.Length == 0
            && (mode == 0 || mode == 0x8000) && (entry.ExternalAttributes & 0x410) == 0, "只允许限长普通文件。");
        using var input = entry.Open();
        var data = new byte[entry.Length];
        input.ReadExactly(data);
        Require(input.ReadByte() == -1, "条目长度不一致。");
        return data;
    }
    public static string Package(byte[] bytes, Item item)
    {
        Require(bytes.Length == item.Size && Hash(bytes) == item.Sha256 && bytes.Length >= 22, "补丁大小或摘要不符。");
        int last = bytes.Length - 22;
        var count = BitConverter.ToUInt16(bytes, last + 10);
        var size = BitConverter.ToUInt32(bytes, last + 12);
        Require(BitConverter.ToUInt32(bytes, last) == 0x06054b50 && BitConverter.ToUInt32(bytes, last+4) == 0
            && BitConverter.ToUInt16(bytes, last+8) == count && count is >= 2 and <= 257 && size <= 131072
            && BitConverter.ToUInt32(bytes, last+16) + (long)size == last && BitConverter.ToUInt16(bytes, last+20) == 0,
            "补丁 ZIP 目录无效。");
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var entries = zip.Entries.ToDictionary(x => x.FullName, StringComparer.Ordinal);
        var plan = JsonSerializer.Deserialize<Plan>(Read(entries["plan.json"], 1048576), Json);
        Require(plan.Format == 2 && !plan.Personal && plan.Profile == "core" && plan.OnlineRevision == null
            && plan.BaseHash == item.BaseHash && plan.TargetHash == item.TargetHash && plan.Revision == item.Revision
            && plan.Version == item.Version && plan.SourceCommit.Length == 40 && plan.SourceCommit.All(char.IsAsciiHexDigitLower)
            && plan.Files.Length is > 0 and <= 256, "仅允许已签发的在线核心补丁。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var blobs = new Dictionary<string,string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var file in plan.Files)
        {
            Require(file != null && names.Add(file.Path) && Digest(file.Before) && Digest(file.After) && file.After != file.Before
                && Regex.IsMatch(file.Path, @"\A(?:MCU StudioX|runtime/mcp-host/StudioX\.Cli|runtime/plugin-host/StudioX\.PluginHost|(?:runtime/(?:mcp-host|plugin-host)/)?StudioX\.(?:Foundation|Packages|Extensions|Extensions\.Abstractions|Engine|Application|Devices))\.dll\z"),
                "检测到非核心文件、重复路径或无效摘要。");
            var name = Path.GetFileNameWithoutExtension(file.Path);
            if (blobs.TryGetValue(file.After, out var old)) { Require(old == name, "模块名称冲突。"); continue; }
            blobs.Add(file.After, name);
            var blob = entries["blobs/" + file.After];
            total += blob.Length;
            Require(total <= 134217728, "解压总量超限。");
            var content = Read(blob, 67108864);
            Require(Hash(content) == file.After, "模块摘要不符。");
            using var image = new PEReader(new MemoryStream(content));
            var metadata = image.GetMetadataReader();
            Require(metadata.IsAssembly && metadata.GetString(metadata.GetAssemblyDefinition().Name) == name, "非预期程序集。");
        }
        Require(entries.Count == blobs.Count + 1, "补丁含未声明内容。");
        return plan.SourceCommit;
    }
}
'@

function Get-PublicationPath([string]$Path) {
    if (![IO.Path]::IsPathFullyQualified($Path) -or $Path.StartsWith('\\')) { throw "需要本机绝对目录。$Path" }
    $full = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    for ($part = $full; $part; $part = [IO.Path]::GetDirectoryName($part)) {
        if ([IO.Path]::GetFileName($part) -eq '.git' -or [IO.File]::Exists((Join-Path $part '.studiox/project.json')) -or
            [IO.File]::Exists((Join-Path $part 'release.json'))) { throw "不能使用 Git 元数据、安装或工程目录。$part" }
        if (Test-Path -LiteralPath $part) {
            $item = Get-Item -Force -LiteralPath $part
            if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw "目录无效或存在链接。$part"
            }
        }
    }
    return $full
}

function Write-PublicationRecord([string]$Name, $Record) {
    $temp = Join-Path $evidence ([guid]::NewGuid().ToString('N'))
    [IO.File]::WriteAllText($temp, ($Record | ConvertTo-Json -Depth 8))
    [IO.File]::Move($temp, (Join-Path $evidence $Name), $true)
}

function Invoke-PublicationGit([string[]]$Arguments, [byte[]]$Content, [switch]$Binary) {
    $psi = [Diagnostics.ProcessStartInfo]::new($git)
    $psi.WorkingDirectory = $gitRoot
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $psi.RedirectStandardError = $psi.RedirectStandardOutput = $true
    # 不继承 git-dir、索引、替代对象库、签名和追踪环境。沿用本机已有的 HTTPS 凭据助手。
    foreach ($key in @($psi.Environment.Keys)) {
        if ($key -like 'GIT_*') { [void]$psi.Environment.Remove($key) }
    }
    $psi.Environment['GIT_TERMINAL_PROMPT'] = '0'
    $psi.Environment['GIT_NO_LAZY_FETCH'] = '1'
    $psi.Environment['GIT_NO_REPLACE_OBJECTS'] = '1'
    $psi.Environment['GIT_ALLOW_PROTOCOL'] = 'https'
    foreach ($role in 'AUTHOR','COMMITTER') {
        $psi.Environment["GIT_$($role)_NAME"] = 'XieJunHui9566'
        $psi.Environment["GIT_$($role)_EMAIL"] = 'XieJunHui9566@users.noreply.github.com'
        $psi.Environment["GIT_$($role)_DATE"] = $commitTime
    }
    foreach ($option in @("core.hooksPath=$emptyHooks",'credential.interactive=false','http.followRedirects=false',
        'http.sslVerify=true','commit.gpgSign=false','push.gpgSign=false','push.followTags=false','gc.auto=0',
        'core.fsmonitor=false','core.splitIndex=false','fetch.writeCommitGraph=false')) {
        $psi.ArgumentList.Add('-c')
        $psi.ArgumentList.Add($option)
    }
    foreach ($arg in $Arguments) { $psi.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($psi)
    $stream = [IO.MemoryStream]::new()
    try {
        $out = $process.StandardOutput.BaseStream.CopyToAsync($stream)
        $errorText = $process.StandardError.ReadToEndAsync()
        if ($Content) { $process.StandardInput.BaseStream.Write($Content,0,$Content.Length) }
        $process.StandardInput.Close()
        if (!$process.WaitForExit(600000)) { $process.Kill($true); throw "git $($Arguments[0]) 超时。" }
        [void]$out.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "git $($Arguments[0]) 失败。$($errorText.GetAwaiter().GetResult())" }
        if ($Binary) { return ,$stream.ToArray() }
        return [Text.Encoding]::UTF8.GetString($stream.ToArray()).TrimEnd([char]13,[char]10)
    } finally {
        $stream.Dispose()
        $process.Dispose()
    }
}

function Get-PublicMain {
    $head = Invoke-PublicationGit @('ls-remote','--refs',$remote,'refs/heads/main')
    if ($head -cnotmatch '^([a-f0-9]{40})\trefs/heads/main$') { throw '无法唯一确认 GitHub main。' }
    return $Matches[1]
}

function New-PublicationCommit([string]$Parent, [string[]]$Names, [string]$Title) {
    if (!$Names.Count) { return $Parent }
    [void](Invoke-PublicationGit @('read-tree',$Parent))
    foreach ($name in $Names) {
        [void](Invoke-PublicationGit @('update-index','--add','--cacheinfo',"100644,$($objects[$name]),updates/$name"))
    }
    $tree = Invoke-PublicationGit @('write-tree')
    $diff = Invoke-PublicationGit @('diff-tree','-r','--no-renames','--no-commit-id','--name-only',$Parent,$tree)
    if ($diff -cne (($Names | ForEach-Object { "updates/$_" }) -join [char]10)) { throw '提交差异超出允许的文件列表。' }
    # 父提交、目录签发时间、身份和内容固定，重试时只能接受逐字节相同的两个提交。
    return Invoke-PublicationGit @('commit-tree',$tree,'-p',$Parent,'-m',$Title)
}

function Push-PublicationCommit([string]$Parent, [string]$Commit) {
    if ($Parent -eq $Commit) { return }
    if ((Get-PublicMain) -cne $Parent) { throw '远端 main 已变化，禁止合并、覆盖或强制推送。' }
    [void](Invoke-PublicationGit @('push','--porcelain','--no-verify','--no-follow-tags','--recurse-submodules=no',
        $remote,($Commit + ':refs/heads/main')))
    if ((Get-PublicMain) -cne $Commit) { throw '提交后 main 与预期不符，已停止。' }
}

function Read-PublicationBytes([string]$Uri, [long]$Limit) {
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $handler.UseCookies = $handler.UseDefaultCredentials = $false
    $client = [Net.Http.HttpClient]::new($handler)
    try {
        $client.MaxResponseContentBufferSize = $Limit
        $client.Timeout = [TimeSpan]::FromMinutes(3)
        $client.DefaultRequestHeaders.AcceptEncoding.ParseAdd('identity')
        $response = $client.GetAsync($Uri).GetAwaiter().GetResult()
        try {
            if ($response.StatusCode -ne 200 -or $response.Content.Headers.ContentRange -or
                $response.RequestMessage.RequestUri.AbsoluteUri -cne $Uri) { throw "公开文件响应异常，HTTP $([int]$response.StatusCode)。" }
            return ,$response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult()
        } finally { $response.Dispose() }
    } finally { $client.Dispose() }
}

function Confirm-PublicationBytes([string]$Name, [string]$Digest, [long]$Size) {
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        try {
            $uri = "$raw$Name"
            if ($Name -eq 'preview.json') { $uri += "?sha256=$Digest&attempt=$attempt" }
            $bytes = Read-PublicationBytes $uri $Size
            if ($bytes.Length -ne $Size -or [StudioXPublishAudit]::Hash($bytes) -cne $Digest) {
                throw "公开文件尚未匹配签发内容。$Name"
            }
            return
        } catch {
            if ($attempt -eq 4) { throw }
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
}

function Get-InputFiles {
    $files = @{}
    foreach ($file in Get-ChildItem -LiteralPath $catalogRoot -Force) {
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.LinkType -or
            $file.Name -cnotmatch '^(preview\.json|[0-9a-f]{64}\.mcupdate)$' -or $files.ContainsKey($file.Name)) {
            throw "发布目录含未知文件、子目录或链接。$($file.Name)"
        }
        $files.Add($file.Name,$file)
    }
    if (!$files.ContainsKey('preview.json') -or $files['preview.json'].Length -gt 1MB) { throw '缺少有效 preview.json。' }
    return $files
}

function Get-PreviousEntries {
    $top = (Invoke-PublicationGit @('ls-tree',$expected)) -split '\n'
    $rootEntry = @($top -match '\tupdates$')
    if ($rootEntry.Count -ne 1 -or $rootEntry[0] -cnotmatch '^040000 tree ([0-9a-f]{40})\tupdates$') {
        throw '旧更新目录缺失或存在路径冲突。'
    }
    $tree = $Matches[1]
    $existing = @{}
    foreach ($line in (Invoke-PublicationGit @('ls-tree',$tree)) -split '\n') {
        if ($line -cnotmatch '^100644 blob ([0-9a-f]{40})\t(preview\.json|[0-9a-f]{64}\.mcupdate)$') {
            throw '旧更新目录包含不支持的文件、链接或子目录。'
        }
        $existing.Add($Matches[2],$Matches[1])
    }
    if (!$existing.ContainsKey('preview.json')) { throw '旧目录缺少 preview.json，不能确认防回退序号。' }
    return $existing
}

function Confirm-Baselines {
    if ($list.Sequence -lt $old.Sequence -or ($list.Sequence -eq $old.Sequence -and $digest -cne $previousDigest) -or
        [StudioXPublishAudit]::Timestamp($list.IssuedAt) -lt [StudioXPublishAudit]::Timestamp($old.IssuedAt)) {
        throw '新目录必须使用更高序号且不得回退签发时间。'
    }
    $allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($base in $AllowDropBaseline) {
        if ($base -cnotmatch '^[a-f0-9]{64}$' -or !$allowed.Add($base)) { throw '撤下的基线必须逐项提供准确摘要。' }
    }
    $incoming = @{}
    foreach ($item in $list.Items) { $incoming.Add($item.BaseHash,$item) }
    foreach ($entry in $old.Items) {
        $next = $incoming[$entry.BaseHash]
        if (!$next) {
            if (!$allowed.Remove($entry.BaseHash)) { throw "不能静默撤下仍支持的基线。$($entry.BaseHash)" }
        } elseif ($next.Version -cne $entry.Version -or $next.Revision -lt $entry.Revision -or
            ($next.Revision -eq $entry.Revision -and ($next.Sha256 -cne $entry.Sha256 -or $next.TargetHash -cne $entry.TargetHash))) {
            throw "不能更改既有版本、回退修订号或对同一修订重发不同内容。$($entry.BaseHash)"
        }
    }
    if ($allowed.Count) { throw '允许撤下的基线与实际变更不一致。' }
}

$catalogRoot = Get-PublicationPath $CatalogDirectory
$evidence = Get-PublicationPath $EvidenceDirectory
if (!(Test-Path -LiteralPath $catalogRoot -PathType Container) -or (Test-Path -LiteralPath $evidence) -or
    ($evidence + '\').StartsWith($catalogRoot + '\',[StringComparison]::OrdinalIgnoreCase)) {
    throw '请提供有效的签发目录及不在其中的新证据目录。'
}
$files = Get-InputFiles
$pem = [IO.File]::ReadAllText((Join-Path $repo 'src/StudioX.Application/Distribution/publisher.pem'))
$bytes = [IO.File]::ReadAllBytes($files['preview.json'].FullName)
$list = [StudioXPublishAudit]::Verify($bytes,$pem,$true)
$digest = [StudioXPublishAudit]::Hash($bytes)
if ($ExpectedCatalogHash -and $ExpectedCatalogHash -ne $digest) { throw '签名目录与本次审核记录不一致。' }
$commitTime = [StudioXPublishAudit]::Timestamp($list.IssuedAt).ToUnixTimeSeconds().ToString() + ' +0000'
$packages = @{}
foreach ($item in $list.Items) {
    $name = $item.Sha256 + '.mcupdate'
    if (!$files.ContainsKey($name) -or $files[$name].Length -ne $item.Size) { throw "缺少签发的补丁或大小不符。$name" }
    $packages.Add($name,$item)
}
if ($packages.Count + 1 -ne $files.Count) { throw '发布目录存在签名未声明的补丁。' }
[void][IO.Directory]::CreateDirectory($evidence)
$emptyHooks = Join-Path $evidence 'no-hooks'
$bare = Join-Path $evidence ('git-' + [guid]::NewGuid().ToString('N'))
$gitRoot = $repo
$status = [ordered]@{ publish=[bool]$Publish; expectedHead=$expected; sequence=$list.Sequence; sha256=$digest; stage='review' }
try {
    if ($Publish) {
        # 独立裸仓库仅接收公开 main 及其两层父提交。无工作树，不检出任何文件，不复用开发仓库对象。
        $gitRoot = [IO.Directory]::CreateDirectory($bare).FullName
        [void][IO.Directory]::CreateDirectory($emptyHooks)
        $remote = 'publish-' + [guid]::NewGuid().ToString('N')
        [void](Invoke-PublicationGit @('init','--bare','--object-format=sha1','--initial-branch=main',"--template=$emptyHooks",$gitRoot))
        [void](Invoke-PublicationGit @('remote','add',$remote,$url))
        if ((Invoke-PublicationGit @('remote','get-url','--all',$remote)) -cne $url -or
            (Invoke-PublicationGit @('remote','get-url','--push','--all',$remote)) -cne $url) { throw 'GitHub 地址被改写。' }
        $head = Get-PublicMain
        [void](Invoke-PublicationGit @('fetch','--depth=3','--no-tags','--no-recurse-submodules',$remote,'refs/heads/main'))
        if ((Invoke-PublicationGit @('rev-parse','--verify','FETCH_HEAD')) -cne $head) { throw '获取时 main 发生变化。' }
    } else {
        $head = Invoke-PublicationGit @('--no-optional-locks','rev-parse','--verify','refs/remotes/origin/main')
        if ($head -cne $expected -and !$ExpectedCatalogHash) { throw "离线记录的 origin/main 为 $head，与指定提交不符。请先核对公开分支。" }
    }
    $entries = Get-PreviousEntries
    $previewId = $entries['preview.json']
    if ([long](Invoke-PublicationGit @('cat-file','-s',$previewId)) -gt 1MB) { throw '旧目录文件超限。' }
    $prior = Invoke-PublicationGit @('cat-file','blob',$previewId) -Binary
    $previousDigest = [StudioXPublishAudit]::Hash($prior)
    $old = [StudioXPublishAudit]::Verify($prior,$pem,$false)
    Confirm-Baselines
    $objects = @{}
    $add = @()
    $review = @()
    $hashArgs = if ($Publish) { @('hash-object','-w','--stdin') } else { @('hash-object','--stdin') }
    foreach ($name in ($packages.Keys | Sort-Object -CaseSensitive)) {
        $item = $packages[$name]
        # 验证与写 Git 对象使用同一份字节，不让 Git 根据工作树属性执行转换或读取其它路径。
        $content = [IO.File]::ReadAllBytes($files[$name].FullName)
        $source = [StudioXPublishAudit]::Package($content,$item)
        $oid = Invoke-PublicationGit $hashArgs -Content $content
        $objects.Add($name,$oid)
        if (!$entries.ContainsKey($name)) { $add += $name }
        elseif ($entries[$name] -cne $oid) { throw "远端同名补丁与审核内容不同。$name" }
        $review += [ordered]@{ path="updates/$name"; source=$source; size=$item.Size; sha256=$item.Sha256
            revision=$item.Revision; version=$item.Version; baseHash=$item.BaseHash; targetHash=$item.TargetHash }
        $content = $null
    }
    $objects.Add('preview.json',(Invoke-PublicationGit $hashArgs -Content $bytes))
    $replace = $digest -cne $previousDigest
    if (!$Publish -and $head -cne $expected) {
        # 中断后用户可能已 fetch。仅接受本任务补丁已发布、或补丁与目录均已发布两种树差异。
        # 真正发布时仍会在独立仓库重建提交并严格匹配提交号。
        $changes = Invoke-PublicationGit @('diff-tree','-r','--no-renames','--no-commit-id','--no-abbrev','--raw',$expected,$head)
        $allowed = @()
        foreach ($name in $add) {
            $allowed += ":000000 100644 $('0' * 40) $($objects[$name]) A`tupdates/$name"
        }
        $partial = $allowed -join [char]10
        if ($replace) { $allowed += ":100644 100644 $previewId $($objects['preview.json']) M`tupdates/preview.json" }
        if (!$changes -or ($changes -cne $partial -and $changes -cne ($allowed -join [char]10))) {
            throw '本机记录的公开分支与本次签发内容无关，请重新核对。'
        }
    }
    Write-PublicationRecord 'plan.json' ([ordered]@{ repository=$url; branch='main'; expectedHead=$expected; observedHead=$head
        sequence=$list.Sequence; previousSequence=$old.Sequence; sha256=$digest; expiresAt=$list.ExpiresAt
        additions=$add; replaceCatalog=$replace; dropBaselines=$AllowDropBaseline; packages=$review; publish=[bool]$Publish })
    if (!$Publish) {
        $status.stage = 'preview'
        Write-PublicationRecord 'result.json' $status
        Write-Host "离线预演通过。目录序号 $($list.Sequence)，新增 $($add.Count) 份补丁，未访问远端。"
        return
    }
    $packageHead = New-PublicationCommit $expected $add "Publish IDE update packages for catalog $digest"
    $final = if ($replace) { New-PublicationCommit $packageHead @('preview.json') "Publish IDE preview catalog $digest" } else { $packageHead }
    if ($head -cnotin @($expected,$packageHead,$final)) { throw "远端 main 发生未审核的变化。$head" }
    $status.packageHead = $packageHead
    $status.finalHead = $final
    $status.stage = 'prepared'
    Write-PublicationRecord 'progress.json' $status
    if ($head -ceq $expected) { Push-PublicationCommit $expected $packageHead }
    $status.stage = 'packages'
    Write-PublicationRecord 'progress.json' $status
    foreach ($name in $packages.Keys) {
        Confirm-PublicationBytes $name $packages[$name].Sha256 $packages[$name].Size
    }
    [void][StudioXPublishAudit]::Verify($bytes,$pem,$true)
    if ($head -cne $final) { Push-PublicationCommit $packageHead $final }
    $status.stage = 'catalog'
    Write-PublicationRecord 'progress.json' $status
    Confirm-PublicationBytes 'preview.json' $digest $bytes.Length
    # 固定地址才是 IDE 使用的入口。仅在拿到有效签名的旧缓存时等待，异常目录立即拒绝。
    $deadline = [DateTimeOffset]::UtcNow.AddMinutes(6)
    while ($true) {
        $fixed = Read-PublicationBytes ($raw + 'preview.json') 1MB
        $status.fixedSha256 = [StudioXPublishAudit]::Hash($fixed)
        $status.cached = $status.fixedSha256 -cne $digest
        if (!$status.cached) { break }
        $cached = [StudioXPublishAudit]::Verify($fixed,$pem,$false)
        if ($cached.Sequence -ge $list.Sequence) { throw '固定地址返回了意外的同序号或更高序号目录。' }
        if ([DateTimeOffset]::UtcNow -ge $deadline) { throw '固定地址仍为旧目录，请稍后使用同一签发记录重试。' }
        Write-Host "正在等待固定地址刷新，当前序号 $($cached.Sequence)。"
        Start-Sleep -Seconds 15
    }
    if ((Get-PublicMain) -cne $final) { throw '验证期间 main 再次发生变化。' }
    $status.stage = 'verified'
    Write-PublicationRecord 'result.json' $status
    Write-Host "在线目录已发布并核对。序号 $($list.Sequence)，main $final。"
} finally {
    if ($Publish -and (Test-Path -LiteralPath $bare)) {
        $actual = (Resolve-Path -LiteralPath $bare).ProviderPath
        if ($actual -cne $bare -or [IO.Path]::GetDirectoryName($actual) -cne $evidence -or
            (Get-PublicationPath $actual) -cne $actual -or
            (Get-ChildItem -LiteralPath $actual -Recurse -Force -Attributes ReparsePoint | Select-Object -First 1)) {
            throw "临时仓库目录异常，已保留。$bare"
        }
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
