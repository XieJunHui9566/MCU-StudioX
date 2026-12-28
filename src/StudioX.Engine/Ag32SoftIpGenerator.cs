namespace StudioX.Engine;

using System.Text;
using System.Text.RegularExpressions;
using static Ag32SoftIpDesign;
using static Ag32SoftIpKind;

internal static class Ag32SoftIpGenerator
{
    private const string Marker = "// @StudioX:SOFT_IP";
    private static string Base => Ag32RegisterBank.Base;
    // 缓存只读嵌入资源，工程参数、接线和驱动替换结果始终按当前预览生成。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Templates = new();
    internal static string Template(string file) => Templates.GetOrAdd(file, static name =>
    {
        using var reader = new StreamReader(typeof(Ag32SoftIpGenerator).Assembly.GetManifestResourceStream($"StudioX.Ag32.SoftIp.{name}")!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    });
    private static readonly (string Direction, int Width, string Name)[] Bus =
    [
        ("input", 2, "htrans"), ("input", 1, "hready"), ("input", 1, "hwrite"),
        ("input", 32, "haddr"), ("input", 3, "hsize"), ("input", 32, "hwdata"),
        ("output", 1, "hreadyout"), ("output", 1, "hresp"), ("output", 32, "hrdata")
    ];

    internal static string Manifest(Ag32SoftIp[] ips)
    {
        var text = new StringBuilder();
        var layout = new Ag32RegisterBank(ips);
        var timers = Ag32MotionIp.Timebases(ips);
        foreach (var ip in ips)
        {
            var source = ip.Source is "MCU" or "PAD" ? ip.Source + " " + ip.Input : ip.Source;
            var target = ip.Target == "gpio" ? ip.Output : ip.Target;
            if (ip.Settings != null)
            {
                Ag32MultiIp.Describe(text, ip);
                continue;
            }
            text.AppendLine($"{ip.Name} · {ip.Kind} ({ip.Parameter}) · sys_clock / resetn");
            if (ip.Package is { } package)
            {
                var desc = package.Descriptor;
                text.AppendLine($"  {desc.Title} · {desc.Id} v{desc.Version} · {desc.Parameter} = {ip.Parameter}");
                text.AppendLine($"  {source} → din [1] → {ip.Name}.out [1] → {target}");
                if (ip.OwnsWord)
                {
                    text.AppendLine($"  AHB word {ip.Word} · {desc.Access}");
                }
            }
            else if (ip.Kind == OneWire)

            {
                Ag32OneWireIp.Manifest(text, ip);
            }
            else if (ip.IsSerial)

            {
                Ag32SerialIp.Manifest(text, ip);
            }
            else if (ip.Kind is Ag32SoftIpKind.Encoder or Pwm)

            {
                Ag32MotionIp.Manifest(text, ip);
            }
            else if (ip.Kind == Registers)
            {
                text.AppendLine($"  mem_ahb · 0x{Base} · {(ip.Map == null ? "RW" : "WORD")}[{ip.Parameter}] × 32 · +0x{ip.Map?.StatusOffset ?? 16:X2} STATUS / W1C");
                layout.Describe(text, ip.Parameter, ips);
                text.AppendLine($"  {ip.Wire}_words[{ip.Parameter * 32 - 1}:0] · word 0 = [31:0]");
                foreach (var p in Bus)
                {
                    text.AppendLine($"  {p.Direction} mem_ahb_{p.Name} [{p.Width}]");
                }
            }
            else
            {
                text.AppendLine($"  {source} → din [1] → {ip.Name}.out [1] → {target}");
                if (ip.Kind == Edge)

                {
                    text.AppendLine($"  {ip.Name}.pulse [1] · pending → out · clear ← {(ip.Target == "gpio" ? ip.Ack : ip.Target + " W1C")}");
                }
            }
        }
        foreach (var group in timers.GroupBy(p => p.Value))

        {
            text.AppendLine($"Shared PWM counter · {string.Join(", ", group.Select(p => p.Key))}");
        }
        return text.ToString();
    }

    internal static string Header(Ag32SoftIp[] ips)
    {
        if (ips.Length == 0)
        {
            return "";
        }
        var code = new StringBuilder();
        code.AppendLine("/* StudioX soft IP ports");
        code.Append(Manifest(ips));
        code.AppendLine("*/");
        var bank = ips.SingleOrDefault(p => p.Kind == Registers);
        if (bank?.DecodeMap is { } map)
        {
            map.Header(code, bank);
        }
        else if (bank != null)
        {
            var padding = bank.Parameter == 4 ? "" : $"\n    uint32_t reserved[{4 - bank.Parameter}];";
            code.AppendLine(Ag32BuiltInIp.Driver(bank).Replace("@PADDING@", padding));
        }
        foreach (var ip in ips.Where(p => p.Kind != Registers))
        {
            if (ip.Settings != null)
            {
                Ag32MultiIp.Driver(code, ip, bank);
                if (ip.Package!.Layout!.HasRegisterWindow)
                {
                    Ag32IpTemplates.Driver(code, ip);
                }
                continue;
            }
            if (ip.IsSerial)
            {
                code.AppendLine(Ag32BuiltInIp.Driver(ip, bank));
                continue;
            }
            if (ip.Kind is Ag32SoftIpKind.Encoder or Pwm)
            {
                Ag32MotionIp.Driver(code, ip, bank!);
                continue;
            }
            var n = "SX_" + ip.Name;
            if (ip.Package is { } package)
            {
                code.AppendLine($"#define {n}_VALUE {ip.Parameter}u");
                if (ip.OwnsWord)
                {
                    code.AppendLine($"#define {n}_WORD {ip.Word}u");
                    if (package.Access != Ag32AhbAccess.RO)

                    {
                        code.AppendLine($"static inline int {n}_WriteWord(uint32_t value) {{ return SX_{bank!.Name}_Write({n}_WORD, value); }}");
                    }
                    if (package.Access != Ag32AhbAccess.WO)

                    {
                        code.AppendLine($"static inline int {n}_ReadWord(uint32_t *value) {{ return SX_{bank!.Name}_Read({n}_WORD, value); }}");
                    }
                }
            }
            var gpio = ip.Target == "gpio";
            var read = gpio ? $"FPGA_{ip.Output}_Read()" : $"((SX_{bank?.Name}_Status() & {n}_MASK) != 0u)";
            // 格式 1 仍使用原有 din/dout 名称，其单比特连接与同步器相同。
            var template = ip.Kind == Open ? Ag32BuiltInIp.For(Sync).Driver!.Replace("@BUS@", n) :
                Ag32BuiltInIp.Driver(ip, bank);
            foreach (var section in template.Split("// @section ", StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = section.Split('\n', 2);
                if (parts[0] == "input" && ip.Source != "MCU" ||
                    parts[0] == "status" && !ip.Target.StartsWith("status.", StringComparison.Ordinal) ||
                    parts[0] is "read" or "clear" && ip.Target == "local")
                {
                    continue;
                }
                var clear = gpio ? $"FPGA_{ip.Ack}_Write(1u); FPGA_{ip.Ack}_Write(0u);" : $"SX_{bank?.Name}_Clear({n}_MASK);";
                code.AppendLine(parts[1].TrimEnd().Replace("@IN@", ip.Input).Replace("@READ@", read)
                    .Replace("@BIT@", ip.Target.Split('.').Last()).Replace("@CLEAR@", clear));
            }
        }
        return code.ToString();
    }

    private static string Signal(Ag32SoftIp ip)
    {
        if (ip.Source is "MCU" or "PAD")
        {
            return ip.Input;
        }
        if (ip.Source.StartsWith("port.", StringComparison.Ordinal))
        {
            return ip.Source[5..];
        }
        return Ag32MultiIp.Signal(ip.Source, 1);
    }

    internal enum Revision
    {
        Current, PriorBundle, PriorAhb, PriorSerial, PriorStoreHit, PriorTiming, PriorControl, SystemClockStore, ExpandedBank, Legacy
    }

    internal static bool UsesPriorControl(Revision revision) =>
        revision is Revision.PriorControl or Revision.SystemClockStore or Revision.ExpandedBank or Revision.Legacy;

    private static (string Ports, string Body, string Library) Render(Ag32SoftIp[] ips,
        Revision revision = Revision.Current, string? priorSource = null)
    {
        var legacy = revision == Revision.Legacy;
        if (ips.Length == 0)
        {
            return ("", "", "");
        }
        var ports = new StringBuilder();
        var body = new StringBuilder();
        var lib = new StringBuilder();
        var bank = ips.SingleOrDefault(p => p.Kind == Registers);
        var serial = ips.Where(p => p.UsesMailbox).SelectMany(p => p.WordIndices.Select(i => (i, p))).ToDictionary(t => t.i, t => t.p);
        foreach (var p in Ports(ips))

        {
            ports.AppendLine($"    {p.Direction.ToLowerInvariant()} wire {(p.IsBus ? $"[{p.Left}:{p.Right}] " : "")}{p.Name},");
        }
        if (bank != null)
        {
            foreach (var (direction, width, name) in Bus)

            {
                ports.AppendLine($"    {direction} wire {(width == 1 ? "" : $"[{width - 1}:0] ")}mem_ahb_{name},");
            }
            if (bank.Map is { Interrupt: >= 0 })
            {
                ports.AppendLine("    output wire [3:0] local_int,");
                body.AppendLine($"    wire {bank.Wire}_irq;");
                body.AppendLine($"    assign local_int = {{3'b0, {bank.Wire}_irq}} << {bank.Map.Interrupt};");
            }
            body.AppendLine($"    wire [{bank.Parameter * 32 - 1}:0] {bank.Wire}_words;");
            body.AppendLine($"    wire [31:0] {bank.Wire}_clear;");
            if (serial.Count != 0)
            {
                body.AppendLine($"    wire [{bank.Parameter - 1}:0] {bank.Wire}_posted;");
            }
        }
        foreach (var ip in ips.Where(p => p.Kind != Registers))
        {
            if (ip.Settings != null)
            {
                foreach (var (name, width) in Ag32MultiIp.Nets(ip))

                {
                    body.AppendLine($"    wire {(width == 1 ? "" : $"[{width - 1}:0] ")}{name};");
                }
                continue;
            }
            if (ip.UsesMailbox || ip.Kind is Ag32SoftIpKind.Encoder or Pwm)
            {
                foreach (var name in Nets(ip))
                {
                    body.AppendLine($"    wire {name};");
                }
                if (ip.UsesMailbox)
                {
                    body.AppendLine($"    wire [31:0] {ip.Wire}_result;");
                }
                if (ip.Kind == Ag32SoftIpKind.Encoder)
                {
                    body.AppendLine($"    wire [22:0] {ip.Wire}_status;");
                }
                continue;
            }
            body.AppendLine($"    wire {ip.Wire}_out;");
            if (ip.Kind == Edge)
            {
                body.AppendLine($"    wire {ip.Wire}_pulse;");
            }
        }
        const string clock = ".clk(sys_clock), .resetn(resetn)";
        var timers = legacy ? [] : Ag32MotionIp.Timebases(ips);
        Ag32MotionIp.DeclareTimers(body, ips, timers, clock);
        foreach (var ip in ips)
        {
            if (ip.Kind == Registers)
            {
                var routed = ips.SelectMany(p => p.StatusBits()).ToDictionary(s => s.Bit, s => Ag32MultiIp.Signal(s.Signal, 1));
                var status = Enumerable.Range(0, 32).Reverse().Select(i =>
                    ips.FirstOrDefault(p => p.Kind == Pwm && p.PwmFaultBit == i) is { } pwm ? pwm.Wire + "_fault" :
                    routed.GetValueOrDefault(i, "1'b0"));
                body.AppendLine($"    sx_ip_registers #(.WORDS({ip.Parameter}), .BASE(32'h{Base})) sx_ip_u_{ip.Name} (");
                body.AppendLine($"        {clock},");
                if (revision is not (Revision.SystemClockStore or Revision.ExpandedBank or Revision.Legacy) && Ag32RegisterBank.UsesStore(ips))

                {
                    body.AppendLine("        .store_clk(bus_clock),");
                }
                foreach (var p in Bus)
                {
                    body.AppendLine($"        .{p.Name}(mem_ahb_{p.Name}),");
                }
                var encoder = ips.SingleOrDefault(p => p.Kind == Ag32SoftIpKind.Encoder);
                var bits = encoder == null ? string.Join(", ", status) : string.Join(", ", status.Take(9)) + ", " + encoder.Wire + "_status";
                body.AppendLine($"        .status({{{bits}}}),");
                if (ip.Map is { Interrupt: >= 0 })
                {
                    body.AppendLine($"        .irq({ip.Wire}_irq),");
                }
                if (serial.Count != 0)
                {
                    var responses = Enumerable.Range(0, ip.Parameter).Reverse().Select(i =>
                        serial.TryGetValue(i, out var port) ? Ag32MultiIp.Response(port, i) : "32'b0");
                    body.AppendLine($"        .responses({{{string.Join(", ", responses)}}}), .posted({ip.Wire}_posted),");
                }
                body.AppendLine($"        .clear({ip.Wire}_clear), .words({ip.Wire}_words));");
                continue;
            }
            if (ip.Settings != null)
            {
                Ag32MultiIp.Instantiate(body, ip, bank, clock);
                continue;
            }
            if (ip.Package is { } package)
            {
                body.AppendLine($"    {package.Module} #(.VALUE({ip.Parameter})) sx_ip_u_{ip.Name} (");
                body.AppendLine($"        {clock}, .din({Signal(ip)}),");
                if (package.Access is Ag32AhbAccess.RW or Ag32AhbAccess.WO)

                {
                    body.AppendLine($"        .control({bank!.Wire}_words[{32 * ip.Word}+:32]), .post({bank.Wire}_posted[{ip.Word}]),");
                }
                if (package.Access is Ag32AhbAccess.RW or Ag32AhbAccess.RO)

                {
                    body.AppendLine($"        .result({ip.Wire}_result),");
                }
                if (package.Access == Ag32AhbAccess.WO)
                {
                    body.AppendLine($"        .dout({ip.Wire}_out));\n    assign {ip.Wire}_result = 0;");
                }
                else
                {
                    body.AppendLine($"        .dout({ip.Wire}_out));");
                }
                if (ip.Target == "gpio")
                {
                    body.AppendLine($"    assign {ip.Output} = {ip.Wire}_out;");
                }
                continue;
            }
            if (ip.IsSerial)
            {
                if (ip.Kind == OneWire)
                {
                    Ag32OneWireIp.Instantiate(body, ip, bank!, clock);
                }
                else
                {
                    Ag32SerialIp.Instantiate(body, ip, bank!, clock, ip.Source == "PAD" ? ip.Pin(Ag32SerialIp.Input(ip)) : Signal(ip));
                }
                continue;
            }
            if (ip.Kind is Ag32SoftIpKind.Encoder or Pwm)
            {
                Ag32MotionIp.Instantiate(body, ip, bank!, clock, ip.Kind == Pwm && ip.Source != "off" ? Signal(ip) : "1'b0",
                    timers.GetValueOrDefault(ip.Name));
                continue;
            }
            var module = ip.Kind switch
            {
                Sync => $"sync #(.STAGES({ip.Parameter}))",
                Debounce => $"debounce #(.SAMPLES({ip.Parameter}), .WIDTH({Math.Max(1, System.Numerics.BitOperations.Log2((uint)(ip.Parameter - 1)) + 1)}))",
                _ => $"edge #(.MODE({ip.Parameter}))"
            };
            var outputs = $".level({ip.Wire}_out)";
            if (ip.Kind == Edge)
            {
                string clear;
                if (ip.Target == "gpio")
                {
                    body.AppendLine($"    reg {ip.Wire}_prev = 0;");
                    body.AppendLine($"    always @(posedge sys_clock) {ip.Wire}_prev <= resetn && {ip.Ack};");
                    clear = $"{ip.Ack} && !{ip.Wire}_prev";
                }
                else
                {
                    clear = $"{bank!.Wire}_clear[{ip.Target[7..]}]";
                }
                outputs = $".clear({clear}), .pulse({ip.Wire}_pulse), .pending({ip.Wire}_out)";
            }
            body.AppendLine($"    sx_ip_{module} sx_ip_u_{ip.Name} (");
            body.AppendLine($"        {clock}, .din({Signal(ip)}), {outputs});");
            if (ip.Target == "gpio")
            {
                body.AppendLine($"    assign {ip.Output} = {ip.Wire}_out;");
            }
        }
        foreach (var kind in ips.Select(p => p.Kind).Distinct())
        {
            if (kind == Open)
            {
                foreach (var package in ips.Where(p => p.Package != null).Select(p => p.Package!).DistinctBy(p => p.Descriptor.Id))

                {
                    lib.AppendLine(package.Verilog);
                }
                continue;
            }
            var rtl = Ag32BuiltInIp.Core(kind);
            if (kind == OneWire)
            {
                rtl = Ag32OneWireIp.Module(rtl, ips.Any(p => p.StrongPullup));
            }
            if (kind == Registers)
            {
                rtl = Ag32RegisterBank.Template(rtl, ips, revision);
            }
            if (priorSource != null)
            {
                rtl = Ag32SoftIpLegacy.RestoreKnownModule(priorSource, rtl, kind, revision);
            }
            lib.AppendLine(rtl);
        }
        static string Block(string name, StringBuilder text) => text.Length == 0 ? "" :
            $"{Marker} {name} 1\n{text}{Marker} END {name}\n".ReplaceLineEndings("\n");
        return (Block("PORTS", ports), Block("NETS", body), Block("MODULES", lib));
    }

    private static IEnumerable<string> Nets(Ag32SoftIp ip) =>
        ip.Signals().Select(signal => "sx_ip_" + signal.Replace('.', '_'));

    internal static string Preview(Ag32SoftIp[] ips)
    {
        var (ports, body, lib) = Render(ips);
        return ports + body + lib;
    }

    // 每块逐字核对后才移除。保留用户代码、BOM 和区域外的原换行。
    internal static string Strip(string source, Ag32SoftIp[] old)
        => Strip(source, old, out _);

    internal static string Strip(string source, Ag32SoftIp[] old, out bool busStore)
    {
        var clean = Strip(source, old, out _, out var unsafePwm, out busStore);
        if (unsafePwm)
        {
            throw Error("旧版 PWM 存在综合输出异常风险，已阻止构建。请在片内互联 → 轻量 IP 中重新应用并编译。");
        }
        return clean;
    }

    internal static string Strip(string source, Ag32SoftIp[] old, out bool refresh, out bool unsafePwm)
        => Strip(source, old, out refresh, out unsafePwm, out _);

    private static string Strip(string source, Ag32SoftIp[] old, out bool refresh, out bool unsafePwm, out bool busStore)
    {
        refresh = unsafePwm = false;
        busStore = Ag32RegisterBank.UsesStore(old);
        var blocks = Render(old);
        if (TryStrip(source, blocks, out var clean))
        {
            return clean;
        }
        if (old.Length != 0)
        {
            // 旧工程仍须按其原始参数逐字匹配全部端口、实例和库，禁止按标记直接删块。
            (string Ports, string Body, string Library) Previous(Revision revision) => Render(old, revision, source);
            // 先匹配当前寄存器组，避免因同一工程内还有旧 PWM 而误切到旧 AHB 版式。
            if (old.Any(p => p.Kind is Uart485 or OneWire or Pwm or Ag32SoftIpKind.Encoder))
            {
                blocks.Library = Ag32SoftIpLegacy.RestorePreviousModules(source, blocks.Library, old);
                if (TryStrip(source, blocks, out clean))
                {
                    refresh = true;
                    return clean;
                }
            }
            var serial = old.Any(p => p.IsSerial);
            if (busStore && serial)
            {
                foreach (var revision in new[] { Revision.PriorBundle, Revision.PriorAhb })
                {
                    blocks = Render(old, revision);
                    blocks.Library = Ag32SoftIpLegacy.RestorePreviousModules(source, blocks.Library, old);
                    if (!TryStrip(source, blocks, out clean))
                    {
                        continue;
                    }
                    refresh = true;
                    return clean;
                }
            }
            // 有些旧生成区已采用 BUSCLK。提示刷新时仍须校验其双向跨域时序。
            if (old.Any(p => p.IsSerial || p.Kind is Ag32SoftIpKind.Encoder or Pwm) && TryStrip(source, Previous(Revision.PriorSerial), out clean) ||
                busStore && TryStrip(source, Previous(Revision.PriorStoreHit), out clean) ||
                TryStrip(source, Previous(Revision.PriorTiming), out clean) ||
                serial && TryStrip(source, Previous(Revision.PriorControl), out clean))
            {
                refresh = true;
                return clean;
            }
            busStore = false;
            if (Ag32RegisterBank.UsesStore(old) &&
                TryStrip(source, Previous(Revision.SystemClockStore), out clean))
            {
                refresh = true;
                return clean;
            }
            // 首版扩展组已支持共享 PWM 时基，不能退回到旧外设的独立时基再匹配。
            if (old.Any(p => p.IsExpandedBank && !p.LogicOnly) && TryStrip(source, Previous(Revision.ExpandedBank), out clean))
            {
                refresh = true;
                return clean;
            }
            var prior = Previous(Revision.Legacy);
            prior.Library = Ag32SoftIpLegacy.Match(source, prior.Library, old, out unsafePwm);
            if (TryStrip(source, prior, out clean))
            {
                refresh = true;
                return clean;
            }
        }
        throw Error("user_logic.v 轻量 IP 生成区与 pins.ve 不一致，请先保留手工修改并恢复生成区。");
    }

    private static bool TryStrip(string source, (string Ports, string Body, string Library) blocks, out string clean)
    {
        clean = source;
        foreach (var block in new[] { blocks.Ports, blocks.Body, blocks.Library })
        {
            if (block.Length == 0)
            {
                continue;
            }
            var exact = clean.Contains(block, StringComparison.Ordinal) ? block : block.ReplaceLineEndings("\r\n");
            var start = clean.IndexOf(exact, StringComparison.Ordinal);
            if (start < 0 || start > 0 && clean[start - 1] is not ('\n' or '\uFEFF'))
            {
                return false;
            }
            clean = clean.Remove(start, exact.Length);
        }
        return !clean.Contains(Marker, StringComparison.Ordinal);
    }

    internal static byte[] Update(byte[] original, string declarations, Ag32SoftIp[] before, Ag32SoftIp[] ips)
    {
        var text = Strip(new UTF8Encoding(false, true).GetString(original), before, out _, out _);
        var bytes = Encoding.UTF8.GetBytes(text);
        if (declarations.Length != 0)
        {
            bytes = Ag32InterconnectGenerator.Insert(bytes, declarations);
        }
        if (ips.Length == 0)
        {
            return bytes;
        }
        CheckDeclarations(Encoding.UTF8.GetString(bytes), ips);
        var (ports, body, lib) = Render(ips);
        text = Encoding.UTF8.GetString(Ag32InterconnectGenerator.Insert(bytes, ports));
        var first = Regex.Match(text, @"(?m)^(?:\uFEFF)?[ \t]*module[ \t]+user_logic[ \t]*\(");
        var end = new Regex(@"(?m)^[ \t]*endmodule\b").Match(text, first.Index);
        if (!first.Success || !end.Success || Regex.IsMatch(text[first.Index..end.Index], @"(?m)^[ \t]*module\s+(?!user_logic\b)"))

        {
            throw Error("轻量 IP 需要独立行的 user_logic 和 endmodule。");
        }
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var start = first.Index + (text[first.Index] == '\uFEFF' ? 1 : 0);
        return Encoding.UTF8.GetBytes(text.Insert(end.Index, body.ReplaceLineEndings(nl)).Insert(start, lib.ReplaceLineEndings(nl)));
    }

    // 手写逻辑可引用生成的网线，但不得与受管模块重名或另行声明同一条线。
    internal static void CheckDeclarations(string original, Ag32SoftIp[] ips)
    {
        if (ips.Length == 0)
        {
            return;
        }
        var names = Ports(ips).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var ip in ips)
        {
            if (ip.Package != null)
            {
                names.Add(ip.Package.Module);
            }
            if (ip.Map is { Interrupt: >= 0 })
            {
                names.Add("local_int");
                names.Add(ip.Wire + "_irq");
            }
        }
        foreach (var name in Ag32MotionIp.Timebases(ips).Values.Distinct())

        {
            foreach (var suffix in new[] { "", "_ramp", "_boundary", "_mark" })
            {
                names.Add(name + suffix);
            }
        }
        foreach (var p in ips)
        {
            if (!names.Add("sx_ip_u_" + p.Name))
            {
                throw Error($"实例 {p.Name} 与已有轻量 IP 网线重名。");
            }
            if (p.Settings != null)
            {
                foreach (var (net, _) in Ag32MultiIp.Nets(p))

                {
                    if (!names.Add(net))
                    {
                        throw Error($"轻量 IP 网线 {net} 重名。");
                    }
                }
                continue;
            }
            if (p.UsesMailbox || p.Kind is Ag32SoftIpKind.Encoder or Pwm)
            {
                foreach (var net in Nets(p))

                {
                    if (!names.Add(net))
                    {
                        throw Error($"轻量 IP 网线 {net} 与实例重名。");
                    }
                }
                if (p.UsesMailbox && !names.Add(p.Wire + "_result"))
                {
                    throw Error($"{p.Name} 接收总线重名。");
                }
                if (p.Kind == Ag32SoftIpKind.Encoder && !names.Add(p.Wire + "_status"))
                {
                    throw Error($"{p.Name} 状态总线重名。");
                }
                continue;
            }
            var suffixes = p.Kind switch
            {
                Registers when ips.Any(i => i.UsesMailbox) => new[] { "_words", "_clear", "_posted" },
                Registers => new[] { "_words", "_clear" },
                Edge when p.Target == "gpio" => ["_out", "_pulse", "_prev"],
                Edge => ["_out", "_pulse"],
                _ => ["_out"]
            };
            foreach (var suffix in suffixes)

            {
                if (!names.Add(p.Wire + suffix))
                {
                    throw Error($"轻量 IP 网线 {p.Wire + suffix} 与实例重名。");
                }
            }
        }
        var source = Regex.Replace(original, @"//[^\r\n]*|/\*[\s\S]*?\*/", " ");
        foreach (Match m in Regex.Matches(source, @"\b(?:module|wire|reg|logic|tri|localparam|parameter)\s+(?:(?:signed|unsigned)\s+)?(?:\[[^\]\r\n]+\]\s*)?([a-zA-Z_]\w*)"))
        {
            var id = m.Groups[1].Value;
            if (names.Contains(id) || id is "sx_ip_sync" or "sx_ip_debounce" or "sx_ip_edge" or "sx_ip_registers"
                or "sx_ip_encoder" or "sx_ip_quad_channel" or "sx_ip_pwm" or "sx_ip_pwm_timebase" or "sx_ip_uart485" or "sx_ip_spi" or "sx_ip_onewire" or "sx_ip_onewire_power")

            {
                throw Error($"user_logic.v 已声明 {id}。请更换实例名或先处理手写声明。");
            }
        }
    }
}
