namespace StudioX.Engine;

using System.Text.Json;
using StudioX.Foundation;

/// <summary>沿用 SDK 对共享 IRAM/DRAM 的归并规则，不将链接地址窗口当作物理芯片容量。</summary>
internal static class EspressifMemoryAnalyzer
{
    internal static async Task<BuildMemoryRegion[]> AnalyzeAsync(string root, string map, ResolvedToolset tools,
        EspressifProjectSettings sdk, CancellationToken token)
    {
        using var lease = ToolUsageLease.Acquire(tools.RootDirectory);
        var environment = await EspressifBuildEnvironment.CreateAsync(root, tools, sdk, token);
        var nativeMap = EspressifNativePath.ForProject(map);
        string[] arguments = ["-m", "esp_idf_size.ng", "--format", "json2", nativeMap];
        var python = tools.Tool("python");
        var request = new ProcessRequest(python, arguments, OperatingSystem.IsWindows() ? "" : EspressifNativePath.ForProject(root),
            TimeSpan.FromMinutes(2), environment, RemoveEnvironment: ToolsetEnvironment.AmbientVariables)
        {
            WriteDirectories = []
        };
        ProcessResult result;
        if (OperatingSystem.IsWindows())
        {
            // Python -m 不能在工程目录查找同名模块。SDK 的分析器从私有空目录运行，只读取本次映射与配套文件。
            var build = PathBoundary.Resolve(root, ".build");
            var mapping = PathBoundary.Resolve(build, Path.GetRelativePath(build, map).Replace('\\', '/'));
            var inputs = new List<string> { mapping };
            // IDF 的 esp_idf_size 根据 ELF 和 LTO 配置归并存储区。不能按 JSON 内容授权外部路径。
            var directory = Path.GetDirectoryName(mapping)!;
            foreach (var relative in new[] { Path.GetFileNameWithoutExtension(mapping) + ".elf",
                "project_description.json", "config/sdkconfig.json" })
            {
                var file = PathBoundary.Resolve(directory, relative);
                if (File.Exists(file))
                {
                    inputs.Add(file);
                }
            }
            using var sandbox = new WindowsComponentSandbox(python, tools.RootDirectory, inputs, token);
            result = await sandbox.RunAsync(request, token);
        }
        else
        {
            result = await new ProcessRunner().RunAsync(request, token);
        }
        // 厂商警告与 JSON 一并保留，即使解析失败也能检查原始工具输出。
        await File.WriteAllTextAsync(PathBoundary.Resolve(root, ".build/studiox-idf-size.log"),
            $"exit={result.ExitCode}; timeout={result.TimedOut}; truncated={result.OutputTruncated}\n" +
            result.StandardOutput + "\n[stderr]\n" + result.StandardError, token);
        if (!result.Success || result.OutputTruncated)
        {
            throw new StudioXException("ESPRESSIF_SIZE", "SDK 内存统计失败：" + result.StandardError + "\n" + result.StandardOutput);
        }
        try
        {
            return Parse(result.StandardOutput);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidDataException("SDK 内存统计格式无效；原始输出保留在 .build/studiox-idf-size.log。", exception);
        }
    }

    private static BuildMemoryRegion[] Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var value = document.RootElement;
        if (value.GetProperty("version").GetString() != "1.1")
        {
            throw new InvalidDataException("不支持此 SDK 内存统计 JSON 格式。");
        }
        var regions = new List<BuildMemoryRegion>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var region in value.GetProperty("layout").EnumerateArray())
        {
            var name = region.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(name) || !names.Add(name))
            {
                throw new InvalidDataException("SDK 内存统计缺少唯一的存储区名称。");
            }
            // Flash 总容量为零是厂商明确的未知值；不能改用映射窗口或假定板载 Flash。
            regions.Add(new(name, 0, region.GetProperty("total").GetUInt64(), region.GetProperty("used").GetUInt64(), IsLogical: true));
        }
        if (regions.Count == 0)
        {
            throw new InvalidDataException("SDK 内存统计没有可用的存储区。");
        }
        return regions.ToArray();
    }
}
