using System.Text;
using StudioX.Engine;
using StudioX.Engine.Hdl;

internal static class IncrementMapChecks
{
    internal static async Task RunAsync(string toolsets, string directory, string mapFile)
    {
        var root = Path.GetFullPath(directory);
        if (Directory.Exists(root))
        {
            throw new IOException("Use a new validation directory.");
        }
        var native = await new ToolsetCatalog(toolsets).ResolveAsync("agm.logic", "1.0.0", "agm.native");
        Directory.CreateDirectory(root);
        File.Copy(mapFile, Path.Combine(root, "increment.v"));

        var source = new StringBuilder();
        var cases = new List<(string Name, bool Match)>();
        void Add(string name, int width, string expression, bool match, string? input = null)
        {
            var range = $"[{width - 1}:0]";
            source.AppendLine($"module ref_{name}(input {input ?? range} x, output {range} y);")
                .AppendLine($"  assign y = {expression};")
                .AppendLine("endmodule");
            cases.Add((name, match));
        }

        foreach (int width in new[] { 24, 27, 32, 33, 48, 64 })
        {
            Add($"right_{width}", width, "x + 1'b1", true);
            Add($"left_{width}", width, $"{width}'d1 + x", true);
        }
        Add("ascending", 32, "x + 1'b1", true, "[0:31]");
        Add("signed_one", 32, "x + 2'sd1", true, "signed [31:0]");
        Add("signed_negative", 32, "x + 1'sb1", false, "signed [31:0]");
        Add("signed_negative_left", 32, "1'sb1 + x", false, "signed [31:0]");
        Add("unsigned_context", 32, "x + 1'sb1", true);
        Add("narrow", 23, "x + 1'b1", false);
        Add("wide", 65, "1'b1 + x", false);
        Add("widen", 32, "x + 1'b1", false, "[26:0]");
        Add("widen_left", 32, "1'b1 + x", false, "[26:0]");
        Add("nonzero_upper", 64, "x + 64'h100000001", false);
        Add("partial", 32, "x + {x[31:1], 1'b1}", false);
        Add("unknown", 32, "x + 2'bx1", false);
        Add("high_z", 32, "2'bz1 + x", false);
        // 直接实例化，避免 Verilog 前端在进入 techmap 前就把 1 + 1 折叠为常量。
        source.AppendLine("""
            module ref_both(output [31:0] y);
              \$add #(.A_WIDTH(32), .B_WIDTH(32), .Y_WIDTH(32), .A_SIGNED(0), .B_SIGNED(0))
                both(.A(32'd1), .B(32'd1), .Y(y));
            endmodule
            """);
        cases.Add(("both", true));

        var script = new StringBuilder("read_verilog -sv -icells cases.v\n");
        foreach (var (name, _) in cases)
        {
            script.AppendLine($"copy ref_{name} dut_{name}")
                .AppendLine($"select -assert-count 1 dut_{name}/t:$add");
        }
        // 先确认实际替换边界，防止未执行映射时两份原电路也能通过等价检查。
        script.AppendLine("select -set originals dut_*/t:$add")
            .AppendLine("techmap -map increment.v dut_*");
        foreach (var (name, match) in cases)
        {
            script.AppendLine($"select -assert-count {(match ? 0 : 1)} dut_{name}/t:$add @originals %i");
            if (match)

            {
                script.AppendLine($"select -assert-none dut_{name}/t:$add dut_{name}/r:Y_WIDTH>=24 %i");
            }
            // 任一输出位不等都会拉高 trigger，输入保持自由，涵盖所有进位和回绕情形。
            script.AppendLine($"miter -equiv -flatten ref_{name} dut_{name} proof_{name}")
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
            throw new InvalidOperationException($"Increment map validation failed in {root}\n{result.StandardError}\n{result.StandardOutput}");
        }
        var proofs = await File.ReadAllLinesAsync(Path.Combine(root, "proofs.txt"));
        if (proofs.Count(line => line.Contains("SAT proof finished - no model found: SUCCESS!", StringComparison.Ordinal)) != cases.Count)

        {
            throw new InvalidDataException("Missing SAT proof results in " + root);
        }
        Console.WriteLine($"PASS {cases.Count} AG32 increment map selection and bitwise SAT equivalence checks.");
    }
}
