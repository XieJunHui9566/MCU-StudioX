using System.Text;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Engine.Hdl;

internal static class CounterMapChecks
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
        var resources = Path.GetDirectoryName(Path.GetFullPath(mapFile))!;
        foreach (var file in new[] { "Counter.tcl", "Counter.v", "CounterNormalize.v" })

        {
            File.Copy(Path.Combine(resources, file), Path.Combine(root, file));
        }

        var source = new StringBuilder();
        var cases = new List<(string Name, bool Match, int? Enable, bool Rising, bool HighReset)>();
        void Add(string name, string limit = "32'd101", bool match = true, bool ascending = false,
            string init = "", string attribute = "", string reset = "0", int? enable = null,
            string edge = "posedge", bool activeHigh = false, string step = "1'b1", int width = 32,
            bool keepReset = true, bool leftStep = false, bool leftLimit = false)
        {
            var range = $"[{width - 1}:0]";
            var comparison = leftLimit ? $"{limit} == q" : $"q == {limit}";
            var sum = leftStep ? $"{step} + q" : $"q + {step}";
            var gate = enable switch
            {
                0 => "if (!enable)",
                1 => "if (enable)",
                _ => ""
            };
            source.AppendLine($"""
                module dut_{name}(input clk, {(keepReset ? "(* keep = 1 *)" : "")} input rst, input enable, input {range} limit, output {range} value, output hit);
                    {attribute} reg {(ascending ? $"[0:{width - 1}]" : range)} q;
                    {init}
                    assign value = q;
                    assign hit = {comparison};
                    always @({edge} clk or {(activeHigh ? "posedge" : "negedge")} rst)
                        if ({(activeHigh ? "rst" : "!rst")}) q <= {reset};
                        else {gate} if (hit) q <= 0;
                        else q <= {sum};
                endmodule
                """);
            cases.Add((name, match, enable, edge == "posedge", activeHigh));
        }

        Add("one", "32'd1");
        // 边界的低位全为 1 减 1。终值清零必须同时取消对下一拍的进位预测。
        Add("cancel_first", "32'h000007fe");
        Add("cancel_second", "32'h003ffffe", ascending: true);
        Add("cross_first", "32'h00000800");
        Add("cross_second", "32'h00400000");
        Add("high", "32'h80000001");
        Add("maximum", "32'hffffffff");
        Add("ascending", "32'd100000000", ascending: true);
        Add("descending", "32'd99999999");
        Add("variable", "limit", match: false);
        Add("zero", "0", match: false);
        Add("initial", match: false, init: "initial q = 17;");
        Add("kept", match: false, attribute: "(* keep *)");
        Add("nonzero_reset", match: false, reset: "1");
        Add("high_reset", activeHigh: true);
        Add("falling", edge: "negedge");
        Add("enabled", enable: 1);
        Add("other_step", match: false, step: "2'd3");
        Add("w24", "123", width: 24, step: "1", leftStep: true, leftLimit: true, keepReset: false);
        Add("w27", "10'd511", width: 27, step: "32'd1", activeHigh: true, keepReset: false);
        Add("w33", "33'h100000000", width: 33, ascending: true, leftLimit: true, step: "1", edge: "negedge");
        Add("w39", "39'h1ffffffe", width: 39, enable: 0, activeHigh: true, keepReset: false, edge: "negedge");
        Add("w48", "16'd12345", width: 48, enable: 1, leftStep: true, keepReset: false);
        Add("w64", "64'hffffffffffffffff", width: 64, step: "1", leftStep: true, leftLimit: true);
        Add("narrow", "23'd101", width: 23, match: false);
        Add("wide", "65'd101", width: 65, match: false);

        var script = new StringBuilder("""
            yosys -import
            yosys read_verilog -sv cases.v
            yosys proc
            yosys opt -nodffe -nosdff
            yosys fsm
            yosys opt
            yosys wreduce
            yosys peepopt
            yosys opt_clean
            yosys design -save reference
            source Counter.tcl
            yosys select -clear
            yosys opt_dff
            yosys opt_clean
            yosys write_json netlist.json
            """).AppendLine();
        foreach (var (name, match, enable, _, _) in cases)
        {
            script.AppendLine($"yosys select {(match ? "-assert-min 3" : "-assert-count 1")} {{dut_{name}/t:$adff}} {{dut_{name}/t:$adffe}} %u")
                .AppendLine($"yosys design -copy-from reference -as ref_{name} dut_{name}")
                .AppendLine($"yosys miter -equiv -flatten ref_{name} dut_{name} proof_{name}")
                .AppendLine($"yosys async2sync proof_{name}")
                .AppendLine($"yosys opt_clean proof_{name}")
                .AppendLine($"yosys check -assert proof_{name}");
            // 归纳按有效计数边沿证明。停顿时所有寄存器必须由同一个使能冻结，另对自由使能做多拍检查。
            var gate = enable.HasValue ? $"-set in_enable {enable.Value}" : "";
            if (enable.HasValue)

            {
                script.AppendLine($"yosys sat -verify -timeout 10 -seq 6 -set-init-zero -prove trigger 0 proof_{name}");
            }
            script.AppendLine($"yosys sat -verify -timeout 10 -tempinduct -seq 2 -maxsteps 4 -set-init-zero {gate} -prove trigger 0 -show-ports proof_{name}");
        }
        await File.WriteAllTextAsync(Path.Combine(root, "cases.v"), source.ToString());
        await File.WriteAllTextAsync(Path.Combine(root, "verify.tcl"), script.ToString());
        var result = await YosysRunner.RunAsync(new(native.Tool("mapper"),
            ["-Q", "-T", "-q", "-l", "yosys.log", "-c", "verify.tcl"], root,
            TimeSpan.FromMinutes(2), ToolsetEnvironment.Create(native), ContainProcessTree: true),
            root, native, null, "netlist.json", "yosys.log", CancellationToken.None);
        if (!result.Success)

        {
            throw new InvalidOperationException($"Counter map validation failed in {root}\n{result.StandardError}\n{result.StandardOutput}");
        }
        var proofs = File.ReadLines(Path.Combine(root, "yosys.log"))
            .Where(line => line.Contains("Induction step proven: SUCCESS!", StringComparison.Ordinal)).ToArray();
        if (proofs.Length != cases.Count)

        {
            throw new InvalidDataException("Missing counter induction results in " + root);
        }
        using var netlist = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "netlist.json")));
        foreach (var (name, match, enable, rising, highReset) in cases)
        {
            if (!match)
            {
                continue;
            }
            var module = netlist.RootElement.GetProperty("modules").GetProperty("dut_" + name);
            foreach (var property in module.GetProperty("cells").EnumerateObject())
            {
                var cell = property.Value;
                var type = cell.GetProperty("type").GetString();
                if (type is not ("$adff" or "$adffe"))
                {
                    continue;
                }
                var ports = cell.GetProperty("connections");
                var parameters = cell.GetProperty("parameters");
                bool Control(string port, string input, bool positive) =>
                    ports.GetProperty(port)[0].GetInt32() == module.GetProperty("ports").GetProperty(input).GetProperty("bits")[0].GetInt32() &&
                    Convert.ToInt32(parameters.GetProperty(port + "_POLARITY").GetString(), 2) == (positive ? 1 : 0);
                if (!Control("CLK", "clk", rising) || !Control("ARST", "rst", highReset) ||
                    (type == "$adffe") != enable.HasValue || (enable.HasValue && !Control("EN", "enable", enable == 1)))

                {
                    throw new InvalidDataException("Counter clock, reset or enable changed in " + name);
                }
            }
        }
        await File.WriteAllLinesAsync(Path.Combine(root, "proofs.txt"), cases.Select((c, i) => c.Name + " · " + proofs[i]));
        Console.WriteLine($"PASS {cases.Count} AG32 counter selection and sequential SAT induction checks.");
    }
}
