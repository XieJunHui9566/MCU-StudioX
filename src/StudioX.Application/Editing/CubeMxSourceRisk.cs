namespace StudioX.Application.Editing;

/// <summary>行号从 1 开始。定位前须核对检查时的文件版本，不能根据提示文字推断位置。</summary>
public sealed record CubeMxSourceRisk(string RelativePath, string DiskHash, int FirstLine, int LastLine,
    int Count, bool MissingMarker)
{
    public string Location => RelativePath + (FirstLine == LastLine ? $" 第 {FirstLine} 行" : $" 第 {FirstLine}–{LastLine} 行");
    public string Advice => MissingMarker
        ? "主循环缺少 USER CODE BEGIN 3 标记。请先备份并核对标记。"
        : "END WHILE 与 BEGIN 3 之间的代码可能被 CubeMX 删除。请将循环代码移到 USER CODE BEGIN 3 之后、循环右花括号之前。";
    public string Warning => Location + (Count > 1 ? $"（共 {Count} 处风险）" : "") + "。" + Advice;
}
