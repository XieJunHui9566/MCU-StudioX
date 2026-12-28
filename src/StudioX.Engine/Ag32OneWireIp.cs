namespace StudioX.Engine;

using System.Text;

/// <summary>DQ 只有一个封装脚。位时序在逻辑中执行，器件命令和校验由 C 端负责。</summary>
internal static class Ag32OneWireIp
{
    internal static void Manifest(StringBuilder text, Ag32SoftIp ip)
    {
        text.AppendLine($"  RW{ip.Word} · 1-Wire standard speed · {ip.Parameter} ticks/us · read sample {ip.Mode} us");
        text.AppendLine($"  {ip.Pin("dq")} ↔ DQ · INOUT open drain · external pull-up required");
        text.AppendLine($"  SX_{ip.Name}_StartScan / PollScan · DS18B20 auto discovery + power detection");
        text.AppendLine($"  SX_{ip.Name}_StartSearch / PollSearch · StartTemperatureAt · ROM CRC8");
        if (ip.StrongPullup)
        {
            text.AppendLine($"  {ip.Pin("spu")} → active HIGH external strong pull-up enable · {ip.Name}.spu");
            text.AppendLine("  opcode 5 = Convert T (44h) + hardware hold ~786 ms · read [23] SPU enabled");
        }
        text.AppendLine($"  {ip.Name}.level, .drive_low, .present, .busy, .valid, .done, .fault");
        text.AppendLine("  write [31] start [30] ack [29] clear errors [10:8] reset/write/read/write bit/read bit [7:0] TX");
        text.AppendLine("  read [31] busy [30] valid [29] ready [28] line error [27] absent [26] DQ [25] rejected [24] present [7:0] RX");
    }

    internal static void Instantiate(StringBuilder body, Ag32SoftIp ip, Ag32SoftIp bank, string clock)
    {
        var dq = ip.Pin("dq");
        body.AppendLine($"    assign {dq} = {ip.Wire}_drive_low ? 1'b0 : 1'bz;");
        if (ip.StrongPullup)
        {
            body.AppendLine($"    assign {ip.Pin("spu")} = {ip.Wire}_spu;");
        }
        var module = ip.StrongPullup ? "sx_ip_onewire_power" : "sx_ip_onewire";
        body.AppendLine($"    {module} #(.MHZ({ip.Parameter}), .SAMPLE({ip.Mode})) sx_ip_u_{ip.Name} (");
        body.AppendLine($"        {clock}, .dq({dq}), .post({bank.Wire}_posted[{ip.Word}]),");
        body.AppendLine($"        .command({bank.Wire}_words[{ip.Word*32}+:32]), .result({ip.Wire}_result),");
        var pins = ip.Signals().Select(s => s.Split('.')[1]).Select(s => $".{s}({ip.Wire}_{s})");
        body.AppendLine("        " + string.Join(", ", pins) + ");");
    }

    // 供电保护逻辑与主机共用同一份 RTL 模板，普通总线不引入供电端口和寄存器。
    internal static string Module(string rtl, bool power)
    {
        var core = rtl.Replace("/*POWER_PORTS*/", power ? ", us_tick, power_window, accepted, released" : "")
            .Replace("/*POWER_TAPS*/", power ? Ag32BuiltInIp.Section(Ag32SoftIpKind.OneWire, "power_taps") + "\n" : "");
        if (!power)
        {
            return core;
        }
        return core + "\n" + Ag32BuiltInIp.Section(Ag32SoftIpKind.OneWire, "power");
    }
}
