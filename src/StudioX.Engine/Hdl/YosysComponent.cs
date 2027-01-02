namespace StudioX.Engine.Hdl;

using System.Runtime.Versioning;
using System.Security.Cryptography;
using StudioX.Foundation;

/// <summary>锁定受管原生映射器、ABC 和 Tcl 数据文件，避免每个综合候选都复制一次组件。</summary>
[SupportedOSPlatform("windows")]
internal sealed class YosysComponent : IDisposable
{
    private readonly List<FileStream> files = [];

    private YosysComponent(string directory) => DirectoryPath = directory;

    internal string DirectoryPath
    {
        get;
    }

    internal static async Task<YosysComponent?> OpenAsync(ResolvedToolset? tools, string program, CancellationToken token)
    {
        if (tools is not { Manifest: { Id: "agm.logic", Purpose: "hdl-native" }, VerifiedFiles: { } verified })

        {
            return null;
        }

        var directory = tools.RootDirectory;
        if (!HostPlatform.PathComparer.Equals(program, tools.Tool("mapper")) ||
            !verified.ContainsKey(tools.Manifest.Executables["mapper"]))

        {
            throw new StudioXException("HDL_TOOL_HASH", "综合程序不属于已校验的原生组件。");
        }
        var result = new YosysComponent(directory);
        try
        {
            // 先按原清单逐项校验，直到子进程退出都禁止覆盖及删除。目录内新增的文件也不能成为隐式输入。
            await PinAsync("toolset.json", tools.Fingerprint);
            foreach (var (path, file) in verified)

            {
                await PinAsync(path, file.Sha256);
            }
            var snapshot = ToolsetSnapshot.Capture(directory, token);
            if (snapshot.Files.Any(file => file != "toolset.json" && !verified.ContainsKey(file)))

            {
                throw new StudioXException("HDL_TOOL_HASH", "原生综合工具目录出现未索引文件。");
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }

        async Task PinAsync(string relative, string expected)
        {
            token.ThrowIfCancellationRequested();
            var path = PathBoundary.Resolve(directory, relative);
            var input = File.OpenRead(path);
            result.files.Add(input);
            WindowsFileIdentity.RequireSingleLink(input.SafeFileHandle, path);
            var hash = await SHA256.HashDataAsync(input, token).ConfigureAwait(false);
            if (!Convert.ToHexString(hash).Equals(expected, StringComparison.OrdinalIgnoreCase))

            {
                throw new StudioXException("HDL_TOOL_HASH", "综合工具文件与校验清单不符：" + relative);
            }
        }
    }

    public void Dispose()
    {
        foreach (var file in files)
        {
            file.Dispose();
        }
        files.Clear();
    }
}
