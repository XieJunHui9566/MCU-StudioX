namespace StudioX.Foundation;

using System.Text.Json;
using System.Text.Json.Serialization;

public static class JsonStore
{
    public static JsonSerializerOptions Options
    {
        get;
    } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<T> ReadAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, Options, cancellationToken)
            ?? throw new StudioXException("JSON_EMPTY", $"文件没有有效内容：{path}");
    }

    public static async Task<T> ReadBoundedAsync<T>(string path, long limit, string errorCode, CancellationToken token, string? emptyCode = null)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, errorCode, token).ConfigureAwait(false);
        var offset = bytes is [0xef, 0xbb, 0xbf, ..] ? 3 : 0;
        return JsonSerializer.Deserialize<T>(bytes.AsSpan(offset), Options)
            ?? throw new StudioXException(emptyCode ?? errorCode, $"文件没有有效内容：{path}");
    }

    public static Task WriteAsync<T>(string path, T value, CancellationToken cancellationToken = default)
        => WriteAsync(path, value, cancellationToken, Options);

    public static async Task WriteAsync<T>(string path, T value, CancellationToken cancellationToken, JsonSerializerOptions options)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var temporary = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, value, options, cancellationToken);
            }
            File.Move(temporary, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }
}
