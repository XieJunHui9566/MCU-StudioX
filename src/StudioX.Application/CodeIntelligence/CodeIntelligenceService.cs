namespace StudioX.Application.CodeIntelligence;

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StudioX.Engine;
using StudioX.Foundation;
using StudioX.Packages;

public sealed partial class CodeIntelligenceService(string runtimeDirectory, string dataDirectory, ToolsetCatalog? sharedTools = null) : IAsyncDisposable
{
    private readonly ToolsetCatalog toolsets = sharedTools ?? new(Path.Combine(runtimeDirectory, "toolsets"), dataDirectory);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentQueue<string> log = new();
    private LanguageServerConnection? connection;
    private string projectRoot = "";
    private string[] flags = [];
    private string? compilerHeaders;
    private string? arduinoLibrariesRoot;
    private readonly Dictionary<string, string> synchronizedDocuments = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> documentsNeedingReparse = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> documentsAwaitingAst = new(StringComparer.OrdinalIgnoreCase);
    private long cubeMxCompletionStarted;
    private int version;
    private bool supportsAst;
    private bool espressifAnalysis;
    public bool IsReady => connection?.IsRunning == true;
    /// <summary>说明语言分析的实际范围，避免把通用目标解析表述为目标 ABI 验证。</summary>
    public string StatusDescription { get; private set; } = "C/C++ 代码提示已就绪";
    public IEnumerable<string> DrainLog()
    {
        while (log.TryDequeue(out var line))
        {
            yield return line;
        }
    }
    public static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".ino" or ".c" or ".h" or ".cpp" or ".cc" or ".cxx" or ".hpp" or ".hh" or ".hxx";

    public Task StartAsync(string directory, CancellationToken token = default)
        => Task.Run(() => StartInBackgroundAsync(directory, token), token);
    private async Task StartInBackgroundAsync(string directory, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            InvalidateDiagnostics();
            unexpectedRestartWindow = DateTimeOffset.MinValue;
            unexpectedRestartCount = 0;
            retryDisconnectedServer = false;
            await StartCoreAsync(directory, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
    private async Task StartCoreAsync(string directory, CancellationToken token)
    {
        analysisDirectory = Path.GetFullPath(directory);
        analysisInputs = null;
        analysisProject = null;
        navigationInputs = null;
        cubeMxCompletionStarted = 0;
        {
            var generation = ResetDiagnosticSession();
            if (connection is { } previous)
            {
                connection = null;
                await previous.DisposeAsync().ConfigureAwait(false);
            }
            synchronizedDocuments.Clear();
            documentsNeedingReparse.Clear();
            documentsAwaitingAst.Clear();
            version = 0;
            projectRoot = Path.GetFullPath(directory);
            var project = await ProjectService.ReadAsync(projectRoot, token).ConfigureAwait(false);
            sdccAnalysis = project.ToolsetId is "stc.sdcc" or Mx251Profile.ToolsetId;
            sdccDiskHeaders.Clear();
            sdccHeaderCache.Clear();
            var before = AnalysisInputStamp.Capture(runtimeDirectory, analysisDirectory, project);
            if (project.Kind == ProjectKind.MicroPython)
            {
                throw MicroPythonProject.NativeOperationUnavailable();
            }
            importedCommands.Clear();
            inferredCommands.Clear();
            mx251SourceDefines.Clear();
            espressifAnalysis = project.Espressif is not null;
            zephyrAnalysis = project.Kind == ProjectKind.Zephyr;
            var keilImport = project.Kind == ProjectKind.Pack && File.Exists(Path.Combine(projectRoot, ".studiox", "keil-import.json"));
            // 用户添加的目录、宏和逐文件参数以 CMake 为准；器件模板只用于尚未配置的工程。
            // SDCC 仍使用专门的通用 C 兼容配置，不能把 MCS-51 参数直接传给 clang。
            var nativeDatabase = project.Kind is ProjectKind.CubeMx or ProjectKind.Vendor or ProjectKind.Zephyr || keilImport ||
                project.Kind == ProjectKind.Pack && project.ToolsetId is not ("stc.sdcc" or Mx251Profile.ToolsetId) &&
                File.Exists(Path.Combine(projectRoot, ".build", "compile_commands.json"));
            if (keilImport && !File.Exists(Path.Combine(projectRoot, ".build", "compile_commands.json")))
            {
                throw new StudioXException("LANGUAGE_DATABASE_MISSING", "Keil 移植工程缺少 CMake 编译数据库，请先配置或编译工程；不会使用器件包模板参数猜测原工程的头文件与宏。");
            }
            StatusDescription = nativeDatabase ? "C/C++ 代码提示使用 CMake 实际编译参数" :
                project.Kind == ProjectKind.Pack && project.Espressif is null && project.ToolsetId is not ("stc.sdcc" or Mx251Profile.ToolsetId)
                    ? "C/C++ 代码提示使用器件模板；请配置或编译工程以同步 CMake 参数。" : "C/C++ 代码提示已就绪";
            EspressifAnalysisProfile? espressifProfile = null;
            ArduinoAnalysisProfile? arduinoProfile = null;
            PicAnalysisProfile? picProfile = null;
            arduinoLibrariesRoot = null;
            var executable = Path.Combine(runtimeDirectory, "languages", "clangd", "bin", "clangd.exe");
            if (!File.Exists(executable))
            {
                throw new StudioXException("LANGUAGE_MISSING", "此安装缺少内置 clangd 组件，代码提示不可用。");
            }
            if (project.Kind == ProjectKind.Pic)
            {
                picProfile = await PicAnalysisProfile.ReadAsync(runtimeDirectory, dataDirectory, projectRoot, project, token).ConfigureAwait(false);
                flags = [.. picProfile.Flags, "-I" + Path.Combine(projectRoot, "include"), "-I" + Path.Combine(projectRoot, "src")];
                StatusDescription = "PIC 通用 C 与官方寄存器提示已就绪；位类型、地址及目标 ABI 以 XC8 编译为准。";
            }
            else if (project.Kind == ProjectKind.Arduino)
            {
                arduinoProfile = await ArduinoAnalysisProfile.ReadAsync(runtimeDirectory, dataDirectory, projectRoot, project, token).ConfigureAwait(false);
                flags = arduinoProfile.Flags;
                arduinoLibrariesRoot = arduinoProfile.LibrariesRoot;
                StatusDescription = "Arduino C++ 代码提示已就绪；sketch 自动原型以官方编译结果为准。";
            }
            else if (project.Espressif is not null)
            {
                projectRoot = EspressifPathIdentity.NormalizePath(projectRoot);
                espressifProfile = await EspressifAnalysisProfile.ReadAsync(runtimeDirectory, projectRoot, project, token).ConfigureAwait(false);
                flags = espressifProfile.Flags;
            }
            else if (project.Kind is ProjectKind.CubeMx or ProjectKind.Vendor or ProjectKind.Zephyr)
            {
                flags = ["--target=arm-none-eabi", "-ffreestanding", "-ferror-limit=0"];
                if (project.Kind == ProjectKind.Zephyr)
                {
                    var headers = PathBoundary.Resolve(runtimeDirectory, $"toolsets/{project.ToolsetId}/{project.ToolsetVersion}/sdk/gnu/arm-zephyr-eabi/arm-zephyr-eabi/include");
                    flags = [.. flags, "-isystem", headers.Replace('\\', '/')];
                }
            }
            else
            {
                var pack = await JsonStore.ReadAsync<PackManifest>(PathBoundary.Resolve(projectRoot, "device/manifest.json"), token).ConfigureAwait(false);
                var device = TemplateResolver.Resolve(pack.Devices.Single(d => d.Id == project.DeviceId), project.TemplateId, project.Logic is not null);
                // 已配置工程的库、宏和源目录来自实际 CMake，不能重新套用新建模板的 SDK。
                flags = CreateFlags(device, templateConfiguration: !nativeDatabase);
                if (project.ToolsetId == "stc.sdcc")
                {
                    var settings = await ProjectBuildSettings.ReadAsync(projectRoot, token).ConfigureAwait(false);
                    settings.ValidateFor(project);
                    var model = settings.MemoryModel switch
                    {
                        SdccMemoryModel.Small => "SMALL",
                        SdccMemoryModel.Medium => "MEDIUM",
                        SdccMemoryModel.Large => "LARGE",
                        _ => device.CpuFlags.Concat(device.CompileOptions).LastOrDefault(flag =>
                            flag is "--model-small" or "--model-medium" or "--model-large") switch
                        {
                            "--model-medium" => "MEDIUM",
                            "--model-large" => "LARGE",
                            _ => "SMALL"
                        }
                    };
                    // 仅为条件编译选择与保存模型一致的分支；clangd 仍不模拟 MCS-51 ABI。
                    flags = [.. flags, "-D__SDCC_MODEL_" + model + "=1"];
                }
                if (project.ToolsetId == Mx251Profile.ToolsetId && await Mx251ClockConfiguration.ReadAsync(projectRoot, token) is { } hz)
                {
                    flags = [.. flags, "-D" + Mx251ClockConfiguration.Define + "=" + hz,
                        "-D" + Mx251ClockConfiguration.TicksDefine + "=" + Mx251ClockConfiguration.DelayTicks(hz)];
                }
                if (project.ToolsetId == Mx251Profile.ToolsetId)
                {
                    await ReadMx251CMakeAnalysisAsync(token);
                }
                if (sdccAnalysis)
                {
                    StatusDescription = "通用 C 提示已就绪；SDCC 内联汇编由实际编译器检查，编辑分析不验证汇编或目标 ABI。";
                }
                if (project.PinMapping is not null && Ag32DeviceCatalog.Find(project.DeviceId) is not null)
                {
                    flags = [.. flags, "-I" + PathBoundary.Resolve(projectRoot, "device/studiox").Replace('\\', '/')];
                }
            }
            compilerHeaders = picProfile?.HeaderRoot ?? arduinoProfile?.HeaderRoot ?? espressifProfile?.HeaderRoot;
            var compilerTriple = project.CompilerId switch
            {
                "arm-gnu-15.2.rel1" => "arm-none-eabi",
                "wch-gcc-12.2.0-v1.4" => "riscv-wch-elf",
                _ => null
            };
            if (compilerTriple is not null)
            {
                var headers = PathBoundary.Resolve(runtimeDirectory, $"toolsets/{project.ToolsetId}/{project.ToolsetVersion}/gcc/{compilerTriple}/include");
                if (Directory.Exists(headers))
                {
                    compilerHeaders = headers;
                    flags = [.. flags, "-isystem", headers.Replace('\\', '/')];
                }
            }
            else if (Mx251SdkProfile.Matches(project))
            {
                // SDK 自己声明标准头文件根目录；不能沿用 R89 的布局或枚举新版身份。
                var tools = await toolsets
                    .ResolveAsync(project.ToolsetId, project.ToolsetVersion, project.CompilerId, token).ConfigureAwait(false);
                compilerHeaders = PathBoundary.Resolve(tools.ResourceDirectory("sdcc"), "include");
                flags = [.. flags, "-nostdinc", "-isystem", compilerHeaders.Replace('\\', '/')];
            }
            else if (project is { ToolsetId: "stc.sdcc", CompilerId: "sdcc-4.5.0-15242" } or { ToolsetId: Mx251Profile.ToolsetId, CompilerId: Mx251Profile.CompilerId })
            {
                var headers = PathBoundary.Resolve(runtimeDirectory, $"toolsets/{project.ToolsetId}/{project.ToolsetVersion}/sdcc/include");
                if (Directory.Exists(headers))
                {
                    compilerHeaders = headers;
                    // 标准声明全部取自锁定的 SDCC；clang 自带 stdarg/stddef 不能与其 size_t、va_list 混用。
                    flags = [.. flags, "-nostdinc", "-isystem", headers.Replace('\\', '/')];
                }
            }
            var cache = Path.Combine(dataDirectory, "language-cache", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectRoot)))[..16]);
            Directory.CreateDirectory(cache);
            string[] configuredResponses = [];
            string? configuredResponseStamp = null;
            var hasDatabase = false;
            if (espressifProfile is not null || nativeDatabase)
            {
                var responses = new CompilationResponseFiles();
                var environment = await AnalysisEnvironmentInspector.InspectAsync(projectRoot, project, espressifProfile?.Tools, responses,
                    (working, path, args) => AddImportedCommand(working, path, args, espressifProfile), dataDirectory, token).ConfigureAwait(false);
                if (environment.Issues.FirstOrDefault() is { } issue)
                {
                    importedCommands.Clear();
                    StatusDescription = environment.Summary;
                    throw new StudioXException(issue.Code, issue.Detail + "\n" + issue.RawDiagnostic);
                }
                hasDatabase = environment.HasDatabase;
                if (!hasDatabase && espressifProfile is null)

                {
                    throw new StudioXException("LANGUAGE_DATABASE_MISSING", "请先配置或编译 CMake 工程，以生成准确的代码提示参数。");
                }
                if (espressifProfile != null)
                {
                    StatusDescription = (hasDatabase ? "SDK 代码提示已就绪；" : "通用提示已就绪；请先配置或编译，生成 SDK 头文件与宏配置。")
                        + espressifProfile.Description;
                    log.Enqueue(StatusDescription);
                }
                configuredResponses = environment.ResponseFiles.Concat(espressifProfile?.ResponsePaths ?? [])
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (configuredResponses.Length > 0)

                {
                    configuredResponseStamp = AnalysisInputStamp.Capture(runtimeDirectory, analysisDirectory, project, configuredResponses);
                }
                // 先记录签名再核对解析时的原文，避免把刚刚替换的响应文件误认为已加载。
                if (!responses.Unchanged)

                {
                    throw new StudioXException("LANGUAGE_INPUTS_CHANGED", "CMake 响应文件在加载期间变化，请稍后重试；未发布旧配置的诊断。");
                }
            }
            var analysisCommands = hasDatabase
                ? await CreateImportedDatabaseAsync(cache, token).ConfigureAwait(false)
                : await CreateNavigationDatabaseAsync(cache, token).ConfigureAwait(false);
            var diagnosticRoot = projectRoot;
            var server = new LanguageServerConnection(executable, projectRoot, cache, log.Enqueue,
                (method, parameters) => ReceiveDiagnostics(generation, diagnosticRoot, method, parameters));
            try
            {
                var initialization = await server.RequestAsync("initialize", new
                {
                    processId = Environment.ProcessId,
                    rootUri = new Uri(projectRoot + Path.DirectorySeparatorChar).AbsoluteUri,
                    clientInfo = new
                    {
                        name = "MCU StudioX",
                        version = typeof(CodeIntelligenceService).Assembly.GetName().Version?.ToString(3) ?? "unknown"
                    },
                    capabilities = new
                    {
                        general = new
                        {
                            positionEncodings = new[] { "utf-16" }
                        },
                        textDocument = new
                        {
                            semanticTokens = new
                            {
                                requests = new
                                {
                                    full = true
                                },
                                tokenTypes = new[] { "comment" },
                                tokenModifiers = Array.Empty<string>(),
                                formats = new[] { "relative" },
                                multilineTokenSupport = false,
                                overlappingTokenSupport = false
                            },
                            codeAction = new
                            {
                                codeActionLiteralSupport = new
                                {
                                    codeActionKind = new
                                    {
                                        valueSet = new[] { "quickfix" }
                                    }
                                }
                            },
                            publishDiagnostics = new
                            {
                                versionSupport = true
                            },
                            rename = new
                            {
                                prepareSupport = true
                            },
                            hover = new
                            {
                                contentFormat = new[] { "plaintext" }
                            },
                            definition = new
                            {
                                linkSupport = true
                            },
                            declaration = new
                            {
                                linkSupport = true
                            },
                            documentSymbol = new
                            {
                                hierarchicalDocumentSymbolSupport = true
                            },
                            completion = new
                            {
                                completionItem = new
                                {
                                    snippetSupport = true,
                                    documentationFormat = new[] { "plaintext" },
                                    insertReplaceSupport = false
                                }
                            },
                            signatureHelp = new
                            {
                                signatureInformation = new
                                {
                                    documentationFormat = new[] { "plaintext" },
                                    parameterInformation = new
                                    {
                                        labelOffsetSupport = true
                                    }
                                }
                            }
                        }
                    },
                    initializationOptions = new
                    {
                        compilationDatabasePath = cache,
                        fallbackFlags = flags
                    }
                }, token).ConfigureAwait(false);
                supportsAst = initialization.TryGetProperty("capabilities", out var serverCapabilities) &&
                    serverCapabilities.TryGetProperty("astProvider", out var astProvider) && astProvider.ValueKind == JsonValueKind.True;
                ConfigureInactiveCode(initialization);
                await server.NotifyAsync("initialized", new
                {
                }, token).ConfigureAwait(false);
                await server.NotifyAsync("workspace/didChangeConfiguration", new
                {
                    settings = new
                    {
                        compilationDatabaseChanges = analysisCommands
                    }
                }, token).ConfigureAwait(false);
                var after = AnalysisInputStamp.Capture(runtimeDirectory, analysisDirectory, project);
                if (before != after || espressifProfile?.InputsUnchanged(token) == false || configuredResponseStamp is not null &&
                    configuredResponseStamp != AnalysisInputStamp.Capture(runtimeDirectory, analysisDirectory, project, configuredResponses))
                {
                    throw new StudioXException("LANGUAGE_INPUTS_CHANGED", "分析配置在加载期间发生变化，稍后将重新加载；未发布旧配置的诊断。");
                }
                connection = server;
                analysisResponseFiles = configuredResponses;
                // 直接发布刚刚比对通过的签名。再次读取既重复访问磁盘，又可能把下一次变更误记为已装载。
                analysisInputs = configuredResponseStamp ?? after;
                analysisProject = project;
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private string[] CreateFlags(DeviceDefinition device, bool templateConfiguration = true)
    {
        var target = device.Architecture.ToLowerInvariant() switch
        {
            "riscv" => device.CpuFlags.Any(f => f.StartsWith("-march=rv64", StringComparison.Ordinal)) ? "riscv64-unknown-elf" : "riscv32-unknown-elf",
            "arm" or "cortex-m" => "arm-none-eabi",
            // clangd 没有 MCS-51/251 目标；只提供通用无操作系统 C 索引，避免 Windows 隐式类型和声明。
            // 此目标不模拟 51/251 的 int、指针、地址空间或调用 ABI；实际编译继续使用锁定编译器。
            "mcs51" or "mcs251" => "i386-unknown-none",
            _ => throw new StudioXException("LANGUAGE_TARGET", "当前代码提示服务尚未支持此器件架构：" + device.Architecture)
        };
        // 只传递影响 C/C++ 解析的参数；不执行编译器，也不把链接/下载参数交给语言服务。
        var result = new List<string> { "-ffreestanding", "-ferror-limit=0" };
        if (target is not null)
        {
            result.Insert(0, "--target=" + target);
        }
        if (device.Architecture is "mcs51" or "mcs251")
        {
            // 仅让寄存器声明、地址空间及调用约定在 clangd 中可解析；选择 MCS-51 头文件分支，不模拟其 ABI。
            result.AddRange([
                "-D__SDCC_" + device.Architecture + "=1", "-D__sdcccall(x)=",
                "-D__sfr=volatile unsigned char", "-D__sfr16=volatile unsigned short", "-D__sbit=volatile unsigned char",
                "-D__bit=unsigned char", "-D__at(x)=", "-D__data=", "-D__idata=", "-D__pdata=", "-D__xdata=", "-D__code=", "-D__far=",
                "-D__interrupt(x)=", "-D__using(x)=", "-D__reentrant=", "-D__critical=", "-D__naked=", "-D__banked=", "-D__nonbanked="
            ]);
            // 新版标准头通过编译器内建游标实现 va_start；仅提供可解析表达式，不仿真目标栈布局。
            result.Add("-D__va_start=((unsigned char *)0)");
        }
        var cpuFlags = device.CpuFlags;
        // clangd 不识别沁恒 XW 扩展；仅语言分析使用标准 ISA，实际编译仍使用包内原始参数。
        if (device.CompilerId == "wch-gcc-12.2.0-v1.4")
        {
            cpuFlags = cpuFlags.Select(f => f == "-march=rv32imac_xw" ? "-march=rv32imac_zicsr" : f).ToArray();
        }
        if (templateConfiguration)
        {
            result.AddRange(cpuFlags.Where(f => f.StartsWith("-march=", StringComparison.Ordinal) || f.StartsWith("-mabi=", StringComparison.Ordinal) ||
                f.StartsWith("-mcpu=", StringComparison.Ordinal) || f.StartsWith("-mfpu=", StringComparison.Ordinal) || f.StartsWith("-mfloat-abi=", StringComparison.Ordinal) || f == "-mthumb"));
            result.AddRange(device.IncludeDirectories.Select(path => "-I" + PathBoundary.Resolve(projectRoot, "device/" + path).Replace('\\', '/')));
            result.Add("-I" + Path.Combine(projectRoot, "src").Replace('\\', '/'));
            result.Add("-I" + Path.Combine(projectRoot, "include").Replace('\\', '/'));
            result.AddRange(device.Defines.Select(define => "-D" + define));
        }
        var standardHeaders = PathBoundary.Resolve(runtimeDirectory, "languages/sysroots/" + device.CompilerId + "/include");
        if (Directory.Exists(standardHeaders))
        {
            result.Add("-isystem");
            result.Add(standardHeaders.Replace('\\', '/'));
        }
        return result.ToArray();
    }

    private async Task<string> SynchronizeAsync(string relativePath, string text, CancellationToken token, bool forceReparse = false, bool waitForAst = true)
    {
        var server = connection ?? throw new StudioXException("LANGUAGE_NOT_READY", "代码提示服务尚未就绪。");
        var path = ResolveDocumentPath(relativePath);
        var uri = new Uri(path).AbsoluteUri;
        if (!synchronizedDocuments.TryGetValue(uri, out var previousText) || previousText != text)
        {
            documentsNeedingReparse.UnionWith(synchronizedDocuments.Keys.Where(other => !other.Equals(uri, StringComparison.OrdinalIgnoreCase)));
            InvalidateDependentDiagnostics(uri);
        }
        forceReparse |= documentsNeedingReparse.Contains(uri);
        if (forceReparse && synchronizedDocuments.ContainsKey(uri))
        {
            CloseDiagnosticDocument(uri);
            // didChange 的异步 preamble 更新可能短暂复用旧 AST；重开引用方后等待首轮解析。
            await server.NotifyAsync("textDocument/didClose", new
            {
                textDocument = new
                {
                    uri
                }
            }, token).ConfigureAwait(false);
            synchronizedDocuments.Remove(uri);
        }
        if (!synchronizedDocuments.TryGetValue(uri, out var synchronizedText))
        {
            var cpp = IsCpp(path);
            var command = AnalysisCommand(path);
            var changes = new Dictionary<string, object> { [path] = new { workingDirectory = AnalysisDirectory(path), compilationCommand = command } };
            await server.NotifyAsync("workspace/didChangeConfiguration", new
            {
                settings = new
                {
                    compilationDatabaseChanges = changes
                }
            }, token).ConfigureAwait(false);
            if (cubeMxCompletionStarted == 0 && analysisProject?.Kind == ProjectKind.CubeMx)
            {
                cubeMxCompletionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            await server.NotifyAsync("textDocument/didOpen", new
            {
                textDocument = new
                {
                    uri,
                    languageId = cpp ? "cpp" : "c",
                    version = TrackDiagnosticText(uri, text),
                    text = sdccAnalysis ? SdccAssemblyProjection.Create(text) : text
                }
            }, token).ConfigureAwait(false);
            synchronizedDocuments[uri] = text;
            documentsAwaitingAst.Add(uri);
        }
        else if (synchronizedText != text)
        {
            await server.NotifyAsync("textDocument/didChange", new
            {
                textDocument = new
                {
                    uri,
                    version = TrackDiagnosticText(uri, text)
                },
                contentChanges = new[] { new { text = sdccAnalysis ? SdccAssemblyProjection.Create(text) : text } }
            }, token).ConfigureAwait(false);
            synchronizedDocuments[uri] = text;
            documentsAwaitingAst.Add(uri);
        }
        // 补全与参数提示请求本身会解析最新草稿；导航、重构和诊断仍保留严格的 AST 屏障。
        if (waitForAst && documentsAwaitingAst.Contains(uri))
        {
            await server.RequestAsync("textDocument/documentSymbol", new
            {
                textDocument = new
                {
                    uri
                }
            }, token).ConfigureAwait(false);
            documentsAwaitingAst.Remove(uri);
        }
        documentsNeedingReparse.Remove(uri);
        return uri;
    }

    public async Task<IReadOnlyList<CodeSuggestion>> CompleteAsync(string relativePath, string text, int offset, CancellationToken token = default, IReadOnlyList<CodeDocumentSnapshot>? documents = null)
    {
        if (!Supports(relativePath))
        {
            return [];
        }
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var cold = !synchronizedDocuments.ContainsKey(new Uri(ResolveDocumentPath(relativePath)).AbsoluteUri);
            var uri = await SynchronizeWorkspaceAsync(relativePath, text, documents, token, waitForAst: false).ConfigureAwait(false);
            var position = CodePositions.FromOffset(text, offset);
            var parameters = new
            {
                textDocument = new
                {
                    uri
                },
                position = new
                {
                    line = position.Line,
                    character = position.Character
                },
                context = new
                {
                    triggerKind = 1
                }
            };
            var response = await connection!.RequestAsync("textDocument/completion", parameters, token).ConfigureAwait(false);
            JsonElement Items(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value : value.ValueKind == JsonValueKind.Object && value.TryGetProperty("items", out var values) ? values : default;
            var items = Items(response);
            // CubeMX 的 HAL 头文件可能在首次悬停、导航之后才进入补全索引。仅第一次请求在启动窗口内短暂补查。
            var firstCubeRequest = cubeMxCompletionStarted > 0 &&
                System.Diagnostics.Stopwatch.GetElapsedTime(cubeMxCompletionStarted) < TimeSpan.FromMilliseconds(650);
            var retries = firstCubeRequest ? 4 : cold ? 1 : 0;
            for (var attempt = 0; attempt < retries && items.ValueKind == JsonValueKind.Array && items.GetArrayLength() == 0; attempt++)
            {
                await Task.Delay(40 * (attempt + 1), token).ConfigureAwait(false);
                items = Items(await connection.RequestAsync("textDocument/completion", parameters, token).ConfigureAwait(false));
            }
            if (cubeMxCompletionStarted > 0)
            {
                cubeMxCompletionStarted = -1;
            }
            if (items.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            var result = new List<CodeSuggestion>();
            foreach (var item in items.EnumerateArray())
            {
                // 仅接收当前文件的替换；片段只解析编号占位符，不执行命令或隐式修改其他文件。
                var isSnippet = item.TryGetProperty("insertTextFormat", out var format) && format.GetInt32() == 2;
                if (item.TryGetProperty("additionalTextEdits", out var additional) && additional.GetArrayLength() > 0)
                {
                    continue;
                }
                var label = String(item, "label");
                var insertion = String(item, "insertText", label);
                CodeRange? range = null;
                if (item.TryGetProperty("textEdit", out var edit))
                {
                    insertion = String(edit, "newText", insertion);
                    if (edit.TryGetProperty("range", out var span))
                    {
                        range = JsonSerializer.Deserialize<CodeRange>(span, JsonStore.Options);
                    }
                }
                var snippet = isSnippet ? CodeSnippet.Parse(insertion) : null;
                if (isSnippet && snippet is null)
                {
                    RecordAnalysisLog("不支持的 clangd 补全片段：" + item.GetRawText());
                    continue;
                }
                result.Add(new(label, snippet?.Text ?? insertion, String(item, "filterText", snippet is null ? insertion : label.Trim()), String(item, "detail"), Documentation(item),
                    item.TryGetProperty("kind", out var kind) ? kind.GetInt32() : 1, range, String(item, "sortText", label))
                {
                    Snippet = snippet
                });
            }
            return result.OrderBy(item => item.SortText, StringComparer.Ordinal).ToArray();
        }
        finally
        {
            gate.Release();
        }
    }
    public async Task<CodeSignature?> SignatureAsync(string relativePath, string text, int offset, CancellationToken token = default, IReadOnlyList<CodeDocumentSnapshot>? documents = null)
    {
        if (!Supports(relativePath))
        {
            return null;
        }
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var uri = await SynchronizeWorkspaceAsync(relativePath, text, documents, token, waitForAst: false).ConfigureAwait(false);
            var position = CodePositions.FromOffset(text, offset);
            var response = await connection!.RequestAsync("textDocument/signatureHelp", new
            {
                textDocument = new
                {
                    uri
                },
                position = new
                {
                    line = position.Line,
                    character = position.Character
                }
            }, token).ConfigureAwait(false);
            if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("signatures", out var signatures) || signatures.GetArrayLength() == 0)
            {
                return null;
            }
            var index = response.TryGetProperty("activeSignature", out var active) ? active.GetInt32() : 0;
            var signature = signatures[Math.Clamp(index, 0, signatures.GetArrayLength() - 1)];
            var label = String(signature, "label");
            var parameters = new List<string>();
            if (signature.TryGetProperty("parameters", out var list))
            {
                foreach (var parameter in list.EnumerateArray())
                {
                    var value = parameter.GetProperty("label");
                    parameters.Add(value.ValueKind == JsonValueKind.String ? value.GetString()! : label[value[0].GetInt32()..value[1].GetInt32()]);
                }
            }
            var activeParameter = signature.TryGetProperty("activeParameter", out var localParameter) ? localParameter.GetInt32() :
                response.TryGetProperty("activeParameter", out var globalParameter) ? globalParameter.GetInt32() : 0;
            return new(label, Documentation(signature), parameters, activeParameter);
        }
        finally
        {
            gate.Release();
        }
    }
    private static string String(JsonElement element, string name, string fallback = "") => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : fallback;
    private static string Documentation(JsonElement element) => element.TryGetProperty("documentation", out var value) ? value.ValueKind == JsonValueKind.String ? value.GetString()! : String(value, "value") : "";
    /// <summary>结束当前工程的语言会话；服务仍可用于随后打开的工程。</summary>
    public async Task StopAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            InvalidateDiagnostics();
            ResetDiagnosticSession();
            var previous = connection;
            connection = null;
            projectRoot = "";
            analysisDirectory = "";
            analysisInputs = null;
            analysisProject = null;
            navigationInputs = null;
            lastEnvironmentFailure = null;
            retryDisconnectedServer = false;
            analysisResponseFiles = [];
            flags = [];
            compilerHeaders = null;
            espressifAnalysis = false;
            StatusDescription = "代码提示尚未就绪";
            version = 0;
            importedCommands.Clear();
            inferredCommands.Clear();
            synchronizedDocuments.Clear();
            documentsNeedingReparse.Clear();
            documentsAwaitingAst.Clear();
            if (previous is not null)
            {
                await previous.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await FlushAnalysisLogAsync().ConfigureAwait(false);
    }
}
