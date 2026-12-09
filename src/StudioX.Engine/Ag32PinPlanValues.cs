namespace StudioX.Engine;

/// <summary>可由引脚规划保存和外设配置导入共用的全部图形参数。</summary>
public sealed record Ag32PinPlanValues(Ag32PinAssignment[] Pins, Ag32PinClockSettings Clocks, Ag32AnalogSettings Analog,
    Ag32UartSettings[] Uarts, Ag32BusSettings[] Buses, Ag32TimerSettings[] Timers, Ag32SystemPeripherals System)
{
    public static Ag32PinPlanValues FromSnapshot(Ag32PinPlanSnapshot snapshot) =>
        new(snapshot.Assignments, snapshot.Clocks, snapshot.Analog ?? new(), snapshot.Uarts ?? [],
            snapshot.Buses, snapshot.Timers, snapshot.SystemPeripherals);
}
