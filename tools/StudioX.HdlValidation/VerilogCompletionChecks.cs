using StudioX.Application.CodeIntelligence;
using StudioX.Engine;

internal static class VerilogCompletionChecks
{
    internal static async Task RunAsync(ToolsetCatalog tools, Action<bool, string> check)
    {
        var service = new VerilogAssistanceService(tools);
        const string path = "sim/tb.v";
        CodeDocumentSnapshot[] drafts =
        [
            new("logic/led.v", """
                module led_twinkle #(parameter EXTRA = 0)(output led);
                    parameter MCNT = 9;
                    localparam FIXED = 2;
                    wire internal_wire;
                endmodule
                """),
            new("logic/wrapper.v", """
                module wrapper;
                    led_twinkle #(.EXTRA(1)) inner(), second();
                endmodule
                """)
        ];
        const string preamble = """
            module other;
                led_twinkle unrelated();
            endmodule
            module tb;
                led_twinkle led_twinkle_tb();
                led_twinkle lanes[1:0]();
                wrapper nested();
            """;
        async Task<(IReadOnlyList<CodeSuggestion> Items, string Text)> Complete(string marked)
        {
            var caret = preamble.Length + marked.IndexOf('|') + 1;
            var source = preamble + "\n" + marked.Replace("|", "", StringComparison.Ordinal) + "\nendmodule";
            return (await service.CompleteAsync(null, path, source, caret, drafts, CancellationToken.None), source);
        }

        var root = (await Complete("defparam le|")).Items;
        check(root.Select(item => item.InsertText).SequenceEqual(["led_twinkle_tb"]),
            "defparam 根据当前模块和前缀补全实例");
        var direct = (await Complete("defparam led_twinkle_tb.|")).Items;
        check(direct.Select(item => item.InsertText).ToHashSet().SetEquals(["MCNT", "EXTRA"]),
            "defparam 只补全被引用模块中的 parameter");
        var (middle, text) = await Complete("defparam led_twinkle_tb.MC|typo = 100_000;");
        var replacement = middle.Single(item => item.InsertText == "MCNT").Range!;
        check(text[CodePositions.ToOffset(text, replacement.Start)..CodePositions.ToOffset(text, replacement.End)] == "MCtypo",
            "参数补全只替换点号后的标识符及其旧后缀");
        var nested = (await Complete("defparam nested. |")).Items;
        check(nested.Select(item => item.InsertText).ToHashSet().SetEquals(["inner", "second"]),
            "层级路径补全包含参数化和并列声明的子实例");
        var target = (await Complete("defparam nested.second.MC|")).Items;
        check(target.Any(item => item.InsertText == "MCNT"), "按层级找到子实例的 parameter");
        var array = (await Complete("defparam lanes[1].MC|")).Items;
        check(array.Any(item => item.InsertText == "MCNT"), "已索引的实例数组可以补全参数");
        var comma = (await Complete("defparam led_twinkle_tb.EXTRA = fn(1, 2), led_twinkle_tb.MC|")).Items;
        check(comma.Any(item => item.InsertText == "MCNT"), "同一条 defparam 的后续赋值可以补全");
        var rhs = (await Complete("defparam led_twinkle_tb.MCNT = $cl|")).Items;
        check(rhs.Any(item => item.Label == "$clog2"), "右侧表达式保留系统函数补全");
        check((await Complete("defparam unrelated.|")).Items.Count == 0, "其它模块内的实例不混入当前范围");
        check((await Complete("// defparam led_twinkle_tb.|")).Items.Count == 0, "注释中不触发补全");
        check((await Complete("led_twinkle port_test(.le|")).Items.Any(item => item.InsertText == "led"),
            "实例的命名端口仍可补全");
        check((await Complete("led_twinkle #(.MC|")).Items.Any(item => item.InsertText == "MCNT"),
            "实例的命名参数仍可补全");
    }
}
