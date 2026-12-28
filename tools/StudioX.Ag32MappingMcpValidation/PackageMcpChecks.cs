using System.Text.Json;
using StudioX.Application;
using StudioX.Application.Mcp;
using StudioX.Engine;
using StudioX.Packages;

internal static class PackageMcpChecks
{
    private sealed class Approval : IStudioXMcpAuthorizer
    {
        public bool Allow;
        public bool DenyArchive;
        public Task<bool> ApproveAsync(StudioXMcpApprovalRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (DenyArchive && request.Permission == StudioXMcpPermission.IpLibraryWrite)
            {
                return Task.FromResult(false);
            }
            return Task.FromResult(Allow && (request.Tool, request.Permission) is
                ("ag32_ip_versions", StudioXMcpPermission.IpLibraryRead) or
                ("external_project_open", StudioXMcpPermission.ExternalRead) or
                ("ag32_interconnect_apply" or "ag32_ip_publish", StudioXMcpPermission.IpLibraryWrite) or
                ("ag32_interconnect_apply" or "ag32_ip_publish", StudioXMcpPermission.FileWrite) or
                ("ag32_ip_check" or "ag32_ip_verify", StudioXMcpPermission.Build));
        }
    }

    private static void Check(bool condition, string label)
    {
        if (!condition)
        {
            throw new InvalidOperationException(label);
        }
        Console.WriteLine("PASS " + label);
    }

    // 用确定性的模型应答验证真实工具发现、句柄传递、工作区通知和编译结果回传。
    private sealed class OfflineAgent(string output) : IAiAgentTransport, IProgress<AiAgentProgress>
    {
        private int round;
        public string Package = "", Revision = "", Preview = "";
        public bool Published, Applied;

        public void Report(AiAgentProgress update)
        {
            if (update.Kind != AiAgentProgressKind.ToolCallCompleted)
            {
                return;
            }
            if (update.ToolName == "ag32_ip_publish")
            {
                Published = update.Text == "src/user_io";
            }
            if (update.ToolName == "ag32_interconnect_apply")
            {
                Applied = update.Text == "logic/pins.ve";
            }
        }

        public Task<AiChatResponse> CompleteAsync(AiSettings settings, AiChatRequest request, CancellationToken token = default)
        {
            var last = request.Messages.LastOrDefault(m => m.Role == "tool")?.Content;
            var result = last == null ? default : JsonSerializer.Deserialize<JsonElement>(last);
            if (last != null && result.TryGetProperty("error", out _))
            {
                throw new InvalidOperationException(last);
            }
            string Value(string key) => result.GetProperty(key).GetString()!;
            AiChatResponse Tool(string name, object args) =>
                new(null, [new("ip-" + round, name, JsonSerializer.Serialize(args))], "tool_calls", "offline");
            AiChatResponse Invoke(string name, object arguments)
            {
                Console.WriteLine("Agent " + name);
                return Tool(AiToolCatalog.CallName, new
                {
                    name,
                    arguments
                });
            }
            AiChatResponse response = ++round switch
            {
                1 => Tool(AiToolCatalog.SearchName, new { query = "自定义IP核" }),
                2 when result.GetProperty("tools").GetArrayLength() >= 5 => Invoke("ag32_ip_create",
                    new
                    {
                        template = "register_port",
                        id = "user_io",
                        title = "自定义端口",
                        version = "1.0.0"
                    }),
                3 => Invoke("ag32_ip_publish", new { package_id = Package = Value("packageId"), target = "project", parent = "src" }),
                4 => Invoke("ag32_ip_import", new { directory = Value("path") }),
                5 when Value("packageId") == Package => Invoke("ag32_interconnect_read", new { }),
                6 => Invoke("ag32_interconnect_preview", new { expected_revision = Revision = Value("revision"), changes_json = $$$"""
                    {"upsert":[{"name":"regs","id":"registers","parameters":{"WORDS":4}},
                      {"name":"send","packageId":"{{{Package}}}","parameters":{"WIDTH":4},"inputs":{"sample":"MCU"},"outputs":{"pins":"local"},"windowOffset":256},
                      {"name":"recv","packageId":"{{{Package}}}","parameters":{"WIDTH":4},"inputs":{"sample":"send.pins"},"outputs":{"pins":"gpio"},"windowOffset":512}]}
                    """ }),
                7 when result.GetProperty("packages")[0].GetProperty("needsCheck").GetBoolean() =>
                    Invoke("ag32_ip_check", new
                    {
                        package_id = Package,
                        preview_id = Preview = Value("previewId")
                    }),
                8 when result.GetProperty("configurations").GetInt32() == 4 =>
                    Invoke("ag32_interconnect_apply", new
                    {
                        preview_id = Preview
                    }),
                9 when result.GetProperty("applied").GetBoolean() => new("已挂载", [], "stop", "offline"),
                10 => Invoke("ag32_interconnect_read", new { }),
                11 => Invoke("ag32_ip_verify", new { expected_revision = Value("revision") }),
                12 => Finish(result),
                _ => throw new InvalidOperationException($"Agent round {round}: {last}")
            };
            return Task.FromResult(response);
        }

        private AiChatResponse Finish(JsonElement result)
        {
            File.WriteAllText(Path.Combine(output, "verify.json"), result.GetRawText());
            Console.WriteLine(result);
            Check(result.GetProperty("verified").GetBoolean() && !result.GetProperty("stale").GetBoolean() &&
                result.GetProperty("requestedSysMhz").GetInt32() == 200 &&
                result.GetProperty("layouts").GetArrayLength() == 3, "three layouts with margin at 200 MHz");
            return new("已验证", [], "stop", "offline");
        }
    }

    internal static async Task RunAsync(string runtime, string archive, string directory, string? externalExample = null)
    {
        var output = Path.GetFullPath(directory);
        if (Directory.Exists(output))
        {
            throw new IOException("Use an isolated new directory.");
        }
        var root = Path.Combine(output, "自定义IP");
        var licensing = new Ag32PinMappingBuildService(new ToolsetCatalog(Path.Combine(runtime, "toolsets")));
        await using var services = new WorkbenchService(runtime, Path.Combine(output, "data"), null, licensing.LicenseDirectory);
        var pack = await new PackRepository(Path.Combine(output, "packs")).ImportAsync(Path.GetFullPath(archive));
        await new ProjectService().CreateAsync(pack, "AG32VF303CCT6", "minimal", "mcp_custom", root, enableAg32Logic: true);
        var approval = new Approval();
        await using var session = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, root, approval, includePlugins: false));
        async Task<JsonElement> Call(string name, object args, string? error = null)
        {
            var response = await session.CallToolAsync(name, JsonSerializer.Serialize(args));
            var value = JsonSerializer.Deserialize<JsonElement>(response);
            if (error == null ? value.TryGetProperty("error", out _) :
                !value.TryGetProperty("code", out var code) || code.GetString() != error)

            {
                throw new InvalidOperationException($"{name} expected {error ?? "success"}, received {response}");
            }
            if (error != null)
            {
                Console.WriteLine($"PASS {name} rejects {error}");
            }
            return value;
        }
        var bank = await Call("ag32_ip_create", new
        {
            template = "register_bank",
            id = "custom_regs",
            title = "寄存器",
            version = "1.0.0",
            parameters_json = """{"WIDTH":4,"RW":1,"WO":1,"RO":2}"""
        });
        Check(bank.GetProperty("manifest").GetProperty("registers").GetArrayLength() == 4, "wizard permissions");
        const string invalid = "AG32_INTERCONNECT_INPUT";
        await Call("ag32_ip_create", new
        {
            template = "register_bank",
            id = "bad",
            title = "无效",
            version = "1.0.0",
            parameters_json = """{"WIDTH":4,"WIDTH":5}"""
        }, invalid);
        var handle = bank.GetProperty("packageId").GetString();
        await Call("ag32_ip_publish", new
        {
            package_id = handle,
            target = "library"
        }, "AG32_IP_UNCHECKED");
        await Call("ag32_ip_publish", new
        {
            package_id = handle,
            target = "project",
            parent = "src"
        }, "MCP_APPROVAL_DENIED");
        await Call("ag32_ip_versions", new
        {
        }, "MCP_APPROVAL_DENIED");
        Check(!Directory.Exists(Path.Combine(root, "src/custom_regs")), "no writes on denial");
        await using (var other = await StudioXMcpSession.CreateAsync(new StudioXMcpTools(services, root, approval, includePlugins: false)))

        {
            Check((await other.CallToolAsync("ag32_ip_check", JsonSerializer.Serialize(new
            {
                package_id = handle
            }))).Contains(invalid),
                            "package handles are session-local");
        }

        approval.Allow = true;
        await Call("ag32_ip_import", new
        {
            directory = "../untrusted"
        }, "MCP_PATH");
        await Call("ag32_ip_import", new
        {
            directory = ".",
            root_id = "unknown"
        }, "MCP_EXTERNAL_GRANT");
        await Call("ag32_ip_publish", new
        {
            package_id = handle,
            target = "project",
            parent = "device"
        }, "MCP_DIRECTORY");
        if (externalExample != null)
        {
            var grant = await Call("external_project_open", new
            {
                directory = Path.GetFullPath(externalExample)
            });
            var root_id = grant.GetProperty("rootId").GetString();
            await Call("ag32_ip_import", new
            {
                directory = "../",
                root_id
            }, "MCP_EXTERNAL_PATH");
            var imported = await Call("ag32_ip_import", new
            {
                directory = ".",
                root_id
            });
            var derived = await Call("ag32_ip_create", new
            {
                template = "revision",
                source_package_id = imported.GetProperty("packageId"),
                id = imported.GetProperty("id"),
                title = "派生版本",
                version = "1.0.1"
            });
            Check(derived.GetProperty("sha256").GetString() != imported.GetProperty("sha256").GetString() &&
                !derived.GetProperty("checkedDefaults").GetBoolean(), "external read grant and independent revision");
        }
        var agent = new OfflineAgent(output);
        var ai = new AiAgentService(agent, new(), session);
        var response = await ai.SendAsync(root, "制作自定义IP核并接线、自检、应用", progress: agent);
        Check(response.Text == "已挂载" && agent.Applied && agent.Published, "agent package and canvas notifications");
        await Call("ag32_ip_publish", new
        {
            package_id = agent.Package,
            target = "project",
            parent = "src"
        }, "AG32_SOFT_IP");
        var original = Path.Combine(root, "src/user_io/ip.json");
        await File.WriteAllTextAsync(original, (await File.ReadAllTextAsync(original)).Replace("自定义端口", "更名端口"));
        await Call("ag32_ip_verify", new
        {
            expected_revision = agent.Revision
        }, "AG32_INTERCONNECT_STALE");
        await Call("ag32_ip_publish", new
        {
            package_id = agent.Package,
            target = "library"
        });
        var snapshot = await Call("ag32_ip_versions", new
        {
            instance = "recv"
        });
        Check(snapshot.GetProperty("packageId").GetString() == agent.Package, "embedded package round trip");
        string Revision(JsonElement read) => read.GetProperty("revision").GetString()!;
        Task<JsonElement> Read() => Call("ag32_interconnect_read", new
        {
        });
        var revision = Revision(await Read());
        var reconfigure = await Call("ag32_interconnect_preview", new
        {
            expected_revision = revision,
            changes_json = """{"upsert":[{"name":"send","parameters":{"WIDTH":5}},{"name":"recv","parameters":{"WIDTH":5}}]}"""
        });
        Check(reconfigure.GetProperty("packages")[0].GetProperty("needsCheck").GetBoolean(),
            "parameter changes cannot reuse checks from other configurations");
        await Call("ag32_interconnect_apply", new
        {
            preview_id = reconfigure.GetProperty("previewId")
        }, "AG32_IP_UNCHECKED");
        Task<JsonElement> Switch(string? id, string? error = null) => Call("ag32_interconnect_preview",
            new
            {
                expected_revision = revision,
                changes_json = JsonSerializer.Serialize(new
                {
                    switchVersion = id
                })
            }, error);
        var incompatible = await Call("ag32_ip_create", new
        {
            template = "register_bank",
            id = "user_io",
            title = "不兼容",
            version = "2.0.0"
        });
        await Switch(incompatible.GetProperty("packageId").GetString(), "AG32_SOFT_IP");
        var conflict = await Call("ag32_ip_import", new
        {
            directory = "src/user_io"
        });
        await Switch(conflict.GetProperty("packageId").GetString(), "AG32_SOFT_IP");
        Check(conflict.GetProperty("packageId").GetString() != agent.Package, "modified files cannot replace the original snapshot");
        var next = await Call("ag32_ip_create", new
        {
            template = "register_port",
            id = "user_io",
            title = "端口升级",
            version = "1.1.0",
            parameters_json = """{"WIDTH":6}"""
        });
        var nextId = next.GetProperty("packageId").GetString();
        var change = await Switch(nextId);
        Check(change.GetProperty("modified").GetArrayLength() == 2, "atomic migration of both instances");
        var preview = change.GetProperty("previewId").GetString();
        await Call("ag32_interconnect_apply", new
        {
            preview_id = preview
        }, "AG32_IP_UNCHECKED");
        await Call("ag32_ip_check", new
        {
            package_id = nextId,
            preview_id = preview
        });
        approval.DenyArchive = true;
        await Call("ag32_interconnect_apply", new
        {
            preview_id = preview
        }, "MCP_APPROVAL_DENIED");
        Check(Revision(await Read()) == revision, "denied archive leaves the project unchanged");
        approval.DenyArchive = false;
        await Call("ag32_interconnect_apply", new
        {
            preview_id = preview
        });
        var updated = await Read();
        revision = Revision(updated);
        var recv = updated.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == "recv");
        Check(recv.GetProperty("version").GetString() == "1.1.0" && recv.GetProperty("windowOffset").GetInt32() == 512 &&
            recv.GetProperty("inputs").GetProperty("sample").GetString() == "send.pins" &&
            recv.GetProperty("parameters").GetProperty("WIDTH").GetInt32() == 4, "migration preserves wiring, parameters and AHB");
        Check((await Call("ag32_ip_versions", new
        {
            id = "user_io"
        })).GetProperty("items").GetArrayLength() == 2,
            "immutable personal library contains both versions");
        var old = await Call("ag32_ip_versions", new
        {
            id = "user_io",
            version = "1.0.0"
        });
        var rollback = await Switch(old.GetProperty("packageId").GetString());
        await Call("ag32_interconnect_apply", new
        {
            preview_id = rollback.GetProperty("previewId").GetString()
        });
        var restored = await Read();
        Check(Revision(restored) != revision && restored.GetProperty("items").EnumerateArray()
            .Count(i => i.GetProperty("version").GetString() == "1.0.0" && i.GetProperty("id").GetString() == "user_io") == 2,
            "rollback to archived package");
        if (externalExample != null)
        {
            var stamp = Path.Combine(output, "data/soft-ip/versions/user_io/1.1.0/sha256.txt");
            await File.WriteAllTextAsync(stamp, new string('0', 64));
            await Call("ag32_ip_versions", new
            {
                id = "user_io",
                version = "1.1.0"
            }, "AG32_SOFT_IP");
            return;
        }
        await File.AppendAllTextAsync(Path.Combine(root, "src/main.c"), """

            int check_custom(uint32_t *p) { return SX_send_Enable() && SX_recv_Sample(p); }
            """);
        var verification = await ai.SendAsync(root, "联合编译并验证三布局", progress: agent);
        Check(verification.Text == "已验证", "agent consumed timing report");
    }
}
