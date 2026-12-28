namespace StudioX.Engine;

using StudioX.Engine.Hdl;
using StudioX.Foundation;

/// <summary>只仿真当前实例的核和自检，用户的 testbench、仿真配置和上一次波形均保持不变。</summary>
public static class Ag32IpSelfTest
{
    /// <summary>在空白配置中检查开放包，不占用当前工程的总线、引脚或仿真设置。</summary>
    public static async Task<int> CheckPackageAsync(ToolsetCatalog tools, string root, Ag32IpPackage package,
        IProgress<string>? progress = null, CancellationToken token = default, Ag32SoftIp[]? design = null)
    {
        token.ThrowIfCancellationRequested();
        if (package.Layout is not { FormatVersion: 3, Binding: null } layout)

        {
            throw Ag32SoftIpDesign.Error("请选择格式 3 的开放包。专用包请在画布上选择实例运行自检。");
        }
        package.Validate();
        var bank = new Ag32SoftIp("regs", Ag32SoftIpKind.Registers, "AHB", 1, "local");
        if (!layout.TryBind(bank, [bank], out var defaults, out var mapped))

        {
            throw Ag32SoftIpDesign.Error("空白设计无法分配该包的 AHB 窗口、权限或中断位。");
        }

        // 每次单独改变一个参数，再检查共同极值。最多 8 个参数、19 组，固定值去重。
        var cases = new List<Ag32IpSettings> { defaults };
        for (var i = 0; i < layout.Parameters.Length; i++)
        {
            var p = layout.Parameters[i];
            cases.Add(defaults with
            {
                Values = defaults.Values.SetItem(i, p.Minimum)
            });
            cases.Add(defaults with
            {
                Values = defaults.Values.SetItem(i, p.Maximum)
            });
        }
        cases.Add(defaults with
        {
            Values = [.. layout.Parameters.Select(p => p.Minimum)]
        });
        cases.Add(defaults with
        {
            Values = [.. layout.Parameters.Select(p => p.Maximum)]
        });
        // 版本切换还要覆盖已经接线的参数组合。只取数值，不把工程里的地址、端口或源码带进隔离自检。
        foreach (var ip in design ?? [])

        {
            if (ip.Package == package && ip.Settings is { } actual)

            {
                cases.Add(defaults with
                {
                    Values = actual.Values
                });
            }
        }
        var tests = cases.Distinct().ToArray();
        for (var i = 0; i < tests.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var config = tests[i];
            var label = $"{layout.Id} {i + 1}/{tests.Length} " +
                string.Join(", ", layout.Parameters.Select((p, n) => $"{p.Name}={config.Values[n]}"));
            progress?.Report(label);
            // 位宽可能越过 MCU 的 8 位端口上限。这里只验证核，输入不占用工程 GPIO。
            var ip = new Ag32SoftIp("probe", Ag32SoftIpKind.Open, "ports", 0, "local")
            {
                Package = package,
                Settings = config with { Sources = [.. layout.Inputs.Select(_ => "zero")] }
            };
            Ag32SoftIp[] probe = layout.HasRegisterWindow ? [mapped, ip] : [ip];
            try
            {
                Ag32SoftIpDesign.Validate(probe);
                _ = Ag32SoftIpGenerator.Header(probe);
                await RunAsync(tools, root, ip, token, probe);
            }
            catch (StudioXException ex)
            {
                throw new StudioXException(ex.Code, $"{label}\n{ex.Message}", ex);
            }
        }
        return tests.Length;
    }

    public static async Task<HdlWaveform> RunAsync(ToolsetCatalog tools, string root, Ag32SoftIp ip, CancellationToken token = default,
        Ag32SoftIp[]? design = null)
    {
        string core, bench;
        string[]? signals = null;
        var native = ip.Kind != Ag32SoftIpKind.Open;
        if (native)
        {
            Ag32BuiltInIp.ValidateInstance(ip);
            (core, bench) = Native(ip, design ?? [ip]);
            var record = bench.Split('\n').FirstOrDefault(l => l.TrimStart().StartsWith("// record ", StringComparison.Ordinal));
            signals = record?.Trim()[10..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            if (ip.Package is not { Layout: { FormatVersion: 3 } layout } package || ip.Settings is not { } settings)

            {
                throw Ag32SoftIpDesign.Error("请选择带自检的格式 3 模块。");
            }
            package.Validate();
            settings.Validate(layout);
            core = package.Verilog;
            bench = Ag32IpTemplates.Bench(package, settings);
        }
        using var sandbox = new ToolWorkspace();
        var dir = sandbox.DirectoryPath;
        Directory.CreateDirectory(Path.Combine(dir, ".studiox"));
        File.Copy(PathBoundary.Resolve(root, ".studiox/project.json"), Path.Combine(dir, ".studiox/project.json"));
        await File.WriteAllTextAsync(Path.Combine(dir, "core.v"), core, token);
        await File.WriteAllTextAsync(Path.Combine(dir, "tb.v"), bench, token);
        var result = await new HdlSimulationEngine(tools).RunAsync(dir,
            new(1, ["core.v"], [], [], "tb.v", "tb_ip", native ? 120_000_000 : 100_000, native ? 180 : 15)
            {
                WaveformSignals = signals
            }, token);
        var log = await File.ReadAllTextAsync(result.LogPath, token);
        if (result.ReachedTimeLimit || !log.Split('\n').Any(s => s.Trim() == "STUDIOX_IP_PASS") ||
            result.Waveform.Signals.Length == 0 || result.Waveform.EndTick <= 0)

        {
            throw Ag32SoftIpDesign.Error($"自检未完成、没有波形或未报告通过。\n{log}");
        }
        return result.Waveform;
    }

    private static (string Core, string Bench) Native(Ag32SoftIp ip, Ag32SoftIp[] design)
    {
        var package = ip.Definition;
        var bench = "`timescale 1ns/1ps\n" + package.Bench;
        foreach (var p in package.Layout!.Parameters)

        {
            bench = bench.Replace("{{" + p.Name + "}}", Ag32BuiltInIp.Value(ip, p.Name).ToString());
        }
        var core = Ag32BuiltInIp.Core(ip.Kind);
        switch (ip.Kind)
        {
            case Ag32SoftIpKind.OneWire:
                core = Ag32OneWireIp.Module(core, ip.StrongPullup);
                bench = bench.Replace("{{MODULE}}", ip.StrongPullup ? "sx_ip_onewire_power" : "sx_ip_onewire");
                break;
            case Ag32SoftIpKind.Spi or Ag32SoftIpKind.Uart485:
                Ag32SerialIp.Validate(ip);
                bench = bench.Replace("{{WIDTH}}", Ag32SerialIp.TimerWidth(ip).ToString());
                break;
            case Ag32SoftIpKind.Encoder when ip.Divider is not (1 or 16 or 256 or 4096):
            case Ag32SoftIpKind.Pwm when ip.DeadTicks >= ip.Parameter:
                throw Ag32SoftIpDesign.Error("请检查编码器分频或 PWM 死区。");
            case Ag32SoftIpKind.Registers:
                if (!design.Contains(ip))
                {
                    throw Ag32SoftIpDesign.Error("请选择当前设计中的 AHB 从端。");
                }
                Ag32SoftIpDesign.Validate(design);
                core = Ag32RegisterBank.Template(core, design);
                bench = RegisterBench(ip, design, bench);
                break;
        }
        return (core, bench);
    }

    // 使用画布的实际译码、权限和存储选择。外设读回接固定测试值，不模拟外设本身。
    private static string RegisterBench(Ag32SoftIp ip, Ag32SoftIp[] design, string bench)
    {
        var words = new Ag32RegisterBank(design);
        var map = ip.Map ?? new Ag32AhbMap();
        var ports = Ag32RegisterBank.UsesStore(design) ? ",.store_clk(store_clk)" : "";
        if (design.Any(p => p.UsesMailbox))
        {
            ports += ",.posted(posted),.responses({N{32'h23456789}})";
        }
        if (map.Interrupt >= 0)
        {
            ports += ",.irq(irq)";
        }
        // 全部写完再回读，避免两个稀疏偏移误选同一物理行时写后立即读仍能通过。
        var writes = new List<string>();
        var reads = new List<string>();
        var resets = new List<string>();
        var mailbox = 0;
        int? abortOffset = null;
        for (var i = 0; i < ip.Parameter; i++)
        {
            var word = map[i];
            var owner = words.Owner(i);
            var value = owner == null ? 0x12345678u ^ ((uint)i * 0x01010101u) : 0x12345678u;
            var expected = owner switch
            {
                { UsesMailbox: true } => "23456789",
                { Kind: Ag32SoftIpKind.Pwm } => "00005678",
                _ when word.Access == Ag32AhbAccess.RO => "53ac0101",
                _ => value.ToString("x8")
            };
            var writable = word.Access != Ag32AhbAccess.RO;
            var mask = owner is { UsesMailbox: true } ? 1 << i : 0;
            mailbox |= mask;
            if (writable && (abortOffset == null || mask != 0))
            {
                abortOffset = word.Offset;
            }
            var write = $"access_word(12'h{word.Offset:X3},1,{(writable ? 0 : 1)},32'h{value:x8},16'h{(writable ? mask : 0):x4});";
            writes.Add(write);
            if (writable && mask != 0)
            {
                // 只有有效写才能产生单拍 post，同值重写也要再次触发。窄写绝不能触发外设。
                writes.Add(write);
                writes.Add($"size=1; access_word(12'h{word.Offset:X3},1,1,0,0); size=2;");
                var reset = owner!.Settings is { } cfg ? owner.Package!.Layout!.Registers[cfg.Words.IndexOf(i)].Reset ?? 0u : 0u;
                resets.Add($"if(words[{i*32}+:32]!==32'h{reset:x8}) $fatal(1,\"reset word {i}\");");
            }
            reads.Add($"access_word(12'h{word.Offset:X3},0,{(word.Access == Ag32AhbAccess.WO ? 1 : 0)},32'h{expected},0);");
        }
        return bench.Replace("{{BASE}}", Ag32RegisterBank.Base).Replace("{{STATUS}}", map.StatusOffset.ToString("X3"))
            .Replace("{{MAILBOX}}", $"16'h{mailbox:x4}").Replace("{{ABORT}}", (abortOffset ?? map.StatusOffset).ToString("X3"))
            .Replace("{{RESET_CHECKS}}", string.Join("\n        ", resets))
            .Replace("{{PORTS}}", ports).Replace("{{CHECKS}}", string.Join("\n        ", writes.Concat(reads)));
    }
}
