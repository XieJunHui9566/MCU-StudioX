namespace StudioX.Engine;

using System.Text;
using StudioX.Foundation;

/// <summary>按已核对的字节偏移生成 C 编译副本，保留原编码、源位置和局部头文件查找顺序。</summary>
internal sealed record LegacyMdkSourceCopy(string Source, string Hash, LegacyMdkSourceCopy.Edit[] Edits)
{
    internal sealed record Edit(int Start, int Length, string Text);

    internal string Render(ref string inputs, string name)
    {
        var original = "\"${SX_ROOT}/" + Source + "\"";
        if (!inputs.Contains(original, StringComparison.Ordinal))

        {
            throw new StudioXException("MDK_SOURCE", $"无法为 {Source} 组合多个源码转换，请人工核对。");
        }
        inputs = inputs.Replace(original, "\"${CMAKE_CURRENT_BINARY_DIR}/" + name + "\"", StringComparison.Ordinal);
        return CMake(name);
    }

    internal string CMake(string name)
    {
        // 只在已校验的输入上应用切片。原 C 文本始终是数据，不进入 CMake 模板正文。
        var result = new StringBuilder()
            .AppendLine("set(SX_UNIT \"${SX_ROOT}/" + Source + "\")")
            .AppendLine("set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS \"${SX_UNIT}\")")
            .AppendLine("file(READ \"${SX_UNIT}\" SX_RAW)")
            .AppendLine("string(REPLACE \"\\r\\n\" \"\\n\" SX_RAW \"${SX_RAW}\")")
            .AppendLine("string(SHA256 SX_SHA \"${SX_RAW}\")")
            .AppendLine($"if(NOT SX_SHA STREQUAL \"{Hash}\")")
            .AppendLine("  message(FATAL_ERROR \"源码已改变，不能再按原字节位置转换。请核对 CMakeLists.txt 中对应的 GCC 适配规则，或改用已移植的源文件。\n${SX_UNIT}\")")
            .AppendLine("endif()")
            .AppendLine("set(SX_TEXT \"\")");
        var pos = 0;
        foreach (var edit in Edits)
        {
            if (edit.Start < pos || edit.Length < 0 || edit.Text.Contains("]=]", StringComparison.Ordinal))

            {
                throw new StudioXException("MDK_SOURCE", $"无法安全转换 {Source} 中的声明。");
            }
            result.AppendLine($"string(SUBSTRING \"${{SX_RAW}}\" {pos} {edit.Start - pos} SX_PART)")
                .AppendLine("string(APPEND SX_TEXT \"${SX_PART}\" [=[" + edit.Text + "]=])");
            pos = edit.Start + edit.Length;
        }
        return result.AppendLine($"string(SUBSTRING \"${{SX_RAW}}\" {pos} -1 SX_PART)")
            .AppendLine("string(APPEND SX_TEXT \"${SX_PART}\")")
            // 先按原字节下标拼接，再去掉文件头的 UTF-8 BOM，不能把 BOM 移到 #line 后面。
            .AppendLine("string(ASCII 239 187 191 SX_BOM)")
            .AppendLine("string(REGEX REPLACE \"^${SX_BOM}\" \"\" SX_TEXT \"${SX_TEXT}\")")
            .AppendLine("string(PREPEND SX_TEXT \"#line 1 \\\"${SX_UNIT}\\\"\\n\")")
            .AppendLine($"set(SX_COPY \"${{CMAKE_CURRENT_BINARY_DIR}}/{name}\")")
            .AppendLine("get_filename_component(SX_UNIT_DIR \"${SX_UNIT}\" DIRECTORY)")
            .AppendLine("set_source_files_properties(\"${SX_COPY}\" PROPERTIES INCLUDE_DIRECTORIES \"${SX_UNIT_DIR}\")")
            .AppendLine("unset(SX_OLD)")
            .AppendLine("if(EXISTS \"${SX_COPY}\")\n  file(READ \"${SX_COPY}\" SX_OLD)\nendif()")
            .AppendLine("if(NOT SX_TEXT STREQUAL SX_OLD)\n  file(WRITE \"${SX_COPY}\" \"${SX_TEXT}\")\nendif()")
            .ToString();
    }
}
