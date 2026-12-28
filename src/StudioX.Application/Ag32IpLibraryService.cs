namespace StudioX.Application;

using StudioX.Engine;

public sealed class Ag32IpLibraryService(string dataDirectory)
{
    private readonly Ag32IpVersions library = new(dataDirectory);
    public (string Id, string Version)[] List() => library.List();
    public Task<Ag32IpPackage> ReadAsync(string id, string version, CancellationToken token = default) => library.ReadAsync(id, version, token);
    public Task StoreAsync(Ag32IpPackage package, CancellationToken token = default) => library.StoreAsync(package, token);
    public static Task<string> ExportAsync(Ag32IpPackage package, string parent, CancellationToken token = default) => Ag32IpVersions.ExportAsync(package, parent, token);
    public static Ag32IpLayout[] Templates() => Ag32IpAuthoring.Templates();
    public static string Manifest(Ag32IpLayout layout) => Ag32IpAuthoring.Manifest(layout);
    public static Ag32IpPackage Create(string? template, string id, string title, string version, int[] values) =>
        template == null && values.Length == 4
            ? Ag32IpAuthoring.RegisterBank(id, title, version, values[0], values[1], values[2], values[3])
            : Ag32IpAuthoring.Create(template ?? "", id, title, version, values);

    public static (Ag32SoftIp[] Design, string Summary) PreviewChange(Ag32PinPlanSnapshot snapshot, Ag32InterconnectLink[] links,
        Ag32SoftIp[] design, Ag32IpPackage candidate)
    {
        var next = Ag32IpVersions.Switch(design, candidate);
        var preview = Ag32PinPlanningService.PreviewSoftIp(snapshot, links, next);
        var instances = design.Where(p => p.Package?.Descriptor.Id == candidate.Descriptor.Id).ToArray();
        var old = instances[0].Package!;
        var direction = Version.Parse(candidate.Descriptor.Version) > Version.Parse(old.Descriptor.Version) ? "升级" : "回退";
        var changes = new List<string>();
        if (old.Layout != candidate.Layout)
        {
            changes.Add("ip.json");
        }
        if (old.Verilog != candidate.Verilog)
        {
            changes.Add("core.v");
        }
        if (old.Driver != candidate.Driver)
        {
            changes.Add("driver.h.in");
        }
        if (old.Bench != candidate.Bench)
        {
            changes.Add("tb.v");
        }
        var summary = $"{direction} {old.Descriptor.Id}　{old.Descriptor.Version} → {candidate.Descriptor.Version}\n" +
            $"涉及 {instances.Length} 个实例　{string.Join("、", instances.Select(p => p.Name))}\n" +
            $"文件变化　{string.Join("、", changes)}\n保留现有参数、端口连线和寄存器地址。功能变化需核对源码。\n" +
            $"整机预估　{preview.Estimate.Lut} LUT · {preview.Estimate.M9k} M9K" +
            (preview.Estimate.Unknown > 0 ? $" · 另有 {preview.Estimate.Unknown} 个未估算" : "");
        return (next, summary);
    }

    public static string Describe(Ag32IpPackage package)
    {
        var layout = package.Layout!;
        var config = layout.Defaults();
        var model = layout.Resources!;
        long units = model.Parameter == null ? 0 : layout.Parameters.Single(p => p.Name == model.Parameter).DefaultValue;
        string Port(Ag32IpPort p) => $"{p.Name}[{layout.Width(p.Width, config)}]" + (p.Interrupt ? " IRQ" : "");
        var rows = new List<string> { $"{layout.Title} · {layout.Id}  {layout.Version} · 格式 3" };
        if (layout.Parameters.Length > 0)
        {
            rows.Add("参数　" + string.Join("、", layout.Parameters.Select(p => $"{p.Name}={p.DefaultValue}")));
        }
        if (layout.Inputs.Length > 0)
        {
            rows.Add("输入　" + string.Join("、", layout.Inputs.Select(Port)));
        }
        if (layout.Outputs.Length > 0)
        {
            rows.Add("输出　" + string.Join("、", layout.Outputs.Select(Port)));
        }
        if (layout.HasRegisterWindow)
        {
            rows.Add($"AHB 窗口 {layout.WindowBytes} 字节 · 占用 {layout.Registers.Length}/{Ag32AhbMap.MaxWords} 个共享字");
            rows.AddRange(layout.Registers.OrderBy(r => r.Offset).Select(r =>
                $"  +0x{r.Offset:X3}　{r.Access}　{r.Name}[{layout.Width(r.Width, config)}]　复位 0x{r.Reset:X}"));
        }
        rows.Add($"模块预估　{model.Lut + units * model.LutPerUnit} LUT · {model.M9k + units * model.M9kPerUnit} M9K，不含共享总线");
        return string.Join("\n", rows);
    }
}
