# MCU StudioX 架构

产品使用独立的 C# 核心与 Windows WPF 桌面。安装包包含运行时；芯片、工具、插件和主题是四种独立资产。具体功能的支持范围与硬件证据以对应模块文档为准，不能沿用早期脚手架阶段的限制或把离线验证当作实板验收。

产品面向开箱即用、新手友好、功能完整且可通过插件扩展的重型 IDE。器件系列由包和对应能力适配，共用编辑、工程、构建、连接与扩展基础设施。工具按 IDE 发行版和工程锁定版本启动，工具进程从空环境构建私有 PATH、用户目录和临时目录。缓存、语言索引和恢复草稿独立存入用户数据目录。[工具链隔离](TOOLCHAIN_ISOLATION.md) 说明了进程权限、组件自检与外部工具边界。

工程搜索和修改计划由 `Application.Editing.WorkspaceEditService` 生成并校验，Desktop 仅呈现预览并在编辑文档中应用可撤销修改。clangd 诊断按工程世代和文档版本关联，引用与重命名共享编辑快照。`EditorSessionStore` 负责原子草稿存储和实例租约；不会在恢复时写入源文件。详见 [工程编辑工作区](EDITOR_WORKSPACE.md)。

源码入口、资源所有权和退出顺序见 [职责导航](RESPONSIBILITIES.md)，统一排版与中文注释约定见 [源码风格](CODE_STYLE.md)。

## 模块

| 模块 | 职责 |
|---|---|
| StudioX.Foundation | 版本化数据、路径边界、原子存储、子进程生命周期 |
| StudioX.Packages | 新格式 Pack 完整性校验、安全导入、内容索引与仓库 |
| StudioX.Engine | 原生 C# 工程生成、构建执行、工具目录和版本锁定 |
| StudioX.Devices | 连接所有权、数据广播、发送串行化、模拟传输、记录格式 |
| StudioX.Extensions.Abstractions | 插件公开 SDK 与协议 DTO，不引用宿主实现 |
| StudioX.Extensions | 插件清单校验、目录、独立宿主客户端 |
| StudioX.PluginHost | 持久加载受用户信任的 .NET 插件，处理版本化双向协议与生命周期 |
| StudioX.Application | 组合工作台用例、文件服务、clangd/LSP 生命周期、主题和用户偏好 |
| StudioX.Desktop | WPF 工作台、命令与只读状态呈现 |
| StudioX.PortableDesktop | Avalonia Linux 工作台迁移入口，工程创建/打开、多文档编辑、主题与原生构建 |

依赖方向：Desktop → Application → Engine / Devices / Extensions → Foundation；Engine → Packages。PluginHost 与插件通过 Abstractions 合同通信；插件不引用 Desktop。

Linux 迁移入口为 `StudioX.PortableDesktop`。它只调用 `Application.PortableWorkspaceService`，复用现有工程生成、器件包校验、文件哈希冲突保护、只读文件规则和 `BuildService`；工程切换与保存、构建、退出互斥，编辑快照绑定工程目录。多文件标签保留各自的文本、撤销和光标，取消关闭或保存失败不清除内存文档。桌面不生成编译参数，不访问设备，不执行插件程序集。

两端使用相同的 `ThemeService` 数据、品牌图片和 `WorkbenchVisuals` 图标路径及区域尺寸。WPF 的 `WorkbenchLengthExtension` 将共享数值转换为网格长度，Avalonia 则在创建网格时转换；不把 WPF 类型带入应用层。Windows 工作台继续使用既有入口。Linux 已开始完整版本迁移，功能尚未齐全，阶段范围与后续顺序见 [工作台界面](WORKBENCH_UI.md#linux-完整版本迁移)；不能将软件编译、模拟器或 PTY 验证表述为实板验收。

`Foundation.HostPlatform` 描述当前进程的 OS/架构。组件需求允许显式 `win-x64` 或 `linux-x64`，未声明宿主的格式 1 包继续表示 Windows；工程和工具清单必须匹配当前宿主，内容锁继续包含清单指纹。不会依据当前机器、文件后缀或已安装组件将 Windows 工程自动改成 Linux 工程。

## 独立原生核心

PIC 使用独立的 XC8 C 后端，通过 CMake + Ninja 管理源码、包含目录、宏及编译链接，支持 ELF/HEX 导出和源码登记；旧的直接 XC8 工程已停止兼容。器件元数据保留程序字、分银行 RAM 与 EEPROM 的实际语义，不套用 GCC 内存模型或 OpenOCD。官方编译器、DFP 与 CMake/Ninja 作为精确版本组件管理，不需要 MPLAB X 编辑界面。

PIC16F877A 开放 PICkit3 普通下载，源码调试按准确型号的片上资源开放 PICkit3 / MDB 入口。普通下载直接写入与校验；独立调试会话先备份，退出后恢复。IPECMD、调试回读和 MDB 统一复用 `PicJavaRuntime`，将日志、用户状态和临时文件放入独立用户数据目录，保持已索引组件目录完整。软件与硬件边界、工具来源见 [PIC 支持](PIC.md)。

根据用户最新决定，本项目不要求兼容旧体系。所有核心模块使用 C#；不分发 Node，不复用旧 TypeScript 运行时，不迁移 PLC 工程。旧产品仅参考已验证的设计经验和芯片启动/链接参数。

Packages 完整校验新的 ZIP 芯片包，Engine 从明确选择构造纯 BuildPlan，再生成 CMake 工程并执行内置工具。Pack 导入先在自身 staging 中校验所有文件 SHA-256，再发布到用户仓库；同 ID/版本的不同内容拒绝覆盖。哈希只提供完整性，不等于作者签名。外部工具取消/超时终止整个进程树，原始诊断保留。

工程保存 `.studiox/project.json` 格式 1，工具锁独立保存于 `.studiox/toolchain.lock.json`。工具只按精确 ID/版本选择，不搜索 PATH，不将绝对安装路径写入工程。工具清单使用安装目录内相对路径，允许完整安装目录搬迁。

Arduino 使用独立 `ProjectKind.Arduino`，在统一器件创建页作为起始模板选择；芯片型号、开发板配置和框架分别记录，保留官方 sketch 结构。AVR 与 ESP32 使用各自精确版本的 Arduino 工具组件，库版本与内容锁独立记录。上传前核对源码、依赖及完整镜像集合，Application 统一预约串口。支持范围与实板待验边界见 [Arduino 编程支持](ARDUINO.md)。

Engine 生成分层 CMake：根 `CMakeLists.txt` 交给用户维护，`device/CMakeLists.txt` 与 `device/platform.cmake` 管理固定 SDK、器件参数和产物规则。Application 将带生成器标识的内部配置视为只读，Desktop 显示原因；器件包内容不承担开发环境组件分发。布局和维护约定见 [工程分层](PROJECT_LAYOUT.md)。

工程入口能力由 `Engine.ProjectCapabilities` 提供；内存统计和构建历史还受具体后端的数据支持限制。PIC、Arduino、Zephyr 当前不自动保存构建历史，不能由“支持编译”推定所有分析视图可用。当前边界与实现入口见 [工程健康检查](PROJECT_HEALTH.md)及 [构建统计与历史范围](PRODUCT_WORKFLOWS.md#构建统计与历史范围)。

## 设备与实用工具

工程版本管理由 WorkbenchService 提供共用的 ProjectGitService。新建与打开独立工程默认自动初始化本地仓库，可在「工具 → Git 与协作」关闭。已有仓库和父仓库保持原样。再生成恢复点保存在本机用户目录，记录分支和提交，恢复时重新核对版本和文件内容。Git 位于 `runtime/git`，与芯片包、编译器工具锁分离。ProjectTerminalService 管理每工程一个持久 CMD 会话，Foundation 的 Windows ConPTY 提供标准控制台交互与 Job 进程树回收，Application 的 ConsoleScreen 解释 VT 显示，Desktop 仅负责输入、着色、滚动和入口。后台持续排空输出，有界历史与版本缓存避免无限内存增长。见 [Git 与工程终端](GIT-TERMINAL.md)。

编辑工作区的代码提示由 Application/CodeIntelligence 管理内置 clangd 子进程、编译分析参数、工程源码索引、所有打开文档的同步和请求取消；Desktop 传递内存快照与位置，呈现补全、参数、悬停与声明/定义导航。Application 校验跳转目标，只读开放内置标准头文件；Desktop 维护标签和文本锚点导航历史。工程数据与语言缓存分离，不依赖 VS Code、Node 或全局 PATH。已配置的普通器件 CMake、Keil 移植和 CubeMX 工程使用真实编译数据库；ESP 工程使用原生数据库与对应分析兼容配置，SDCC 保留专门的通用 C 分析。诊断与条件编译灰化共享当前工程和文档快照。

当前文件结构同样通过 Application 获取 clangd `documentSymbol` 语义声明；展开函数时再请求 `textDocument/ast` 读取参数和局部变量。Desktop 负责分组、筛选、展开和导航，使用后台请求、编辑防抖、取消及文档版本检查，避免把旧文件结果显示到新标签。

每个连接键只有一个会话；一份接收数据广播给多个订阅者。各订阅者有有界队列，慢消费者只影响自身且有丢帧计数。发送通过同一串行锁，观察者不能擅自占用传输。

工作台保留确定性的模拟设备，用于验证日志、数值曲线、数字状态波形共用会话。模拟时间/宿主接收时间明确区分。TCP/采集硬件仍为预留，未接入的传输不会标记为可用。采集文件为版本化 JSON Lines，可离线读取；高吞吐二进制采集、硬件时间同步留待后续。

文字串口现已接入：Devices 中的 SerialTransport 通过 System.IO.Ports 提供有界超时字节传输、参数与信号控制；Application/Serial 管理接收解码、ANSI 显示状态、原始历史、导出及连接清理。Desktop 的 SerialTerminalView 独立于工程，使用 AvalonEdit 呈现有颜色的只读终端；不直接访问端口。首包在建立观察者后开始读取，后台测试使用同一传输接口的可控数据源。功能范围与暂缓的实板界面验收见 [文字串口终端](SERIAL_TERMINAL.md)。

串口绘图作为独立工具接入 Application/SerialPlot 与 SerialPlotView，不与文字终端共享导航页。可配置分隔符的增量解析在后台运行，数值 / 时间曲线使用有界历史、按像素保峰值绘制及原生滚轮缩放路由；端口仍受 DeviceHub 单一所有者约束。格式、时钟语义、内存边界和验证范围见 [串口绘图](SERIAL-PLOT.md)。

## 插件与主题

插件清单格式为 1，API 1 保留明确的数据解码契约，API 2 开放命令、声明式面板和 Agent 工具。C# 使用公开 SDK；Python、Rust、C++ 通过插件目录内固定 EXE 和相同的双向 JSON 行协议接入。`.studioxplugin` 安装只校验文件，显式启用才信任当前版本的代码执行。用户安装与启用指纹保存在用户数据目录；内容更新撤销启用，避免授权继承到新代码。详见 [插件开发](PLUGINS.md)。

Application/Plugins 管理安装目录、贡献校验和每工程宿主。PluginWorkspaceBroker 将主机请求交给既有 MCP 应用工具，继续检查工程范围、文件哈希、脏缓冲区和逐次写入、构建、设备授权。串口、调试和下载仍由应用服务拥有；插件声明 HostTools 不能替代用户操作授权。Desktop 只渲染经校验的面板数据，不执行用户 XAML；编辑缓冲区通过应用接口读取与定位。

插件在独立进程运行，宿主负责取消、退出和原始诊断。Windows 插件宿主使用低完整性令牌限制写入，保留部分文件读取和网络能力。插件仅适用于可信来源。哈希和 AssemblyLoadContext 无法限制操作系统权限。具体范围见[工具链隔离](TOOLCHAIN_ISOLATION.md)。

主题接受 JSON 语义颜色，WPF 由应用控制的 ResourceDictionary 映射。用户偏好在 LocalAppData，主题不进入工程和构建指纹。工作台采用 CLion 风格的中性深灰布局，支持浅/深主题、配色导入、本地背景图片和静音循环视频。AppearanceService 管理媒体导入与设置，Desktop 负责渲染和播放生命周期；媒体不作为插件代码执行。`Application.Editing.WorkbenchLayoutService` 已持久化窗口大小、最大化状态、侧栏宽度、底部高度、分栏比例及区域显示状态；这不等于任意工具窗口的自由停靠布局。详见 [工作台界面](WORKBENCH_UI.md)，主题包市场仍待后续。

## 基础架构验收目标

1. 不依赖 VS Code 的桌面程序可发布运行。
2. 导入按新格式制作的 AG32 `.mcupack`，完整验证，明确选择设备/模板后创建工程；旧格式明确拒绝。
3. 使用明确配置的内置工具编译工程，生成该后端支持的 ELF/BIN/HEX/MAP。OpenOCD 附加调试不隐式烧录；PIC 调试构建的写入与恢复、Mon51 用户程序加载遵循各自明确的启动流程，不将附加模式的规则套用到所有后端。
4. 模拟连接只有一个实例，两个观察者收到同序列；慢消费者、取消和重复连接有测试。
5. 正式插件示例在独立进程处理数据；不兼容 API、错误入口和异常响应被拒绝。
6. 主题切换及重启恢复有效；无效主题不替换当前主题。

## 调试与能力边界

Application 管理调试状态与断点设置，Engine 管理 MI 协议、硬件进程和模拟传输，Desktop 提供寄存器、调用栈、变量、反汇编和 RTOS 窗口。离线演示明确标记模拟来源；硬件连接与固件写入分别授权。范围和证据见 [调试交互](DEBUGGING.md)及 [RTOS 调试](RTOS_DEBUGGING.md)。

各能力的可用状态由实际实现与验证证据决定。预留的 TCP、硬件时序采集和扩展市场不因界面入口或接口存在而宣称可用。
