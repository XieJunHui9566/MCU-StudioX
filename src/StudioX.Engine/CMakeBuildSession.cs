namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>共享一次配置和正式编译的权限范围。调用方负责持有锁定组件的租约。</summary>
internal sealed class CMakeBuildSession : IDisposable
{
    private readonly IDisposable? engine;
    private readonly string project;
    private readonly string output;
    private readonly string[] roots;
    private readonly string cmake;
    private WindowsBuildSandbox? sandbox;
    private bool disposed;

    internal CMakeBuildSession(string dataDirectory, string project, string output, ResolvedToolset tools,
        params ResolvedToolset[] extra)
    {
        this.project = project;
        this.output = output;
        cmake = tools.Tool("cmake");
        roots = [tools.RootDirectory, .. extra.Select(t => t.RootDirectory)];
        if (OperatingSystem.IsWindows())
        {
            var ninja = BuildNinja.Open(dataDirectory, tools);
            engine = ninja;
            Ninja = ninja.Executable;
        }
        else
        {
            Ninja = tools.Tool("ninja");
        }
    }

    internal string Ninja
    {
        get;
    }
    internal IReadOnlyList<string> SupportFiles { get; init; } = [];

    internal Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            return new ProcessRunner().RunAsync(request, token);
        }
        if (!HostPlatform.PathComparer.Equals(cmake, request.Executable))

        {
            throw new StudioXException("BUILD_SCOPE", "CMake 程序必须来自当前锁定的组件。");
        }
        sandbox ??= new WindowsBuildSandbox(cmake, Ninja, project, output, roots, SupportFiles, token);
        var environment = request.Environment is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(request.Environment, StringComparer.OrdinalIgnoreCase);
        environment["PATH"] = Path.GetDirectoryName(Ninja)! + Path.PathSeparator +
            environment.GetValueOrDefault("PATH", Environment.SystemDirectory);
        const string make = "-DCMAKE_MAKE_PROGRAM=";
        var arguments = request.Arguments.Select(arg => arg.StartsWith(make, StringComparison.Ordinal)
            ? make + Ninja.Replace('\\', '/') : arg).ToArray();
        return sandbox.RunAsync(request with
        {
            Arguments = arguments,
            Environment = environment
        }, token);
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                sandbox?.Dispose();
            }
        }
        finally
        {
            engine?.Dispose();
        }
    }
}
