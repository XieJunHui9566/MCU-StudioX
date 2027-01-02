namespace StudioX.OnlineUpdateValidation;

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Application.Updates;

internal static class FeedTests
{
    private const string DirectoryUrl = "https://raw.githubusercontent.com/XieJunHui9566/MCU-StudioX/main/updates/";

    internal static async Task RunAsync(string testDirectory)
    {
        var cache = Path.Combine(Path.GetFullPath(testDirectory), "feed-" + Guid.NewGuid().ToString("N"));
        using var signer = RSA.Create(2048);
        var mock = new OfflineHandler();
        using var feed = new OnlineUpdateFeed(mock, signer.ExportSubjectPublicKeyInfoPem());
        var bytes = RandomNumberGenerator.GetBytes(160 * 1024 + 1);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var item = new FeedItem("0.2.6.15", "win-x64", 7, new string('a', 64), new string('b', 64),
            hash, bytes.Length, "在线补丁测试");
        var now = DateTimeOffset.UtcNow;
        var catalog = new FeedCatalog(1, "preview", 8, now.AddMinutes(-1), now.AddDays(7), [item]);

        byte[] Sign(FeedCatalog value, bool domain = true)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
            byte[] data = domain ? [.. "MCU-StudioX/online-feed/v1\n"u8, .. payload] : payload;
            var signature = signer.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                payload,
                signature
            });
        }

        void Invalid(byte[] data)
        {
            try
            {
                feed.Verify(data);
            }
            catch (InvalidDataException)
            {
                return;
            }
            throw new InvalidOperationException("错误的签名或目录条目通过了验证。");
        }

        var raw = Sign(catalog);
        mock.Reply = () => Ok(raw);
        var fetched = await feed.FetchAsync(CancellationToken.None);
        Require(fetched.SequenceEqual(raw) && feed.Verify(fetched).Items.Single() == item, "在线更新目录读取结果不符。");
        Require(feed.Verify(Sign(catalog with
        {
            Items = []
        })).Items.Length == 0, "未接受已签名空目录。");
        var other = item with
        {
            BaseHash = new string('c', 64)
        };
        Require(feed.Verify(Sign(catalog with
        {
            Items = [item, other]
        })).Items.Length == 2, "未接受多基线目录。");
        Invalid(Sign(catalog, domain: false));
        Invalid(Sign(catalog with
        {
            IssuedAt = now.AddMinutes(1)
        }));
        Invalid(Sign(catalog with
        {
            ExpiresAt = now.AddSeconds(-10)
        }));
        Invalid(Sign(catalog with
        {
            ExpiresAt = now.AddDays(46)
        }));
        Invalid(Sign(catalog with
        {
            Items = [item, item with { Revision = 8 }]
        }));
        Invalid(Sign(catalog with
        {
            Items = [item with { Size = 130L * 1024 * 1024 + 1 }]
        }));
        Invalid(Sign(catalog with
        {
            Items = [item with { Sha256 = "../patch" }]
        }));
        Invalid(Sign(catalog with
        {
            Channel = "other"
        }));
        var signature = JsonSerializer.Deserialize<Dictionary<string, byte[]>>(raw)!;
        signature["signature"][0] ^= 1;
        Invalid(JsonSerializer.SerializeToUtf8Bytes(signature));

        mock.Reply = () => new HttpResponseMessage(HttpStatusCode.NotFound);
        var missing = await RejectAsync<HttpRequestException>(() => feed.FetchAsync(CancellationToken.None));
        Require(missing.StatusCode == HttpStatusCode.NotFound && missing.Message.Contains("尚未发布"), "目录不存在时应明确提示。");
        mock.Reply = () => new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://example.invalid/") }
        };
        await RejectAsync<HttpRequestException>(() => feed.FetchAsync(CancellationToken.None));
        mock.Reply = () => Ok(new byte[1024 * 1024 + 1]);
        await RejectAsync<InvalidDataException>(() => feed.FetchAsync(CancellationToken.None));

        mock.ExpectedUrl = DirectoryUrl + hash + ".mcupdate";
        var reports = new List<IdeUpdateProgress>();
        var progress = new ReportTo(reports.Add);
        Task<string> Download() => feed.DownloadAsync(item, cache, progress, CancellationToken.None);
        var changed = bytes.ToArray();
        changed[0] ^= 1;
        mock.Reply = () => Ok(changed);
        await RejectAsync<InvalidDataException>(Download);
        mock.Reply = () =>
        {
            var truncated = Ok(bytes[..^1]);
            truncated.Content.Headers.ContentLength = bytes.Length;
            return truncated;
        };
        await RejectAsync<InvalidDataException>(Download);
        mock.Reply = () => Ok(bytes);
        using (var cancellation = new CancellationTokenSource())
        {
            var cancel = new ReportTo(value =>
            {
                if (value.Received > 0)
                {
                    cancellation.Cancel();
                }
            });
            await RejectAsync<OperationCanceledException>(() => feed.DownloadAsync(item, cache, cancel, cancellation.Token));
        }
        Require(!Directory.EnumerateFileSystemEntries(cache).Any(), "失败或取消后残留了补丁或临时文件。");

        reports.Clear();
        var path = await Download();
        Require(path == OnlineUpdateFeed.PackagePath(cache, hash) && File.ReadAllBytes(path).SequenceEqual(bytes),
            "补丁落盘路径或内容不正确。");
        Require(reports.Count >= 2 && reports[0].Received == 0 && reports[^1].Received == bytes.Length &&
            reports.All(report => report.Total == bytes.Length), "补丁下载进度不完整。");
        var requests = mock.Count;
        Require(await Download() == path && mock.Count == requests, "有效缓存未复用。");
        File.WriteAllBytes(path, changed);
        Require(await Download() == path && mock.Count == requests + 1 && File.ReadAllBytes(path).SequenceEqual(bytes),
            "同长度缓存被篡改后未重新下载。");
        Require(Directory.EnumerateFileSystemEntries(cache).Single() == path, "缓存目录中存在额外文件。");
        Console.WriteLine("通过 · 在线目录验签和时效、多个基线、404 和跳转、补丁校验、下载取消、缓存复用与修复（离线模拟）");
    }

    private static HttpResponseMessage Ok(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static async Task<T> RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T expected)
        {
            return expected;
        }
        throw new InvalidOperationException($"操作意外成功，预期异常 {typeof(T).Name}。");
    }

    private sealed class ReportTo(Action<IdeUpdateProgress> report) : IProgress<IdeUpdateProgress>
    {
        public void Report(IdeUpdateProgress value) => report(value);
    }

    // 不设置下游处理器，任意请求只能取得测试内存中的响应。
    private sealed class OfflineHandler : HttpMessageHandler
    {
        internal string ExpectedUrl { get; set; } = DirectoryUrl + "preview.json";
        internal Func<HttpResponseMessage> Reply { get; set; } = () => throw new InvalidOperationException("缺少模拟响应。");
        internal int Count
        {
            get; private set;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == ExpectedUrl &&
                request.Content is null && request.Headers.Authorization is null && !request.Headers.Contains("Cookie"),
                "更新请求地址、方法或请求内容与预期不符。");
            Count++;
            return Task.FromResult(Reply());
        }
    }
}
