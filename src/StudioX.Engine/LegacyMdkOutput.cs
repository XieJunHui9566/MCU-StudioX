namespace StudioX.Engine;

using System.Text;
using StudioX.Foundation;

/// <summary>仅在导入时新增根 CMake。工程清单提交失败时，只撤销本事务写入且未被用户修改的文件。</summary>
internal sealed class LegacyMdkOutput(string path, byte[] published) : IDisposable
{
    internal const string RelativePath = "CMakeLists.txt";
    private bool committed;

    internal static void RequireFree(string root)
    {
        if (Path.Exists(PathBoundary.Resolve(root, RelativePath)))

        {
            throw new StudioXException("MDK_OUTPUT", "工程根目录已有 CMakeLists.txt，未覆盖任何文件。请在独立工程副本中转换，或先另存已有配置。");
        }
    }

    internal static async Task<LegacyMdkOutput> StageAsync(string root, VendorBuildPlan plan, CancellationToken token)
    {
        RequireFree(root);
        var settings = await ProjectBuildSettings.ReadAsync(root, token);
        settings.Validate();
        var output = Encoding.UTF8.GetBytes(VendorCMake.RenderStandalone(plan, settings));
        if (output.Length > 8 * 1024 * 1024)
        {
            throw new StudioXException("MDK_OUTPUT", "生成的 CMake 文件过大。");
        }
        var path = PathBoundary.Resolve(root, RelativePath);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))

            {
                await stream.WriteAsync(output, token);
            }
            token.ThrowIfCancellationRequested();
            RequireFree(root);
            File.Move(temp, path);
            return new(path, output);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    internal void Commit() => committed = true;

    public void Dispose()
    {
        if (!committed && File.Exists(path) && new FileInfo(path).Length == published.Length &&
            File.ReadAllBytes(path).AsSpan().SequenceEqual(published))
        {
            File.Delete(path);
        }
    }

    internal static string RuntimeScript(LegacyMdkRuntime runtime)
    {
        var result = new StringBuilder();
        result.AppendLine("# Generated from the selected MDK startup and target memory windows.")
            .AppendLine("file(CONFIGURE OUTPUT \"${CMAKE_CURRENT_BINARY_DIR}/mdk-startup.s\" CONTENT [=[")
            .AppendLine(runtime.Startup).AppendLine("]=] @ONLY NEWLINE_STYLE UNIX)")
            .AppendLine("file(CONFIGURE OUTPUT \"${CMAKE_CURRENT_BINARY_DIR}/mdk-memory.ld\" CONTENT [=[")
            .AppendLine(runtime.Linker).AppendLine("]=] @ONLY NEWLINE_STYLE UNIX)");
        var index = 0;
        foreach (var assembly in runtime.AssemblySources.Values)
        {
            if (assembly.Contains("]=]") || assembly.Contains('@') || assembly.Contains('\0'))

            {
                throw new StudioXException("MDK_ASM", "转换后的汇编包含不支持的模板字符。");
            }
            result.AppendLine("file(CONFIGURE OUTPUT \"" + AssemblyPath(index++) + "\" CONTENT [=[")
                .AppendLine(assembly).AppendLine("]=] @ONLY NEWLINE_STYLE UNIX)");
        }
        if (runtime.CmsisSource is { } source)
        {
            // 原文件只作为数据读取，不把 C 源码交给 CMake 解释或展开。
            result.AppendLine("set(SX_CORE \"${SX_ROOT}/" + source + "\")")
                .AppendLine("set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS \"${SX_CORE}\")")
                .AppendLine("file(READ \"${SX_CORE}\" SX_TEXT)");
            foreach (var op in LegacyMdkRuntime.Exclusive)
            {
                var old = LegacyMdkRuntime.ExclusiveStore(op);
                result.AppendLine("string(REPLACE [=[" + old + "]=] [=[" + old.Replace("=r", "=&r") + "]=] SX_TEXT \"${SX_TEXT}\")");
            }
            result.AppendLine("set(SX_COPY \"${CMAKE_CURRENT_BINARY_DIR}/mdk-core_cm3.c\")")
                .AppendLine("get_filename_component(SX_CORE_DIR \"${SX_CORE}\" DIRECTORY)")
                .AppendLine("set_source_files_properties(\"${SX_COPY}\" PROPERTIES INCLUDE_DIRECTORIES \"${SX_CORE_DIR}\")")
                .AppendLine("if(EXISTS \"${SX_COPY}\")\n  file(READ \"${SX_COPY}\" SX_OLD)\nendif()")
                .AppendLine("if(NOT SX_TEXT STREQUAL SX_OLD)\n  file(WRITE \"${SX_COPY}\" \"${SX_TEXT}\")\nendif()");
        }
        return result.ToString();
    }

    internal static string AssemblyPath(int index) => "${CMAKE_CURRENT_BINARY_DIR}/mdk-asm-" + index + ".s";
}
