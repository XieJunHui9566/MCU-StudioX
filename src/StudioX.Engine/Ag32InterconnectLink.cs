namespace StudioX.Engine;

/// <summary>GPIO 从最低位开始连续占用；Verilog 右端下标对应 MCU 数据的第 0 位。</summary>
public sealed record Ag32InterconnectLink(string Gpio, Ag32VerilogPort Port, int Initial = 0)
{
    // 无标记的历史连线始终保持组合行为。新连线由编辑器显式选择是否寄存。
    public bool RegisterWrite
    {
        get; init;
    }
    public int Width => Math.Abs(Port.Left - Port.Right) + 1;
    public bool ToLogic => Port.Direction == "INPUT";
    public string Function => "FPGA_" + Port.Name + (ToLogic ? "_Write" : "_Read");
    public string Bank => Gpio[..Gpio.IndexOf('_')];
    public int Offset => Gpio[^1] - '0';
    public string Bit(int i) => $"{Bank}_{Offset + i}";
    public string Signal(int i) => Port.IsBus ? $"{Port.Name}[{Port.Right + Math.Sign(Port.Left - Port.Right) * i}]" : Port.Name;
    public int Mask => ((1 << Width) - 1) << Offset;
    internal string Net(int i) => $"sx_link_{Port.Name}_{i}";
}
