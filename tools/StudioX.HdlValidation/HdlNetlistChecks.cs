using System.Text.Json;
using StudioX.Engine.Hdl;
using StudioX.Foundation;

internal static class HdlNetlistChecks
{
    internal static void Run(HdlSchematicResult result, Action<bool, string> check)
    {
        var run = Path.GetDirectoryName(result.NetlistPath)!;
        check(Directory.Exists(Path.Combine(run, "source/logic")) && !Directory.Exists(Path.Combine(run, "includes")),
            "普通包含目录直接读取本次预览快照，不再重复复制源码");

        // 宽接口覆盖大对象索引。方向分别来自连接和被实例化的模块，稀疏位号不依赖缓存容量。
        var names = Enumerable.Range(1, 32).Select(i => $"p{i}").ToArray();
        var bits = names.ToDictionary(name => name, name => new object[] { int.Parse(name[1..]), "0", "1", "x", "z", 900001 });
        var directions = names.ToDictionary(name => name, _ => "input");
        var ports = names.ToDictionary(name => name, name => new { direction = "input", bits = bits[name], offset = 4, upto = 1 });
        var netnames = names.Reverse().ToDictionary(name => name, name => new
        {
            bits = bits[name],
            hide_name = 0,
            attributes = new
            {
                src = name + ".v:1"
            }
        });
        var child = new
        {
            ports,
            netnames,
            cells = new
            {
            }
        };
        var cells = new
        {
            declared = new
            {
                type = "child",
                parameters = new
                {
                },
                connections = bits
            },
            explicit_cell = new
            {
                type = "external",
                parameters = new
                {
                },
                connections = bits,
                port_directions = directions
            }
        };
        var top = new
        {
            ports,
            netnames,
            cells,
            attributes = new
            {
                top = "1"
            }
        };
        string Netlist() => JsonSerializer.Serialize(new
        {
            modules = new
            {
                child,
                top
            }
        });
        var module = YosysNetlistReader.Read(Netlist()).Single(m => m.IsTop);
        check(module.Ports.All(p => p.Source == p.Name + ".v:1") &&
            module.Cells.All(c => c.Ports.All(p => p.Direction == "input" &&
                p.Bits.SequenceEqual(new[] { "n" + p.Name[1..], "0", "1", "x", "z", "n900001" }))) &&
            module.Cells.Single(c => c.Name == "declared").Ports.All(p => p.Upto && p.Offset == 4),
            "宽接口按名称定位源码和端口，保留常量、稀疏位号和总线方向");
        directions.Remove("p20");
        try
        {
            YosysNetlistReader.Read(Netlist());
            check(false, "未声明端口方向时必须拒绝网表");
        }
        catch (StudioXException error) when (error.Code == "HDL_PORT_DIRECTION")
        {
            check(error.Message.Contains("p20", StringComparison.Ordinal), "未声明端口方向时诊断仍准确定位");
        }
    }
}
