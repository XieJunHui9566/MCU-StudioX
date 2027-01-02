namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using StudioX.Foundation;

/// <summary>预览、系统层和最终硬件包裹模块共用相同的位序与连接规则。</summary>
internal static class Ag32InterconnectGenerator
{
    // 只有能明确识别的 ANSI 顶层才允许插入新端口，原声明及业务代码不做字符串替换。
    private static readonly Regex Entry = new(@"(?m)^[ \t]*module[ \t]+user_logic[ \t]*\([ \t]*\r?\n(?=[ \t]*(?:input|output|inout)\b)");
    internal static bool CanDeclare(string source) => Entry.Matches(source).Count == 1;
    internal static byte[] Insert(byte[] source, string declarations)
    {
        var text = new UTF8Encoding(false, true).GetString(source);
        var body = text.TrimStart('\uFEFF');
        if (!CanDeclare(body))
        {
            throw new StudioXException("AG32_INTERCONNECT", "当前顶层不适合自动插入，请在 user_logic.v 中声明端口后重新读取。");
        }
        var entry = Entry.Match(body);
        var nl = entry.Value.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return Encoding.UTF8.GetBytes(text.Insert(text.Length - body.Length + entry.Index + entry.Length, declarations.ReplaceLineEndings(nl)));
    }

    internal static Ag32InterconnectPreview Preview(Ag32PinPlanSnapshot snapshot, Ag32InterconnectLink[] links, Ag32SoftIp[]? ips = null)
    {
        var plan = snapshot.Interconnect ?? throw new StudioXException("AG32_INTERCONNECT", "请先读取自定义逻辑工程。");
        ips ??= plan.Ips;
        var declarations = Validate(snapshot, plan, links, ips);
        var api = new StringBuilder();
        var init = new StringBuilder();
        SystemCode(links, api, init);
        api.Append(Ag32SoftIpGenerator.Header(ips));
        var adapter = new StringBuilder();
        var connections = new List<string>();
        Bridge(links, adapter, connections);
        return new(Ag32Interconnect.Mapping(links), api.ToString(), init.ToString(),
            adapter + string.Join(",\n", connections), declarations);
    }

    // 拖过每个候选端子都需要同一套校验，但不应为每次悬停生成整套 IP 驱动和适配代码。
    internal static string Validate(Ag32PinPlanSnapshot snapshot, Ag32InterconnectPlan plan, Ag32InterconnectLink[] links, Ag32SoftIp[] ips)
    {
        var ports = snapshot.VerilogPorts.Except(Ag32SoftIpDesign.Ports(plan.Ips)).Concat(Ag32SoftIpDesign.Ports(ips)).ToArray();
        var additions = links.Where(l => ports.All(p => p.Name != l.Port.Name)).Select(l => l.Port).ToArray();
        if (additions.Any(p => plan.Links.Any(l => l.Port.Name == p.Name)))

        {
            throw new StudioXException("AG32_INTERCONNECT", "顶层端口已被删除。请先断开旧连线，或恢复原声明。");
        }
        if (additions.Length > 0 && !plan.CanDeclare)

        {
            throw new StudioXException("AG32_INTERCONNECT", "请先在 user_logic.v 中声明所需的端口。");
        }
        Ag32Interconnect.Validate(plan with
        {
            Ips = ips
        }, links, snapshot.Functions, snapshot.Assignments, [.. ports, .. additions]);
        var declarations = new StringBuilder();
        foreach (var port in additions)
        {
            if (plan.SystemPorts.Contains(port.Name) || snapshot.Functions.Any(f => f.Name == port.Name) ||
                port.Name is "sys_clock" or "bus_clock" or "resetn" or "stop" or "local_int" ||
                Regex.IsMatch(port.Name, @"^(mem_ahb_|slave_ahb_|ext_dma_|pll_phase|studiox_)"))

            {
                throw new StudioXException("AG32_INTERCONNECT", "端口名与系统资源冲突：" + port.Name);
            }
            var range = port.IsBus ? $"[{port.Left}:{port.Right}] " : "";
            declarations.AppendLine($"    {port.Direction.ToLowerInvariant()} wire {range}{port.Name},");
        }
        return declarations.ToString();
    }

    internal static void SystemCode(IEnumerable<Ag32InterconnectLink> links, StringBuilder api, StringBuilder init)
    {
        foreach (var link in links)
        {
            var bank = link.Bank;
            var mask = $"0x{link.Mask:X2}u";
            init.AppendLine($"    /* {link.Port.Name} · {link.Gpio} · {link.Width} bit */");
            init.AppendLine($"    SYS_EnableAPBClock(APB_MASK_{bank});");
            init.AppendLine($"    GPIO_SetSoftwareMode({bank}, {mask});");
            if (link.ToLogic)
            {
                init.AppendLine($"    GPIO_SetValue({bank}, {mask}, 0x{link.Initial << link.Offset:X2}u);");
                init.AppendLine($"    GPIO_SetOutput({bank}, {mask});");
                if (link.RegisterWrite)

                {
                    api.AppendLine("/* FPGA 输入和本 GPIO 回读在 SYSCLK 上升沿同步更新，延迟 1 拍。 */");
                }
                api.AppendLine($"static inline void {link.Function}(uint8_t value)");
                api.AppendLine($"{{ GPIO_SetValue({bank}, {mask}, (uint8_t)(value << {link.Offset})); }}");
            }
            else
            {
                init.AppendLine($"    GPIO_SetInput({bank}, {mask});");
                api.AppendLine($"static inline uint8_t {link.Function}(void)");
                api.AppendLine($"{{ return (uint8_t)((GPIO_GetValue({bank}, {mask}) & {mask}) >> {link.Offset}); }}");
            }
        }
    }

    internal static void Bridge(IEnumerable<Ag32InterconnectLink> links, StringBuilder decl, List<string> connections)
    {
        foreach (var link in links)
        {
            var bits = new List<string>();
            // 端口拼接从左端到右端，升序总线也由右端接 GPIO 的最低位。
            for (var i = link.Width - 1; i >= 0; i--)
            {
                var net = link.Net(i);
                decl.AppendLine($"wire {net}_out_data, {net}_out_en, {net}_in;");
                if (link.RegisterWrite)
                {
                    // GPIO 数据、使能和低有效复位在同一拍采样。回读也取寄存值，避免残留 MCU→LUT→MCU 组合路径。
                    decl.AppendLine($"reg {net}_q = 1'b0;");
                    decl.AppendLine($"always @(posedge sys_gck) {net}_q <= sys_resetn & {net}_out_data & {net}_out_en;");
                    decl.AppendLine($"assign {net}_in = {net}_q;");
                }
                else if (link.ToLogic)
                {
                    decl.AppendLine($"assign {net}_in = {net}_out_data & {net}_out_en;");
                }
                bits.Add(net + "_in");
            }
            var expr = bits.Count == 1 ? bits[0] : "{" + string.Join(", ", bits) + "}";
            connections.Add($".{link.Port.Name}({expr})");
        }
    }
}
