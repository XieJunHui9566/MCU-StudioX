# 工具链隔离

Windows 发行版随 IDE 提供编译器、SDK、解释器和构建工具。工程记录组件版本和内容指纹。普通用户无需向系统 PATH 添加目录，也无需安装全局 Python、Java 或 Node。系统驱动、操作系统服务和用户主动选择的外部程序有各自的依赖。

## 启动与存储

- 短命令使用 `ProcessRunner`，语言服务、调试器和插件使用 `ToolProtocolProcess.Launch`。Git 凭据管理、伪终端和 Windows 离线工具使用同一份 `ToolProcessEnvironment`。工具路径必须为绝对路径。启动环境从空集合构建，包含系统基础项和当前后端声明的组件目录、SDK 变量及参数。禁止把调用者的环境或 PATH 拼回来。
- `ToolWorkspace` 在应用数据目录的 `tool-sessions` 下为每次调用创建独立目录。HOME、用户配置、临时文件、Python 缓存、NuGet、.NET CLI 和 PowerShell 分析缓存随进程释放。下次启动仅回收标记匹配且可取得独占租约的会话。工具使用锁位于用户本地应用数据目录的 `MCUStudioX/locks/toolsets`，不同 TEMP 及不同数据目录的实例共用。升级维护前应关闭沿用旧临时锁目录的 IDE。
- 构建产物、工程 SDK 状态和可复用的 Arduino 副本保留在工程构建区或应用数据目录。PIC Java 通过 `PicJavaRuntime` 指定用户、日志和临时目录。发现发行目录新增文件时保留诊断，禁止通过改写发行清单或放宽校验修复。
- CMake 配置统一关闭[用户包注册表查找](https://cmake.org/cmake/help/latest/variable/CMAKE_FIND_USE_PACKAGE_REGISTRY.html)、系统包注册表查找和[包注册表导出](https://cmake.org/cmake/help/latest/variable/CMAKE_EXPORT_NO_PACKAGE_REGISTRY.html)。MX251 的构建复用依据实际传入的稳定配置计算，排除临时租约。
- Git 使用内置程序，忽略系统和用户全局配置。工程终端仅额外提供系统命令解释器。仓库配置、用户明确发起的凭据管理和交互式命令仍可产生持久效果。STC 只检查明确保存的路径与内置运行时。AG32 的外部交接只检查明确配置的绝对路径。

## Windows 权限边界

启动方式按实际操作选择，同一组件的版本探测、编译和设备访问可以采用不同权限。隔离启动失败时保留原始错误，禁止提高权限重试。

| 操作 | Windows 权限及可写位置 |
| --- | --- |
| Yosys 预览、端口读取、AG32 原生映射、封装查询与 VE 转换，Icarus 编辑分析与仿真，内置 STC 模块自检，SDCC 的 Ninja 命令核对，原生构建中 IDE 直接执行的 size、objcopy，GDB 离线地址定位，兼容的组件版本探测 | [AppContainer](https://learn.microsoft.com/en-us/windows/win32/secauthz/appcontainer-isolation)，不声明网络等额外能力。私有副本的根目录和工具文件只读、可执行，容器在副本中的修改权限限于 `run`、`tmp`、`local`、`roaming`。 |
| IDE 托管的原生 CMake 配置、Ninja 正式构建及子进程，含 ARM、RISC-V、AG32 的 MCU 部分、SDCC、CubeMX 和 MDK 导入工作区、Zephyr STM32，以及使用 CMake 的 MX251 | 每次使用独立的 AppContainer 身份，未授予网络能力。读取当前工程的构建输入和锁定的工具组件，写入本工程构建区和私有会话。 |
| PIC XC8 配置、普通构建和预留 PICkit3 资源的调试构建 | 无网络能力的 AppContainer。只读工程快照、锁定的组件与专用适配程序，可写本次构建区和临时目录。 |
| ESP-IDF 的 Ninja 依赖核对和 SDK 内存分析 | 无网络能力的 AppContainer。只读当前组件及单独列出的构建图副本或分析输入。 |
| ESP 工程中受支持的 CMake 自定义构建命令及其子进程 | 无网络能力的 AppContainer。开放锁定的组件、工程副本的普通输入、构建输出与容器临时目录。 |
| AG32 厂商 Supra 基础映射和原生布局布线 | 无网络能力的 AppContainer。只读已核对的程序、资源和私有许可副本，按种子在独立目录执行。仅发布指定报告、网表、位流和诊断。 |
| 旧式非 CMake 的 MX251 | 无网络能力的 AppContainer。输入为工程源码、内置脚本和已选工具，产物写入 `.build/mx251`。仍需匹配原版本和配置指纹。 |
| CubeMX 导入时的 CMake 预设枚举 | 无网络能力的 AppContainer。按正式构建的工程输入规则读取预设和引用文件，不开放工程外文件和顶层隐藏项，不授予工程写权限。 |
| ESP 离线转储解码 | Python 和 GDB 在同一个无网络能力的 AppContainer 内运行。仅开放锁定组件、解码脚本和转储、ELF 的只读快照。解码结果写入私有运行区。需要组件声明与目标匹配的 GDB。 |
| Arduino 库列表与本地索引搜索 | 无网络能力的 AppContainer。配置和库描述只读，库目录只授权目录本身。首次由 CLI 在临时目录生成安装标识。搜索需要有效的本地索引，过期时请显式更新。 |
| ESP-IDF 5.5.4 和 Arduino ESP32 3.3.8 的受保护 GCC 阶段 | Windows 受限令牌、额外的文件访问检查、禁止派生进程。构建前验证 Winsock 和文件权限。具体范围见下文。 |
| ESP-IDF 原生配置和部分 SDK 内部命令、Arduino CLI 编排、AVR 原厂编译工具和 ESP32 辅助命令、Git 和固定基址程序的版本探测 | [受限令牌](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-createrestrictedtoken)和[低完整性级别](https://learn.microsoft.com/en-us/windows/win32/secauthz/mandatory-integrity-control)。IDE 为本次临时目录和指定的构建、缓存目录设置低完整性标签。不能据此认定整棵进程树已强制断网或受文件读取白名单保护。 |
| clangd、插件、串口脚本、Git 图中的状态和历史等只读查询 | 低完整性。clangd 持久写入范围限于分析缓存下的 `.cache`，Git 查询关闭可选索引锁。插件通过宿主接口发起的操作仍由宿主判断。 |
| 烧录、上传、硬件会话中的 OpenOCD、GDB 和 MDB | 禁用非必要令牌特权，保留调用者完整性级别和驱动访问。设备授权、会话租约和固件检查仍独立生效。 |
| 显式 Git 写操作、交互登录、工程终端和用户选择的外部程序 | 保留当前用户权限。仓库钩子和用户命令可以修改用户可写文件。 |

### 执行和回收

Windows 隔离启动在执行首条指令前绑定 Job Object，只继承标准输入、输出和错误三个句柄。受限令牌进程使用独立桌面。父端以异步管道支持阻塞取消，子端保持普通同步标准流。

离线工具和低完整性协议进程在启动时[禁用旧式扩展点](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute)，包括 AppInit DLL 和全局窗口钩子。每组[同时活动的进程数](https://learn.microsoft.com/en-us/windows/win32/api/winnt/ns-winnt-jobobject_basic_limit_information)上限取 256 和当前进程可用逻辑处理器数的 8 倍中较大值。线程和累计编译单元不计入该上限。硬件下载和调试保留原来的进程组与驱动访问，未对 CPU、内存和磁盘设置硬配额。

AppContainer 授权前检查暂存树的重解析点和硬链接。每批最多处理 1024 个文件，少于 128 个时串行检查，大批次最多同时查询 4 个文件的链接数。检查结果不跨调用缓存，整批检查结束前不修改权限。低完整性目录的撤权仍串行处理等待关闭的文件。

AG32 原生 Yosys 复用锁定组件的读取能力。每次检查清单和工具文件的 SHA-256，持有只读句柄到进程结束，避免每个候选布局都复制映射器、ABC 和 Tcl 数据。独立前端仍校验后暂存。原生映射跳过工作目录顶层已知的历史布局、拒绝候选和布线数据库，保留源文件和包含目录下的同名子目录。回收产物时从会话父目录复核路径，通过同一只读句柄核对文件类型、链接数并复制。

普通离线命令按已校验程序的 PE 导入表选择同目录 DLL，按需补充嵌入式 Python 标准库。暂存时只拷贝指定的 ELF、规则或输入快照，工具目录和用户目录不增加容器权限。Icarus 编辑分析省略仿真后端，编译、仿真两步共用一次私有副本。AG32 最多在进程内保留一份已校验的封装目录，组件指纹、目标或引脚数改变后重新查询。SDCC 在隔离区解析 `build.ninja` 和显式引用的构建区内规则，拒绝外部引用、链接和无法静态确定的规则路径。

版本探测使用启动前确定的策略。在本机，Git for Windows 需要读写空设备，剥离重定位表的程序在容器内返回 Win32 623。两类探测保留低完整性，固定基址程序先用同一只读句柄核对清单。已选容器的操作失败时报告原始错误。

### Windows 正式构建

配置和编译共用一次 `WindowsBuildSandbox`。每一阶段启动前绑定 Job Object，子进程继承相同的权限边界。关闭时先结束子进程，再撤销本次文件权限，最后删除临时配置。构建流程与硬件下载、GDB 调试分开，硬件会话不复用构建身份。

- 输入范围为执行根目录中普通的顶层文件、非隐藏目录及其子树。根目录不向下继承授权，跳过顶层点号名称、隐藏和系统项。工程的 `.git`、`.studiox`、`.env` 以及工程父目录不在读取清单内。已批准的源码子树包含其中所有普通文件，请勿在源码子树放置私密文件。MDK 和需镜像的 CubeMX 工程使用已有的私有副本。外部绝对路径依赖需要先纳入工程或受管组件。
- 只有指定的构建输出树和会话私有数据可写。授权前检查路径身份、重解析点和硬链接。工程与构建引擎的授权使用每次新建的 SID，退出时只移除该身份，保留其他权限。进程被强制终止时，文件上可能残留已失效的临时身份规则。
- 工具组件经内容清单验证后，在每个版本目录首次按当前用户及规范化路径登记一条持久的[私有读取能力](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-derivecapabilitysidsfromname)。后续构建只检查规则，避免每次复制 SDK 或遍历数万个文件写权限。只向本次容器提供所选组件的读取和执行能力，不使用公共应用包身份，不给整个安装根或用户目录授权。权限配置失败将停止并保留诊断。
- IDE 使用与锁定工具相同上游版本的 Ninja 容器构建引擎。仓库 `src/StudioX.Engine/BuildTools/Ninja/` 提供 Apache 2.0 许可、修改说明、补丁和按摘要复建脚本。引擎使用 [LOCAL 命名管道](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-createnamedpipea)和只返回 EOF 的输入管道，处理 CMake 生成的简单切换目录和程序调用链，保留首个失败码。复杂脚本仍交由容器内的命令解释器，依赖磁盘根目录访问的脚本可能失败。引擎按资源摘要缓存，使用时验证完整哈希并持有只读句柄，不替换组件中的 Ninja，也不修改系统 PATH。
- Ninja 1.10.2 对中文工程的依赖名仅在原 ANSI 路径不存在、UTF-8 严格解码可无损往返且对应普通文件存在时转换。避免仅因依赖路径编码差异反复重编。MX251 受管 SDK 的兼容脚本以校验后的私有副本限制路径检查范围，工程根及其上级由宿主检查，SDK 继续检查工程内部的输出路径。
- Zephyr STM32 每个工程保留一份私有构建图，每次构建重新建立隔离会话。Kconfig 的配置预写使用构建区内的文件，避免打开全局空设备。生成依赖清单时，已核验无链接的 SDK 源码使用绝对短路径，省去逐个输入查询安装目录上级的开销。兼容脚本、构建图、依赖数据库和对象文件随工作区一起核对路径、修改时间和内容。校验记录保存在工作区外，只有成功发布后才写回。校验不匹配时重新配置，发现链接或目录归属不明时停止。
- 兼容范围按启动入口确定。已选择容器的任务失败时保留诊断并停止。手工在终端执行的命令不使用此构建边界。

### Arduino 正式构建

Windows 使用独立草图副本，排除根目录的 `.git`、`.studiox`、`.build`，拒绝重解析点及多重硬链接。首次复制私有核心最多并行处理 4 个文件，校验最多 8 个，仍逐项匹配安装组件的哈希和文件集合。已初始化且锁定库列表与库根目录均为空时略过 CLI 库枚举，保留依赖内容核对。上传使用原来的独立凭据和设备权限。

- ESP32 3.3.8 的预处理、C、C++、汇编和非 LTO 链接复用下方 ESP 受限令牌机制。仅向 GCC 阶段授权本次私有核心 packages、草图、锁定库及核心缓存的读取，写入范围为本次构建和临时目录。读取 CLI 配置的反向自检失败会停止构建。CLI、ctags、打包与导出等辅助工具仍是低完整性进程。额外固件导出不依赖宿主 PowerShell。编译数据库记录真实驱动。
- AVR 1.8.8 保留原厂 32 位编译器。本机在 AppContainer 启动时返回 Win32 623，ESP 使用的受限令牌也无法启动该工具。IDE 在私有副本中检查草图的直接包含路径和汇编文件引用，拒绝明显的绝对路径或越界引用。此项检查不展开宏，也不覆盖第三方库内部读取。AVR 编译进程尚无操作系统级断网和文件读取白名单，请只构建可信的草图和库。

### PIC 与 ESP 的兼容范围

PIC 的 XC8 前端和器件索引从受校验的版本目录复制，适配器只展开该前端生成的单个响应文件。它在相同容器内按参数调用真正的驱动并返回退出码，不执行命令解释器。展开后的命令上限是 32,766 个字符，超限明确报错。为避免 Clang 解析自身路径时需要读取安装目录的上级，编译期间通过 [DefineDosDeviceW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-definedosdevicew) 为已校验的 XC8 版本分配当前登录会话的临时盘符。D 到 Z 需至少一个空闲盘符。跳过已保存的断开映射，结束、失败、取消时核对目标后撤销。异常强杀宿主时映射可能保留至注销。烧录及 MDB 调试进程仍走独立的设备权限路径。

ESP-IDF 在配置校验后补授 `sdkconfig`、组件锁和新增的 `managed_components` 读取权限。自定义配置回写仅允许实际选中的工程内 SDK 配置文件和内容匹配的备份。缺少可选的 ROM 调试符号时仍生成应用和引导程序的调试初始化文件。

ESP 的两种检查可以直接在容器中进行。Ninja 只获得主图和引导程序图的规则、依赖和日志副本。同一次核对共用一个身份，路径仍按原图所在位置校验，不将投影中的时间戳用于决定重编。内存分析在空工作目录运行，按需开放 map、对应 ELF 和配套配置，避免在工程目录导入同名 Python 模块。

当前 ESP-IDF 5.5.4 的多款原厂 GCC、汇编器和链接器缺少 PE 重定位表，本机在 AppContainer 中启动时报 Win32 623。Windows 上的 ESP 构建继续在低完整性私有副本和 Job 内运行。**请只构建可信工程**，以下编译保护没有覆盖整棵构建进程树。

- 对已验证的 ESP-IDF GCC `esp-14.2.0_20260121`，主工程和引导程序的 C、C++、ASM 对象编译及非 LTO 链接由内置启动器调度。保留真实 GCC 路径和调试信息。启动器用 [CreateRestrictedToken](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-createrestrictedtoken) 为每条命令创建受限令牌，驱动、cc1、cc1plus、汇编器及 ld 均以该令牌运行。仅继承空输入和诊断输出句柄。汇编器需要 USER32，只向本次编译标识开放临时不可见桌面。
- Windows 对普通文件的访问再做一次 [限制 SID 检查](https://learn.microsoft.com/en-us/windows/win32/secauthz/restricted-tokens)。读权限覆盖已校验的当前 SDK 版本、工程副本的非隐藏顶层输入及其子树，写权限限定在副本的 .build 和私有临时目录。工具组件只在首次建立可继承的只读规则，构建结束撤回本次工程授权。系统加载和窗口站还需要 Everyone 和本次登录会话 SID，明确向这些身份开放的资源也可能可读。不要将凭据放入源码子树或公开目录。
- 每次构建前用同一策略验证能读取指定文件、读取范围外的普通测试文件返回拒绝访问，并核对 Winsock 初始化或 IPv4/IPv6 TCP、UDP 套接字创建受到限制。本机受限进程的 WSAStartup 返回 10107。若套接字可用或文件检查失败，停止构建。该检查针对普通 Winsock 访问，不提供独立的防火墙规则，不能证明任意原生代码、系统代理或其他协议均无法联网。
- 受限 GCC 无法自行启动下一阶段。启动器按原厂 GCC 的 `-###` 计划逐步运行，先以相同受限身份打开本地响应文件，核对计划中程序的真实文件身份，禁止额外命令。RISC-V 汇编器按[对应版本的上游规则](https://github.com/espressif/esp-toolchain-bin-wrappers/blob/78ce39a850adcf42480865bb4d0f89b961de24d1/gnu-riscv-binutils/main.rs#L132-L179)选择两种已索引的实现。为传递汇编中间文件忽略 `-pipe`。已核对的 cc1、cc1plus、as 和 ld 命令超出 Windows 长度限制时改用会话内的私有响应文件。驱动生成计划的 `-###` 命令展开后仍限 32,766 个字符。超限、附加阶段或自定义编译启动器会明确报错。
- 正式目标通过 [CMake 链接启动器](https://cmake.org/cmake/help/latest/prop_tgt/LANG_LINKER_LAUNCHER.html)接入。核对 collect2 身份及参数后直接调用当前组件的 ld，保留输入顺序和链接脚本。IDF 只接受明确关闭 LTO 的计划。上述受调度阶段使用 [Windows 进程创建策略](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-updateprocthreadattribute)禁止另启子进程和加载远程映像。需要另起进程的 LTO、外部链接插件和冲突启动器会报错。
- 工程调用 `project()` 加载钩子后，工程与组件文件中的常规 `add_custom_command` 和 `add_custom_target` 通过本地管道提交参数。每次构建共用一个[无网络能力的 AppContainer](https://learn.microsoft.com/en-us/windows/win32/secauthz/appcontainer-isolation) 和一套临时授权。宿主仅启动固定的受校验入口，在容器内切换工作目录和执行程序。可读取当前 SDK 和普通工程输入，可写 .build 和独立临时目录。需要管道、重定向等 shell 语法的命令使用脚本或 `cmake -E`，直接拼接操作符会被拒绝。命令依赖的外部程序必须能在容器内运行。
- 工程钩子不能约束任意 CMake 代码。钩子加载前的命令、配置期 `execute_process`、生成目录及 SDK 自身的命令、编译器身份探测、镜像生成、未适配的辅助工具与其他版本的 GCC 沿用原来的低完整性策略。下载和调试仍按独立设备授权执行。
- 离线验证工具 `StudioX.EspressifBuildValidation` 的 `--compiler-policy` 检查真实编译、链接与越界输入，`--custom-policy` 用 ESP-IDF 的 Python 父子进程检查文件和回环网络。两种入口都接收运行时目录和新的测试输出目录。UDP 检查以监听端是否收到数据为准。

- IDF 入口会确认离线策略已加载。标准 Python 子进程通过私有 `sitecustomize.py` 继承[审计钩子](https://docs.python.org/3/library/sys.html#sys.addaudithook)，检查文件打开与目录枚举，拦截普通 TCP、UDP 和域名查询。读取范围包括锁定组件、工程副本、私有会话及策略文件，排除副本顶层的 `.git`、`.env` 和 `.studiox`。Windows asyncio 仅保留标准库内部的临时自连唤醒。原生扩展、跳过启动脚本的解释器或恶意代码可能不受此限制。
- Git 不再向上查找宿主仓库，CMake 默认禁止 FetchContent 拉取和更新，随包 libcurl 使用不可用的代理协议。原生程序可以忽略这些设置。正式编译前检查 File API 列出的路径、强制包含和响应文件，编译后再核对依赖。凭据检查无法阻止任意自定义脚本在检查前访问文件。

低完整性工具默认将 Git 传输限制到 file，禁用 pip 索引并开启 Cargo、npm 离线模式，Git 属性、配置、netrc 及包管理器的用户配置查找与宿主分离。Arduino 显式更新索引和安装库通过 `IsPackageDownload` 保留下载能力，仍受低完整性与输出目录限制。硬件和用户交互会话不应用这些默认值。

Yosys 在容器内查询短名时可能无法枚举上级目录。IDE 校验暂存路径和工具哈希后，在父进程用 [GetShortPathNameW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getshortpathnamew) 解析程序和工作目录。映射器按组件清单保留 Tcl 和数据布局。AG32 原生映射另外设置 [`abc.nocleanup`](https://github.com/YosysHQ/yosys/blob/main/passes/techmap/abc.cc)，让 ABC 在容器工作目录生成中间文件，避免再查询系统临时目录的短名。中间文件随会话一起回收。只取回约定的网表、端口或映射文件和日志。不开放工程父目录和整个安装根。没有可用短名的卷仍可能不兼容该版本的 Yosys。

普通构建使用 `ProcessRequest.WriteDirectories` 明确列出 IDE 管理的输出目录，只读任务传空数组。桌面、CLI/MCP、插件宿主通过 `InstallationActivity.EnterApplication` 启用默认隔离。Windows 下产品宿主中的 `ProcessRunner` 省略输出配置时仍以低完整性运行，不额外授权输出目录。独立开发验证器未调用该入口时保留原通用接口的缺省权限。禁止传入用户源码根目录、安装目录或任意来自工程的输出路径。ESP-IDF 在 Windows 使用工程副本。Arduino 首次查询为私有数据生成安装标识，编译时只开放构建缓存和产物目录，库更新使用独立权限。新增硬件入口必须显式传递 `RequiresDeviceAccess` 或设备会话的进程组。仅显式 Git 写入、远程交互或账号管理通过 `RequiresUserAccess` 保留用户权限。短命令混用这些模式时在启动前拒绝。

相同目录身份的授权互斥。先取得排他租约再遍历输出树，避免扫描正在被其它工具写入的目录。设置目录标签前检查所有者、目录身份、路径链接和多重硬链接。授权和还原前都再次核对根目录身份及父路径。若当前用户拥有目录但缺少写入标签的权限，短暂为该用户添加 `WRITE_OWNER` 并在设置后还原访问规则，不更改所有者。正常退出、超时或取消时还原目录标签。卷必须支持所需的 Windows 权限操作。若 IDE 被强制终止或目录在执行期间遭到替换，持久输出区的标签可能未还原。应先检查受影响的构建或缓存目录，不应递归重置工程权限。

clangd 退出时，临时索引可能仍在等待最后一个文件句柄关闭，此时 Windows 可能返回拒绝访问。[Windows 文件删除说明](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-deletefilew)
仅在撤回写权限前，对这类短暂的文件访问失败做有限重试。每个输出目录共用最多 630 毫秒的退避等待，最多追加两次完整扫描。只有目录身份、重解析点和文件链接数全部通过检查后才还原标签。持续无法访问的文件仍会报告错误，文件名和后缀不构成豁免。

### 使用限制

当前 Arduino AVR 和 ESP32 核心中有固定基址的 GCC 和 binutils。受影响的版本查询还包括 WCH 的 OpenOCD、ESP-IDF 的 GCC 和 Git for Windows。版本查询与正式编译分别选择权限，WCH 的 OpenOCD 探测不改变 WCH 原生 CMake 构建边界。Arduino 主动下载索引和安装库、硬件烧录、设备调试、交互终端等入口保留各自的授权。

AppContainer 仍可访问 Windows 和已有权限向应用容器开放的资源。低完整性可拦截对默认中完整性文件的写入，工具可忽略离线环境变量、直接访问网络、读取部分用户文件或写入其他已允许低完整性写入的位置。设备进程也保留常规用户写入能力。只打开可信工程、脚本和插件。Linux 预览使用环境隔离和系统基础程序目录，未实现以上 Windows 权限机制。

## 离线复验

以下参数交给 `StudioX.EnvironmentReliabilityValidation`，每次使用新的结果目录。

```text
--sandbox <output>
--process-policy <output>
--network-files <runtime> <output>
--formal-build <runtime> <STM32F103 pack> <output>
--offline-probes <runtime> <output> [id/role...]
--output-close <output>
--appcontainer <runtime> <output>
--yosys <runtime> <output>
--sandbox-tools <runtime> <output> arm.gnu/1.0.0 stc.sdcc/1.0.0 espressif.idf/5.5.4 agm.pin-mapping/1.0.0 agm.logic/1.0.0
```

- `--sandbox` 检查宿主变量干扰、并发、启动失败和回收。
- `--process-policy` 通过实际子进程检查默认写入边界、离线环境、库下载例外、内核进程数上限、旧式扩展点策略、混合权限拒绝和设备模式兼容性，不连接设备。
- `--network-files` 用随包 Python 和本机临时 TCP 监听器做对照，验证容器进程和后代对外部测试文件及回环连接的拒绝、输入只读及会话清理。仅在测试文件上操作，不访问互联网。
- `--formal-build` 使用中文 HAL 工程，验证真实 CMake 配置步骤和 Ninja 自定义任务均拒绝外部文件、顶层 .env、只读输入写入及本机 TCP 连接。另查首次与增量构建、头文件触发重编、失败时的下载凭据、工具权限复用以及工程权限恢复。
- `StudioX.PicValidation --sandbox <output> <runtime> <pack>` 检查 XC8 的配置及编译子进程、回环连接、文件权限和盘符回收。`StudioX.EspressifBuildValidation --script-policy <runtime> <output>` 验证 ESP-IDF 自带 Python 的正对照、脚本及子脚本、文件和本地网络调用。
- `--offline-probes` 通过生产入口运行指定或全部已安装的受支持角色版本探测，检查诊断和会话清理。另用 `StudioX.HdlWorkflowValidation --icarus-isolation` 验证仿真文件访问，`StudioX.Ag32MappingValidation --offline-ve` 检查 VE 转换，`StudioX.DebugValidation --stm32-unicode` 检查离线地址解析、断点和 OpenOCD 脚本。
- `--output-close` 在 Windows 模拟关闭工程时仍有待删除的索引，验证撤权后受限进程无法写入、目录可重新授权、持续拒绝访问和多重硬链接仍会报错。
- `--appcontainer` 在 Windows 验证运行区写入、工具副本及外部拒写、硬链接拒绝与内置工具自检。
- `StudioX.CubeMxValidation --boundaries <runtime> <output>` 覆盖正常、隐藏和工程外预设。另用 `StudioX.ArduinoValidation --offline-policy <output> <runtime>`、`StudioX.Ag32MappingValidation --offline-supra <toolsets> <output> <pack>` 和 `StudioX.FaultPeripheralValidation --coredump <toolsets> <fixtures> <output>` 检查库查询、布局布线权限与转储解析。转储验证使用带对应 GDB 的 IDF 组件及[官方样本](COREDUMP_ANALYSIS.md)。
- `--yosys` 在 Windows 使用中文路径工程生成真实网表，另测受限令牌越界写入、权限恢复、超时、取消、互斥和硬链接拒绝。
- `--sandbox-tools` 只运行指定组件的离线操作，并比较前后组件指纹。验证 AG32 时先指定引脚映射组件，再指定原生逻辑组件，使用随包的 `af_map.tcl` 对最小电路执行映射。版本探测、目标文件编译、仿真和完整工程验收需要分别记录。

维护者从源码构建 IDE 仍需 .NET SDK。运行时制作与 RT51 脚本通过 `Invoke-StudioXPrivateTool.ps1` 向子进程传递私有环境。制作 STM32 包时提供独立 Python 路径，另见 [STM32 系列制包](STM32_SERIES.md)。
