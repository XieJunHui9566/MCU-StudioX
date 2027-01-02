namespace StudioX.Foundation;

using System.Runtime.Versioning;

/// <summary>只读分析共用一次离线身份。调用方持有已核验组件的使用租约，每项输入单独授权。</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsComponentSandbox(string executable, string componentDirectory,
    IReadOnlyList<string> readOnlyInputs, CancellationToken token) : IDisposable
{
    private readonly WindowsBuildSandbox scope = new(executable, componentDirectory, readOnlyInputs, token);

    public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken) =>
        scope.RunAsync(request, cancellationToken);

    public void Dispose() => scope.Dispose();
}
