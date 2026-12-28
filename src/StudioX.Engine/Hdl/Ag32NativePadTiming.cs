namespace StudioX.Engine.Hdl;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>仅对已分配封装脚到相邻寄存器的直接数据路径给出片内传播预算。外部时序由工程 SDC 声明。</summary>
internal static class Ag32NativePadTiming
{
    internal static void Append(StringBuilder sdc, string vqm, string? vex, string sys, ulong sysHz, string bus, ulong busHz,
        HashSet<string>? managed = null, HashSet<string>? openDrain = null)
    {
        var pins = Regex.Matches(vex ?? "", @"(?m)^[ \t]*([A-Za-z_]\w*)[ \t]+PIN_\d+[ \t]*\r?$")
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        if (pins.Count == 0 && managed?.Count is not > 0 && openDrain?.Count is not > 0)
        {
            return;
        }
        var dqDrivers = new Dictionary<string, string>(StringComparer.Ordinal);
        var dqInputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var systemInputs = new HashSet<string>(StringComparer.Ordinal);

        var pads = new List<(string Name, string Net, bool Input)>();
        var inputs = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var outputs = new Dictionary<string, (ulong Hz, bool SystemClock)>(StringComparer.Ordinal);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        // VQM 在转义标识符和向量下标间保留空格。只穿过单根连线或极性变换。
        const string netId = @"\\?[A-Za-z_][A-Za-z0-9_|.$\[\]]*(?:[ \t]+\[\d+\])?";
        static string Net(string s) => Regex.Replace(s, @"\s+", "");
        foreach (Match a in Regex.Matches(vqm, $@"(?m)^\s*assign\s+({netId})\s*=\s*[~!]?\s*({netId})\s*;"))

        {
            aliases[Net(a.Groups[1].Value)] = Net(a.Groups[2].Value);
        }
        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(vqm, @"(?m)^[ \t]*(cycloneive_io_ibuf|cycloneive_io_obuf|dffeas)\s+\S+\s+\(([^;]*)\);"))
        {
            var ports = Regex.Matches(m.Groups[2].Value, @"\.(\w+)\(([^()]*)\)")
                .ToDictionary(p => p.Groups[1].Value, p => Net(p.Groups[2].Value), StringComparer.Ordinal);
            string Port(string name) => ports.GetValueOrDefault(name, "");
            if (m.Groups[1].Value == "dffeas")
            {
                var clk = Port("clk");
                var hz = clk.Length == 0 ? 0 : clk == sys ? sysHz : clk == bus ? busHz : 0;
                if (hz == 0)
                {
                    continue;
                }
                if (clk == sys && openDrain?.Count > 0)
                {
                    systemInputs.Add(Port("d"));
                }
                if (Port("d") is { Length: > 0 } d)
                {
                    inputs[d] = Math.Max(hz, inputs.GetValueOrDefault(d));
                }
                if (Port("q") is { Length: > 0 } q)
                {
                    outputs[q] = (hz, clk == sys);
                }
            }
            else
            {
                var input = m.Groups[1].Value == "cycloneive_io_ibuf";
                var name = Port(input ? "i" : "o");
                var net = Port(input ? "o" : "i");
                if (openDrain?.Contains(name) == true)
                {
                    // 双向 DQ 只能驱动 0，数据输出端是常量，时序端点是三态使能。
                    if (input)
                    {
                        dqInputs.Add(name, net);
                    }
                    else if (net is "1'h0" or "1'b0")
                    {
                        dqDrivers.Add(name, Port("oe"));
                    }
                    continue;
                }
                if ((!input && managed?.Contains(name) == true || pins.Contains(name) && Regex.IsMatch(net, @"\A[A-Za-z_]\w*\z")) &&
                    (input || Port("oe") is "1'h1" or "1'b1"))

                {
                    pads.Add((name, net, input));
                }
            }
        }
        foreach (var name in openDrain ?? [])
        {
            if (!dqDrivers.TryGetValue(name, out var enable) || !outputs.TryGetValue(enable, out var driver) ||
                !driver.SystemClock || !dqInputs.TryGetValue(name, out var sample) || !systemInputs.Contains(sample))

            {
                throw new StudioXException("AG32_LOGIC_OUTPUT", $"无法确认 {name} 的开漏输出使能和回读寄存器，已阻止生成位流。请检查 pins.vqm。");
            }
            if (vex == null)
            {
                continue;
            }
            sdc.AppendLine("# Internal pad-register propagation only. Bidirectional DQ input and registered output enable.");
            sdc.AppendLine(FormattableString.Invariant($"set_max_delay -from [get_ports {{{name}}}] {1_000_000_000m/sysHz:0.#########}"));
            sdc.AppendLine(FormattableString.Invariant($"set_max_delay -to [get_ports {{{name}}}] {2_000_000_000m/sysHz:0.#########}"));
        }
        foreach (var name in managed ?? [])
        {
            var pad = pads.SingleOrDefault(p => p.Name == name && !p.Input);
            var net = pad.Net ?? "";
            var visited = new HashSet<string>();
            while (aliases.TryGetValue(net, out var next) && visited.Add(net))
            {
                net = next;
            }
            if (!outputs.TryGetValue(net, out var driver) || !driver.SystemClock)

            {
                throw new StudioXException("AG32_LOGIC_OUTPUT", $"无法确认 {name} 由系统时钟寄存器驱动，已阻止生成位流。请检查 pins.vqm。");
            }
            if (vex == null)
            {
                continue;
            }
            // Supra 的端口路径包含启动时钟插入、触发器、布线和输出缓冲。对这些非反馈端口
            // 限定两拍总延迟；寄存器间的建立和保持检查仍由实际系统时钟决定。
            var ns = (2_000_000_000m / driver.Hz).ToString("0.#########", CultureInfo.InvariantCulture);
            sdc.AppendLine("# Internal pad-register propagation only. Two cycles including source clock insertion and pad.");
            sdc.AppendLine($"set_max_delay -to [get_ports {{{name}}}] {ns}");
        }
        // 输入网只允许一处声明、一个缓冲器输出和一个 D 端。引作时钟、异步控制或复用时不能套用该预算。
        foreach (var pad in pads.Where(p => p.Input))
        {
            uses[pad.Net] = 0;
        }
        if (uses.Count > 0)

        {
            foreach (Match id in Regex.Matches(vqm, @"[A-Za-z_]\w*"))

            {
                if (uses.TryGetValue(id.Value, out var count))
                {
                    uses[id.Value] = count + 1;
                }
            }
        }
        foreach (var (name, net, input) in pads)
        {
            if (!input && managed?.Contains(name) == true)
            {
                continue;
            }
            if (input && uses[net] != 3)
            {
                continue;
            }
            var hz = input ? inputs.GetValueOrDefault(net) : outputs.GetValueOrDefault(net).Hz;
            if (hz == 0)
            {
                continue;
            }
            var period = (1_000_000_000m / hz).ToString("0.#########", CultureInfo.InvariantCulture);
            sdc.AppendLine("# Internal pad-register propagation only. External setup/hold not modeled.");
            sdc.AppendLine($"set_max_delay {(input ? "-from" : "-to")} [get_ports {{{name}}}] {period}");
        }
    }
}
