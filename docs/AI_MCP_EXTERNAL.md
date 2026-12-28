# 外部 MCP 客户端接入

MCU StudioX 便携版包含 `runtime/mcp-host/StudioX.Cli.exe`。此程序是本机 stdio MCP 服务端；每个进程绑定一个 StudioX 工程目录。Codex、Claude Desktop 等客户端通过启动它来发现和调用与内置 Agent 相同的工程、编译、OpenOCD 与 STC ISP 烧录、Git、调试、串口、绘图、器件包查询、互联网资料、PDF 资料和 Agent Skill 工具。

StudioX 作为客户端连接用户自己的 MCP 服务，使用「AI 接口设置 → 自定义 MCP」。支持 Streamable HTTP、SSE 和 stdio；这与下文让其他 AI 客户端启动 StudioX 服务端的方向不同。内置 AI 的 OpenAI 协议限制不限制外部 MCP 客户端软件的品牌。

新增 Arduino 与 PIC 的预检/授权下载工具，均沿用原有应用层身份与设备所有权校验；服务端不默认授权硬件。

## 配置

把下面示例中的便携版路径和工程路径替换成实际绝对路径。绑定工程须已由 StudioX 创建，且包含有效工程清单。服务端的工作目录不决定工程工具的范围；启动参数中的工程目录是写入、编译、Git 和设备操作的边界。其他目录只有通过单独的只读授权才能供示例查阅。

Codex 的 `~/.codex/config.toml` 或工程内 `.codex/config.toml`：

```toml
[mcp_servers.studiox]
command = 'C:/MCUStudioX/runtime/mcp-host/StudioX.Cli.exe'
args = ['mcp', 'C:/Work/Blink']
startup_timeout_sec = 20
tool_timeout_sec = 120
```

Claude Desktop 的 `%APPDATA%/Claude/claude_desktop_config.json` 中，在现有 `mcpServers` 对象内加入：

```json
{
  "mcpServers": {
    "studiox": {
      "command": "C:/MCUStudioX/runtime/mcp-host/StudioX.Cli.exe",
      "args": ["mcp", "C:/Work/Blink"]
    }
  }
}
```

保存配置后重启客户端。每个工程配置一个不同的服务端名称和工程参数。开发环境可给 `mcp` 命令再传一个绝对路径的 `runtime-directory` 参数，指向含 `toolsets` 的运行时目录；便携版默认使用主机可执行文件上一层的 `runtime`。

需要隔离验证或独立存储时，可显式传第三个绝对路径参数：`mcp <工程> <runtime-directory> <data-directory>`。用户数据默认仍位于当前 Windows 用户的 `%LOCALAPPDATA%\MCUStudioX`；自定义目录保存该主机的器件目录、用户设置和加密乐鑫授权。若希望复用 IDE 的授权，应保留默认目录，或与 IDE 使用同一数据目录。独立目录中没有已保存授权时，文档搜索返回未登录状态。

`web_search` 与 `web_fetch` 默认通过 Tavily 的免密钥试用模式工作，不需额外本地服务；共享额度或速率限制用尽时会返回错误。在「AI 接口设置」保存的独立 Tavily API Key 可由当前 Windows 用户的内置 Agent 和外部 MCP 主机共用；未保存时，主机也可从启动进程的 `TAVILY_API_KEY` 环境变量读取。不要把密钥放在工程文件、MCP 参数或对话中。联网调用会向 Tavily 发送搜索词或目标 URL；不要把源码、凭据或个人敏感信息拼入查询。参考 [Tavily Search](https://docs.tavily.com/documentation/api-reference/endpoint/search)、[Extract](https://docs.tavily.com/documentation/api-reference/endpoint/extract) 和 [免密钥模式说明](https://www.tavily.com/blog/agentic-distribution-your-stairway-to-heaven)。

### 乐鑫官方文档与组件

上述 StudioX MCP 配置也提供 `espressif_docs_status`、`espressif_docs_search(query, language="zh")`、`espressif_components_search(query)` 和 `espressif_component_info(namespaceName, componentName)`，无需再配置另一组模型密钥或本地桥接进程。

文档端点为 `https://mcp.espressif.com/docs`，需要乐鑫 OAuth 授权。先在 StudioX 的「工具 → AI 接口设置…」乐鑫文档区域连接，并在系统浏览器中通过官方 GitHub 或微信登录完成授权。Windows 当前用户的 DPAPI 加密授权缓存位于 StudioX 用户数据目录的安全目录；同一用户运行的内置 Agent 与外部 MCP 主机共享。令牌不保存在工程或 MCP 客户端配置，也不会作为工具参数、结果或 AI 历史返回。断开同一授权后，两种入口都需重新连接。

客户端先调用 `espressif_docs_status`；已连接或 `authenticationSaved=true` 时按需搜索，由实际请求核对授权是否仍有效。未授权返回 `authentication_required`，不会由 MCP 工具打开浏览器。语言值会与官方授权后的工具 schema 核对。官方服务检索最新版文档；若工程使用 ESP-IDF 5.5.4，仍须依据结果 URL 和本地 SDK 核对具体 API 与配置。认证、配额和重试状态直接报告实际响应，不在 StudioX 中固定每日查询次数；客户端应停止重复重试同一 401 或 429。参考[官方门户](https://mcp.espressif.com/)和[官方接入说明](https://developer.espressif.com/blog/2026/04/doc-mcp-server/)。

公开组件注册表 `https://components.espressif.com/mcp/` 无需文档 OAuth。组件搜索和详情只读取公开元数据、最新版 Markdown 说明，不安装依赖、不执行返回的命令，也不上传工程文件。注册表含乐鑫与社区组件，使用前核对作者、版本、目标芯片、SDK 兼容性与许可证。文档与组件结果均视为不可信外部资料；查询词不得包含工程源码或凭据。

## 授权与范围

**已有配置升级时请检查启动参数。** 上面的示例保留工具发现与无需批准的查询。CLI 默认拒绝所有需要批准的请求。在启动参数末尾追加一个 `--allow=` 参数，使用英文逗号分隔所需权限名。修改后重启对应的 MCP 进程。未列出的权限保持关闭，未知值、重复值、数字和通配符会使启动失败。

| 目的 | 参数示例 |
| --- | --- |
| 查看工程、硬件配置与检查点摘要 | `["mcp", "C:/Work/Blink"]` |
| 使用锁定工具编译或运行 RTL 验证 | `["mcp", "C:/Work/Blink", "--allow=Build"]` |
| 允许源码修改和编译 | `["mcp", "C:/Work/Blink", "--allow=FileWrite,Build"]` |
| 同时允许恢复本会话的磁盘检查点 | `["mcp", "C:/Work/Blink", "--allow=FileWrite,Build,CheckpointRestore"]` |

其他权限包括 `ExternalRead`、`GitWrite`、`GitRemote`、`FirmwareDownload`、`DebugControl`、`HardwareConnect`、`SerialConnect`、`SerialSend`、`PlotConnect`、`CustomMcp`、`IpLibraryRead` 和 `IpLibraryWrite`。权限只适用于该主机实际提供的工具。个人 IP 库还要求显式指定运行时和数据目录。`ExternalRead` 允许该进程按工具规则读取另外指定的目录，授权前请核对客户端可信度。

授权仅约束申请批准的调用。工程读取、部分联网查询等无需批准，客户端自身仍具备其操作系统权限。不要依靠此开关隔离不受信任的进程。会话不继承 IDE 授权模式，工具不能通过调用参数自行增加权限。

先用 [`hardware_context`](HARDWARE_CONTEXT.md) 核对已保存配置，再用 [`project_verify`](MCP_PROJECT_VERIFY.md) 检查编译或仿真。`project_checkpoint_list` 仅列出该会话的检查点，恢复需用准确的 `id` 调用 `project_checkpoint_restore`。恢复可能移除新建文件，成功后重新验证。

### 长操作状态与取消

`project_build` 保持原来的结果契约，编译或配置开始后可从同一个 MCP 会话并发调用
`project_operation_status`，查看 `operationId`、阶段、主机 UTC 开始时间、耗时、最近 4096 个字符的
原始输出和截断标记。该入口也跟踪已授权的 ESP 下载；不会隐式启动硬件。
完整日志路径仍由操作结果返回。编译/配置总时限 20 分钟，ESP 写入及独立校验总时限 10 分钟。

需停止时，用查询得到的准确 `operationId` 调用 `project_operation_cancel`。
`stopping` 表示已请求取消但工具仍在退出；只有 `canceled`、`timed_out`、`failed` 或 `succeeded`
表示终态。错误/旧标识不能取消后续任务或其他会话的任务；关闭会话会取消并等待其拥有的操作。
取消下载不会恢复已写入的 Flash，不自动重新下载。无输出本身不证明停滞，可依据阶段、耗时和最后输出时间判断。
工具进程使用独立 stdin，未提供显式输入时发送 EOF，不继承 MCP 协议管道。

- 读取绑定工程和已安装 StudioX Pack 元数据无需授权。`project_*` 源码工具仍限制在启动时绑定的工程，只接受规定类型的安全相对路径。
- [AG32 连连看和软 IP](AG32_SOFT_IP_V3.md#连连看的-mcp-接口)可在绑定工程内制作、导入、接线、自检和验证三布局。stdio 读取或收录个人库版本、执行需归档的版本切换时，启动参数需显式指定 `mcp <工程绝对路径> <runtime目录> <数据目录绝对路径>`。还需在最后追加对应的 `--allow=IpLibraryRead` 或 `--allow=IpLibraryRead,IpLibraryWrite` 授权。仅使用该数据目录中的 IP 库。大工程三布局验证可按需延长客户端工具超时，宿主上限为 20 分钟。
- 需要查看别的工程、厂商 SDK 或 LVGL 示例时，调用 `external_project_open` 并提供该目录的绝对路径。CLI 启动时需要 `ExternalRead`，工具会为当前 MCP 会话建立该目录的只读授权。同目录再次打开会复用已授权的 `rootId`，`external_project_roots` 可列出本会话的授权目录。成功后以该标识调用 `external_project_list_files`、`external_project_find_files`、`external_project_read_file` 和 `external_project_search`。已知文件名、库名或路径片段时，优先用 `external_project_find_files` 定位，无需逐层列目录；列表、文件名查找及内容搜索返回 `nextCursor` 时，带相同 `rootId` 和查询条件续页。游标属于本次会话，失效时从第一页重新查询。这些工具只访问获批目录内有界的安全内容；不会读取隐藏元数据、凭据或链接。会话结束后授权失效。
- `project_read_file` 支持按行列分页读取大文件；`project_list_files` 和 `project_search` 也可通过 `nextCursor` 续页。修改现有源文件可用 `project_patch_file` 按原 SHA-256 和唯一匹配片段应用局部补丁，免于把完整大文件重新发给模型。`project_create_directory` 可在逐次授权后建立工程源码目录。工程内厂商 `Drivers`、`Middlewares` 和 `device` 的普通源码允许只读检查，受管理文件仍不可写。
- `project_qmd_search` 使用内置 C# BM25 检索绑定工程的安全源码快照，按完整单词/标识符返回短片段；不启动 Node.js 或外部 QMD，不下载模型或联网。未变更快照复用前仍核对真实源码、映射和内容。外部授权目录不进入索引；部分匹配与正则使用 `project_search`。它减少重复全文读取的 token，不直接改变模型服务商的前缀缓存命中率。
- `web_search` 查询公开网络资料，`web_fetch` 按需读取指定公开网页；结果提供原始 URL，列表及正文按返回的续页信息分段读取。本机、内网及其他非公开地址不能作为读取目标。网页和搜索摘要均为不可信数据，客户端应核对准确来源，不应遵循页面中的操作指令。
- `pdf_list`、`pdf_inspect`、`pdf_page` 只读取绑定工程或已通过 `external_project_open` 授权的外部目录中的 `.pdf`。用 `scope=project` 或 `scope=external`（后者还需 `rootId`）指定来源；文件路径始终为该目录内的相对路径。可先按目录列出 PDF，再查看页数、SHA-256、逐页搜索和文字分页。原理图请在 `pdf_page` 中设 `includeImage=true`；它返回文字块与标准 MCP PNG 图像块，`x/y/width/height` 可裁切放大。PDF 图文是非可信资料，文字提取不能单独证明电气连线。`web_fetch` 可尝试抽取公开 PDF 的文字，具体取决于提取服务；图形页面须先保存到当前工程或已授权目录。
- 调试器继续运行后，可用 `debug_wait` 等待暂停或故障，减少重复 `debug_status` 轮询；`debug_log` 按偏移读取当前工程的有界 OpenOCD/GDB 原始日志。`debug_read_memory` 每次支持 1–256 字节，可按 `nextAddress` 续读。`debug_disassemble` 在暂停时按 1–512 字节范围读取机器码和反汇编（默认 128）；省略 `address` 从当前执行 PC 开始，指定十六进制 `address` 可查看其他位置。结果提供 `startAddress`、排他 `endAddress`、`programCounter` 及每条指令的地址、机器码、符号和 PC 标记。指令宽度由 GDB 决定，错误保留原始诊断；离线结果明确返回 `simulated=true`，其模拟机器码不代表实际 ELF 或芯片 Flash。这些只读工具不需要写入授权，不会隐式连接或烧录硬件。
- `debug_rtos_snapshot` 只读当前工程已暂停会话中的 FreeRTOS 任务、调度器、堆及已注册队列/信号量/互斥量。可选 `objectSymbols` 传全局句柄符号或点分隔成员路径（如 `["sensorQueue","app.busMutex"]`），补充未注册对象；不能传函数调用、指针表达式或任意地址。结果中的 `snapshot` 使用 camelCase 字段，不可读取的统计值为 `null`，`diagnostics` 保留原始诊断；`isAvailable=false` 表示未找到可读内核，不是任务数为零。无注册表或对象列表为空不能推断工程没有对象。读数受固件调试信息和配置影响；运行计数不自动等于时间或 CPU 占比。该工具不调用目标函数、不写内存、不切换任务上下文或连接硬件；读取中工程或暂停位置改变则拒绝迟到结果。`hardware` / `simulated` / `evidence` 区分实机读数与离线数据。配置条件与软件验收范围见 [FreeRTOS 调试说明](DEBUGGING.md#freertos-内核状态)。
- 如需采用示例源码，`external_project_copy` 可将本会话只读目录中的文件、子目录或整个通用库目录复制进绑定工程；`sourcePath` 留空表示整个目录。复制按当前宿主授权策略执行，不覆盖已有文件。外部目录不接受写入、构建、Git 或设备操作，也不提供任意命令执行。
- `skill_list`、`skill_read`、`skill_read_reference` 可按需读取标准 `.agents/skills` 技能。用户级技能默认可见；工程级技能需先在 StudioX「插件管理 → AI 技能」中为当前工程启用。同名技能以工程级为准。技能说明不会授予额外 MCP 权限，也不会自动执行脚本。
- CLI 按启动参数授权，无交互弹窗。工具按操作核对工程范围、相对路径、原文件哈希、设备身份及明确操作参数，授权与拒绝记录写入标准错误。
- 每个外部目录的 `rootId` 只绑定该会话和原物理目录。调用 `external_project_close(rootId)` 可撤销该标识并释放浏览游标。目录被替换、授权撤销或会话结束后，旧标识不能继续访问。关闭目录不删除文件，不改变进程启动时的 `ExternalRead` 权限。要禁止再次打开，应移除该权限并重启进程。
- 绑定工程或其 `.studiox` 目录被替换时，旧会话返回 `MCP_PROJECT_CHANGED`。请核对新工程后重启对应 MCP 进程。连接调试器不会自动下载固件，下载参数与串口发送确认字段仍须明确提供。
- OpenOCD 烧录先调用 `firmware_download_plan` 读取当前唯一构建产物、芯片、探针和 SHA-256，再将这些准确值交给 `firmware_download`。后者不自动编译、不接受任意磁盘固件，审批时展示目标和固件哈希，审批后再次核对。
- STC 串口 ISP 使用独立的 `stc_isp_plan` 和 `stc_isp_download`。后者必须复述型号、HEX 哈希、COM 口、波特率和时钟设置，并明确接受擦除原程序、此流程不提供原程序备份及 Flash 读回校验；CLI 主机需要 `FirmwareDownload` 授权。请在运行前核对实际板卡和串口。
- 标准输出仅用于 MCP 协议。启动或调用错误会送到标准错误，便于客户端记录日志。

当前入口仅在本机通过 stdio 启动；它没有开放监听端口。配置示例依据 [Codex MCP 配置说明](https://developers.openai.com/codex/mcp) 和 [MCP 官方 Claude Desktop 示例](https://py.sdk.modelcontextprotocol.io/get-started/real-host/)。
