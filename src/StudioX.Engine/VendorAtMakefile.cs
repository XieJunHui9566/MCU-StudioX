namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;
using static VendorMdkProject;

/// <summary>读取 Work Bench 的 GCC 工程清单。不会启动 make 或求值工程中的变量和命令。</summary>
internal static class VendorAtMakefile
{
    // AT32DB/projectTemplate/*/Makefile/Makefile（Work Bench 1.2.08 共 29 套）共享相同规则。
    // 仅比较去掉注释、空行和可变字段值后的构建规则，避免漏掉自定义配方、条件、宏或链接选项。
    private const string RulesSha256 = "56361681768D1DA3FE64C08AD5678511271B18D8E9560ADE748D83E3D29DE4D1";

    internal static async Task<VendorBuildPlan> ReadAsync(string root, VendorProjectInspection inspection, CancellationToken token)
    {
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, "Makefile"), 2 * 1024 * 1024, "VENDOR_FILE", token);
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').ReplaceLineEndings("\n").Replace("\\\n", " ");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var rules = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            token.ThrowIfCancellationRequested();
            var value = line.Trim();
            if (value.Length == 0 || value.StartsWith('#'))
            {
                continue;
            }
            var split = value.IndexOf('=');
            var name = split < 0 ? "" : value[..split].TrimEnd();
            if (name is not ("TARGET" or "OPT" or "C_SOURCES" or "ASM_SOURCES" or "ASMM_SOURCES" or
                "CPU" or "FPU" or "FLOAT-ABI" or "C_DEFS" or "C_INCLUDES" or "LDSCRIPT"))
            {
                rules.Add(Regex.Replace(value, @"\s+", " "));
                continue;
            }

            value = value[(split + 1)..].Trim();
            if (line.StartsWith('\t') || value.IndexOfAny(['$', '#', '\\', '"', '\'']) >= 0 ||
                !fields.TryAdd(name, value))

            {
                throw Unsupported($"AT32 Makefile 的 {name} 存在动态输入、转义或重复赋值。");
            }
            if (name is not ("FPU" or "FLOAT-ABI"))
            {
                rules.Add(name);
            }
        }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', rules))));
        if (hash != RulesSha256)

        {
            throw Unsupported("AT32 Makefile 的构建规则与标准模板不一致，无法可靠映射附加命令或选项。");
        }

        var flags = new[] { fields["CPU"], fields.GetValueOrDefault("FPU"), fields.GetValueOrDefault("FLOAT-ABI") }
            .OfType<string>().ToArray();
        ValidateAtFlags(flags);
        var defines = Values("C_DEFS", "-D");
        var includes = Values("C_INCLUDES", "-I").Select(PathInProject).ToArray();
        var cSources = Values("C_SOURCES").Select(PathInProject).ToArray();
        var startup = PathInProject(fields["ASM_SOURCES"]);
        if (!cSources.All(s => Path.GetExtension(s) == ".c") || fields["ASMM_SOURCES"].Length != 0 ||
            !startup.EndsWith(".s", StringComparison.Ordinal) || !await IsGccStartupAsync(root, startup, flags[0], token))

        {
            throw Unsupported("AT32 Makefile 仅支持 C 源码和一个匹配处理器的 GCC 启动汇编文件。");
        }
        CheckTarget(inspection.DeclaredDevice, startup, defines);
        // 厂商的 OBJECTS 使用 notdir，两个目录中的同名源会写入同一对象文件。
        string[] sources = [.. cSources, startup];
        if (sources.Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Length)

        {
            throw Unsupported("AT32 Makefile 存在重名对象文件，请检查不同目录下的同名源码。");
        }
        var linker = PathInProject(fields["LDSCRIPT"]);
        var memory = VendorBuildInputs.ReadMemory(root, linker);
        return new(Entry(sources), linker, sources, includes, defines, [.. flags, "-mthumb"], memory.FlashOrigin,
            memory.FlashBytes, memory.RamOrigin, memory.RamBytes, Optimization: fields["OPT"]);

        string PathInProject(string path) => Resolve(root, "", path);

        string[] Values(string key, string prefix = "")
        {
            var items = fields[key].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (items.Length == 0 || items.Any(item => !item.StartsWith(prefix, StringComparison.Ordinal) || item.Length == prefix.Length))

            {
                throw Unsupported($"AT32 Makefile 的 {key} 未声明完整的静态清单。");
            }
            return items.Select(item => item[prefix.Length..]).ToArray();
        }
    }
}
