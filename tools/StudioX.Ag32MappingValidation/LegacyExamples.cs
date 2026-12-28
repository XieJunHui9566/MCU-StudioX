using StudioX.Engine;

// 保持旧工程布局和验证向量不变，包括格式 1 的单字接口和格式 2 的散布偏移。
internal static class LegacyExamples
{
    private static Ag32IpPackage Load(string name) =>
        Ag32IpPackage.ImportAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", name, "ip.json")).GetAwaiter().GetResult();

    public static Ag32SoftIp[] SharedBankExample()
    {
        var meter = PeakExample()[0];
        var map = new Ag32AhbMap { Interrupt = 2, InterruptMask = 0xc0000000u };
        foreach (var start in new[] { 1, 5 })

        {
            foreach (var (i, register) in meter.Package!.Layout!.Registers.Index())

            {
                map = map.WithWord(start + i, map[start + i] with
                {
                    Access = register.Access
                });
            }
        }
        return [
            meter with { Name = "left", Settings = new([8, 8], ["regs.0.0", "regs.0.8", "regs.0.31"], ["status.0", "local"], [1, 2, 3]) },
            meter with { Name = "right", Settings = new([8, 8], ["regs.4.0", "regs.4.8", "regs.4.31"], ["status.8", "local"], [5, 6, 7]) },
            new("event1", Ag32SoftIpKind.Edge, "left.alarm", 1, "status.30"),
            new("event2", Ag32SoftIpKind.Edge, "right.alarm", 1, "status.31"),
            new("regs", Ag32SoftIpKind.Registers, "AHB", 8, "local") { Map = map }
        ];
    }

    public static Ag32SoftIp[] PeakExample()
    {
        var package = Load("peak_monitor");
        return [
            new("meter", Ag32SoftIpKind.Open, "ports", 0, "local")
            {
                Package = package,
                Settings = new([12, 12], ["regs.0.0", "regs.0.16", "regs.0.31"], ["status.0", "local"], [1, 3, 2])
            },
            new("event1", Ag32SoftIpKind.Edge, "meter.alarm", 1, "status.31"),
            new("regs", Ag32SoftIpKind.Registers, "AHB", 4, "local")
            {
                Map = new()
                {
                    Word0 = new(0x20), Word1 = new(0x44, Ag32AhbAccess.WO), Word2 = new(0xfc, Ag32AhbAccess.RO),
                    Word3 = new(0x2c), StatusOffset = 0x80, Interrupt = 2, InterruptMask = 0x80000000u
                }
            }
        ];
    }

    public static Ag32SoftIp[] CounterExample()
    {
        var package = Load("pulse_counter");
        return [
            new("count", Ag32SoftIpKind.Open, "regs.1.0", 12, "local") { Package = package, Word = 3 },
            new("hit", Ag32SoftIpKind.Edge, "count.out", 1, "status.31"),
            new("regs", Ag32SoftIpKind.Registers, "AHB", 4, "local")
            {
                Map = new()
                {
                    Word0 = new(0x3c0), Word1 = new(0x44, Ag32AhbAccess.WO), Word2 = new(0xffc, Ag32AhbAccess.RO),
                    Word3 = new(0x2c), StatusOffset = 0x80, Interrupt = 2, InterruptMask = 0x80000000u
                }
            }
        ];
    }
}
