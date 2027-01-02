namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text.Json;
using StudioX.Foundation;

/// <summary>仅替换需要专用 Flash 算法的 OpenOCD。编译器、GDB 和接口脚本仍由原 ARM 工具锁约束。</summary>
internal sealed class VendorOpenOcd
{
    private sealed record Component(string Version, Dictionary<string, string> Files, Dictionary<string, string>? Notices = null,
        string? Archive = null);
    private static readonly Lazy<Component> GigaDevice = new(() => ReadComponent("gd32"));
    private static readonly Lazy<Component> Puya = new(() => ReadComponent("py32"));
    private readonly string dataDirectory;
    private readonly string family;
    private readonly Component component;
    internal bool IsPy32 => family == "PY32";
    internal bool UsesCygwin => IsPy32;
    internal static VendorOpenOcd Gd32(string data) => new(data, "GD32");
    internal static VendorOpenOcd Py32(string data) => new(data, "PY32");
    internal bool IsGd32 => family == "GD32";

    private VendorOpenOcd(string dataDirectory, string family)
    {
        this.dataDirectory = dataDirectory;
        this.family = family;
        component = (IsPy32 ? Puya : GigaDevice).Value;
    }

    private static Component ReadComponent(string family)
    {
        using var stream = typeof(VendorOpenOcd).Assembly.GetManifestResourceStream($"StudioX.Engine.Resources.{family}-openocd.json")!;
        return JsonSerializer.Deserialize<Component>(stream, JsonStore.Options)!;
    }

    private string Installation => $"vendor-tools/{family.ToLowerInvariant()}-openocd/{component.Version}";
    internal bool HasInstallation => Directory.Exists(Path.Combine(dataDirectory, Installation));
    private string Bin => PathBoundary.Resolve(dataDirectory, Installation + "/bin");
    internal string Executable => PathBoundary.Resolve(Bin, "openocd.exe");

    // 预览和启动各自校验。会话持有 EXE 和 DLL 的只读句柄，避免确认后文件被替换。
    internal IDisposable Acquire() => Acquire(null);

    private IDisposable Acquire(string? sourceBin)
    {
        var files = new FileLease();
        try
        {
            var bin = sourceBin ?? Bin;
            if (!Directory.Exists(bin))

            {
                throw new StudioXException(family + "_DRIVER_MISSING", IsPy32
                                    ? "缺少普冉专用 OpenOCD。请在下载设置中从 PY32 GCC DFP 1.0.2 导入 openocd.zip。"
                                    : "缺少 GD32 专用 OpenOCD。请选择 GD32 Embedded Builder 1.5.13 中包含 plugins 的 GD32EB 目录导入驱动。");
            }
            foreach (var (name, expected) in component.Files)
            {
                var stream = File.Open(PathBoundary.Resolve(bin, name), FileMode.Open, FileAccess.Read, FileShare.Read);
                files.Streams.Add(stream);
                if (stream.Length > 32 * 1024 * 1024 || Convert.ToHexString(SHA256.HashData(stream)) != expected)

                {
                    throw new StudioXException(family + "_DRIVER_HASH", $"{family} 驱动文件 {name} 与内置清单不一致，已停止连接。");
                }
            }
            if (Directory.EnumerateFileSystemEntries(bin).Take(component.Files.Count + 1).Count() != component.Files.Count)

            {
                throw new StudioXException(family + "_DRIVER_HASH", $"{family} 驱动目录包含未登记文件，已停止连接。");
            }
            return files;
        }
        catch (Exception ex)
        {
            files.Dispose();
            if (ex is IOException or UnauthorizedAccessException)

            {
                throw new StudioXException(family + "_DRIVER_IO", $"无法校验 {family} 专用 OpenOCD。{ex.Message}", ex);
            }
            throw;
        }
    }

    internal void ImportPy32(string archive, CancellationToken token)
    {
        var source = LocalDirectory(archive);
        using var input = File.OpenRead(source);
        if (!IsPy32 || input.Length != 10318352 || Convert.ToHexString(SHA256.HashData(input)) != component.Archive)

        {
            throw new StudioXException("PY32_DRIVER_HASH", "请选择普冉 PY32 GCC DFP 1.0.2 压缩包内原始的 openocd.zip。");
        }
        input.Position = 0;
        using var zip = new System.IO.Compression.ZipArchive(input, System.IO.Compression.ZipArchiveMode.Read);
        var destination = PathBoundary.Resolve(LocalDirectory(dataDirectory), Installation);
        if (Path.Exists(destination))

        {
            throw new StudioXException("PY32_DRIVER_EXISTS", "普冉驱动目录已存在，未覆盖。");
        }
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
        var staging = PathBoundary.Resolve(parent, Guid.NewGuid().ToString("N") + ".staging");
        Directory.CreateDirectory(PathBoundary.Resolve(staging, "bin"));
        try
        {
            foreach (var name in component.Files.Keys)
            {
                Extract("bin/" + name);
            }
            foreach (var license in new[] { "hidapi", "libftdi", "libusb-win32", "libusb", "openocd" })

            {
                Extract("license-" + license + ".txt");
            }
            using (Acquire(PathBoundary.Resolve(staging, "bin")))
            {
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }

        void Extract(string relative)
        {
            token.ThrowIfCancellationRequested();
            using var content = (zip.GetEntry("openocd/" + relative) ?? throw new InvalidDataException(relative)).Open();
            using var file = File.Open(PathBoundary.Resolve(staging, relative), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            content.CopyTo(file);
        }
    }

    internal void ImportGd32(string builderDirectory, CancellationToken token)
    {
        if (!IsGd32 || component.Notices is not { Count: > 0 } notices)

        {
            throw new StudioXException("GD32_DRIVER_MANIFEST", "GD32 驱动清单不完整。");
        }
        var builder = LocalDirectory(builderDirectory);
        var source = PathBoundary.Resolve(builder, $"plugins/com.gd.tools.openocd_{component.Version}/Tools/OpenOCD");
        var bin = PathBoundary.Resolve(source, "bin");
        if (!Directory.Exists(bin))

        {
            throw new StudioXException("GD32_DRIVER_SOURCE", "未找到匹配的 OpenOCD。请选择 GD32 Embedded Builder 1.5.13 中包含 plugins 的 GD32EB 目录。");
        }
        var destination = PathBoundary.Resolve(LocalDirectory(dataDirectory), Installation);
        if (Path.Exists(destination))

        {
            throw new StudioXException("GD32_DRIVER_EXISTS", $"GD32 驱动目录已存在，未覆盖。{destination}");
        }
        using var lease = Acquire(bin);
        token.ThrowIfCancellationRequested();
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(destination)!).FullName;
        var staging = PathBoundary.Resolve(parent, Guid.NewGuid().ToString("N") + ".staging");
        Directory.CreateDirectory(staging);
        try
        {
            // 只复制内置清单列明的主数据流，不继承原目录中额外的脚本、配置、链接或备用数据流。
            foreach (var name in component.Files.Keys)
            {
                Copy("bin/" + name, null);
            }
            foreach (var (path, hash) in notices)
            {
                Copy(path, hash);
            }
            using (Acquire(PathBoundary.Resolve(staging, "bin")))
            {
            }
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }

        void Copy(string relative, string? expected)
        {
            token.ThrowIfCancellationRequested();
            using var input = File.OpenRead(PathBoundary.Resolve(source, relative));
            if (input.Length > 32 * 1024 * 1024)

            {
                throw new StudioXException("GD32_DRIVER_HASH", $"GD32 驱动文件大小异常。{relative}");
            }
            var path = PathBoundary.Resolve(staging, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            input.CopyTo(output);
            if (expected is null)
            {
                return;
            }
            output.Position = 0;
            if (Convert.ToHexString(SHA256.HashData(output)) != expected)

            {
                throw new StudioXException("GD32_DRIVER_HASH", $"GD32 驱动授权声明与内置清单不一致。{relative}");
            }
        }
    }

    private static string LocalDirectory(string path)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(path) ||
            OperatingSystem.IsWindows() && (root.Length != 3 || new DriveInfo(root).DriveType == DriveType.Network))

        {
            throw new StudioXException("VENDOR_DRIVER_SOURCE", "请从本机磁盘选择驱动来源。");
        }
        return PathBoundary.Resolve(root, Path.GetRelativePath(root, path).Replace('\\', '/'));
    }

    private sealed class FileLease : IDisposable
    {
        internal List<FileStream> Streams { get; } = [];
        public void Dispose()
        {
            foreach (var stream in Streams)
            {
                stream.Dispose();
            }
        }
    }
}
