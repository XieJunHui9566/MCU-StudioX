using System.Text;
using StudioX.Engine;
using StudioX.Engine.Hdl;

internal static class LogicMapChecks
{
    internal static async Task RunAsync(string toolsets, string directory, string resources)
    {
        var root = Path.GetFullPath(directory);
        if (Path.Exists(root))
        {
            throw new IOException("Use a new validation directory.");
        }
        var native = await new ToolsetCatalog(toolsets).ResolveAsync("agm.logic", "1.0.0", "agm.native");
        Directory.CreateDirectory(root);
        foreach (var file in new[] { "Logic.v", "Selector.v" })

        {
            File.Copy(Path.Combine(resources, file), Path.Combine(root, file));
        }

        var source = new StringBuilder();
        var cases = new List<(string Name, string Kind, bool Match)>();
        // 直接指定 RTLIL 单元的宽度，避免前端把不等宽比较提前补齐或把超宽输出截成单比特。
        void Add(string kind, int a, int b = 0, int y = 1, bool signed = false, bool match = true,
            string valueA = "a", string valueB = "b")
        {
            var name = $"{kind}_{a}_{b}_{y}_{(signed ? "s" : "u")}";
            var sign = signed ? 1 : 0;
            var inputB = b == 0 ? "" : $", input [{b - 1}:0] b";
            source.AppendLine($"module ref_{name}(input [{a - 1}:0] a{inputB}, output [{y - 1}:0] y);");
            if (kind == "shiftx")

            {
                source.AppendLine("  assign y = a[b];");
            }
            else if (kind == "bmux")

            {
                source.AppendLine($"  \\$bmux #(.WIDTH({y}), .S_WIDTH({b})) op(.A(a), .S(b), .Y(y));");
            }
            else
            {
                // 算术右移对数据作符号扩展，移位量仍是无符号数。
                var signB = kind is "shl" or "shr" or "sshl" or "sshr" ? 0 : sign;
                var parameters = b == 0 ? "" : $", .B_WIDTH({b}), .B_SIGNED({signB})";
                var ports = b == 0 ? "" : $", .B({valueB})";
                source.AppendLine($"  \\${kind} #(.A_WIDTH({a}), .A_SIGNED({sign}), .Y_WIDTH({y}){parameters}) op(.A({valueA}){ports}, .Y(y));");
            }
            source.AppendLine("endmodule");
            cases.Add((name, kind, match));
        }

        Add("lt", 16, 16);
        Add("lt", 64, 1, signed: true);
        Add("le", 32, 11);
        Add("le", 17, 32, signed: true);
        Add("gt", 27, 27, signed: true);
        Add("gt", 24, 24, 3);
        Add("ge", 31, 9, signed: true);
        Add("ge", 64, 64);
        Add("eq", 33, 33);
        Add("eq", 1, 23, signed: true);
        Add("ne", 64, 64);
        // 单边常量允许每个 LUT 同时比较四位，也要检查尾部补位和有符号常量。
        Add("eq", 27, 5, signed: true, valueB: "5'b10010");
        Add("ne", 9, 31, valueA: "9'h11a");
        Add("ne", 15, 15, match: false);
        Add("gt", 65, 65, match: false);
        Add("ge", 23, 4, match: false, valueB: "4'b01x1");
        Add("lt", 2, 32, match: false, valueA: "2'bz1");
        Add("reduce_and", 16);
        Add("reduce_and", 21);
        Add("reduce_or", 29);
        Add("reduce_bool", 31, y: 4);
        Add("reduce_xor", 64);
        Add("reduce_xnor", 127);
        Add("reduce_and", 128);
        Add("reduce_or", 129, match: false);
        Add("shiftx", 8, 3);
        Add("shiftx", 64, 6);
        Add("shiftx", 4, 2, match: false);
        Add("shiftx", 15, 4, match: false);
        Add("bmux", 8, 3);
        Add("bmux", 128, 5, 4);
        Add("bmux", 1024, 6, 16);
        Add("bmux", 8, 2, 2, match: false);
        // 移位量的所有编码均参与验证，包含等于或大于数据位宽的移位。
        Add("shl", 13, 6, 13);
        Add("shr", 8, 5, 8);
        Add("sshr", 32, 6, 32, signed: true);
        Add("sshl", 21, 3, 21, signed: true);
        Add("sshr", 16, 4, 16);
        Add("shl", 33, 6, 33, match: false);
        Add("shr", 16, 4, 9, match: false);

        var script = new StringBuilder("read_verilog -sv -icells cases.v\n");
        foreach (var (name, kind, _) in cases)

        {
            script.AppendLine($"copy ref_{name} dut_{name}")
                            .AppendLine($"select -assert-count 1 dut_{name}/t:${kind}");
        }
        // 保存原单元集合，仅检查该单元是否被替换，允许分解后产生同类型的小单元。
        script.AppendLine("select -set originals dut_*/c:*")
            .AppendLine("techmap -autoproc -map Logic.v -map Selector.v dut_*");
        foreach (var (name, kind, match) in cases)
        {
            script.AppendLine($"select -assert-count {(match ? 0 : 1)} dut_{name}/t:${kind} @originals %i");
            if (match && kind == "shiftx")

            {
                script.AppendLine($"select -assert-none dut_{name}/t:$bmux");
            }
            script.AppendLine($"miter -equiv -flatten ref_{name} dut_{name} proof_{name}")
                .AppendLine($"bmuxmap proof_{name}")
                .AppendLine($"check -assert proof_{name}")
                .AppendLine($"tee -a proofs.txt sat -verify -timeout 10 -set-def-inputs -prove trigger 0 -show-ports proof_{name}");
        }
        await File.WriteAllTextAsync(Path.Combine(root, "cases.v"), source.ToString());
        await File.WriteAllTextAsync(Path.Combine(root, "verify.ys"), script.ToString());
        var result = await YosysRunner.RunAsync(new(native.Tool("mapper"),
            ["-Q", "-T", "-q", "-l", "yosys.log", "-s", "verify.ys"], root,
            TimeSpan.FromMinutes(2), ToolsetEnvironment.Create(native), ContainProcessTree: true),
            root, native, null, "proofs.txt", "yosys.log", CancellationToken.None);
        if (!result.Success)

        {
            throw new InvalidOperationException($"Logic map validation failed in {root}\n{result.StandardError}\n{result.StandardOutput}");
        }
        var proofs = File.ReadLines(Path.Combine(root, "proofs.txt"));
        if (proofs.Count(line => line.Contains("SAT proof finished - no model found: SUCCESS!", StringComparison.Ordinal)) != cases.Count)

        {
            throw new InvalidDataException("Missing logic SAT results in " + root);
        }
        Console.WriteLine($"PASS {cases.Count} AG32 logic mapping selection and bitwise SAT equivalence checks.");
    }
}
