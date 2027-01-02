namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>迁移 Cortex-M 的 Thumb-2 上下文切换代码。仅处理独立代码区，不透传汇编伪指令、宏或文件引用。</summary>
internal static class LegacyMdkAssembly
{
    private const string Name = @"[a-zA-Z_][a-zA-Z_0-9]{0,126}";
    private const string Register = @"(?:R(?:1[0-4]|[0-9])|LR)";
    private const string Number = @"(?:0[xX][a-fA-F0-9]{1,8}|0|[1-9][0-9]{0,8})";

    internal static async Task<string> ConvertAsync(string root, string relative, string[] cpuFlags, CancellationToken token)
    {
        var line = 0;
        if (!cpuFlags.Contains("-mthumb") ||
            !cpuFlags.Any(f => f is "-mcpu=cortex-m3" or "-mcpu=cortex-m4" or "-mcpu=cortex-m7"))

        {
            throw Invalid("仅支持 Cortex-M3/M4/M7 的 Thumb-2 代码");
        }
        var fpu = cpuFlags.Contains("-mfloat-abi=hard") &&
            cpuFlags.Any(f => f is "-mfpu=fpv4-sp-d16" or "-mfpu=fpv5-sp-d16");
        var bytes = await BoundedFile.ReadAllBytesAsync(PathBoundary.Resolve(root, relative), 256 * 1024, "MDK_ASM", token);
        using var source = new StringReader(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'));
        var result = new StringBuilder(".syntax unified\n.thumb\n.text\n.p2align 2\n");
        var globals = new HashSet<string>(StringComparer.Ordinal);
        var imports = new HashSet<string>(StringComparer.Ordinal);
        var constants = new HashSet<string>(StringComparer.Ordinal);
        var labels = new HashSet<string>(StringComparer.Ordinal);
        var branches = new HashSet<string>(StringComparer.Ordinal);
        string[] header = ["AREA |.text|, CODE, READONLY, ALIGN=2", "THUMB", "REQUIRE8", "PRESERVE8"];
        var stage = 0;
        var conditional = false;
        var ended = false;
        var instructions = 0;
        while (source.ReadLine() is { } raw)
        {
            line++;
            token.ThrowIfCancellationRequested();
            // 旧工程注释常为 GBK。只解读分号前的 ASCII 指令，生成结果不包含注释或工程路径。
            var statement = raw.Split(';', 2)[0].TrimEnd(' ', '\t');
            if (statement.Length == 0)
            {
                continue;
            }
            if (ended || statement.Length > 512 || statement.Any(c => c != '\t' && (c < ' ' || c > '~')))

            {
                throw Invalid("指令格式异常或 END 后仍有代码");
            }
            var text = string.Join(' ', statement.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
            if (text == "IF {FPU} != \"SoftVFP\"")
            {
                // 旧 ARMCC 移植头还用 __TARGET_FPU_SOFTVFP 决定 C 栈帧布局，软浮点下不能只跳过汇编分支。
                if (conditional || !fpu)
                {
                    throw Invalid("浮点上下文条件需要明确的硬浮点目标和配套 C 端栈帧");
                }
                conditional = true;
                continue;
            }
            if (text == "ENDIF" && conditional)
            {
                conditional = false;
                continue;
            }
            if (stage < header.Length)
            {
                if (text == header[stage])
                {
                    if (++stage == header.Length)
                    {
                        result.Append(".eabi_attribute 24, 1\n.eabi_attribute 25, 1\n");
                    }
                    continue;
                }
                var fields = text.Split(' ');
                if (stage != 0)
                {
                    throw Invalid("需要标准 THUMB、REQUIRE8 和 PRESERVE8 声明");
                }
                if (fields is ["EXPORT", var export] && Is(export, Name) && globals.Add(export))
                {
                    continue;
                }
                if (fields is ["EXTERN" or "IMPORT", var import] && Is(import, Name) && imports.Add(import))
                {
                    continue;
                }
                if (fields is [var key, "EQU", var value] && Is(key, Name) && Is(value, Number) && constants.Add(key))
                {
                    result.AppendLine($".equ {key}, {value}");
                    continue;
                }
                throw Invalid("仅支持单个只读 .text 代码区、显式符号和整数常量");
            }
            if (text == "END")
            {
                ended = true;
                continue;
            }
            if (text == "ALIGN")
            {
                result.AppendLine(".p2align 2");
                continue;
            }
            if (statement[0] is not (' ' or '\t'))
            {
                if (!Is(text, Name) || !labels.Add(text))
                {
                    throw Invalid("代码标签无效或重复");
                }
                if (globals.Contains(text))
                {
                    result.AppendLine($".global {text}\n.type {text}, %function\n.thumb_func");
                }
                result.AppendLine(text + ":");
                continue;
            }
            if (labels.Count == 0 || ++instructions > 4096)
            {
                throw Invalid("代码入口缺失或代码区过大");
            }
            var split = text.Split(' ', 2);
            var op = split[0];
            var args = split.Length == 2 ? split[1].Replace(", ", ",") : "";
            var pair = args.Split(',', 2);
            var target = pair.Length == 2 ? pair[1] : "";
            if (op == "MOV32" && Is(pair[0], Register) && imports.Contains(target))
            {
                // 用成对重定位装入符号地址。不要改成间接读内存，也不改变 APSR。
                result.AppendLine($"    movw {pair[0]}, #:lower16:{target}\n    movt {pair[0]}, #:upper16:{target}");
                continue;
            }
            var valid = op switch
            {
                "MOV32" => Is(args, Register + ",#0"),
                "MOV" or "CLZ" or "RBIT" => Is(args, Register + "," + Register),
                "MOVS" => Is(args, Register + ",#" + Number),
                "ORR" => Is(args, Register + "," + Register + ",#" + Number),
                "CPSID" or "CPSIE" => args == "I",
                "DSB" or "ISB" or "WFI" or "WFE" => args.Length == 0,
                "PUSH" or "POP" => Is(args, @"\{" + Register + @"\}"),
                "MRS" => Is(args, Register + ",(?:BASEPRI|CONTROL|PSP|MSP)"),
                "MSR" => Is(args, "(?:BASEPRI|CONTROL|PSP|MSP)," + Register),
                "BX" => Is(args, Register),
                "BL" => imports.Contains(args),
                "CBZ" => Is(pair[0], Register) && Is(target, Name),
                "LDR" when target.StartsWith('=') => Is(pair[0], Register) &&
                    (imports.Contains(target[1..]) || constants.Contains(target[1..])),
                "LDR" or "STR" or "LDRB" or "STRB" => Is(args, Register + @",\[" + Register + @"\]"),
                "VSTMDB" or "VLDMIA" => fpu && Is(args, Register + @"!,\{S16-S31\}"),
                "STMFD" or "LDMFD" => IsRegisterTransfer(pair[0], target),
                _ => false
            };
            if (!valid)
            {
                throw Invalid("未支持的指令、操作数或未声明的符号");
            }
            if (op == "CBZ")
            {
                branches.Add(target);
            }
            // 保留原寄存器列表及异常返回值，明确指定满递减栈对应的寻址方向。
            op = op switch
            {
                "MOV32" => "MOVW",
                "STMFD" => "STMDB",
                "LDMFD" => "LDMIA",
                _ => op
            };
            result.AppendLine(args.Length == 0 ? "    " + op : $"    {op} {args}");
        }
        if (!ended || conditional || instructions == 0 || globals.Count == 0 || !globals.IsSubsetOf(labels) ||
            !branches.IsSubsetOf(labels) || labels.Except(globals).Except(branches).Any() ||
            labels.Overlaps(imports) || labels.Overlaps(constants) || imports.Overlaps(constants))

        {
            throw Invalid("入口、局部跳转、符号定义或条件块不完整");
        }
        return result.Append(".section .note.GNU-stack,\"\",%progbits\n").ToString().ReplaceLineEndings("\n");

        StudioXException Invalid(string reason) =>
            new("MDK_ASM", $"无法转换附加汇编 {relative}（行 {line}）。{reason}，请检查或移植为 GCC 代码。");
    }

    // 限定可无歧义直译成 Thumb-2 多寄存器读写的带回写列表。无序、重复和基址寄存器参与传输均拒绝。
    private static bool IsRegisterTransfer(string basis, string list)
    {
        if (!basis.EndsWith('!') || !list.StartsWith('{') || !list.EndsWith('}'))
        {
            return false;
        }
        var address = Index(basis[..^1]);
        if (address < 0)
        {
            return false;
        }
        var previous = -1;
        var count = 0;
        foreach (var group in list[1..^1].Split(','))
        {
            var bounds = group.Split('-', 2);
            var start = Index(bounds[0]);
            var end = Index(bounds[^1]);
            if (start <= previous || end < start || start <= 13 && end >= 13 || start <= address && end >= address)

            {
                return false;
            }
            previous = end;
            count += end - start + 1;
        }
        return count >= 2;

        static int Index(string reg) => reg switch
        {
            "SP" => 13,
            "LR" => 14,
            ['R', >= '0' and <= '9'] => reg[1] - '0',
            ['R', '1', >= '0' and <= '4'] => reg[2] - '0' + 10,
            _ => -1
        };
    }

    private static bool Is(string value, string pattern) => Regex.IsMatch(value, @"\A" + pattern + @"\z");
}
