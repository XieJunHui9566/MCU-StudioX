namespace StudioX.Engine;

using System.Text;
using StudioX.Foundation;
using static Ag32SoftIpKind;

/// <summary>所有数值来自应用后的同一逻辑字表。供模型读取的内容不含包作者的源代码、标题或自由文本。</summary>
public static class Ag32IpSummary
{
    internal static Ag32IpEstimate Estimate(Ag32SoftIp[] ips, out IReadOnlyDictionary<string, Ag32IpEstimate> byInstance)
    {
        var store = Ag32RegisterBank.UsesStore(ips);
        var parts = new Dictionary<string, Ag32IpEstimate>(ips.Length);
        byInstance = parts;
        long lut = 0, ram = 0;
        int unknown = 0;
        var timers = new HashSet<(int, bool)>();
        int owners = ips.Sum(p => p.WordIndices.Count());
        foreach (var ip in ips)
        {
            if (ip.Definition.Layout is not { Resources: { } model } layout)
            {
                parts[ip.Name] = new(0, 0, 1);
                unknown++;
                continue;
            }
            var (beforeLut, beforeRam) = (lut, ram);
            void Add(Ag32IpResources resource)
            {
                long units = resource.Parameter is not { } parameter ? 0 :
                    ip.Settings is { } settings ? settings.Values[layout.Parameters.IndexOf(layout.Parameters.Single(p => p.Name == parameter))] :
                    Ag32BuiltInIp.Value(ip, parameter);
                if (resource.Scale == "bits")
                {
                    units = Math.Max(1, (int)Math.Ceiling(Math.Log2(Math.Max(1, units))));
                }
                if (ip.Kind == Registers)
                {
                    // 通用字与独占字的读回代价不同。共享 RAM 与计数时基均按实际实例数计入。
                    units -= owners;
                    lut += owners * resource.LutPerOwner;
                }
                lut += resource.Lut + units * resource.LutPerUnit;
                ram += resource.M9k + units * resource.M9kPerUnit;
            }
            Add(ip.Kind == Registers && store ? layout.AlternateResources! : model);
            if (ip.Kind == Pwm && timers.Add((ip.Parameter, ip.Center)))
            {
                Add(layout.AlternateResources!);
            }
            parts[ip.Name] = new(lut - beforeLut, ram - beforeRam, 0);
        }
        return new(lut, ram, unknown);
    }

    internal static string RegistersText(Ag32SoftIp[] ips)
    {
        if (ips.SingleOrDefault(p => p.Kind == Registers) is not { } bank)
        {
            return "";
        }
        var table = new Ag32RegisterBank(ips);
        var map = bank.Map ?? new Ag32AhbMap();
        var text = new StringBuilder();
        void Fields(string title, System.Collections.Immutable.ImmutableArray<Ag32IpField> fields)
        {
            if (fields.IsDefaultOrEmpty)
            {
                return;
            }
            text.Append(" " + title);
            foreach (var f in fields)
            {
                text.Append($" {f.Name}[{f.Lsb+f.Width-1}:{f.Lsb}]=0x{Ag32IpLayout.FieldMask(f):X}");
            }
        }
        text.AppendLine($"AHB SX_{bank.Name} BASE=0x{Ag32RegisterBank.Base} uint32_t STATUS=+0x{map.StatusOffset:X3} IRQ={map.Interrupt} MASK=0x{map.InterruptMask:X8}");
        for (int i = 0; i < bank.Parameter; i++)
        {
            var word = map[i];
            var owner = table.Owner(i);
            text.Append($"word{i} +0x{word.Offset:X3} {word.Access}");
            if (owner?.Settings is { } config)
            {
                var layout = owner.Package!.Layout!;
                var r = layout.Registers[config.Words.IndexOf(i)];
                var n = "SX_" + owner.Name;
                text.Append($" {owner.Name}.{r.Name} [{layout.Width(r.Width, config)}]");
                if (r.Access != Ag32AhbAccess.RO)
                {
                    text.Append($" {n}_Write_{r.Name}(value)");
                }
                if (r.Access != Ag32AhbAccess.WO)
                {
                    text.Append($" {n}_Read_{r.Name}(&value)");
                }
                if (r.Reset is uint reset)
                {
                    text.Append($" reset=0x{reset:X}");
                    foreach (var f in r.Fields)
                    {
                        text.Append($" {f.Name}[{f.Lsb+f.Width-1}:{f.Lsb}]=0x{Ag32IpLayout.FieldMask(f):X}");
                    }
                }
            }
            else if (owner?.Definition.Layout is { Binding: not null } native)
            {
                var reg = native.Registers.Single();
                text.Append($" {owner.Name}.{reg.Name} {native.Id} reset=0x{reg.Reset:X}");
                Fields(reg.WriteFields.IsDefault ? "RW" : "R", reg.Fields);
                Fields("W", reg.WriteFields);
                if (owner.Kind == Spi)
                {
                    text.Append($" bits={owner.Parameter}");
                }
                if (owner.Kind == OneWire)
                {
                    text.Append($" spu={(owner.StrongPullup ? 1 : 0)}");
                }
            }
            else
            {
                text.Append(owner == null ? $" SX_{bank.Name}" : $" {owner.Name} {owner.Kind}");
            }
            text.AppendLine();
        }
        foreach (var ip in ips)
        {
            if (ip.Kind == Ag32SoftIpKind.Encoder)
            {
                text.Append(ip.Name);
                Fields("STATUS", ip.Definition.Layout!.StatusFields);
                Fields("COMMAND", ip.Definition.Layout.CommandFields);
                text.AppendLine();
            }
            if (ip.Settings?.WindowOffset is int offset)

            {
                text.AppendLine($"{ip.Name} BASE=0x{Ag32AhbMap.AddressHex(offset)} bytes={ip.Package!.Layout!.WindowBytes}");
            }
            foreach (var (bit, signal) in ip.StatusBits())
            {
                text.AppendLine($"STATUS[{bit}] {signal} {(ip.Kind == Edge ? "W1C" : "RO")}");
            }
            if (ip.Kind == Pwm)
            {
                text.AppendLine($"STATUS[{ip.PwmFaultBit}] {ip.Name}.fault RO");
            }
        }
        return text.ToString();
    }

    public static async Task<string> ReadAppliedAsync(string root, CancellationToken token = default)
    {
        var project = await ProjectService.ReadAsync(root, token);
        if (project.Logic == null || project.PinMapping == null)
        {
            return "";
        }
        var path = PathBoundary.Resolve(root, project.Logic.PinMapFile);
        if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024)
        {
            return "";
        }
        var source = await File.ReadAllBytesAsync(path, token);
        if (!Ag32SoftIpDesign.Present(source))
        {
            return "";
        }
        var ips = Ag32SoftIpDesign.Read(source);
        var verilog = PathBoundary.Resolve(root, project.Logic.VerilogFile);
        if (new FileInfo(verilog).Length > 2 * 1024 * 1024)
        {
            return "";
        }
        Ag32SoftIpGenerator.Strip(await File.ReadAllTextAsync(verilog, token), ips);
        return RegistersText(ips);
    }
}
