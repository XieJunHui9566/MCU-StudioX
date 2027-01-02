namespace StudioX.Application.Updates;

using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using StudioX.Application.Distribution;
using StudioX.Foundation;

internal sealed class OnlineUpdateFeed : IDisposable
{
    private static readonly Uri Catalog = new("https://raw.githubusercontent.com/XieJunHui9566/MCU-StudioX/main/updates/preview.json");
    private readonly HttpClient client;
    private readonly string publisher;

    internal OnlineUpdateFeed(HttpMessageHandler? handler = null, string? publicKey = null)
    {
        publisher = publicKey ?? TrustedDevelopmentCatalog.PublicKey();
        client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ActivityHeadersPropagator = null,
            ConnectTimeout = TimeSpan.FromSeconds(12),
            SslOptions = new SslClientAuthenticationOptions { CertificateRevocationCheckMode = X509RevocationMode.Online },
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 32
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    internal async Task<byte[]> FetchAsync(CancellationToken token)
    {
        using var buffer = new MemoryStream();
        await ReceiveAsync(buffer, null, null, null, token).ConfigureAwait(false);
        return buffer.ToArray();
    }

    internal FeedCatalog Verify(byte[] raw) => FeedVerification.Read(raw, publisher);

    internal static string PackagePath(string updatesDirectory, string sha256)
    {
        if (!FeedVerification.IsDigest(sha256))
        {
            throw new InvalidDataException("更新补丁摘要无效。");
        }
        return CachePath(updatesDirectory, sha256 + ".mcupdate");
    }

    private static string CachePath(string directory, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Path.IsPathFullyQualified(directory) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.GetDirectoryName(root) is null)

        {
            throw new IOException("在线更新缓存必须位于本机的独立绝对目录。");
        }
        // 缓存可能尚未创建，仍必须检查所有已存在的上级目录，包括目录联接。
        for (var current = root; current != null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory)

            {
                throw new IOException($"在线更新缓存路径含链接或不是目录。{current}");
            }
        }
        return PathBoundary.Resolve(root, name);
    }

    internal async Task<string> DownloadAsync(FeedItem item, string updatesDirectory,
        IProgress<IdeUpdateProgress> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        FeedVerification.ValidateItem(item);
        var target = PackagePath(updatesDirectory, item.Sha256);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        if (File.Exists(target))
        {
            progress.Report(new("正在核对已下载的补丁…", 0, item.Size));
            await using var cached = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (cached.Length == item.Size &&
                Convert.ToHexStringLower(await SHA256.HashDataAsync(cached, token).ConfigureAwait(false)) == item.Sha256)
            {
                token.ThrowIfCancellationRequested();
                progress.Report(new("已验证本地补丁。", item.Size, item.Size));
                return target;
            }
        }

        var name = Guid.NewGuid().ToString("N") + ".partial";
        var temporary = CachePath(directory, name);
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            await using (output.ConfigureAwait(false))
            {
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                progress.Report(new("正在下载更新补丁…", 0, item.Size));
                await ReceiveAsync(output, item, digest, progress, token).ConfigureAwait(false);
                if (Convert.ToHexStringLower(digest.GetHashAndReset()) != item.Sha256)

                {
                    throw new InvalidDataException("更新补丁与签名目录的 SHA-256 摘要不符。");
                }
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            // 先校验再在同一目录原子发布。网络中断或摘要不符时保留旧缓存。
            File.Move(CachePath(directory, name), PackagePath(directory, item.Sha256), overwrite: true);
        }
        catch (Exception failure)
        {
            try
            {
                File.Delete(CachePath(directory, name));
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("下载失败，临时文件清理也未完成。", failure, cleanup);
            }
            throw;
        }
        progress.Report(new("更新补丁已下载并通过摘要校验。", item.Size, item.Size));
        return target;
    }

    private async Task ReceiveAsync(Stream destination, FeedItem? item, IncrementalHash? digest,
        IProgress<IdeUpdateProgress>? progress, CancellationToken token)
    {
        // URL 仅由内置目录位置和已校验的十六进制摘要组成，不发送安装、工程、设备或用户标识。
        var uri = item is null ? Catalog : new Uri(Catalog, item.Sha256 + ".mcupdate");
        var limit = item?.Size ?? FeedVerification.CatalogLimit;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(item is null ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(10));
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var cancellation = idle.Token;
        var wait = TimeSpan.FromSeconds(45);
        idle.CancelAfter(wait);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
                .ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri is { } effective && effective.AbsoluteUri != uri.AbsoluteUri)

            {
                throw new HttpRequestException("在线更新不接受地址跳转。");
            }
            if (response.StatusCode == HttpStatusCode.NotFound && item is null)

            {
                throw new HttpRequestException("在线更新目录尚未发布（HTTP 404），暂时无法检查更新。", null, response.StatusCode);
            }
            if (response.StatusCode != HttpStatusCode.OK)

            {
                throw new HttpRequestException($"获取{(item is null ? "更新目录" : "更新补丁")}失败（HTTP {(int)response.StatusCode}）。",
                                    null, response.StatusCode);
            }
            var headers = response.Content.Headers;
            if (headers.ContentRange != null ||
                headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))

            {
                throw new InvalidDataException("在线更新不接受分段或压缩编码的响应。");
            }
            if (headers.ContentLength is { } declared && (declared <= 0 || declared > limit || item != null && declared != limit))

            {
                throw new InvalidDataException("在线更新响应长度超限或与签名目录不符。");
            }

            await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            var previous = Stopwatch.GetTimestamp();
            long received = 0;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                idle.CancelAfter(wait);
                var next = (int)Math.Min(buffer.Length, limit - received + 1);
                var count = await source.ReadAsync(buffer.AsMemory(0, next), cancellation).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }
                received += count;
                if (received > limit)
                {
                    throw new InvalidDataException("在线更新实际内容超出长度限制。");
                }
                digest?.AppendData(buffer, 0, count);
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                if (progress != null && (received == limit || Stopwatch.GetElapsedTime(previous).TotalMilliseconds >= 100))
                {
                    progress.Report(new("正在下载更新补丁…", received, limit));
                    previous = Stopwatch.GetTimestamp();
                }
            }
            cancellation.ThrowIfCancellationRequested();
            if (received == 0 || item != null && received != limit || headers.ContentLength is { } length && received != length)

            {
                throw new InvalidDataException("未收到完整的在线更新内容。");
            }
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(item is null ? "检查在线更新超时。" : "下载更新补丁超时。", error);
        }
    }

    public void Dispose() => client.Dispose();
}
