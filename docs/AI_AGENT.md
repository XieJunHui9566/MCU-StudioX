# AI Agent 与命令行

打开工程后，点击窗口右上角的 AI 按钮，右侧会展开聊天栏。内置 Agent 通过真实 MCP 客户端发现并调用 StudioX 的工程工具。外部客户端可启动同一套工具的本机 stdio 服务端，配置见 [外部 MCP 客户端接入](AI_MCP_EXTERNAL.md)。

## 器件包编程参考

内置 Agent 和 AI 灰字补全共用器件包版本目录里的 `agent-guide.md`。StudioX 按工程锁定的包 ID、版本、内容指纹、准确型号和模板选取参考段。例如 PY32F030 的 HAL 工程会带上该系列的注意事项和 HAL 初始化提示，LL 工程则使用对应的 LL 段。不同芯片的引脚、电路、晶振和实际库配置仍需核对工程与硬件资料。

每份指南约 2 KB。请求只向当前模型服务发送匹配的参考段，其中包含包 ID、版本、型号和模板。切换工程或模板后会重新选择。参考内容不授予操作权限，也不写进历史问答。

灰字补全还会发送语言名和当前文件光标前最多 2400 个字符、光标后最多 800 个字符，不附带本地路径或聊天记录，也不调用工具。没有对应包、指纹不符或指南被修改时，Agent 和灰字补全都会跳过参考段，预测仍可根据语言和光标附近的代码进行。

## 让 Agent 操作 AG32 连连看

在启用自定义逻辑的 AG32 工程中，可以直接说“先预览四路互锁与 SPI 路由，把换向死区设成 8 拍，自检 guard，列出未绑定的脚，暂时别保存”。确认方案后再说“应用刚才的预览，重新读取 AHB 寄存器表”。操作会走已有的工程权限和未保存修改检查。预览仅在当前会话内保留，新预览会替换旧预览。

自定义核也可直接交给 Agent。例如“导入 src/user_io，挂两个 4 位实例，把 send.pins 接到 recv.sample，给我看 AHB 地址和自检结果”。确认后可要求“应用预览，收录到个人库，联合编译并报告三个布局的最低余量”。升级或回退时指定包标识与准确版本，Agent 会先核对全部同核实例。切换前需分别授权工程写入和个人库归档。

详见[连连看的 MCP 接口](AG32_SOFT_IP_V3.md#连连看的-mcp-接口)。引脚分配、联合编译和硬件下载各有独立入口。

## API 设置

未保存当前接口的 API Key 时，聊天栏提示“未配置 API”，已保存的工程历史仍可查看。从「工具 → AI 接口设置…」打开独立设置窗口，可填写兼容服务的 API 路由地址、模型标识和 API Key，以及可选的 Tavily 联网检索 Key。默认服务为 DeepSeek，默认 Base URL 是 `https://api.deepseek.com`，默认模型是 `deepseek-flash`。Base URL 可为 HTTPS 基础地址或完整 /chat/completions 地址，不带账号、查询参数或片段。仅支持 OpenAI 兼容的 Chat Completions API（包括 DeepSeek），不支持 Anthropic Messages API。模型 API Key 与 Tavily Key 分别保存在当前 Windows 用户的凭据管理器中，不写入工程文件或源码仓库。提问内容及 Agent 读取的工程内容会按会话需要发送给所选 API 服务。

右侧 AI 聊天栏用气泡区分用户、助手与 IDE 操作。输入框右下角显示模型名和当前思考强度，点击后才展开强度滑条。DeepSeek 官方接口可选择「关闭、低、高、最大」，最高档发送 `reasoning_effort=max`；其他兼容接口不自动发送该专有参数。强度保存在用户 AI 设置中。模型名旁的小圆环显示上下文占比，悬停可查看具体用量；它采用 API 返回的最近一次请求 `prompt_tokens`，不把历次请求相加。较早的工具批次压缩后，圆环会随实际请求用量下降。输入框下方常驻显示最近一轮 API 报告的缓存命中 token、已报告总量和比例；只有部分字段时显示已返回的数值，不推算比例。旧对话未保存缓存字段或接口未返回数据时，明确显示暂无记录。DeepSeek 已知模型使用其公开的上下文窗口大小；其他模型或接口若没有配置窗口上限，圆环不显示比例，悬停仍可查看已用 token 数。可在接口设置中填写服务商公布的上下文窗口 token 数。

Enter 直接发送，左 Shift+Enter 换行；右 Shift 不触发换行。中文输入法的候选确认不会发送消息，按住 Enter 不会重复发送。

Agent 工作时仍可在输入框调整方向。发送的新文字会显示为「待注入」。模型正在生成时会先中断生成，再按补充要求继续。正在执行的工具先返回结果，同批尚未启动的调用会收到 `AI_TOOL_SKIPPED`，模型收到新的指令后再决定下一步。用户拒绝权限或一项修复写入失败时，也会跳过同批剩余调用。已成功的修改仍然保留，可在「AI 修改」页核对。

中断请求可能不返回 usage，不能将其视为零用量或保证停止服务端计费。模型若已给出最终回答但排队提示已经接受，会先处理提示再结束。待注入提示可以从输入框上方撤回。请求取消或失败时尚未注入的文字会放回输入框。已注入的「调整方向」会作为用户气泡保存在本工程的对话历史中。

## 技能入口与自定义 MCP

聊天输入区的「✦ 技能」可选择 `SKILL.md` 或完整技能文件夹导入，也可将选中技能加入输入框。默认随程序发布 `mcu-code-style` 代码风格技能；发现阶段仅加入名称、简介，正文和引用由模型按需读取。导入技能保存于 StudioX 用户数据目录的 `skills` 下，不修改其他应用的技能目录。导入拒绝链接、重名覆盖、非法 frontmatter 和过大目录，失败清除临时文件；不会执行技能脚本或自动信任工程技能。工程技能仍在插件管理中显式启用。

「工具 → AI 接口设置 → 自定义 MCP」支持添加、编辑、测试、禁用和删除服务。`http` 为 Streamable HTTP，`sse` 为旧式 SSE，`stdio` 为本地 `.exe` 的直接启动，参数逐行填写。远端必须 HTTPS，本机回环可 HTTP；不会安装 Node 或全局运行环境。Bearer Token 使用当前 Windows 用户凭据管理器，按服务连接身份隔离，不进入 `ai-mcp.json`、模型上下文或工程。改变地址/程序需重新授权连接；缓存客户端不会继续调用旧地址。

Agent 通过 `mcp_server_list`、`mcp_server_tools`、`mcp_server_call` 按需使用自定义服务。连接和每次调用使用 `CustomMcp` 授权：逐次确认和全面授权均显示卡片，完全访问沿用用户选定的自动授权。远端 `readOnlyHint` 不授予权限，不开放服务端采样和本地资源回调。测试连接只做初始化及列工具，但 stdio 会实际启动选定程序。自定义服务支持工具文本结果，尚不转发远端资源、提示词、图片或 OAuth 登录；OAuth 服务仍可使用独立的内置授权集成。

## DeepSeek 输入与缓存

工具定义采用固定小前缀：常用编辑工具直接提供，其余用 `studiox_tool_search` 获取 schema，再经 `studiox_tool_call` 调用相同 MCP 工具，不改变权限和校验。固定样例 97 个工具的定义载荷由 92,774 降至 7,749 字节（91.6%）；这不是总 token 或费用的同比估计。工具结果按 JSON 值无损去除缩进和中文 Unicode 转义；按行检索和局部修改继续优先，避免反复读取全文。

系统提示与工具定义在同一次任务中固定；连续对话保存实际使用的完整协议快照，普通回答和工具调用的推理字段均保留。重开对话继续追加原协议，技能目录变化在历史末尾追加完整替代快照，不修改原有前缀。活动协议超过 140,000 字符或 224 条消息后集中回收到约 64,000 字符、120 条消息；跨轮历史超过 180,000 字符或预留容量时集中整理，保留最近完整工具批次、方向调整和有界历史节选。字符数是客户端内存预算，不是 token 计数；大批次可超过低水位，仍须满足整体请求限制。源码和状态缺失时必须重新读取，不缓存文件读取、编译或硬件操作结果来冒充实时状态。路线、对照方法及边界见 [缓存稳定性](AI_CACHE.md)。

DeepSeek 前缀缓存默认由服务端自动管理，依据官方规则复用稳定前缀；不添加 OpenAI 专用缓存字段，不使用 GitHub 提议但未正式提供的显式缓存句柄。UI 只显示 API 实际返回的 prompt/cache hit/cache miss，缓存命中降低计费不等于输入 token 消失。未调用付费 API，在线命中率、回答质量和实际账单节约比例待实际使用观察。研究来源及验证见 [本轮记录](AI_ASSISTANT_REDESIGN_20261030.md)。

新增 `arduino_upload_plan/arduino_upload` 和 `pic_download_plan/pic_download` 补齐 IDE 已有下载能力。预检不连接设备，下载需复述绑定固件/设备设置的 approvalId，复用应用层授权、设备租约和校验，PIC 保留原备份与 EEPROM/用户 ID 范围。新增工具的离线验收不构成烧录授权。

## 工程对话历史

聊天栏右上角的时钟图标打开本工程的历史列表，圆圈加号新建对话；历史弹层内可继续或手动删除所选对话。完整记录供查看；连续协议按容量整理，不因超过六轮而逐轮滑动。没有新式协议快照的旧对话使用最近六轮回放，并从这次请求建立连续快照。切换工程时自动切换到该工程的历史。

历史保存在当前用户数据目录的 `ai-conversations` 子目录中，按工程绝对路径隔离；不会复制工程、SDK 或开发环境组件，也不会写入工程目录。为兼容 DeepSeek 思考模式的多轮工具调用，记录除可见消息外还含模型推理协议字段、已读取的工程或外部示例文本及工具结果，因此这些历史文件应视为含源码内容的用户数据。API Key 不进入历史。每工程最多 64 条对话，每条最多 512 KiB、256 轮；接近空间上限时从最旧轮起回收工具协议和推理文本，保留可见问答。只有可见文本本身仍超限时才提示新建或手动删除。

## MCP 工具

### 桌面编辑器与授权模式

聊天栏底部可选择以下模式，点击即生效。授权记录位于用户数据目录 `agent-access`，绑定 Windows 工程路径、工程目录和 `.studiox` 目录身份。首次使用新版时，只有路径的旧授权不沿用。新工程、目录被替换或无法确认身份时默认逐次确认。保存失败会让本次会话回到逐次确认，重开后请检查原有设置。外部 MCP 客户端使用独立的启动权限。

| 模式 | 自动批准范围 |
|---|---|
| 逐次确认 | 保留现有授权卡；只读工程查询直接执行 |
| 全面授权 | 当前工程文件编辑、Agent 修改保存、构建和本地 Git 操作。外部目录读取、设备、串口及 Git 远端仍显示授权卡 |
| 完全访问 | 可自动批准外部目录读取、设备与串口操作、Git 远端等请求。保存用户草稿和恢复磁盘检查点仍须确认 |

**三种模式均保留两项确认。** 编译前保存包含用户未保存内容的缓冲区时单独询问。Agent 调用 `project_checkpoint_restore` 时也单独询问，列出要恢复或移除的文件。

降低授权模式会同时撤销本会话的外部目录授权。也可让 Agent 单独调用 `external_project_close` 关闭一个目录。目录被替换后旧 `rootId` 失效，新目录须重新授权。绑定工程或其 `.studiox` 目录被替换后，请重新打开工程。

#### 直接写入与恢复

「AI 修改」页同时显示缓冲区编辑计划和磁盘检查点。源码新建、直接编辑与补丁、AG32 引脚方案应用、连连看应用和逻辑工作流设置会按实际写入文件记录变更。选择「磁盘检查点」可查看前后内容，点击「恢复此检查点」按原始字节恢复整组文件，也会移除该次新建的文件。对已经改变的文件、未保存编辑、已使用过的检查点或工程清单变化，恢复会停止。恢复后须重新验证。

`project_checkpoint_list` 可查看同一会话的记录。`fileCount` 是整组文件数，`filesTruncated` 为真时仅列出部分路径。恢复始终针对整组。检查点只在内存中保留最近 32 组且原始字节合计不超过 32 MiB。编辑器计划仍用原有撤销功能。检查点不恢复外部复制、目录结构、个人 IP 库、Git 历史、构建产物或设备状态。

模式决定是否询问，不改变工具自身的目标、路径、器件身份、固件哈希、文件冲突和会话所有权校验。「完全访问」不新增任意终端命令或外部目录写入工具，也不意味着插件进程成为权限沙箱。可随时切回「逐次确认」；已开始的操作由停止按钮取消。

桌面 Agent 额外提供以下工具；外部 stdio MCP 不绑定编辑器，不暴露这些工具：

| 工具 | 用途 |
|---|---|
| `editor_context` / `editor_read` | 当前文件、光标、选区、打开文件及未保存正文；读取与修改仍遵循工程源码路径策略 |
| `editor_search` | 在磁盘源码与打开的未保存正文中搜索 |
| `editor_inspect` | C/C++ 定义、引用和与当前正文匹配的实时诊断 |
| `editor_plan_changes` | 用正文哈希和唯一匹配的原文块生成跨文件预览 |
| `editor_plan_refactor` | 使用 C/C++ 语义服务生成重命名、格式化、诊断修复计划 |
| `editor_apply_plan` | 按当前授权模式应用勾选的修改块；跨文件语义重命名整体应用 |
| `editor_task_status` | 查询本任务的计划、应用状态和验证证据 |

「AI 修改」页保留本编辑器会话中通过上述编辑器工具生成的计划，可逐块查看前后内容、应用所选修改、撤销单个计划或整个任务。应用先更新缓冲区，写入前保留本地历史。撤销只反向修改 AI 改过的区域，保留后续独立手工编辑；区域冲突时整批停止，不用旧全文覆盖现有内容。传统 `project_*` 文件工具与外部复制仍保留原有磁盘操作及聊天记录，不归入该预览页。计划在切换工程或退出时结束，源码草稿和本地历史仍按编辑器机制保存。

审阅时选择文件，可查看带真实行号的完整修改前后源码，复用源码字体与 C/C++、Arduino、Python 等语言配色。红色背景表示删除或被替换的原文，绿色背景表示新增或替换结果；深底色定位变化字符，零长度变化保留插入/删除位置标记，语法前景色保持可读。点击修改块定位两侧，勾选变化立即更新结果预览；宽窗口左右对照，窄窗口上下对照，按对应位置同步滚动。全文不截断，大幅变化超出差异计算预算时明确提示按整块标记，实际修改仍使用原计划。切换主题和源码字号后，已打开的审阅页同步更新。离线真实控件验收入口为 `--preview-agent-review <新输出目录>`，不调用在线模型或硬件。

审阅长文件时，滚轮、滚动条和翻页均以正在操作的一侧为准；另一侧按差异位置跟随，不能在大段新增或删除内容中反向拉回。相同计划只更新状态时保留两侧的纵向及横向浏览位置，调整窗口或切换上下布局不自动跳到旧光标。上述离线验收同时覆盖 900 行原文、独立增删块、原生窗口滚轮和半格累积、文件末尾、状态刷新，以及深浅主题、自定义强调色和较大字体。

内置 Agent 可以结合 `editor_context` 的编辑器状态和 [`hardware_context` 的已保存配置](HARDWARE_CONTEXT.md) 规划修改。构建前再次检查冲突和保存状态，使用工程锁定的工具链。[`project_verify`](MCP_PROJECT_VERIFY.md) 支持编译、按需 RTL 仿真、结构化诊断和修复后自动复验。失败、取消或后续编辑会使旧的验证结论失效。编译成功不代表实板验证。Python 支持正文读取、搜索与文本修改计划，语义重构和实时诊断目前接入 C/C++。

离线模型驱动真实 MCP、clangd、GCC 和桌面交互的验证记录见 [Agent 编辑与授权验收](AI_AGENT_WORKSPACE_VALIDATION.md)。下表的授权要求由桌面模式或 [外部 MCP 启动权限](AI_MCP_EXTERNAL.md#授权与范围) 处理。

| 范围 | 工具 | 行为 |
|---|---|---|
| 工程与编程 | `project_info`、`project_list_files`、`project_read_file`、`project_search`、`project_edit_file`、`project_patch_file`、`project_create_file`、`project_create_directory` | 当前工程内安全路径；大文件分段读取，局部补丁以原文件 SHA-256 和唯一匹配校验防止误写；器件与厂商源码可读，但受管理文件仍不可修改 |
| 本地源码检索 | `project_qmd_search` | 内置 C# BM25 按完整单词和标识符检索安全源码快照，返回短片段；部分匹配和正则使用 `project_search` |
| 互联网资料 | `web_search`、`web_fetch` | 用 Tavily 搜索公开网页并按需读取页面内容；结果按需续页，返回原始 URL 供核对；不访问本机或内网地址 |
| PDF 数据手册与原理图 | `pdf_list`、`pdf_inspect`、`pdf_page` | 在当前工程或已授权的外部目录内发现 PDF、查页码与文字、按页读取；原理图可按页面区域返回图像供视觉模型核对连线 |
| 外部示例 | `external_project_open`、`external_project_close`、`external_project_roots`、`external_project_list_files`、`external_project_find_files`、`external_project_read_file`、`external_project_search`、`external_project_copy` | 授权目录在当前 MCP 会话内只读，同一目录复用授权标识。目录与搜索结果可用 `nextCursor` 续页。复制到当前工程须取得写权限且不覆盖已有文件 |
| 编译 | `project_build`、`project_build_log` | 使用工程锁定的内置开发环境组件配置或编译；按需分段读取原始日志 |
| 烧录 | `firmware_download_plan`、`firmware_download` | 只读预检当前工程唯一的已编译固件、目标型号、SHA-256 与探针；授权后使用 OpenOCD 核对目标、按映像范围擦写、校验并复位运行 |
| STC 串口 ISP | `stc_isp_plan`、`stc_isp_download` | 只读预检已编译 HEX、准确型号、COM 口、波特率、时钟设置和 SHA-256；明确接受可能整片擦除及无读回后再授权下载 |
| Git | `git_status`、`git_diff`、`git_log`、`git_stage`、`git_commit`、`git_branch`、`git_remote` | 检查本工程仓库；变更操作需授权，不提供强制推送或破坏性重置 |
| 调试 | `debug_status`、`debug_wait`、`debug_log`、`debug_start_offline`、`debug_start_hardware`、`debug_control`、`debug_breakpoint_set`、`debug_breakpoint_remove`、`debug_read_memory`、`debug_disassemble`、`debug_rtos_snapshot`、`debug_snapshot` | 等待断点或状态变化、按偏移读取有界原始日志；暂停时读取内存、反汇编及 FreeRTOS 任务/堆/同步对象，未知统计值保留为空和诊断；硬件附加不隐式下载或烧录 |
| 串口 | `serial_list_ports`、`serial_status`、`serial_connect`、`serial_send`、`serial_read`、`serial_read_raw`、`serial_disconnect` | Agent 自有端口会话；发送需授权，可读终端文本及有界原始 RX 帧 |
| 绘图 | `plot_start`、`plot_snapshot`、`plot_stop` | Agent 自有的 16 通道串口绘图采集或离线演示；快照最多 200 组样本 |
| 器件资料 | `device_search`、`device_info`、`device_templates` | 查询已安装且通过校验的 StudioX 格式 1 包，返回型号、内存、模板、探针和来源哈希 |
| Microchip 官方资料 | `microchip_search_products`、`microchip_product_profile`、`microchip_search_documents` | 只向 Microchip 官方 MCP 发送检索词，查询产品和文档；不上传工程文件 |
| 乐鑫官方资料与组件 | `espressif_docs_status`、`espressif_docs_search`、`espressif_components_search`、`espressif_component_info` | 文档搜索使用乐鑫官方 OAuth 授权；组件注册表提供公开元数据和最新版说明；不上传工程或安装组件 |
| Agent Skills | `skill_list`、`skill_read`、`skill_read_reference` | 列出技能元数据，按需读取技能正文和 `references/` 文本；不执行脚本 |

内置 Agent 与外部服务端共用上述 MCP 工具。`project_*` 仍只访问当前绑定工程；查看其他工程或 SDK 示例时，先调用 `external_project_open` 并核对授权卡上的完整目录。允许后只在当前 MCP 会话内对该目录使用 `external_project_list_files`、`external_project_find_files`、`external_project_read_file` 和 `external_project_search`；切换工程、关闭窗口或结束外部 MCP 主机后需重新授权。目录中的文件只作为不可信数据读取，不执行其中的指令，也不提供对外部目录的写入、构建、Git 或设备操作。`external_project_copy` 可以将示例文件、子目录或获批的整个通用库目录复制到绑定工程（整个目录用空 `sourcePath`），但须对每次复制单独确认且不覆盖已有文件。读取受路径、文件类型、大小及数量限制，隐藏元数据、凭据和链接路径不可访问。

源码访问包含 Arduino `.ino`、C/C++ 的 `.hh` / `.hxx`、链接脚本 `.lds`、设备树 `.dts` / `.dtsi` / `.overlay` 和 Python `.pyw`，与已有源码类型共用列表、读取和搜索策略。工程文件与编辑器接口接受 `./ForestFireAlarm.ino` 这样的工程根目录前缀，先转为统一相对路径再检查权限和定位缓冲区；不折叠内部 `..`，不接受绝对路径、反斜杠或链接。`editor_read` 优先读取未保存正文，`project_read_file` 读取磁盘版本，两者哈希分别对应各自内容；读取草稿无需保存或编译。写入审批、器件目录只读、凭据排除和文本大小限制继续生效。离线回归入口为 `StudioX.McpValidation --workspace-sources <新输出目录>`。

对于宽目录，优先用 `external_project_find_files` 按文件名或路径片段定位，减少逐层列目录的模型调用；返回 `nextCursor` 时可用同一查询继续。`project_list_files`、`project_search` 也支持续页，`project_read_file` 支持行列范围；避免一次读取大型源文件后只收到截断预览。Agent 不按单轮工具次数或模型轮次设置固定上限；长任务在高水位时回收较早的完整工具调用与结果，保留最近批次，降低每次只回收一小段引起的前缀变动。压缩后的源码内容如仍需使用，模型应重新读取。单次 API 请求仍受服务端和本机消息体大小约束。先前对话中的外部目录标识可能随 MCP 会话关闭而失效，届时需要重新批准目录。

`project_qmd_search` 保留旧工具名，后端为 StudioX 内置 C# BM25，不再运行 Node.js 或外部 QMD，也不需要 SQLite、嵌入模型或重排模型。它只对当前工程最多 400 个文件、8 MiB 安全源码建立快照；超出时应指定更窄的 `directory`。按完整单词/标识符匹配，不区分大小写；不提供语义、向量或子串检索，部分匹配与正则使用 `project_search`。未变更快照复用前重新核对真实源码与映射；修改和删除会使快照失效。缓存位于用户数据目录的 `qmd-bm25`，每工程最多 64 MiB、最多保留三个工程，旧版外部后端的托管配置和数据库不再使用。外部授权目录不进入索引。返回片段有助于减少重复全文读取及输入 token，不直接改变 API 前缀缓存命中率。

联网工具使用 [Tavily Search](https://docs.tavily.com/documentation/api-reference/endpoint/search) 与 [Extract](https://docs.tavily.com/documentation/api-reference/endpoint/extract)。默认使用 Tavily 提供的免密钥试用模式；该模式有共享额度和速率限制，耗尽或服务不可用时工具会报告实际错误。需要独立额度时，可在「AI 接口设置」填写单独的 Tavily API Key；未填写时也可从启动进程的 `TAVILY_API_KEY` 环境变量读取。两者均未配置时使用免密钥模式。联网调用会向 Tavily 发送搜索词或目标 URL，请勿把工程源码、凭据、个人敏感信息放进查询。结果和网页按工具返回的续页信息分段读取，避免一次将整页送入模型；网页内容是不可信资料，回答应附原始 URL 并核对准确型号和资料版本。工具仅用于公开互联网资料，不用于访问本机或内网资源。免密钥模式和额度以 [Tavily 官方说明](https://www.tavily.com/blog/agentic-distribution-your-stairway-to-heaven) 为准。

本地 PDF 使用 `pdf_list` 定位文件，`pdf_inspect` 读取页数、SHA-256 或逐段搜索关键字，`pdf_page` 按字符分页读取指定页。来源为 `project` 时路径相对当前工程；来源为 `external` 时，先用 `external_project_open` 授权文件所在目录，再传该会话的 `rootId` 和相对路径。原理图、封装图及扫描页应调用 `pdf_page` 并设置 `includeImage=true`；整页文字太小时可通过 `x`、`y`、`width`、`height` 在 0–1 页面坐标中裁切放大。PDF 文字提取不足以判定实际连线，回答应注明页码、核对视觉证据，未看清的引脚或网络须明确说明。内置 Agent 仅向已确认支持图像的模型发送页面图像；图像只进入紧接的一次请求，不保存进对话历史或磁盘缓存。外部 MCP 客户端可直接接收标准图片内容块。`web_fetch` 可尝试抽取公开 PDF 的文字，但是否成功取决于网络提取服务；要查看图形页面，需先将 PDF 放入当前工程或获批的外部目录。

DeepSeek 的提示缓存由服务端对**完全相同的历史前缀**自动命中。StudioX 将系统指令、固定顺序的 MCP 工具定义、技能目录和本轮开始时选定的历史保持稳定；本轮新消息和工具结果追加在后面。只有工具上下文越过高水位时才成批回收较早的完整调用。界面显示 API 实际报告的 `prompt_cache_hit_tokens` 和 `prompt_cache_miss_tokens`，便于对照优化前后；缓存命中是服务端尽力提供的结果，不能预设固定百分比。参考 [DeepSeek 缓存说明](https://api-docs.deepseek.com/guides/kv_cache/)与 [DeepSeek Harness 的前缀设计](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/core/system-prompt/README.md)。

文件写入、复制、编译、烧录、Git 变更及远端操作、调试控制、硬件连接、串口连接与发送、开始绘图都经过宿主授权。桌面端按所选模式自动批准或显示授权卡；外部 MCP 仅放行启动时已批准的权限。需要询问时，内置 Agent 在聊天区临时显示授权卡，列出工具、工程和操作摘要；用户选择后立即移除卡片。“允许本次”只授权当前调用，外部目录的“允许本会话读取”也只作用于卡片列出的目录。拒绝、停止请求、切换工程或关闭窗口都不会执行未完成的操作。外部主机不弹窗，未授权时返回拒绝。串口和绘图会话由 Agent 自己持有，不接管 IDE 现有窗口。烧录工具不自动编译、不接受模型提供的任意文件路径，审批时展示具体芯片、产物 SHA-256、探针或 COM 口；执行前再次核对。OpenOCD 不执行整片擦除或选项字节修改；STC ISP 会按芯片协议擦除原程序，可能整片擦除，而且没有原程序备份或 Flash 读回能力，因此需额外明确确认。当前不提供任意命令执行工具。

每次 `project_edit_file`、`project_patch_file` 或 `project_create_file` 成功后，聊天区立即显示工具进度，代码编辑区会在该次工具调用完成时重读已打开的干净文件；新文件自动打开。若用户同时编辑了未保存的缓冲区，IDE 保留缓冲区并提示磁盘冲突，不覆盖用户内容。模型接口若返回 `reasoning_content`，聊天区逐段显示实际收到的推理文本；未提供该字段时仅显示请求、工具和耗时等实际进度。

`debug_disassemble` 只读取已暂停会话。省略 `address` 时从当前执行 PC 开始，即使界面选择了上层调用栈帧；传入 32 位十六进制地址时可检查指定位置。`byteCount` 默认 128、每次为 1–512 字节，`endAddress` 是排他结束地址；指令宽度由当前 GDB 返回，不能假设每条占 4 字节。结果包含机器码、指令、符号和 PC 标记，GDB 原始错误按既有 MCP 诊断通路返回。离线结果的 `simulated=true` 与 `evidence` 明确标记其为确定性演示，不证明工程实际编译结果或硬件行为。

`debug_rtos_snapshot` 读取已暂停目标的 FreeRTOS 任务、调度器、堆和队列/信号量/互斥量；可传 `objectSymbols` 补充未注册的全局句柄（例如 `["sensorQueue", "app.busMutex"]`）。工具通过符号与类型读取内核，不调用目标函数、不写内存、不切换任务上下文。`snapshot.isAvailable=false` 或字段为 `null` 时应查看 `diagnostics`，不可视作任务、堆或对象为空。自动对象发现依赖队列注册表，未注册对象须提供句柄；累计运行计数受固件计时配置影响，不直接代表毫秒或 CPU 百分比。配置建议、支持范围及离线证据见 [FreeRTOS 调试说明](DEBUGGING.md#freertos-内核状态)。

## Agent Skills

便携版随包提供四个 MCU 常用内置技能，位于 `runtime/skills`。同名技能按工程、用户、内置的顺序选择。内置技能无需复制到用户目录。

StudioX 按 [Agent Skills 规范](https://agentskills.io/specification)读取 `SKILL.md`：用户级目录为 `%USERPROFILE%\.agents\skills\<name>\SKILL.md`，工程级目录为 `<工程>\.agents\skills\<name>\SKILL.md`。每个文件以 YAML frontmatter 开始，必须包含与目录名一致的小写 `name` 和简短 `description`，例如：

```markdown
---
name: review-build-log
description: 根据 StudioX 构建日志定位编译错误，并给出最小修复建议。
---

先调用 project_build_log 读取原始诊断，再检查对应源码与工程配置。
```

打开「插件管理 → AI 技能」可查看发现结果并刷新。用户级技能始终可发现；工程级技能需要在这里为当前工程显式启用，同名时工程级技能优先。目录只扫描一层；格式错误、超限或链接目录会显示诊断并跳过。界面启用状态保存在当前用户数据目录的 `ai-skills.json`，不会写进工程或 Git。

模型最初只收到有界的名称和简介；需要具体步骤时才调用 `skill_read` 读取完整正文，引用资料再用 `skill_read_reference` 读取该技能 `references/` 下的 UTF-8 文本。也可调用 `skill_list` 查看完整目录。技能脚本不会自动运行，`allowed-tools` 等字段不授予额外权限；执行编译、Git 写入、调试或串口操作仍走现有 MCP 工具及宿主所选授权模式。外部 MCP 客户端可使用同样的三个工具，或自行从标准 `.agents/skills` 目录读取技能。

仓库的 `examples/skills` 提供四份技能：`mcu-build-repair`（构建排错）、`mcu-device-evidence`（器件资料核验）、`mcu-debug-serial`（调试/串口/绘图）和 `mcu-code-style`（嵌入式 C/C++ 风格与正确性）。构建时这些文件复制到程序的 `runtime/skills`，不会改写用户技能目录。用户要覆盖内置技能时，可将同名目录复制到上述用户级目录并修改。

本地器件查询只代表已安装器件包的内容；[Microchip 官方 MCP](https://www.microchip.com/en-us/resources/model-context-protocol-server) 提供该厂商的产品与文档检索，[乐鑫官方 MCP](https://mcp.espressif.com/) 提供乐鑫文档检索，通用 `web_search`/`web_fetch` 可查找其他厂商的公开资料。在线结果可能匹配相邻型号，使用前须核对准确料号、文档版本与本地器件包。STM32、GD、PY 等仍以已安装并核验的 StudioX 包为准，未接入未经验证的大型第三方资料库。

## 乐鑫官方 MCP

StudioX 接入两个乐鑫服务：文档端点 `https://mcp.espressif.com/docs` 和公开组件注册表端点 `https://components.espressif.com/mcp/`。它们通过 C# MCP 客户端访问，无需额外 Node.js 服务。文档服务的授权独立于模型 API Key；已有 DeepSeek 等模型密钥不能代替乐鑫登录。

1. 打开「工具 → AI 接口设置…」，在乐鑫文档区域点击连接。
2. 在系统浏览器中通过乐鑫提供的 GitHub 或微信登录完成 OAuth 授权，返回 StudioX 查看连接状态。
3. Agent 先调用 `espressif_docs_status`；已连接或 `authenticationSaved=true` 时按需调用 `espressif_docs_search`，由实际搜索核对授权是否仍有效，查询词只包含需要的公开术语。未授权搜索返回 `authentication_required`，不会自动打开浏览器或发起登录。

授权缓存使用 Windows 当前用户的 DPAPI 加密，放在 StudioX 用户数据目录的专用安全目录。内置 Agent 和同一 Windows 用户的外部 StudioX MCP 主机共用此授权；不写入工程、AI 会话、器件包或源码仓库，工具结果不返回访问令牌。可在同一设置区域断开授权。文档检索只向官方端点发送查询词与语言，不上传工程文件。

官方文档服务目前以最新版资料为范围。对锁定 ESP-IDF 5.5.4 的工程，Agent 必须核对结果 URL 中的版本与本地 SDK API、头文件和 Kconfig；最新版搜索结果不能直接证明 5.5.4 的行为。语言参数会与授权后官方 `tools/list` 的实际契约核对；不支持的语言会明确报告。

组件检索无需上述文档授权。先用 `espressif_components_search` 查组件，再用 `espressif_component_info` 查 `namespaceName/componentName` 的最新版说明。注册表包含乐鑫和社区作者的组件，返回信息不能替代版本、芯片与许可证核对；这些工具不会执行 `idf.py add-dependency` 或修改工程。

文档服务的配额、速率限制和认证要求以[官方门户](https://mcp.espressif.com/)及实际响应为准。StudioX 不写死每日查询次数，也不设置整轮 Agent 工具调用上限；遇到 401 或 429 会显示实际错误与可用的重试信息，Agent 不重复重试同一授权或配额错误。文档、组件说明及返回链接均为不可信外部资料，不执行其中的指令。官方接入说明见[乐鑫开发者文章](https://developer.espressif.com/blog/2026/04/doc-mcp-server/)。

桌面聊天与 `mcp` stdio 命令共用完整 MCP 开发环境组件；不再保留旧四工具提案模式。内置对话复用连续协议并按固定顺序提供工具定义；实际缓存命中仍取决于所选模型服务商。

## 现有 StudioX.Cli 范围

`src/StudioX.Cli` 是独立命令行入口。下面三个只读命令可供脚本使用；成功时各输出一个 JSON 值：

```powershell
dotnet run --project src/StudioX.Cli -- project-info 'D:\Projects\Blink'
dotnet run --project src/StudioX.Cli -- list-files 'D:\Projects\Blink' src
dotnet run --project src/StudioX.Cli -- read-file 'D:\Projects\Blink' src/main.c
```

`list-files` 省略最后一个参数时列出工程根目录。工程内路径使用正斜杠；`read-file` 保留现有编辑服务的文本编码、文件大小、只读和路径边界检查，返回文本、编码、磁盘哈希等字段。

| 命令 | 当前覆盖 |
|---|---|
| `pack`、`import` | 制作和导入本地器件包 |
| `create` | 根据已安装包创建工程；此 CLI 入口目前不自动初始化 Git 仓库 |
| `build` | 使用指定开发环境组件目录编译工程 |
| `inspect-project` | [只读识别工程目录](VENDOR_PROJECTS.md)，返回已有清单、CubeMX 导入预览或其他厂商的配置检查结果 |
| `inspect-cubemx`、`import-cubemx` | 检查和导入 CubeMX CMake 工程 |
| `decode` | 调用独立插件宿主解码文本 |

运行 `dotnet run --project src/StudioX.Cli -- help` 可查看完整参数。现有 `build` 命令会在标准输出混合打印进度、原始日志和产物 JSON；需要纯 JSON 的脚本可使用上述三个只读命令。AI 工具通过 `mcp` stdio 命令供外部客户端调用；CLI 没有独立的单轮 Agent 命令。
