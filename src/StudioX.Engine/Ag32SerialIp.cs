namespace StudioX.Engine;

using System.Numerics;
using System.Text;
using static Ag32SoftIpKind;

/// <summary>串行端口的命令、应答共用一个字。提交由总线写脉冲触发，相同数据可连续发送。</summary>
internal static class Ag32SerialIp
{
    internal static string Input(Ag32SoftIp ip) => ip.Kind == Spi ? "miso" : "rx";
    internal static string[] Pads(Ag32SoftIp ip) => ip.Kind == Spi ? ["mosi", "sck", "cs"] : ["tx", "de"];

    internal static void Validate(Ag32SoftIp ip)
    {
        if (ip.Source == "MCU" || ip.Target is not ("pads" or "local") || ip.Mode is < 0 or > 3 ||
            ip.LeadTicks is < 1 or > 4095 || ip.TailTicks is < 3 or > 4095)

        {
            throw Ag32SoftIpDesign.Error($"{ip.Name} 需要有效的输入和模式，前置 1–4095 拍，保持 3–4095 拍。");
        }
        if (ip.Kind == Uart485 && ip.Parameter is < 16 or > 65535)

        {
            throw Ag32SoftIpDesign.Error($"{ip.Name} 每位需要 16–65535 拍，请核对实际波特率。");
        }
        if (ip.Kind == Spi && (ip.Parameter is < 1 or > 24 || ip.LeadTicks < 4 ||
            ip.ActiveTicks is < 4 or > 4095 || ip.IdleTicks is < 4 or > 4095))

        {
            throw Ag32SoftIpDesign.Error($"{ip.Name} 每帧 1–24 位，片选前置和两个时钟相位各为 4–4095 拍。");
        }
    }

    internal static void Manifest(StringBuilder text, Ag32SoftIp ip)
    {
        var spi = ip.Kind == Spi;
        var input = Input(ip);
        var detail = spi
            ? $"SPI mode {ip.Mode} · {ip.Parameter} bits · {(ip.LsbFirst ? "LSB" : "MSB")} first · active/idle {ip.ActiveTicks}/{ip.IdleTicks}"
            : $"RS-485 {new[] { "8N1", "8E1", "8O1", "8N2" }[ip.Mode]} · SYSCLK/{ip.Parameter} baud";
        text.AppendLine($"  RW{ip.Word} · {detail}");
        text.AppendLine($"  {(spi ? "CS" : "DE")} active {(ip.Inverted == spi ? "high" : "low")} · lead/hold {ip.LeadTicks}/{ip.TailTicks} SYSCLK");
        text.AppendLine($"  {input} ← {(ip.Source == "PAD" ? ip.Pin(input) : ip.Source)}");
        foreach (var pad in Pads(ip))

        {
            text.AppendLine($"  {ip.Name}.{pad} → {(ip.Target == "pads" ? ip.Pin(pad) : ip.Wire + "_" + pad)}");
        }
        text.AppendLine($"  {ip.Name}.busy, .valid, .fault, .done · write [31] start [30] ack [29] clear errors");
        text.AppendLine("  read [31] busy [30] valid [29] ready [25] rejected" +
            (spi ? " [24] selected · write [28] keep CS [27] release CS" : " [28] overrun [27] framing [26] parity"));
    }


    internal static int TimerWidth(Ag32SoftIp ip)
    {
        var period = ip.Kind == Spi ? Math.Max(ip.ActiveTicks, ip.IdleTicks) : ip.Parameter;
        return BitOperations.Log2((uint)(Math.Max(period, Math.Max(ip.LeadTicks, ip.TailTicks)) - 1)) + 1;
    }

    internal static void Instantiate(StringBuilder body, Ag32SoftIp ip, Ag32SoftIp bank, string clock, string source)
    {
        var spi = ip.Kind == Spi;
        var width = TimerWidth(ip);
        var config = spi ? $"spi #(.BITS({ip.Parameter}), .LSB({(ip.LsbFirst ? 1 : 0)}), .ACTIVE({ip.ActiveTicks}), .IDLE({ip.IdleTicks}),"
            : $"uart485 #(.TICKS({ip.Parameter}),";
        body.AppendLine($"    sx_ip_{config} .MODE({ip.Mode}), .LEAD({ip.LeadTicks}), .TAIL({ip.TailTicks}), .INVERT({(ip.Inverted ? 1 : 0)}), .WIDTH({width})) sx_ip_u_{ip.Name} (");
        body.AppendLine($"        {clock}, .{Input(ip)}({source}), .post({bank.Wire}_posted[{ip.Word}]),");
        body.AppendLine($"        .command({bank.Wire}_words[{ip.Word*32}+:32]), .result({ip.Wire}_result),");
        var pins = ip.Signals().Select(s => s.Split('.')[1]).Select(s => $".{s}({ip.Wire}_{s})");
        body.AppendLine("        " + string.Join(", ", pins) + ");");
        if (ip.Target == "pads")

        {
            foreach (var pin in Pads(ip))
            {
                body.AppendLine($"    assign {ip.Pin(pin)} = {ip.Wire}_{pin};");
            }
        }
    }
}
