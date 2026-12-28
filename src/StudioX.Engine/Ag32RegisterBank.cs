namespace StudioX.Engine;

using System.Text;
using static Ag32SoftIpKind;
using Revision = Ag32SoftIpGenerator.Revision;

/// <summary>集中处理 AHB 字分配、状态位保留和返回通路。读和写可以有不同的含义。</summary>
internal sealed class Ag32RegisterBank
{
    private enum StoreRead
    {
        Legacy, Direct, Sampled, SharedStatus
    }
    private enum StoreControl
    {
        Combined, PriorSplit, Local, Compact
    }

    internal static string Base => Ag32AhbMap.AddressHex();
    private readonly Ag32SoftIp?[] words = new Ag32SoftIp?[Ag32AhbMap.MaxWords];
    private readonly string?[] status = new string?[32];
    internal Ag32RegisterBank(IEnumerable<Ag32SoftIp> ips)
    {
        foreach (var ip in ips)
        {
            foreach (var slot in ip.WordIndices)
            {
                words[slot] = ip;
            }
            for (var bit = 0; bit < status.Length; bit++)
            {
                if (!ip.ReservesStatus(bit))
                {
                    continue;
                }
                if (status[bit] != null)
                {
                    throw Ag32SoftIpDesign.Error($"状态位 {bit} 已由 {status[bit]} 占用，请更换 PWM 字号。");
                }
                status[bit] = ip.Kind == Pwm ? ip.Name + ".fault" : ip.Name;
            }
        }
    }

    internal string? Reserved(int bit) => status[bit];
    internal Ag32SoftIp? Owner(int index) => words[index];

    internal void Describe(StringBuilder text, int count, Ag32SoftIp[] ips)
    {
        var map = ips.Single(p => p.Kind == Registers).Map;
        var events = map?.StatusOffset ?? 16;
        for (var i = 0; i < count; i++)
        {
            var owner = Owner(i);
            var entry = map?[i] ?? new Ag32AhbWord(Ag32AhbMap.DefaultOffset(i));
            var usage = owner?.Settings != null ? owner.RegisterName(i) :
                owner == null ? entry.Access switch
                {
                    Ag32AhbAccess.RO => "status mirror",
                    Ag32AhbAccess.WO => "control",
                    _ => "general R/W"
                } : owner.Package != null ? owner.Name : owner.Kind == Pwm ?
                $"{owner.Name} · duty + enable" : $"{owner.Name} · read response / write command";
            text.AppendLine($"  +0x{entry.Offset:X2} · {entry.Access}{i} · {usage}");
        }
        if (map is { Interrupt: >= 0 })

        {
            text.AppendLine($"  local_int[{map.Interrupt}] · STATUS & 0x{map.InterruptMask:X8} · active high · LOCAL_INT{map.Interrupt}_isr");
        }
        if (Reserved(0) != null)

        {
            text.AppendLine($"  +0x{events:X2} · R[22:0] {Reserved(0)} · W[3:0] select / W[7:4] clear errors");
        }
        foreach (var channel in ips.Where(p => p.Kind == Pwm))

        {
            text.AppendLine($"  +0x{events:X2} · R[{channel.PwmFaultBit}] {channel.Name}.fault");
        }
        foreach (var signal in ips.Where(p => p.Target.StartsWith("status.", StringComparison.Ordinal)))

        {
            text.AppendLine($"  +0x{events:X2} · R[{signal.Target[7..]}] {signal.Name}.out · {(signal.Kind == Edge ? "W1C" : "read only")}");
        }
    }

    internal static string Template(string rtl, Ag32SoftIp[] ips, Revision revision = Revision.Current)
    {
        var legacy = revision is Revision.Legacy or Revision.ExpandedBank;
        var priorStore = revision == Revision.SystemClockStore;
        var priorControl = Ag32SoftIpGenerator.UsesPriorControl(revision);
        var pwm = ips.Where(p => p.Kind == Pwm).Select(p => $"k == {p.Word}").ToArray();
        var mask = pwm.Length == 0 ? "" : $" & (({string.Join(" || ", pwm)}) ? 32'h0001ffff : 32'hffffffff)";
        var slots = ips.Where(p => p.UsesMailbox).SelectMany(p => p.WordIndices).Select(i => $"k == {i}").ToArray();
        var used = slots.Length > 0;
        var bank = ips.Single(p => p.Kind == Registers);
        var count = bank.Parameter;
        var map = bank.DecodeMap;
        var read = used ? $"(({string.Join(" || ", slots)}) ? responses[32*k+:32] : value)" : "value";
        var layout = new Ag32RegisterBank(ips);
        if (map != null)
        {
            var ro = new List<string>();
            for (var i = 0; i < count; i++)
            {
                if (map[i].Access == Ag32AhbAccess.RO)
                {
                    ro.Add($"k == {i}");
                    if (layout.Owner(i) == null)
                    {
                        read = $"(k == {i} ? status : {read})";
                    }
                }
                if (map[i].Access == Ag32AhbAccess.WO)
                {
                    read = $"(k == {i} ? 32'b0 : {read})";
                }
            }
            if (ro.Count != 0)
            {
                var storage = Section(rtl, "STORAGE");
                rtl = rtl.Replace(storage, $"        wire [31:0] value;\n        if ({string.Join(" || ", ro)}) begin: readonly\n" +
                    "            assign value = 0;\n        end else begin: writable\n" +
                    storage.Replace("value", "control") + "            assign value = control;\n        end\n");
            }
        }
        var resets = ips.Where(p => p.Package?.Layout?.FormatVersion == 3)
            .SelectMany(p => p.Package!.Layout!.Registers.Select((r, i) => (Reg: r, Slot: p.Settings!.Words[i])))
            .Where(t => t.Reg.Access != Ag32AhbAccess.RO && t.Reg.Reset > 0)
            .Select(t => $"k == {t.Slot} ? 32'h{t.Reg.Reset:X8} : ").ToArray();
        if (resets.Length != 0)
        {
            var initial = string.Concat(resets) + "32'b0";
            rtl = rtl.Replace(Section(rtl, "STORAGE"), Section(rtl, "STORAGE")
                .Replace(" = 0;", $" = {initial};").Replace(" <= 0;", $" <= {initial};"));
        }
        var wide = bank.IsExpandedBank;
        var stored = legacy ? 0 : layout.StoreMask(bank);
        var busStore = stored != 0 && !priorStore;
        // 纯存储和只有旧开放包的 M9K 设计沿用原有译码。旧快照的局部复位
        // 可能与总线复位被合并，不能假定它们已保留格式 3 样板的本地触发器。
        var splitControl = revision is Revision.Current or Revision.PriorBundle or Revision.PriorAhb;
        var stagedRead = splitControl || revision == Revision.PriorSerial;
        var isolate = (stagedRead || revision == Revision.PriorStoreHit) && (!busStore || ips.Any(p => p.OwnsWord &&
            (p.Kind != Open || p.Package?.Layout?.FormatVersion == 3)));
        if (!isolate)
        {
            rtl = rtl.Replace(Section(rtl, "LOCAL_WAIT"), "");
        }
        rtl = rtl.Replace("/*LOCAL_WAIT*/", "").Replace("/*END_LOCAL_WAIT*/", "")
            .Replace("/*WAIT_TERM*/", isolate ? "waiting" : "address_q || (|phase[2:1])")
            .Replace("/*RESET_ATTR*/", isolate ? "(* keep *) " : "");
        var splitError = !legacy && (used || busStore) && count > 8;
        var serial = ips.Any(p => p.IsSerial);
        var storeRead = priorStore ? StoreRead.Legacy :
            !stagedRead || !busStore || !isolate ? StoreRead.Direct :
            serial ? StoreRead.SharedStatus : StoreRead.Sampled;
        var splitWait = splitControl && storeRead == StoreRead.SharedStatus;
        // 连续 RW 窗口可直接从地址判断越界。稀疏布局和有方向限制的字仍使用逐字命中，
        // 否则越界地址、空洞或未授权的读写可能被错误应答。
        var rangeCheck = splitWait && splitError && map != null &&
            Enumerable.Range(0, count).All(i => map[i].Access == Ag32AhbAccess.RW) &&
            Enumerable.Range(0, count).Select(i => map[i].Offset).Append(map.StatusOffset)
                .Order().SequenceEqual(Enumerable.Range(0, count + 1).Select(i => 4 * i));
        var control = !splitWait ? StoreControl.Combined : revision == Revision.PriorAhb ? StoreControl.PriorSplit :
            rangeCheck ? StoreControl.Compact : StoreControl.Local;
        var narrow = control == StoreControl.Compact;
        if (map != null)
        {
            rtl = rtl.Replace(Section(rtl, "DECODE"), Decode(map, count, rangeCheck, narrow));
        }
        rtl = rtl.Replace("/*MATCH_MSB*/", rangeCheck && !narrow ? "3" : "2")
            .Replace("/*VALID_FLAG*/", narrow ? "" : ", valid_q");
        splitError &= !rangeCheck;
        // 串行核在同一拍消费写脉冲。混挂时最多八个外设字，可直接寄存脉冲，
        // 避免共享 post_valid 跨越整个布局后才与每条命令组合。
        var localPost = !legacy && wide && (slots.Length > 8 || busStore && used && storeRead != StoreRead.SharedStatus);
        var irq = map is { Interrupt: >= 0 };
        // 边沿保持位与 bank_resetn 在同一拍复位。中断只来自这类位时，不再把
        // 高扇出的通用寄存器复位网拉到 RV32 中断输出寄存器。
        var irqGate = "bank_resetn && ";
        if (!legacy && bank.IsExpandedBank && irq)
        {
            var events = ips.Where(p => p.Kind == Edge).SelectMany(p => p.StatusBits())
                .Aggregate(0u, (bits, t) => bits | (1u << t.Bit));
            if ((map!.InterruptMask & ~events) == 0)
            {
                irqGate = "";
            }
        }
        rtl = rtl.Replace("/*IRQ_PORT*/", irq ? ",\n    output reg irq" : "")
            // IRQ 的末级只由逻辑区信号驱动，不把 RV32 的长复位路径引回中断输出。
            .Replace("/*IRQ_LOGIC*/", irq ? $"    initial irq = 0;\n    always @(posedge clk) irq <= {irqGate}|(status & 32'h{map!.InterruptMask:X8});\n" : "")
            // 页面和两组命中并行寄存，错误响应仍然是两拍。
            .Replace("/*MISS_REGS*/", splitError ? ", miss_lo, miss_hi" : "")
            .Replace("/*MISS_CAPTURE*/", narrow ? "" : splitError ?
                ";\n            miss_lo <= !(flag_q || (|word_q[7:0]));\n            miss_hi <= !(|word_q[WORDS-1:8])" :
                map == null || rangeCheck ? " || !valid_q" : " || !(flag_q || (|word_q))")
            .Replace("/*HRESP_ERROR*/", splitError ? "(error_q || (miss_lo && miss_hi))" : "error_q")
            .Replace("/*DECODE*/", "").Replace("/*END_DECODE*/", "")
            .Replace("/*STORAGE*/", "").Replace("/*END_STORAGE*/", "");
        // 宽状态总线与多个外设并存时，状态单独寄存再与两组字合并，
        // 防止状态源直接穿过整组读回多路器。保留原有等待拍数和状态采样时刻。
        var wideStatus = ips.Any(p => p.Settings != null && p.StatusBits().Skip(1).Any());
        var pair = !legacy && count >= 3 && (slots.Length + pwm.Length == count || wideStatus && slots.Length >= 2);
        if (wide)
        {
            // 每组最多四字，组选与状态在同一拍采样，末级仅合并有效组。保持原总线等待拍数。
            var readable = Enumerable.Range(0, count)
                .Where(i => map![i].Access != Ag32AhbAccess.WO && (stored & (1 << i)) == 0).ToArray();
            if (!legacy && readable.Length > 8 && used)
            {
                // 先配对全宽通用字，让窄外设的高位在组寄存器之前消除。
                readable = readable.OrderBy(i => layout.Owner(i) != null).ToArray();
            }
            // 超过八个读源后，让选通到组寄存器只经过一级 LUT4。写专用字不进入读回树。
            var groups = readable.Chunk(readable.Length > 8 || (!legacy && used && (busStore || readable.Length > 4)) ? 2 : 4).ToArray();
            var names = groups.Select((_, i) => $"group{i}").ToArray();
            var lines = groups.Select((g, i) => $"{names[i]} <= {string.Join(" | ", g.Select(k => $"read_word[{k}]"))};");
            var declarations = groups.Length == 0 ? "" : $"reg [31:0] {string.Join(", ", names)};";
            var sources = names.Append("read_q");
            var statusSource = "status_q ? status : 32'b0";
            if (stored != 0)
            {
                // 分组命中只用于具有独立本地控制路径的混挂设计，纯存储与旧包保持原网表。
                declarations += "\n" + StoreTemplate(map!, count, stored, storeRead, control, revision);
                // 双时钟读口先在 SYSCLK 采样，下一拍才与其他读源合并。
                // 复用原请求应答的等待时间，未初始化的字仍由 store_hit 屏蔽。
                // 串行响应已需要多组返回寄存器，复用互斥的 STATUS 寄存器节省触发器。
                if (storeRead == StoreRead.SharedStatus)
                {
                    statusSource = $"({statusSource}) | (store_hit ? store_q : 32'b0)";
                }
                else
                {
                    sources = sources.Append(storeRead == StoreRead.Sampled ? "(store_hit ? sampled : 32'b0)" : "(store_hit ? store_q : 32'b0)");
                }
            }
            rtl = rtl.Replace("/*MUX*/", declarations)
                .Replace("/*RETURN*/", string.Join("\n        ", lines
                    .Append($"read_q <= {statusSource};")
                    .Append($"if (phase[3]) hrdata <= {string.Join(" | ", sources)};")));
        }
        var upper = count == 3 ? "read_word[2]" : "read_word[2] | read_word[3]";
        // 提前一拍生成独热写使能，避免完成相位直接驱动多组高扇出时钟使能。
        var advance = busStore ? "phase[2] && store_wait ? phase : " : "";
        // 串行外设或 M9K 混挂时，状态清除与读回共用写数据。提前寄存清除位，
        // 避免 STATUS 译码直接跨到边沿保持触发器，仍在原完成拍生效。
        // 仅生成被实际消费的位，其余由综合器裁剪。状态字永远不会等待 M9K。
        var stageClear = !priorControl && (serial || isolate && busStore && used)
            && ips.Any(p => p.Kind is Edge or Ag32SoftIpKind.Encoder);
        // bank_resetn 与 clear_q 在同一沿采样。将复位移到寄存器之后，避免把
        // RV32 长路径引入每个 W1C 位的数据输入，中途复位仍在原拍屏蔽清除。
        var clear = !stageClear ? "    assign clear = (phase[3] && status_q && write_q) ? data_q : 32'b0;" :
            control is StoreControl.Local or StoreControl.Compact ?
            "    reg [31:0] clear_q = 0;\n    always @(posedge clk) clear_q <= phase[2] && status_q && write_q ? data_q : 32'b0;\n    assign clear = bank_resetn ? clear_q : 32'b0;" :
            "    reg [31:0] clear_q = 0;\n    always @(posedge clk) clear_q <= resetn && phase[2] && status_q && write_q ? data_q : 32'b0;\n    assign clear = clear_q;";
        // 地址捕获后 match_q 和 word_q 保持到下一笔传输。只在 phase[2] 使用等待信号，
        // 分开寄存页面、字号与完成状态，避免跨域应答和宽译码挤在同一拍的优先选择器上。
        var wait = splitWait ? "\n    reg store_page = 0, store_word = 0, store_done = 0;\n    wire store_wait = store_page && store_word && !store_done;" :
            busStore ? "\n    reg store_wait = 0;" : "";
        // 只有未被外设使用的 M9K 字才会停在 phase[2]。等待时保持字选，直到
        // phase[3] 才公布写脉冲和初始化标志，避免存储应答跨片控制每一位。
        return rtl.Replace("/*PWM_WORD_MASK*/", mask)
            .Replace("/*CLEAR_PATH*/", clear)
            .Replace("/*STORE_PORT*/", busStore ? "\n    input wire store_clk," : "")
            .Replace("/*ADVANCE*/", $"resetn ? {advance}{{phase[2:1], address_q}} : 3'b0")
            .Replace("/*COMMIT*/", wide ? wait + "\n    reg [WORDS-1:0] commit = 0;\n" +
                "    always @(posedge clk) commit <= phase[2] && " + (busStore && !splitWait ? "!store_wait && " : "") + "write_q ? selected : 0;" : "")
            .Replace("/*WORD_ENABLE*/", wide ? "commit[k]" : "phase[3] && selected[k] && write_q")
            .Replace("/*DATA_PHASE*/", !wide && (!pair || !used) ? "if (address_q) begin\n            data_q <= hwdata;" : """
                // AHB holds HWDATA throughout the wait states. Use the
                        // registered sample before completion, without distributing
                        // a combinational HREADY/HTRANS enable to all 32 bits.
                        data_q <= hwdata;
                        if (address_q) begin
                """)
            .Replace("/*SERIAL_PORTS*/", used ?
                ",\n    input wire [WORDS*32-1:0] responses,\n    output " + (localPost ? "wire" : "reg") + " [WORDS-1:0] posted" : "")
            .Replace("/*SERIAL_READ*/value", read)
            // 大量写脉冲共享一个有效位，RV32 的复位不再分别跨片驱动每一条写命令。
            .Replace("/*SERIAL_POST*/", localPost ? """

                    reg [WORDS-1:0] post_bits = 0;
                    reg post_valid = 0;
                    always @(posedge clk) begin
                        post_bits <= commit;
                        post_valid <= resetn && phase[3];
                    end
                    assign posted = post_valid ? post_bits : 0;
                """ : used ?
                "\n    initial posted = 0;\n    always @(posedge clk) posted <= " +
                (splitWait ? "resetn && bank_resetn && phase[3] ? commit : 0;" :
                    wide ? "resetn && bank_resetn ? commit : 0;" : "resetn && phase[3] && write_q ? selected : 0;") : "")
            .Replace("/*MUX*/", pair ? "reg [31:0] pair0, pair1;" : """
                reg [31:0] mux;
                    always @* begin
                        mux = status_q ? status : 32'b0;
                        for (i = 0; i < WORDS; i = i + 1) mux = mux | read_word[i];
                    end
                """)
            .Replace("/*RETURN*/", pair ? $$"""
                pair0 <= read_word[0] | read_word[1];
                        pair1 <= {{upper}};
                        read_q <= status_q ? status : 32'b0;
                        if (phase[3]) hrdata <= pair0 | pair1 | read_q;
                """ : "read_q <= mux;\n        if (phase[3]) hrdata <= read_q;");
    }

    // 只合并由通用字自身负责读回的存储。外设返回值、PWM 和状态镜像均保留独立通路。
    internal static bool UsesStore(Ag32SoftIp[] ips) =>
        ips.SingleOrDefault(p => p.IsExpandedBank) is { LogicOnly: false, Parameter: >= 8 } bank &&
        new Ag32RegisterBank(ips).StoreMask(bank) != 0;

    private int StoreMask(Ag32SoftIp bank)
    {
        if (bank.LogicOnly || bank.Parameter < 8)
        {
            return 0;
        }
        var map = bank.DecodeMap!;
        int mask = 0, count = 0;
        for (var i = 0; i < bank.Parameter; i++)

        {
            if (Owner(i) == null && map[i].Access == Ag32AhbAccess.RW)
            {
                mask |= 1 << i;
                count++;
            }
        }
        return count >= 8 ? mask : 0;
    }

    // 混挂时直接寄存能区分通用字的地址线，缩短译码路径。旧模板只用于匹配升级。
    // 纯存储或无法用 8 根地址线区分的稀疏布局，复用已有译码，按逻辑字号寻址。
    private static string StoreTemplate(Ag32AhbMap map, int count, int stored, StoreRead path, StoreControl control, Revision revision)
    {
        var priorStore = path == StoreRead.Legacy;
        var template = (priorStore ? Ag32SoftIpGenerator.Template("RegisterStoreLegacy.v") : Ag32BuiltInIp.Section(Registers, "store"))
            .Replace("/*MASK*/", $"16'h{stored:x4}").TrimEnd();
        var slots = Enumerable.Range(0, count).Where(i => (stored & (1 << i)) != 0).ToArray();
        // word_q 在地址阶段锁存，直至下一次传输才会改变。每两个有效位在单个
        // LUT4 内完成筛选，利用原有的 M9K 等待拍归并。只有完成地址、宽度和
        // 权限检查且真正发出请求后 issued 才为 1，地址别名不能使读回有效。
        var valid = "store_hit <= |(selected & initialized & STORED);";
        var declaration = "";
        if (path is StoreRead.Sampled or StoreRead.SharedStatus)
        {
            var pairs = slots.Chunk(2).ToArray();
            declaration = $"\n    reg [{pairs.Length - 1}:0] valid_pair;";
            valid = string.Join("\n        ", pairs.Select((pair, i) =>
                $"valid_pair[{i}] <= " + string.Join(" || ", pair.Select(k => $"(word_q[{k}] && initialized[{k}])")) + ";")
                .Append("store_hit <= issued && (|valid_pair);"));
            if (path == StoreRead.Sampled)
            {
                declaration += "\n    reg [31:0] sampled;";
                valid += "\n        sampled <= store_q;";
            }
        }
        // 只有完整译码通过且已发出的请求才会收到 store_done。word_q 在等待和
        // 完成拍均保持不变，可直接复用，省去存储字的 selected 和 commit 两级。
        // 本地写完成脉冲与 phase[3] 同拍，复位后由 bank_resetn 优先丢弃旧应答。
        var splitWait = control != StoreControl.Combined;
        var localPublish = control is StoreControl.Local or StoreControl.Compact;
        // 与 launch 同拍采入，避免跨域应答直接驱动整组数据的使能。store_idle 滞后一拍，
        // 发出后的第一拍由 issued 锁住，此后即使单拍复位清掉 issued 也要等应答返回。
        var bundleEnable = localPublish && revision == Revision.Current ? "store_idle && !issued" : "!busy";
        var complete = localPublish ?
            "initialized <= initialized | (word_q & STORED & {WORDS{store_publish}});\n" +
            "        store_publish <= phase[2] && store_done && writing;" :
            (splitWait ? "if (phase[3]) " : "") + "initialized <= initialized | (commit & STORED);";
        // 请求发出后的第一拍由 issued 屏蔽。复位冲刷流水线后，旧请求必须
        // 先排空才能再次启动。寄存空闲状态可切断 request 经 busy 的组合反馈。
        var launch = localPublish ?
            "\n    reg store_idle = 0;\n    (* keep *) wire launch = phase[2] && store_wait && !issued && store_idle;" :
            splitWait ? "\n    (* keep *) wire launch = phase[2] && store_wait && !issued && !busy;" : "";
        // 仅在全 RW 连续窗口内，合法地址排除 STATUS 和外设字后必定命中存储。
        // 选择扇入较少的一侧，空洞和访问权限由原有的正向字选判定。
        var storeWord = control == StoreControl.Compact && slots.Length > count - slots.Length + 1 ?
            "!flag_q && !(|(word_q & ~STORED))" : "|(word_q & STORED)";
        template = template.Replace("/*VALID_DECL*/", declaration).Replace("/*VALID_READ*/", valid)
            .Replace("/*PUBLISH_DECL*/", localPublish ? ", store_publish = 0" : "")
            .Replace("/*BUNDLE_ENABLE*/", bundleEnable)
            .Replace("/*STORE_COMPLETE*/", complete)
            .Replace("/*LOCAL_LAUNCH*/", launch)
            .Replace("/*LAUNCH*/", splitWait ? "launch" : "store_wait && !issued && !busy")
            .Replace("/*WAIT_DECODE*/", splitWait ?
                $"store_page <= &match_q;\n        store_word <= {storeWord};\n        " +
                (localPublish ? "store_idle <= !busy;\n        " : "") + "store_done <= issued && !busy;\n" :
                "if (phase[1]) store_wait <= (&match_q) && |(word_q & STORED);\n        else if (issued && !busy) store_wait <= 0;");
        if (slots.Length < count)
        {
            // 4 KiB 窗口有 10 根字地址线。枚举最多 45 对可同时省略的线，保证不同偏移不混叠。
            var varying = slots.Aggregate(0, (bits, i) => bits | (map[slots[0]].Offset ^ map[i].Offset)) >> 2;
            var keys = new HashSet<int>();
            for (var high = 9; high > 0; high--)

            {
                for (var low = high - 1; low >= 0; low--)
                {
                    var omit = (1 << high) | (1 << low);
                    keys.Clear();
                    if (!slots.All(i => keys.Add((map[i].Offset >> 2) & ~omit)))
                    {
                        continue;
                    }
                    var bits = Enumerable.Range(0, 10).Reverse().Where(i => (varying & ~omit & (1 << i)) != 0)
                        .Select(i => $"addr[{i + 2}]");
                    if (!priorStore)

                    {
                        return template.Replace("/*HIGH_BIT*/", "7").Replace("/*ADDR*/", "row")
                                                .Replace("/*INDEX*/", "if (address_q) row_q <= {" + string.Join(", ", bits) + "};")
                                                .Replace("/*LAST_ROW*/", "255");
                    }
                    return template.Replace("/*INDEX*/", """
                        // Read address sampled alongside the full decoder. Only an authorized
                        // one-hot selection may qualify a write or a read result.
                        reg [7:0] store_addr;
                        always @(posedge clk) if (address_q) begin
                            store_addr <= {/*LINES*/};
                        end
                    """).Replace("/*LINES*/", string.Join(", ", bits))
                        .Replace("/*LAST_ROW*/", "255").Replace("/*ROW*/", "store_addr");
                }
            }
        }
        if (!priorStore)

        {
            return template.Replace("/*HIGH_BIT*/", "3").Replace("/*ADDR*/", "{4'b0, row}")
                            .Replace("/*INDEX*/", """
                    row_q <= { |(word_q & 16'hff00), |(word_q & 16'hf0f0),
                                       |(word_q & 16'hcccc), |(word_q & 16'haaaa) };
                    """).Replace("/*LAST_ROW*/", "15");
        }
        return template.Replace("/*INDEX*/", """
                // word_q stays stable throughout the wait states. Encode the logical
                // word, never a truncated bus address (sparse offsets may alias).
                wire [7:0] store_addr = {4'b0, |(word_q & STORED & 16'hff00),
                    |(word_q & STORED & 16'hf0f0), |(word_q & STORED & 16'hcccc),
                    |(word_q & STORED & 16'haaaa)};
            """).Replace("/*LAST_ROW*/", "15").Replace("/*ROW*/", "store_addr[3:0]");
    }

    private static string Section(string rtl, string name)
    {
        var marker = $"/*{name}*/";
        return rtl[(rtl.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..rtl.IndexOf($"/*END_{name}*/", StringComparison.Ordinal)];
    }

    private static string Decode(Ag32AhbMap map, int count, bool rangeCheck, bool narrow)
    {
        // 将页面、传输宽度与低位译码并行寄存。权限在地址相位采样，非法访问不能产生写使能。
        var result = new StringBuilder();
        if (narrow)
        {
            // 两段页地址与访问条件并行比较，三路命中和独热字选恰好占一个 LUT4。
            result.AppendLine("            match_q[0] <= addr[28:18] == BASE[28:18];");
            result.AppendLine("            match_q[1] <= addr[17:7] == {BASE[17:12], 5'b0};");
            result.AppendLine($"            match_q[2] <= size_q == 3'd2 && addr[1:0] == 0 && addr[6:2] <= 5'd{count};");
        }
        else
        {
            result.AppendLine("            match_q[0] <= addr[28:21] == BASE[28:21];");
            result.AppendLine("            match_q[1] <= addr[20:12] == BASE[20:12];");
            result.AppendLine("            match_q[2] <= size_q == 3'd2 && addr[1:0] == 0;");
        }
        // 连续窗口最多 17 个字，页内上界也必须计入 match_q，才能同时保护
        // 外设写使能、STATUS 和 M9K 请求。通过范围检查后仅 0 和 16 低四位相同。
        string SelectWord(int offset) => !narrow ? $"addr[11:2] == 10'd{offset / 4}" : (offset / 4) switch
        {
            0 when count == 16 => "addr[6:2] == 5'd0",
            16 => "addr[6]",
            var index => $"addr[5:2] == 4'd{index}"
        };
        for (var i = 0; i < count; i++)
        {
            var access = map[i].Access switch
            {
                Ag32AhbAccess.WO => " && wr_q",
                Ag32AhbAccess.RO => " && !wr_q",
                _ => ""
            };
            result.AppendLine($"            word_q[{i}] <= {SelectWord(map[i].Offset)}{access};");
        }
        result.AppendLine($"            flag_q <= {SelectWord(map.StatusOffset)};");
        if (rangeCheck && !narrow)
        {
            // 最多 16 个通用字和一个状态字，末偏移为 count * 4。高低五位并行比较。
            result.AppendLine("            match_q[3] <= addr[11:7] == 0;");
            result.AppendLine($"            valid_q <= addr[6:2] <= 5'd{count};");
        }
        return result.ToString();
    }
}
