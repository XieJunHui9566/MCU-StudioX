namespace StudioX.Engine;

using StudioX.Foundation;

/// <summary>只在 Windows 私有 ESP 工程快照内启用，硬件会话不继承此 Python 配置。</summary>
internal static class EspressifScriptPolicy
{
    internal static async Task PrepareAsync(ToolWorkspace workspace, string project, string component,
        Dictionary<string, string> environment, CancellationToken token)
    {
        var directory = workspace.DirectoryPath;
        await using var script = typeof(EspressifScriptPolicy).Assembly.GetManifestResourceStream("StudioX.Engine.EspOffline")
            ?? throw new StudioXException("ESPRESSIF_POLICY", "缺少 ESP 构建脚本的离线策略。");
        await using (var file = File.Create(Path.Combine(directory, "sitecustomize.py")))

        {
            await script.CopyToAsync(file, token);
        }
        environment["STUDIOX_ESP_PROJECT"] = project;
        environment["STUDIOX_ESP_COMPONENT"] = component;
        environment["STUDIOX_ESP_SHORT_COMPONENT"] = EspressifNativePath.For(component);
        environment["PYTHONPATH"] = EspressifNativePath.ForProject(directory);
        // IDF 会在没有提交记录时向上寻找版本。既要认同工程内的仓库，也不能使用
        // IDE、临时目录或安装路径上层仓库的配置、标签和提交号。
        environment["GIT_CEILING_DIRECTORIES"] = string.Join(Path.PathSeparator, new[]
        {
            project, EspressifNativePath.ForProject(project), component, EspressifNativePath.For(component)
        }.Select(path => Path.GetDirectoryName(path)!).Distinct(HostPlatform.PathComparer));
        // 随包 CMake 的 libcurl 对不支持的代理协议直接报错，目的主机不会收到请求。
        // 这是普通 file(DOWNLOAD) 的离线默认值，不能约束主动清空环境的原生程序。
        environment["http_proxy"] = environment["https_proxy"] = environment["all_proxy"] = "studiox-offline://127.0.0.1";
    }

    internal static string[] Frontend(IReadOnlyList<string> arguments) =>
    [
        "-s", "-B", "-c", """
            import os, sys
            guard = sys.modules.get('sitecustomize')
            if (not getattr(guard, '_studiox_offline', False) or
                    not os.path.samefile(os.path.dirname(guard.__file__), os.environ['PYTHONPATH'])):
                raise SystemExit('STUDIOX_ESP_OFFLINE: missing build policy')
            sys.argv.pop(0)
            sys.path[0] = os.path.dirname(sys.argv[0])
            import runpy
            runpy.run_path(sys.argv[0], run_name='__main__')
            """, .. arguments
    ];
}
