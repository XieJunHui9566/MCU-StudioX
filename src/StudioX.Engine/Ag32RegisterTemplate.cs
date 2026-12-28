namespace StudioX.Engine;

using static Ag32AhbAccess;

// 总线握手、存储、权限和地址译码全部复用共享从机。开放模块只接本地控制和状态信号。
internal static class Ag32RegisterTemplate
{
    internal static Ag32IpPackage Generate(string id, string title, string version, int width, int rw, int wo, int ro)
    {
        var inputs = new List<Ag32IpPort>();
        var outputs = new List<Ag32IpPort>();
        var words = new List<Ag32IpRegister>();
        var ports = new List<string> { "input wire clk", "input wire resetn" };
        var logic = new List<string>();
        var pins = new List<string>();
        var drive = new List<string>();
        var verify = new List<string>();
        var reset = new List<string>();
        var driver = new List<string>();
        var bits = new Ag32IpWidth(0, "WIDTH");

        void Add(string name, Ag32AhbAccess access, int n)
        {
            words.Add(new(name, bits, access)
            {
                Offset = 4 * words.Count,
                Reset = 0,
                Fields = []
            });
            if (access != RO)
            {
                outputs.Add(new($"out{n}", bits));
                ports.Add($"input wire [WIDTH-1:0] {name}_control, input wire {name}_post");
                ports.Add($"output wire [WIDTH-1:0] out{n}");
                logic.Add($"assign out{n} = {name}_control;");
                pins.Add($"reg [W-1:0] {name}_control=0; reg {name}_post=0; wire [W-1:0] out{n};");
                drive.Add($"{name}_control=(i=={n}) ? '1 : '0; {name}_post=(i=={n});");
                verify.Add($"if (out{n} !== {name}_control) $fatal(1, \"out{n}\");");
                driver.Add("static inline int {{ip}}_Set" + n + "(uint32_t value) { return {{write:" + name + "}}(value); }");
            }
            if (access == WO)
            {
                return;
            }
            pins.Add($"wire [W-1:0] {name}_result;");
            driver.Add("static inline int {{ip}}_Get" + (access == RO ? "Sample" : "Value") + n +
                "(uint32_t *value) { return {{read:" + name + "}}(value); }");
            if (access == RO)
            {
                inputs.Add(new($"in{n}", bits));
                ports.Add($"input wire [WIDTH-1:0] in{n}, output reg [WIDTH-1:0] {name}_result");
                logic.Add($"always @(posedge clk) {name}_result <= resetn ? in{n} : 0;");
                pins.Add($"reg [W-1:0] in{n}='1;");
                drive.Add($"in{n}=(i=={n}) ? '1 : '0;");
                verify.Add($"if ({name}_result !== in{n}) $fatal(1, \"{name}\");");
                reset.Add($"if ({name}_result !== 0) $fatal(1, \"reset {name}\");");
            }
            else
            {
                ports.Add($"output wire [WIDTH-1:0] {name}_result");
                logic.Add($"assign {name}_result = {name}_control;");
                verify.Add($"if ({name}_result !== {name}_control) $fatal(1, \"{name}\");");
            }
        }
        for (int i = 0; i < rw + wo; i++)
        {
            Add("ctrl" + i, i < rw ? RW : WO, i);
        }
        for (int i = 0; i < ro; i++)
        {
            Add("sample" + i, RO, i);
        }

        var layout = new Ag32IpLayout(3, id, version, title, [new("WIDTH", "数据位宽", 1, 32, width)],
            [.. inputs], [.. outputs], [.. words])
        {
            WindowBytes = 256,
            Resources = new(2, 0, "WIDTH", ro, 0)
        };
        var core = $"module sx_open_{id} #(parameter WIDTH = {width}) (\n    {string.Join(",\n    ", ports)}\n);\n    " +
            string.Join("\n    ", logic) + "\nendmodule";
        var bench = "module tb_ip;\n    localparam W = {{WIDTH}};\n    reg clk=0, resetn=0;\n    integer i;\n    " +
            string.Join("\n    ", pins) + $"\n    always #2.5 clk=~clk;\n    sx_open_{id} #(.WIDTH(W)) dut(.*);\n" +
            "    initial begin\n        repeat (3) @(negedge clk);\n        " + string.Join("\n        ", reset) +
            $"\n        resetn=1;\n        for (i=0; i<={Math.Max(rw + wo, ro)}; i=i+1) begin\n            " +
            string.Join("\n            ", drive) + "\n            @(negedge clk);\n            " +
            string.Join("\n            ", verify) + "\n        end\n        $display(\"STUDIOX_IP_PASS\");\n        $finish;\n    end\nendmodule";
        return Ag32IpPackage.Parse(Ag32IpAuthoring.Manifest(layout), core, string.Join("\n", driver), bench);
    }
}
