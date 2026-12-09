namespace StudioX.Engine;

/// <summary>保留绑定时的端口方向和位范围，导入时校验目标顶层接口。</summary>
public sealed record Ag32ConfigurationBinding(Ag32PinAssignment Pin, string Port, string Direction, int Left, int Right);
