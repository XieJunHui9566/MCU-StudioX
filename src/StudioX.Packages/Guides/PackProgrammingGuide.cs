namespace StudioX.Packages;

using System.Text;

/// <summary>按清单中实际存在的模板分组，共享一份包级指南。不会改写已索引的 SDK。</summary>
internal sealed class PackProgrammingGuide
{
    internal const string FileName = "agent-guide.md";
    internal const int MaxBytes = 3072;
    private readonly string heading;
    private readonly string targets;
    private readonly string family;
    private readonly Dictionary<string, string> libraries;

    private const string Checks = """
        ## 编写与检查
        - 从工程入口追踪初始化顺序，先搜索已有驱动、引脚配置和中断实现，复用工程约定。核对实际板卡原理图、时钟源及准确封装，不能从系列名确定引脚。
        - 轮询要有超时和可报告的错误。中断只做必要的状态处理，耗时工作交给主循环或任务。多处共享的数据要明确所有权，volatile 不能替代同步。
        - 以当前工程的构建日志、链接结果或解释器诊断检查改动，区分编译结果与实板现象。此文件只提供编程参考，不授予硬件操作权限。
        """;

    private const string GenericFamily = """
        ## 器件与工具链
        从工程配置确认准确器件、工具链和模板。在器件包清单的 devices 中定位相同 id，查看 defines、includeDirectories、sources 和模板的 build 增量。宏、启动文件和链接脚本应来自同一目标。容量、外设实例和中断向量以该型号资料为准，板级接线另行核实。
        """;

    private const string GenericLibrary = """
        在 templates 中定位所选 id，沿 entryFile 和 files 映射找到工程实际入口。用已有调用点和当前库头文件核对函数签名、返回值、句柄生命周期及初始化前提。先完成单个外设的初始化、一次有界收发和错误处理，再接入异步流程。不要把相邻系列的例程或另一版 SDK 的接口直接拼进工程。新增源文件时检查是否已被构建系统收录，避免同时编译两个启动入口或两份中断实现。
        """;

    private const string ZephyrLibrary = """
        Zephyr 工程从 src/main.c、prj.conf、CMakeLists.txt 和板级 DTS 入手。先核对 board target、板级修订和设备树节点的 status、别名及 GPIO 极性。驱动功能通过 Kconfig 启用，新增源文件在应用的 CMake 中登记。用设备前先检查就绪状态和返回值，线程等待用内核接口。避免直接改生成的设备树或复用裸机中断入口。
        """;

    private PackProgrammingGuide(string id, string version, IEnumerable<string> devices, string family,
        Dictionary<string, string> libraries)
    {
        PackValidator.Token(id);
        PackValidator.Version(version);
        heading = $"# {id} · {version} 编程参考";
        var ids = devices.ToArray();
        foreach (var name in ids)
        {
            PackValidator.Token(name);
        }
        targets = ids.Length <= 3 ? "适用目标 " + string.Join("、", ids) :
            $"包内共 {ids.Length} 个目标。请按工程记录的器件 ID 和模板选择下列条目。";
        this.family = family;
        this.libraries = libraries;
    }

    internal static PackProgrammingGuide Create(PackManifest manifest)
    {
        var id = manifest.Id;
        var family = SpecialGuideNotes.Family(id) ?? ArmGuideNotes.Family(id);
        var libraries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var device in manifest.Devices)
        {
            foreach (var template in device.Templates)
            {
                if (libraries.ContainsKey(template.Id))
                {
                    continue;
                }
                PackValidator.Token(template.Id);
                libraries.Add(template.Id, SpecialGuideNotes.Library(id, template.Id) ??
                    ArmGuideNotes.Library(id, template.Id) ?? GenericLibrary);
            }
            // 工程创建器另行提供的框架模板，不能由芯片系列猜测具体板卡。
            if (device.Espressif?.Framework == "esp-idf" && SpecialGuideNotes.Library(id, "arduino-sketch") is { } sketch)

            {
                libraries.TryAdd("arduino-sketch", sketch);
            }
            if (ZephyrDeviceCatalog.ForDevice(device) is not null)

            {
                libraries.TryAdd(ZephyrDeviceCatalog.TemplateId, ZephyrLibrary);
            }
        }
        return new(id, manifest.Version, manifest.Devices.Select(d => d.Id),
            family is null ? GenericFamily : "## 器件与工具链\n" + family, libraries);
    }

    internal static PackProgrammingGuide Create(ZephyrPackManifest manifest) =>
        new(manifest.Id, manifest.Version, manifest.Boards.Select(b => b.Id), $"""
            ## 板级工程 · Zephyr {manifest.ZephyrVersion}
            按 zephyr-manifest.json 的 boards 查找准确 board id、boardTarget 和 boardRevision。先看所选模板的 files 映射及应用目录中的板级配置。检查板级时钟、控制台和引脚复用是否已占用目标端口。使用 GPIO 别名前先查看它指向的控制器、引脚和有效电平，使用设备树描述符的逻辑电平接口时避免手动再次反相。
            """, manifest.Boards.SelectMany(b => b.Templates).Select(t => t.Id).Distinct(StringComparer.Ordinal)
                .ToDictionary(t => t, _ => ZephyrLibrary + "\n用 DT_ALIAS 和 GPIO_DT_SPEC_GET 取得板级 GPIO 配置，调用 gpio_is_ready_dt、gpio_pin_configure_dt 并检查错误。实验工程还需逐项核对板卡实际连线。"));

    internal string Render()
    {
        var sections = libraries.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .Select(group => Section(string.Join(" / ", group.Select(pair => pair.Key)), group.Key));
        var markdown = string.Join("\n\n", heading, targets, family, string.Join("\n\n", sections), Checks) + "\n";
        // 第三方包可能含数百个同类模板。不要截断某一条代码示例或生成无界提示。
        if (Encoding.UTF8.GetByteCount(markdown) > MaxBytes)

        {
            markdown = string.Join("\n\n", heading, family, Section("按当前工程选择", GenericLibrary), Checks) + "\n";
        }
        return markdown;
    }

    private static string Section(string templates, string body) => $"## 模板 {templates}\n{body}";

    internal string? Select(string markdown, string device, string template)
    {
        // 版本目录内的派生文件未经包索引签名，仅使用与内置规则和已核对清单逐字匹配的段落。
        if (!libraries.TryGetValue(template, out var note) || markdown != Render())
        {
            return null;
        }
        PackValidator.Token(device);
        var selected = markdown.Contains(note, StringComparison.Ordinal) ? note : GenericLibrary;
        var separateFramework = template is ZephyrDeviceCatalog.TemplateId or "arduino-sketch" && libraries.Count > 1;
        var common = separateFramework ? "" : family + "\n\n";
        return $"{heading}\n当前目标 {device}，模板 {template}。只采用当前工程启用的库。\n\n{common}" +
            Section(template, selected) + "\n\n" + Checks;
    }
}
