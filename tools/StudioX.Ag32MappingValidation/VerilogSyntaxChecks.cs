using StudioX.Engine;
using StudioX.Engine.Hdl;
using StudioX.Foundation;
using StudioX.Packages;

internal static class VerilogSyntaxChecks
{
    internal static async Task RunAsync(string toolsets, string directory, string archive)
    {
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use a new validation directory.");
        }
        Directory.CreateDirectory(output);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        var projects = new ProjectService();
        var root = Path.Combine(output, "逻辑工程 with spaces");
        await projects.CreateAsync(pack, "AG32VF303CCT6", "minimal", "综合检查", root, enableAg32Logic: true);
        var service = new Ag32NativeBuildService(new ToolsetCatalog(Path.GetFullPath(toolsets)), Path.Combine(output, "no-license"));
        var top = Path.Combine(root, "logic/user_logic.v");
        var input = Path.Combine(root, "logic/unit.sv");
        var build = Path.Combine(root, ".build");
        var logic = Path.Combine(build, "ag32-logic");
        Directory.CreateDirectory(Path.Combine(logic, "latest"));
        var receipt = Path.Combine(logic, "receipt.json");
        var image = Path.Combine(logic, "latest/pins.bin");
        await File.WriteAllTextAsync(receipt, "preserve receipt");
        await File.WriteAllTextAsync(image, "preserve image");
        await File.WriteAllTextAsync(Path.Combine(root, "src/main.c"), "#error MCU must not run");
        await File.WriteAllTextAsync(Path.Combine(root, "logic/pins.ve"), "INVALID_VE");
        await File.WriteAllTextAsync(Path.Combine(root, "logic/tb_invalid.v"), "bad testbench");
        var first = await service.CheckVerilogAsync(root);
        Check(first.Success && first.Artifacts.Count == 0 && File.Exists(first.LogPath), "default discovery omits testbench and checks without MCU, VE or license", first.Log);

        var header = Directory.CreateDirectory(Path.Combine(root, "include/自定义 头")).FullName;
        await File.WriteAllTextAsync(Path.Combine(header, "width.vh"), "`define WIDTH 8\n");
        await File.WriteAllTextAsync(input, """
            `include "width.vh"
            `ifndef STUDIOX_AG32_NATIVE
            invalid_native
            `endif
            `ifndef ALTA_SYN
            invalid_primitive
            `endif
            `ifndef TEST_CHECK
            invalid_define
            `endif
            module unit(output wire [`WIDTH-1:0] data);
                assign data = `TEST_CHECK;
            endmodule
            """);
        await File.WriteAllTextAsync(top, "module user_logic(output wire [7:0] data); unit u(.data(data)); endmodule\n");
        await File.WriteAllTextAsync(Path.Combine(root, "logic/unselected.v"), "invalid HDL");
        await JsonStore.WriteAsync(Path.Combine(root, Ag32NativeBuildSettings.RelativePath),
            new Ag32NativeBuildSettings(1, ["logic/user_logic.v", "logic/unit.sv"], ["include/自定义 头"], ["TEST_CHECK=3"], ["absent.sdc"]));
        var configured = await service.CheckVerilogAsync(root);
        Check(configured.Success && configured.LogPath == first.LogPath,
            "actual design files, includes, defines and native macros, no SDC dependency", configured.Log);
        var saved = await service.ReadSettingsAsync(root);
        var draft = saved with
        {
            Defines = [],
            SdcFiles = ["unfinished.sdc"]
        };
        var fromDraft = await service.CheckVerilogAsync(root, draft: draft);
        var fromDisk = await service.CheckVerilogAsync(root);
        Check(!fromDraft.Success && fromDraft.Log.Contains("logic/unit.sv:9") && fromDisk.Success,
            "unsaved defines affect only the requested check, without committing the draft", fromDraft.Log);
        await File.WriteAllTextAsync(input, "module unit(output wire [7:0] data);\n assign data = ;\nendmodule\n");
        var syntax = await service.CheckVerilogAsync(root);
        Check(!syntax.Success && syntax.Log.Contains("logic/unit.sv:2") && File.Exists(syntax.LogPath),
            "syntax error retains project path and line", syntax.Log);
        await File.WriteAllTextAsync(input, "module unit(output wire [7:0] data); missing_module u(); endmodule\n");
        var missing = await service.CheckVerilogAsync(root);
        Check(!missing.Success && missing.Log.Contains("missing_module"), "unresolved module detected", missing.Log);
        Check(await File.ReadAllTextAsync(receipt) == "preserve receipt" && await File.ReadAllTextAsync(image) == "preserve image" &&
            !File.Exists(Path.Combine(build, "CMakeCache.txt")) && !File.Exists(Path.Combine(root, ".studiox/ag32-logic-toolchain.lock.json")) &&
            Directory.GetDirectories(Path.Combine(build, "ag32-verilog")).Length == 1,
            "checks never publish a joint build, alter prior artifacts or accumulate runs");

        var basic = Path.Combine(output, "basic");
        await projects.CreateAsync(pack, "AG32VF303CCT6", "minimal", "普通工程", basic);
        try
        {
            await service.CheckVerilogAsync(basic);
            throw new InvalidOperationException("Plain MCU project was accepted");
        }
        catch (StudioXException error) when (error.Code == "HDL_PROJECT")
        {
            Check(true, "plain MCU project rejected");
        }

        static void Check(bool ok, string label, string detail = "")
        {
            if (!ok)
            {
                throw new InvalidOperationException(label + "\n" + detail);
            }
            Console.WriteLine("PASS " + label);
        }
    }
}
