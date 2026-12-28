namespace StudioX.Engine;

using System.Numerics;
using System.Text;

/// <summary>编码器复用状态字的读写通道，PWM 复用读写字。两者不再实例化第二个总线从端。</summary>
internal static class Ag32MotionIp
{
    internal static void Manifest(StringBuilder text, Ag32SoftIp ip)
    {
        if (ip.Kind == Ag32SoftIpKind.Encoder)
        {
            text.AppendLine($"  x4 · {ip.Channels} ch · {ip.Parameter} samples @ SYSCLK/{ip.Divider} · 16-bit modulo");
            for (var i = 0; i < ip.Channels; i++)
            {
                var pair = ip.Source == "MCU" ? ip.Pin($"ab{i}") + "[1:0]" : ip.Pin($"a{i}") + ", " + ip.Pin($"b{i}");
                text.AppendLine($"  {ip.Source} A/B ← {pair} · {ip.Name}.step{i}, reverse{i}, error{i}");
            }
            text.AppendLine("  STATUS [15:0] position, [19:16] select, [20] valid, [21] error, [22] reverse");
            text.AppendLine("  W1C port [3:0] select one channel, [7:4] clear corresponding error");
        }
        else
        {
            text.AppendLine($"  RW{ip.Word} [15:0] duty, [16] enable, [31:17] read zero · {(ip.Center ? "center" : "edge")} · dead {ip.DeadTicks} SYSCLK");
            text.AppendLine($"  brake ← {ip.Source} · {ip.Name}.high, low, cycle, fault → STATUS[{ip.PwmFaultBit}]");
            if (ip.Target == "pads")
            {
                text.AppendLine($"  PAD → {ip.Pin("high")}, {ip.Pin("low")}");
            }
        }
    }

    private static int Width(int count) => Math.Max(1, BitOperations.Log2((uint)(count - 1)) + 1);

    internal static Dictionary<string, string> Timebases(Ag32SoftIp[] ips)
    {
        var timers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in ips.Where(p => p.Kind == Ag32SoftIpKind.Pwm).GroupBy(p => (p.Parameter, p.Center)))
        {
            if (group.Count() < 2)
            {
                continue;
            }
            var name = $"sx_ip_timebase_{group.Min(p => p.Word)}";
            foreach (var channel in group)
            {
                timers.Add(channel.Name, name);
            }
        }
        return timers;
    }

    internal static void DeclareTimers(StringBuilder body, Ag32SoftIp[] ips, Dictionary<string, string> timers, string clock)
    {
        foreach (var name in timers.Values.Distinct())
        {
            var ip = ips.First(p => timers.GetValueOrDefault(p.Name) == name);
            body.AppendLine($"    wire [15:0] {name}_ramp;");
            body.AppendLine($"    wire {name}_boundary, {name}_mark;");
            body.AppendLine($"    sx_ip_pwm_timebase #(.SPAN({ip.Parameter}), .CENTER({(ip.Center ? 1 : 0)}), .WIDTH({Width(ip.Parameter)})) {name} (");
            body.AppendLine($"        {clock}, .ramp({name}_ramp), .boundary({name}_boundary), .mark({name}_mark));");
        }
    }

    internal static void Instantiate(StringBuilder body, Ag32SoftIp ip, Ag32SoftIp bank, string clock, string brake, string? timer)
    {
        var w = ip.Wire;
        if (ip.Kind == Ag32SoftIpKind.Encoder)
        {
            var order = Enumerable.Range(0, ip.Channels).Reverse();
            var pairs = order.Select(i => ip.Source == "MCU" ? ip.Pin($"ab{i}") : ip.Pin($"a{i}") + ", " + ip.Pin($"b{i}"));
            string Bus(string pin) => "{" + string.Join(", ", order.Select(i => $"{w}_{pin}{i}")) + "}";
            body.AppendLine($"    sx_ip_encoder #(.CHANNELS({ip.Channels}), .SAMPLES({ip.Parameter}), .WIDTH({Width(ip.Parameter)}), .DIV_BITS({BitOperations.Log2((uint)ip.Divider)})) sx_ip_u_{ip.Name} (");
            body.AppendLine($"        {clock}, .ab({{{string.Join(", ", pairs)}}}), .command({bank.Wire}_clear[7:0]),");
            body.AppendLine($"        .step({Bus("step")}), .error({Bus("error")}), .reverse({Bus("reverse")}), .status({w}_status));");
            return;
        }
        var offset = ip.Word * 32;
        var shared = timer == null ? "" : ", .SHARED(1)";
        body.AppendLine($"    sx_ip_pwm #(.SPAN({ip.Parameter}), .CENTER({(ip.Center ? 1 : 0)}), .DEAD({ip.DeadTicks}), .WIDTH({Width(ip.Parameter)}), .TIMER_BITS({Width(Math.Max(2, ip.DeadTicks))}){shared}) sx_ip_u_{ip.Name} (");
        if (timer != null)

        {
            body.AppendLine($"        .base_ramp({timer}_ramp), .base_boundary({timer}_boundary), .base_mark({timer}_mark),");
        }
        body.AppendLine($"        {clock}, .enable({bank.Wire}_words[{offset + 16}]), .brake({brake}),");
        body.AppendLine($"        .duty({bank.Wire}_words[{offset + 15}:{offset}]), .high({w}_high), .low({w}_low),");
        body.AppendLine($"        .cycle({w}_cycle), .fault({w}_fault));");
        if (ip.Target == "pads")
        {
            body.AppendLine($"    assign {ip.Pin("high")} = {w}_high;");
            body.AppendLine($"    assign {ip.Pin("low")} = {w}_low;");
        }
    }

    internal static void Driver(StringBuilder code, Ag32SoftIp ip, Ag32SoftIp bank)
    {
        var n = "SX_" + ip.Name;
        code.AppendLine(Ag32BuiltInIp.Driver(ip, bank));
        if (ip.Kind != Ag32SoftIpKind.Encoder || ip.Source != "MCU")
        {
            return;
        }
        code.AppendLine($"/* Bit 1 = A, bit 0 = B. Hold each state for at least SAMPLES sampling intervals. */");
        code.AppendLine($"static inline int {n}_Drive(uint32_t channel, uint8_t ab)");
        code.AppendLine("{\n    if (ab > 3u) return 0;\n    switch (channel) {");
        for (var i = 0; i < ip.Channels; i++)

        {
            code.AppendLine($"    case {i}u: FPGA_{ip.Pin($"ab{i}")}_Write(ab); return 1;");
        }
        code.AppendLine("    default: return 0;\n    }\n}");
    }
}
