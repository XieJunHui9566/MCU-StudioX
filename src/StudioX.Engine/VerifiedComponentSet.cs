namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>从校验开始到最后一个工具进程退出，一直持有工程精确版本的共享租约。</summary>
public sealed class VerifiedComponentSet : IDisposable
{
    private readonly IReadOnlyList<ToolUsageLease> leases;
    public IReadOnlyList<ResolvedToolset> Tools
    {
        get;
    }

    internal VerifiedComponentSet(IReadOnlyList<ResolvedToolset> tools, IReadOnlyList<ToolUsageLease> leases)
        => (Tools, this.leases) = (tools, leases);

    public void Dispose()
    {
        foreach (var lease in leases)
        {
            lease.Dispose();
        }
    }
}
