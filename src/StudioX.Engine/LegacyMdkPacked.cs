namespace StudioX.Engine;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>ARMCC 允许 __packed 放在 struct 前面，GCC 要求属性紧跟 struct 才会应用于类型。</summary>
internal sealed class LegacyMdkPacked
{
    private const string Destination = "${CMAKE_CURRENT_BINARY_DIR}/mdk-packed";
    private const string Declaration = "typedef __packed struct";
    private static readonly Regex QuotedInclude = new(
        @"(?m)^[ \t]*#[ \t]*include[ \t]*""(?:\./)?([^""\n]+)""", RegexOptions.NonBacktracking);
    private readonly string directory;
    private readonly Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> localSources = new(StringComparer.OrdinalIgnoreCase);

    private LegacyMdkPacked(string directory) => this.directory = directory;

    internal static async Task<LegacyMdkPacked[]> FindAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        // 只检查应用入口目录下参与当前目标的 C 模块及同名头，不扫描 SDK 或修改公共编译选项。
        var dir = Path.GetDirectoryName(input.EntryFile)!.Replace('\\', '/');
        var prefix = dir.Length == 0 ? "" : dir + "/";
        var include = input.IncludeDirectories.FirstOrDefault(p => p.Equals(dir.Length == 0 ? "." : dir, StringComparison.OrdinalIgnoreCase));
        if (include == null || input.Defines.Any(d => d.Split('=')[0] == "__packed"))
        {
            return [];
        }
        var result = new LegacyMdkPacked(include);
        var app = input.Sources.Where(s => s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            s.EndsWith(".c", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var source in app)
        {
            token.ThrowIfCancellationRequested();
            var file = Path.ChangeExtension(source, ".h");
            var name = file[prefix.Length..];
            if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_./-]+\.h\z") || name.Contains(".."))
            {
                continue;
            }
            var text = await ReadAsync(file);
            if (text == null || !text.Contains(Declaration) || !Matches(text))
            {
                continue;
            }
            // 头文件移入私有目录后不能让其本地相对引用静默切换到另一份头。
            var folder = file[..(file.LastIndexOf('/') + 1)];
            if (QuotedInclude.Matches(text).Any(m => !SafeReference(m.Groups[1].Value)))
            {
                continue;
            }
            var unit = await ReadAsync(source);
            if (unit == null || !QuotedInclude.Matches(unit).Any(m =>
                m.Groups[1].Value.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                m.Groups[1].Value.Equals(Path.GetFileName(name), StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            result.headers[name] = Convert.ToHexStringLower(SHA256.HashData(Encoding.Latin1.GetBytes(text)));

            bool SafeReference(string value) => Regex.IsMatch(value, @"\A[A-Za-z0-9_./-]+\z") && !value.Contains("..")
                && !File.Exists(PathBoundary.Resolve(root, folder + value));
        }
        if (result.headers.Count == 0)
        {
            return [];
        }

        // #include "..." 先查源文件所在目录，优先于所有 -I。只镜像会直接命中旧头的单元。
        foreach (var source in app)
        {
            var relative = source[prefix.Length..];
            var folder = relative[..(relative.LastIndexOf('/') + 1)];
            if (!result.headers.Keys.Any(h => h.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var unit = await ReadAsync(source);
            if (unit != null && QuotedInclude.Matches(unit).Any(m => result.headers.ContainsKey(folder + m.Groups[1].Value)))

            {
                result.localSources.Add(relative);
            }
        }
        return [result];

        async Task<string?> ReadAsync(string relative)
        {
            const int limit = 128 * 1024;
            var path = PathBoundary.Resolve(root, relative);
            if (new FileInfo(path) is not { Exists: true, Length: <= limit })
            {
                return null;
            }
            var bytes = await BoundedFile.ReadAllBytesAsync(path, limit, "MDK_PACKED", token);
            if (bytes.AsSpan().Contains((byte)0) || bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble))
            {
                return null;
            }
            // 按字节定位和校验，不把 GBK 注释转码为 UTF-8。
            return Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n");
        }
    }

    private static bool Matches(string text)
    {
        if (text.IndexOf("__packed", StringComparison.Ordinal) != text.LastIndexOf("__packed", StringComparison.Ordinal) ||
            text.Contains("\\\n"))
        {
            return false;
        }
        var clean = Regex.Replace(text, @"/\*.*?\*/|//[^\n]*", " ", RegexOptions.Singleline | RegexOptions.NonBacktracking);
        // 仅接受不含条件分支的匿名结构体，保留头文件内原有 __packed 定义的实际语义。
        return Regex.IsMatch(clean, @"(?m)^[ \t]*typedef __packed struct\s*\{[^{}#]+\}\s*[A-Za-z_]\w*\s*;",
            RegexOptions.NonBacktracking);
    }

    internal string Render(ref string inputs, ref string includes)
    {
        var original = "\"${SX_ROOT}/" + directory + "\"";
        includes = includes.Replace(original, "\"" + Destination + "\"\n    " + original, StringComparison.Ordinal);
        var script = new StringBuilder();
        foreach (var (name, hash) in headers)
        {
            Copy(name, hash);
        }
        foreach (var name in localSources)
        {
            var unit = "\"${SX_ROOT}/" + (directory == "." ? "" : directory + "/") + name + "\"";
            if (!inputs.Contains(unit, StringComparison.Ordinal))
            {
                continue;
            }
            inputs = inputs.Replace(unit, "\"" + Destination + "/" + name + "\"", StringComparison.Ordinal);
            Copy(name, null);
        }
        return script.ToString();

        void Copy(string name, string? hash)
        {
            script.AppendLine("set(SX_PACK_SRC \"${SX_ROOT}/" + directory + "/" + name + "\")")
                .AppendLine("set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS \"${SX_PACK_SRC}\")")
                .AppendLine("file(READ \"${SX_PACK_SRC}\" SX_TEXT)")
                .AppendLine("string(REPLACE \"\\r\\n\" \"\\n\" SX_TEXT \"${SX_TEXT}\")")
                .AppendLine("set(SX_COPY \"" + Destination + "/" + name + "\")");
            if (hash != null)

            {
                script.AppendLine("string(SHA256 SX_SHA \"${SX_TEXT}\")")
                                    .AppendLine("if(NOT SX_SHA STREQUAL \"" + hash + "\")")
                                    .AppendLine("  message(FATAL_ERROR \"头文件已改变，请核对 CMakeLists.txt 中对应的 __packed 适配规则和结构体布局。\n${SX_PACK_SRC}\")")
                                    .AppendLine("endif()")
                                    .AppendLine("string(REPLACE \"typedef __packed struct\" \"typedef struct __packed\" SX_TEXT \"${SX_TEXT}\")");
            }
            else

            {
                script.AppendLine("get_filename_component(SX_PACK_DIR \"${SX_PACK_SRC}\" DIRECTORY)")
                                    .AppendLine("set_source_files_properties(\"${SX_COPY}\" PROPERTIES INCLUDE_DIRECTORIES \"${SX_PACK_DIR}\")");
            }
            script.AppendLine("set(SX_TEXT \"#line 1 \\\"${SX_PACK_SRC}\\\"\\n${SX_TEXT}\")")
                .AppendLine("unset(SX_OLD)")
                .AppendLine("if(EXISTS \"${SX_COPY}\")\n  file(READ \"${SX_COPY}\" SX_OLD)\nendif()")
                .AppendLine("if(NOT SX_TEXT STREQUAL SX_OLD)\n  file(WRITE \"${SX_COPY}\" \"${SX_TEXT}\")\nendif()");
        }
    }
}
