namespace StudioX.Engine;

/// <summary>GD32 Embedded Builder 1.5.13 的器件构建约束。硬件操作还需独立核对驱动与实物身份。</summary>
internal sealed record VendorGdTarget(string Series, string Core, string? Fpu, uint FlashKiB, uint RamKiB,
    string Startup, string[] Symbols)
{
    private static readonly Dictionary<string, VendorGdTarget> Catalog = CreateCatalog();
    internal static IEnumerable<string> Models => Catalog.Keys;

    internal static VendorGdTarget? Find(string id) => Catalog.GetValueOrDefault(id);

    // GD32F30x_DFP 的 Dname 截止到封装和容量，例如 GD32F303ZE。只有全部订货后缀都指向
    // 同一份存储、启动及宏定义时才共用硬件参数，不补造 T6，也不将短名用作 GD32EB 的 MCUPartNo。
    internal static VendorGdTarget? FindMdk(string id)
    {
        if (id.Length != 10 || !id.StartsWith("GD32F30", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        VendorGdTarget? match = null;
        foreach (var (part, target) in Catalog)
        {
            if (part.Length != 12 || !part.StartsWith(id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (target.Series != "GD32F30x" || match != null && match != target)
            {
                return null;
            }
            match = target;
        }
        return match;
    }

    // GD32EB mcu_selector.xml 分别列出 RAM 总量、链接用 LDRAM 和 ENVM。
    // G5x3 的启动文件清零整个连续区，只有链接脚本单列 TCMSRAM 时才需要剔除别名。
    // F527 启动文件先单独清零 TCM，再按总量减 64 KiB 清零主区，不存在该连续映射。
    internal VendorTcmLayout? Tcm => this switch
    {
        { Series: "GD32F527" } => new(RamKiB - 64, 0x10000000, 64, "TCMRAM", false),
        { Series: "GD32G5x3", Symbols: ["GD32G533"], RamKiB: 64 } => new(44, 0x10000000, 20, "TCMSRAM", true),
        { Series: "GD32G5x3", Symbols: ["GD32G553"], RamKiB: 128 } => new(96, 0x10000000, 32, "TCMSRAM", true),
        _ => null
    };

    internal bool MatchesRam(uint bytes) => Tcm is { } layout
        ? bytes == layout.MainKiB * 1024 || layout.ContiguousAlias && bytes == RamKiB * 1024
        : bytes == RamKiB * 1024;

    private static Dictionary<string, VendorGdTarget> CreateCatalog()
    {
        var targets = new Dictionary<string, VendorGdTarget>(StringComparer.OrdinalIgnoreCase);
        void Add(string series, string core, string? fpu, uint flash, uint ram, string startup, string[] symbols, string ids)
        {
            var target = new VendorGdTarget(series, core, fpu, flash, ram, startup, symbols);
            foreach (var id in ids.Split(' '))
            {
                targets.Add(id, target);
            }
        }

        // 来自各系列 GDProject_Public/mcu_selector.xml（202612010607）中同时启用器件支持与代码生成的记录。
        // 同容量、同系列的封装仍可能有不同的 RAM 或启动文件，保留完整后缀并逐个匹配。
        Add("GD32C2x1", "cortex-m23", null, 32, 12, "startup_gd32c231_221.S", ["GD32C231"],
            "GD32C231C6T6 GD32C231C6U6 GD32C231F6P6TR GD32C231F6V6TR GD32C231G6U6TR GD32C231K6T6 GD32C231K6U6");
        Add("GD32C2x1", "cortex-m23", null, 64, 12, "startup_gd32c231_221.S", ["GD32C231"],
            "GD32C231C8T6 GD32C231C8U6 GD32C231F8P6TR GD32C231F8V6TR GD32C231G8U6TR GD32C231K8T6 GD32C231K8U6");
        Add("GD32C2x1", "cortex-m23", null, 64, 8, "startup_gd32c231_221.S", ["GD32C221"],
            "GD32C221C8T6 GD32C221F8P6TR GD32C221K8U6");
        Add("GD32E53x", "cortex-m33", "fpv5-sp-d16", 512, 192, "startup_gd32e53x.S", ["GD32E53X", "GD32E535"],
            "GD32E535CEO6 GD32E535CEO7 GD32E535CET6 GD32E535CET7 GD32E535CEY7TR GD32E535MEY6TR GD32E535MEY7TR GD32E535REL6 GD32E535REL7 GD32E535RET6 GD32E535RET7 GD32E535VEH6 GD32E535VEH7 GD32E535VET6 GD32E535VET7");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 1024, 96, "startup_gd32f30x_cl.S", ["GD32F30X_CL"],
            "GD32F305RGT6 GD32F305VGT6 GD32F305ZGT6 GD32F307RGT6 GD32F307VGT6 GD32F307ZGT6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 128, 64, "startup_gd32f30x_cl.S", ["GD32F30X_CL"],
            "GD32F305RBT6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 256, 96, "startup_gd32f30x_cl.S", ["GD32F30X_CL"],
            "GD32F305RCT6 GD32F305VCT6 GD32F305ZCT6 GD32F307RCT6 GD32F307VCT6 GD32F307ZCT6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 512, 96, "startup_gd32f30x_cl.S", ["GD32F30X_CL"],
            "GD32F305RET6 GD32F305VET6 GD32F305ZET6 GD32F307RET6 GD32F307VET6 GD32F307ZET6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 128, 32, "startup_gd32f30x_hd.S", ["GD32F30X_HD"],
            "GD32F303CBT6 GD32F303RBT6 GD32F303VBT6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 256, 48, "startup_gd32f30x_hd.S", ["GD32F30X_HD"],
            "GD32F303CCT6 GD32F303RCT6 GD32F303VCT6 GD32F303ZCT6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 512, 64, "startup_gd32f30x_hd.S", ["GD32F30X_HD"],
            "GD32F303CET6 GD32F303RET6 GD32F303VET6 GD32F303ZET6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 1024, 96, "startup_gd32f30x_xd.S", ["GD32F30X_XD"],
            "GD32F303CGT6 GD32F303RGT6 GD32F303VGT6 GD32F303ZGT6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 2048, 96, "startup_gd32f30x_xd.S", ["GD32F30X_XD"],
            "GD32F303RIT6 GD32F303VIT6 GD32F303ZIT6");
        Add("GD32F30x", "cortex-m4", "fpv4-sp-d16", 3072, 96, "startup_gd32f30x_xd.S", ["GD32F30X_XD"],
            "GD32F303RKT6 GD32F303VKT6 GD32F303ZKT6");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 1024, 128, "startup_gd32f50x.S", ["GD32F50X", "GD32F502"],
            "GD32F502CGT6 GD32F502RGL6 GD32F502RGO6 GD32F502RGT6 GD32F502VGT6");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 1024, 128, "startup_gd32f50x.S", ["GD32F50X", "GD32F503"],
            "GD32F503CGO6 GD32F503CGO7 GD32F503CGT6 GD32F503CGT7 GD32F503RGL6 GD32F503RGL7 GD32F503RGO6 GD32F503RGO7 GD32F503RGT6 GD32F503RGT7 GD32F503VGT6 GD32F503VGT7");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 1024, 192, "startup_gd32f50x.S", ["GD32F50X", "GD32F505"],
            "GD32F505CGO7 GD32F505CGT7 GD32F505RGL7 GD32F505RGO7 GD32F505RGT7 GD32F505VGT7");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 1024, 64, "startup_gd32f50x.S", ["GD32F50X", "GD32F502"],
            "GD32F502CGO6");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 128, 64, "startup_gd32f50x.S", ["GD32F50X", "GD32F502"],
            "GD32F502CBT6 GD32F502KBU6 GD32F502RBT6");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 256, 64, "startup_gd32f50x.S", ["GD32F50X", "GD32F502"],
            "GD32F502CCO6 GD32F502CCT6 GD32F502KCU6 GD32F502RCL6 GD32F502RCO6 GD32F502RCT6 GD32F502VCT6");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 256, 64, "startup_gd32f50x.S", ["GD32F50X", "GD32F503"],
            "GD32F503CCO6 GD32F503CCO7 GD32F503CCT6 GD32F503CCT7 GD32F503KCU6 GD32F503KCU7 GD32F503RCL6 GD32F503RCL7 GD32F503RCO6 GD32F503RCO7 GD32F503RCT6 GD32F503RCT7 GD32F503VCT6 GD32F503VCT7");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 512, 128, "startup_gd32f50x.S", ["GD32F50X", "GD32F505"],
            "GD32F505CET7 GD32F505RET7 GD32F505VET7");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 512, 64, "startup_gd32f50x.S", ["GD32F50X", "GD32F502"],
            "GD32F502CEO6 GD32F502CET6 GD32F502KEU6 GD32F502REL6 GD32F502REO6 GD32F502RET6 GD32F502VET6");
        Add("GD32F50x", "cortex-m33", "fpv5-sp-d16", 512, 64, "startup_gd32f50x.S", ["GD32F50X", "GD32F503"],
            "GD32F503CEO6 GD32F503CEO7 GD32F503CET6 GD32F503CET7 GD32F503KEU6 GD32F503KEU7 GD32F503REL6 GD32F503REL7 GD32F503REO6 GD32F503REO7 GD32F503RET6 GD32F503RET7 GD32F503VET6 GD32F503VET7");
        Add("GD32F527", "cortex-m33", "fpv5-sp-d16", 4096, 1088, "startup_gd32f527.S", ["GD32F527"],
            "GD32F527IMK7 GD32F527IMT7 GD32F527RMT7 GD32F527VMT7 GD32F527ZMT7");
        Add("GD32F527", "cortex-m33", "fpv5-sp-d16", 7680, 576, "startup_gd32f527.S", ["GD32F527"],
            "GD32F527ISK7 GD32F527IST7 GD32F527RST7 GD32F527VST7 GD32F527ZST7");
        Add("GD32G5x3", "cortex-m33", "fpv5-sp-d16", 256, 64, "startup_gd32g5x3.S", ["GD32G533"],
            "GD32G533CCT7 GD32G533MCT7 GD32G533RCH3 GD32G533RCT7");
        Add("GD32G5x3", "cortex-m33", "fpv5-sp-d16", 512, 128, "startup_gd32g5x3.S", ["GD32G553"],
            "GD32G553CET3 GD32G553CET7 GD32G553CEU3 GD32G553CEU7 GD32G553MET3 GD32G553MET7 GD32G553MEY7TR GD32G553QET3 GD32G553QET7 GD32G553RET3 GD32G553RET7 GD32G553VET3 GD32G553VET7");
        return targets;
    }
}
