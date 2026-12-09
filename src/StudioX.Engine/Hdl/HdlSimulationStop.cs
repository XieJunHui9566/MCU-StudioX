namespace StudioX.Engine.Hdl;

/// <summary>仿真器报告的结束语句及本次运行使用的工程源码位置。</summary>
public sealed record HdlSimulationStop(string Task, string File, int Line);
