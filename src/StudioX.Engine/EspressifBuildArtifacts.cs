namespace StudioX.Engine;

using System.Text.Json;
using StudioX.Foundation;

/// <summary>从原生构建描述确认应用目标，不从工程名称猜测 BIN 或 ELF 文件。</summary>
internal sealed record EspressifBuildArtifacts(string ApplicationBin, string ApplicationElf, string[] Artifacts)
{
    internal static async Task<EspressifBuildArtifacts> ReadAsync(string root, ResolvedToolset tools,
        EspressifProjectSettings settings, bool requireArtifacts, CancellationToken token)
    {
        var build = PathBoundary.Resolve(root, ".build");
        var descriptionPath = PathBoundary.Resolve(build, "project_description.json");
        using var description = JsonDocument.Parse(await File.ReadAllTextAsync(descriptionPath, token));
        var value = description.RootElement;
        string Required(string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()!
            : throw new StudioXException("ESPRESSIF_DESCRIPTION", "IDF 构建描述缺少字段：" + name);
        if (settings.Framework != "esp-idf" || Required("target") != settings.Target)
        {
            throw new StudioXException("ESPRESSIF_TARGET", "原生构建目标与工程锁定的芯片不一致。");
        }
        var expectedPaths = new List<(string Field, string Expected)> { ("project_path", root), ("build_dir", build) };
        var compiler = EspressifXtensaBinding.Create(tools, settings)?.Gcc ?? tools.ForEspressifTarget(settings.Target).Tool("gcc");
        expectedPaths.AddRange([("idf_path", tools.ResourceDirectory("idf")), ("c_compiler", compiler)]);
        foreach (var (field, expected) in expectedPaths)
        {
            if (!EspressifPathIdentity.AreEqual(Path.GetFullPath(Required(field), build), expected))
            {
                throw new StudioXException("ESPRESSIF_DESCRIPTION", "IDF 构建描述引用了其他工程或工具（" + field + "）：" + Required(field));
            }
        }
        string Artifact(string field)
        {
            var absolute = EspressifPathIdentity.NormalizePath(Path.GetFullPath(Required(field), build));
            return PathBoundary.Resolve(build, Path.GetRelativePath(build, absolute).Replace('\\', '/'));
        }
        var bin = Artifact("app_bin");
        var elf = Artifact("app_elf");
        if (Path.GetExtension(bin) != ".bin" || Path.GetExtension(elf) != ".elf")
        {
            throw new StudioXException("ESPRESSIF_ARTIFACT", "IDF 应用映像或符号文件扩展名无效。");
        }
        var candidates = new[] { bin, elf, Path.ChangeExtension(elf, ".map"), descriptionPath,
            PathBoundary.Resolve(build, "compile_commands.json"), PathBoundary.Resolve(build, "flasher_args.json") };
        if (requireArtifacts && candidates.Any(path => !File.Exists(path)))
        {
            throw new StudioXException("ESPRESSIF_ARTIFACT", "IDF 报告成功，但应用映像、符号、映射或下载参数缺失。");
        }
        return new(bin, elf, candidates.Where(File.Exists).ToArray());
    }
}
