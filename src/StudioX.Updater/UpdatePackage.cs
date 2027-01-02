namespace StudioX.Updater;

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>来源只负责获得文件。缓存、下载和本地文件均须经过相同的验签和内容校验。</summary>
internal interface IUpdateSource
{
    ValueTask<string> GetPackagePathAsync(CancellationToken token = default);
}

// 签发方由更新器的可信配置决定，不能由来源或补丁自行指定。
internal interface IUpdateSignatureVerifier
{
    void Verify(byte[] plan, byte[] signature);
}

internal sealed class LocalUpdateSource(string file) : IUpdateSource
{
    public ValueTask<string> GetPackagePathAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Path.GetFullPath(file));
    }
}

internal static class UpdatePackage
{
    private const int FileLimit = 64 * 1024 * 1024;
    private const int TotalLimit = 128 * 1024 * 1024;
    private const int PlanLimit = 1024 * 1024;
    private const int CountLimit = 256;
    private const int SignatureLength = 64;
    private const string Manifest = "plan.json";
    private const string Signature = "signature.bin";
    private const string Prefix = "blobs/";
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 6,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    internal static void Write(string destination, UpdatePayload payload) => Write(destination, payload, new LocalUpdateKey());

    internal static void Write(string destination, UpdatePayload payload, LocalUpdateKey key) =>
        WriteCore(destination, payload, key);

    // 在线归档的完整摘要由独立签发的目录认证，不能混用本机用户密钥。
    internal static void WriteDistribution(string destination, UpdatePayload payload) =>
        WriteCore(destination, payload, null);

    private static void WriteCore(string destination, UpdatePayload payload, LocalUpdateKey? key)
    {
        var path = Path.GetFullPath(destination);
        if (!Path.GetExtension(path).Equals(".mcupdate", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).Contains(':'))

        {
            throw new ArgumentException("本机补丁文件名必须以 .mcupdate 结尾。", nameof(destination));
        }
        if (Path.Exists(path))
        {
            throw new IOException("目标已存在，未覆盖补丁。" + path);
        }
        var expected = ValidatePlan(payload.Plan, distribution: key is null);
        var blobs = payload.Blobs;
        if (blobs == null || blobs.Count != expected.Count)
        {
            throw new InvalidDataException("补丁内容数量与清单不符。");
        }
        long total = 0;
        foreach (var (name, data) in blobs)
        {
            if (!expected.Contains(name) || data == null)
            {
                throw new InvalidDataException("补丁包含未声明的文件内容。");
            }
            CheckLength(data.Length, ref total);
            VerifyContent(name, data);
        }

        NewUpdateFile.Write(path, stream => WriteArchive(stream, payload, key));
    }

    private static void WriteArchive(Stream stream, UpdatePayload payload, LocalUpdateKey? key)
    {
        // 本机事务沿用原有顺序。公开包的清单、条目顺序和时间均固定，签发时可独立重建。
        var model = key != null ? payload.Plan :
            payload.Plan with
            {
                Files = payload.Plan.Files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray()
            };
        var plan = JsonSerializer.SerializeToUtf8Bytes(model, Json);
        if (plan.Length > PlanLimit)
        {
            throw new InvalidDataException("补丁清单超过 1 MiB。");
        }
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        Add(Manifest, plan);
        if (key != null)
        {
            Add(Signature, key.Sign(plan));
        }
        foreach (var hash in payload.Blobs.Keys.Order(StringComparer.Ordinal))
        {
            Add(Prefix + hash, payload.Blobs[hash]);
        }
        void Add(string name, byte[] data)
        {
            var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
            if (key == null)
            {
                entry.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                entry.ExternalAttributes = 0;
            }
            using var output = entry.Open();
            output.Write(data);
        }
    }

    // 仅签发前执行。客户端继续按签名目录摘要读取既有格式 2 归档。
    internal static void VerifyDistributionEncoding(Stream original, UpdatePayload content)
    {
        using var rebuilt = new MemoryStream();
        WriteArchive(rebuilt, content, null);
        if (original.Length != rebuilt.Length)
        {
            throw new InvalidDataException("在线补丁含非规范数据或附加内容，请重新制作。");
        }
        original.Position = 0;
        var expected = rebuilt.GetBuffer().AsSpan(0, checked((int)rebuilt.Length));
        var buffer = new byte[64 * 1024];
        while (!expected.IsEmpty)
        {
            var block = buffer.AsSpan(0, Math.Min(buffer.Length, expected.Length));
            original.ReadExactly(block);
            if (!block.SequenceEqual(expected[..block.Length]))

            {
                throw new InvalidDataException("在线补丁与规范归档逐字节核对不符，请重新制作。");
            }
            expected = expected[block.Length..];
        }
    }

    internal static UpdatePayload Read(string file) => Read(file, new LocalUpdateKey());

    internal static UpdatePayload Read(string file, IUpdateSignatureVerifier key) => ReadCore(file, key, null);

    internal static UpdatePayload ReadDistribution(string file, string signedDigest) => ReadCore(file, null, signedDigest);

    private static UpdatePayload ReadCore(string file, IUpdateSignatureVerifier? key, string? signedDigest)
    {
        using var stream = File.OpenRead(file);
        CheckContainer(stream);
        if (key == null)
        {
            if (signedDigest == null || Convert.ToHexStringLower(SHA256.HashData(stream)) != signedDigest)

            {
                throw new InvalidDataException("在线归档与签名目录摘要不符。");
            }
            stream.Position = 0;
        }
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var item in zip.Entries)
        {
            var name = item.FullName;
            if (!entries.TryAdd(name, item))
            {
                throw new InvalidDataException("补丁包含重复条目。" + name);
            }
            var mode = (item.ExternalAttributes >> 16) & 0xf000;
            if (mode is not (0 or 0x8000) ||
                ((FileAttributes)item.ExternalAttributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)

            {
                throw new InvalidDataException("补丁仅允许普通文件。" + name);
            }
            if (name == Manifest)
            {
                if (item.Length is <= 0 or > PlanLimit)
                {
                    throw new InvalidDataException("补丁清单为空或超过 1 MiB。");
                }
            }
            else if (name == Signature)
            {
                if (item.Length != SignatureLength)
                {
                    throw new InvalidDataException("补丁签名长度无效。");
                }
            }
            else
            {
                if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !IsHash(name[Prefix.Length..]))

                {
                    throw new InvalidDataException("补丁包含不允许的条目。" + name);
                }
                CheckLength(item.Length, ref total);
            }
        }
        if (entries.Remove(Signature, out var signature) != (key != null))

        {
            throw new InvalidDataException("补丁缺少本机签名或与更新来源不符。");
        }
        if (!entries.Remove(Manifest, out var manifest))
        {
            throw new InvalidDataException("补丁缺少清单。");
        }
        var bytes = ReadEntry(manifest);
        key?.Verify(bytes, ReadEntry(signature!));
        var plan = JsonSerializer.Deserialize<UpdatePlan>(bytes, Json) ?? throw new InvalidDataException("补丁清单为空。");
        var expected = ValidatePlan(plan, distribution: key == null);
        if (expected.Count != entries.Count)
        {
            throw new InvalidDataException("补丁内容数量与已签名清单不符。");
        }
        var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var hash in expected)
        {
            if (!entries.TryGetValue(Prefix + hash, out var item))

            {
                throw new InvalidDataException("缺少已签名清单中声明的内容。" + hash);
            }
            var data = ReadEntry(item);
            VerifyContent(hash, data);
            blobs.Add(hash, data);
        }
        return new(plan, blobs);
    }

    // 普通 ZIP，禁止跨卷、ZIP64 和尾部注释。先限制目录自身大小，避免加载海量空条目。
    private static void CheckContainer(FileStream stream)
    {
        Span<byte> end = stackalloc byte[22];
        if (stream.Length < end.Length || stream.Length > TotalLimit + 2 * PlanLimit)

        {
            throw new InvalidDataException("补丁容器长度异常。");
        }
        stream.Seek(-end.Length, SeekOrigin.End);
        stream.ReadExactly(end);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054b50 ||
            BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) != count ||
            count > CountLimit + 2 || size > 128 * 1024 || (long)offset + size + end.Length != stream.Length ||
            BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != 0)

        {
            throw new InvalidDataException("补丁目录无效或条目数超限。");
        }
        stream.Position = 0;
    }

    private static HashSet<string> ValidatePlan(UpdatePlan plan, bool distribution)
    {
        if (plan == null || plan.Format != (distribution ? 2 : 1) || plan.Revision < 1 ||
            (distribution && (plan.Profile != "core" || plan.Personal || plan.OnlineRevision != null ||
                plan.SourceCommit is not { Length: 40 } || !plan.SourceCommit.All(char.IsAsciiHexDigitLower))) ||
            (!distribution && plan.SourceCommit != null) ||
            !IsHash(plan.BaseHash) || !IsHash(plan.TargetHash) || plan.BaseHash == plan.TargetHash ||
            string.IsNullOrWhiteSpace(plan.Version) || string.IsNullOrWhiteSpace(plan.Profile) ||
            plan.Files is not { Length: > 0 and <= CountLimit })

        {
            throw new InvalidDataException("补丁格式、版本、清单摘要、修订号或文件数量无效。");
        }
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in plan.Files)
        {
            if (file == null || string.IsNullOrWhiteSpace(file.Path) || file.Path.Contains('\\') ||
                file.Path.Contains(':') || file.Path.Any(char.IsControl) ||
                file.Path.Split('/').Any(p => p.Length == 0 || p[^1] is ' ' or '.'))

            {
                throw new InvalidDataException("补丁目标必须是安全的相对路径。");
            }
            if (!paths.Add(file.Path))
            {
                throw new InvalidDataException("补丁清单包含重复路径。" + file.Path);
            }
            if (!IsHash(file.Before) || !IsHash(file.After) || file.Before == file.After)

            {
                throw new InvalidDataException("补丁文件摘要无效或未发生变化。" + file.Path);
            }
            expected.Add(file.After);
        }
        return expected;
    }

    private static bool IsHash(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower);

    private static void CheckLength(long length, ref long total)
    {
        if (length is < 0 or > FileLimit || length > TotalLimit - total)

        {
            throw new InvalidDataException("补丁解压内容超限，单文件最多 64 MiB，去重后合计最多 128 MiB。");
        }
        total += length;
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var input = entry.Open();
        var bytes = new byte[checked((int)entry.Length)];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1)
        {
            throw new InvalidDataException("实际解压长度超过声明值。" + entry.FullName);
        }
        return bytes;
    }

    private static void VerifyContent(string hash, byte[] contents)
    {
        if (Convert.ToHexStringLower(SHA256.HashData(contents)) != hash)

        {
            throw new InvalidDataException("补丁内容与 SHA-256 摘要不符。" + hash);
        }
    }
}

/// <summary>在同一目录中完成写入再发布，不覆盖已有密钥或补丁。</summary>
internal static class NewUpdateFile
{
    internal static void Write(string path, Action<FileStream> write)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (stream)
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path);
        }
        catch (Exception error)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup)
            {
                throw new AggregateException("写入和清理更新临时文件均失败。", error, cleanup);
            }
            throw;
        }
    }
}
