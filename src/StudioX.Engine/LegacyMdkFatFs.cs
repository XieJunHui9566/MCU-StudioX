namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>ARMCC 的 uint32_t 与 FatFs 的 UINT 常为同一类型，GCC 的 uint32_t 则可能是 unsigned long。</summary>
internal sealed record LegacyMdkFatFs(string Implementation, string[] Headers)
{
    internal static async Task<LegacyMdkFatFs?> FindAsync(string root, LegacyMdkInputs input, CancellationToken token)
    {
        if (input.Sources.Where(s => Path.GetFileName(s).Equals("ff.c", StringComparison.OrdinalIgnoreCase))
            .ToArray() is not [var implementation])
        {
            return null;
        }
        var header = Path.ChangeExtension(implementation, ".h");
        var path = PathBoundary.Resolve(root, header);
        if (new FileInfo(path) is not { Exists: true, Length: <= 128 * 1024 })
        {
            return null;
        }
        var bytes = await BoundedFile.ReadAllBytesAsync(path, 128 * 1024, "MDK_FATFS", token);
        var text = Encoding.Latin1.GetString(bytes);
        if (!Regex.IsMatch(text, @"(?m)^#define\s+FF_DEFINED\s+(86606|86631)\b") ||
            !Regex.IsMatch(text, @"(?m)^typedef\s+unsigned\s+int\s+UINT;") ||
            !text.Contains("FRESULT f_read (FIL* fp, void* buff, UINT btr, UINT* br);") ||
            !text.Contains("FRESULT f_write (FIL* fp, const void* buff, UINT btw, UINT* bw);"))
        {
            return null;
        }

        // 兼容 ff.h 和 FATFS/source/ff.h。只拦截原搜索顺序会命中同一份头文件的路径。
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in input.IncludeDirectories)
        {
            var prefix = dir == "." ? "" : dir + "/";
            if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var name = header[prefix.Length..];
            if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_./-]+\z") || name.Contains(".."))
            {
                continue;
            }
            var match = input.IncludeDirectories.Select(p => p == "." ? name : p + "/" + name)
                .FirstOrDefault(p => File.Exists(PathBoundary.Resolve(root, p)));
            if (header.Equals(match, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }
        return names.Count == 0 ? null : new(implementation, [.. names]);
    }

    internal string Render(ref string includes)
    {
        const string dir = "${CMAKE_CURRENT_BINARY_DIR}/mdk-fatfs";
        includes = "\"" + dir + "\"\n    " + includes;
        // 部分发行版 ff.c 自身也经由 FATFS/source/ff.h 包含声明，不能宏展开函数定义。
        var result = new StringBuilder().AppendLine("set_property(SOURCE \"${SX_ROOT}/" + Implementation +
            "\" APPEND PROPERTY COMPILE_DEFINITIONS SX_MDK_FATFS_IMPL=1)");
        foreach (var header in Headers)

        {
            result.AppendLine("file(CONFIGURE OUTPUT \"" + dir + "/" + header + "\" CONTENT [=[")
                            .AppendLine("#include_next <" + header + ">").AppendLine(Bridge)
                            .AppendLine("]=] @ONLY NEWLINE_STYLE UNIX)");
        }
        return result.ToString();
    }

    // 保留原 ABI。只适配类型不同的输出指针，不能将 unsigned long* 强转为 unsigned int* 后写入。
    private const string Bridge = """
        #if !defined(__cplusplus) && !defined(SX_MDK_FATFS_IMPL) && !defined(SX_MDK_FATFS_COUNT)
        #define SX_MDK_FATFS_COUNT
        #include <stdint.h>
        _Static_assert(sizeof(UINT) == sizeof(uint32_t), "FatFs requires 32-bit UINT");
        static inline FRESULT sx_mdk_read_count(FIL *file, void *data, UINT size, uint32_t *count)
        {
            UINT transferred = 0;
            FRESULT result = f_read(file, data, size, &transferred);
            *count = transferred;
            return result;
        }
        #define f_read(f,p,n,c) _Generic((c), uint32_t*: sx_mdk_read_count, default: f_read)((f),(p),(n),(c))
        #if !FF_FS_READONLY
        static inline FRESULT sx_mdk_write_count(FIL *file, const void *data, UINT size, uint32_t *count)
        {
            UINT transferred = 0;
            FRESULT result = f_write(file, data, size, &transferred);
            *count = transferred;
            return result;
        }
        #define f_write(f,p,n,c) _Generic((c), uint32_t*: sx_mdk_write_count, default: f_write)((f),(p),(n),(c))
        #endif
        #endif
        """;
}
