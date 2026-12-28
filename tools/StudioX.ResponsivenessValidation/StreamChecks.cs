using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Editing;
using StudioX.Devices;
using StudioX.Engine.Debugging;
using StudioX.Extensions;
using StudioX.Foundation;
using static FrameworkChecks;

/// <summary>使用自己的子进程、内存流和独立目录，测量大批消息的读取与验证。没有外部服务或硬件依赖。</summary>
internal static class StreamChecks
{
    private static readonly Type Connection = typeof(TextSearchService).Assembly.GetType(
        "StudioX.Application.CodeIntelligence.LanguageServerConnection", true)!;
    internal static readonly Func<HttpContent, Action<AiStreamUpdate>, CancellationToken, Task<AiChatResponse>> ReadEvents =
        typeof(AiChatResponse).Assembly.GetType("StudioX.Application.AiSseResponseReader", true)!
            .GetMethod("ReadAsync", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<HttpContent, Action<AiStreamUpdate>, CancellationToken, Task<AiChatResponse>>>();
    private static byte[]? burst;

    internal static async Task RunAsync(string output)
    {
        if (Directory.Exists(output))
        {
            throw new IOException("需要全新的隔离目录。");
        }
        Directory.CreateDirectory(output);
        var results = new List<Sample>();
        await MeasureLanguageAsync(output, results);
        var script = string.Concat(Enumerable.Repeat(new string('x', 8192) + "\r\n", 256));
        await MeasureAsync(results, "script-lines-256", async () =>
        {
            using var source = new StringReader(script);
            var count = 0;
            var lines = PluginLineReader.ForScript(source);
            while (await lines.ReadAsync() is { } line)
            {
                Require(line.Length == 8192);
                count++;
            }
            Require(count == 256);
        });
        var events = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(
            "data: {\"choices\":[{\"delta\":{\"content\":\"中文😀\"}}]}\r\n\r\n", 12000)) + "data: [DONE]\n\n");
        await MeasureAsync(results, "sse-12000", async () =>
        {
            using var content = new ByteArrayContent(events);
            var updates = 0;
            var response = await ReadEvents(content, _ => updates++, default);
            Require(updates == 12000 && response.Content?.Length == 48000);
        });
        await MeasureAsync(results, "openocd-100000", () =>
        {
            for (var i = 0; i < 100000; i++)
            {
                var bytes = OpenOcdMemoryClient.ParseResponse("OK 0x01 2 3 4 5 6 7 0xff", 8);
                Require(bytes is [1, 2, 3, 4, 5, 6, 7, 255]);
            }
            return Task.CompletedTask;
        });
        var path = Path.Combine(output, "capture.jsonl");
        var payload = Convert.ToBase64String(Enumerable.Repeat((byte)255, 1024).ToArray());
        await using (var writer = File.CreateText(path))
        {
            await writer.WriteLineAsync(JsonSerializer.Serialize(new CaptureHeader(1, "host-monotonic", 1000, "test", true)));
            for (var i = 0; i < 4096; i++)
            {
                await writer.WriteLineAsync(JsonSerializer.Serialize(new CapturedFrame(i, i, payload)));
            }
        }
        await MeasureAsync(results, "capture-4096", async () =>
        {
            var count = 0;
            await foreach (var item in CaptureFile.ReadAsync(path))
            {
                Require(item.Sequence == count++ && item.Base64 == payload);
            }
            Require(count == 4096);
        });
        var history = new LocalHistoryService(output);
        var text = string.Concat(Enumerable.Repeat("main(void) { /* 中文 */ }\r\n", 48000));
        await history.CaptureAsync(output, "main.c", text, "测试");
        await MeasureAsync(results, "history-same-5", async () =>
        {
            for (var i = 0; i < 5; i++)
            {
                await history.CaptureAsync(output, "main.c", text, "测试");
            }
        });
        Require((await history.ListAsync(output, "main.c")) is [var entry] && entry.Text == text);
        await StreamBoundaryChecks.RunAsync(output);
        await JsonStore.WriteAsync(Path.Combine(output, "measurements.json"), results);
    }

    private static async Task MeasureLanguageAsync(string output, List<Sample> results)
    {
        var directory = Directory.CreateDirectory(Path.Combine(output, "language-burst")).FullName;
        var count = 0;
        var connection = Activator.CreateInstance(Connection, Environment.ProcessPath!, directory, directory,
            new Action<string>(_ =>
            {
            }), new Action<string, JsonElement>((method, value) =>
                        {
                            Require(method == "diagnostic" && value.GetString() == "中文😀");
                            count++;
                        }))!;
        var process = (ToolProtocolProcess)Connection.GetField("process", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(connection)!;
        try
        {
            var request = Connection.GetMethod("RequestAsync")!;
            await MeasureAsync(results, "lsp-1000", async () =>
            {
                count = 0;
                var reply = await (Task<JsonElement>)request.Invoke(connection, ["echo", "结束", CancellationToken.None])!;
                Require(count == 1000 && reply.GetString() == "结束");
            });
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }
            await ((IAsyncDisposable)connection).DisposeAsync();
        }
    }

    internal static void WriteBurst(Stream output)
    {
        const string body = "{\"jsonrpc\":\"2.0\",\"method\":\"diagnostic\",\"params\":\"中文😀\"}";
        burst ??= Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}", 1000)));
        output.Write(burst);
    }

    internal static void Require(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException("消息、顺序或验证结果发生变化。");
        }
    }
}
