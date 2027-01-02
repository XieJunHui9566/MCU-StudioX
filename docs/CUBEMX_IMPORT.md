# 打开与更新 CubeMX CMake 工程

从欢迎页、文件菜单或空工程侧栏选择「打开工程…」，也可以按 `Ctrl+O`。StudioX 根据根目录识别工程，首次选择 CubeMX CMake 工程时显示「打开 STM32CubeMX 工程」。此流程不需要安装 STM32 `.mcupack`。其他图形配置格式见[厂商工程识别范围](VENDOR_PROJECTS.md)。

在工作台打开 **工具 → Git 与协作 → 快照与恢复**，可核对再生成前后的差异、恢复用户区或合并草稿。详见[Git 快照与再生成恢复](../src/StudioX.Application/Help/Articles/graphical-project.md)。

在 STM32CubeMX 中选择 CMake 并生成代码。选择包含 `.ioc` 和根 `CMakeLists.txt` 的目录，导入页先显示工程和器件信息。若工程带预设，等后台校验开发环境组件并读取配置后，选择实际列出的预设。等待时可取消，当前工程和草稿继续保留。CMake 负责展开预设的继承、include 和条件。没有预设文件时可选择 Debug、Release、RelWithDebInfo 或 MinSizeRel。

当前支持单工程、ARM GCC 的标准 CubeMX 目录：根目录恰好一个 `.ioc`、`cmake/gcc-arm-none-eabi.cmake`、`cmake/stm32cubemx/CMakeLists.txt`。芯片名称取自 `.ioc`，默认打开 `Core/Src/main.c`。多核、TrustZone 多子工程入口及非 GCC 开发环境组件尚未适配；不会根据不完整目录猜测器件配置。

首次确认导入会新增 `.studiox/project.json`。独立工程打开时默认初始化本地 Git 仓库，可在「工具 → Git 与协作」关闭。导入时不会复制、移动或改写原有 Core、Drivers、Middlewares、用户库、链接脚本、CMake 或 `.ioc`，也不会应用 StudioX 模板中的默认时钟。普通打开沿用已保存配置。要切换预设，请在工程打开时按 `Ctrl+O` 再选一次当前目录。在「更新 CubeMX 工程配置」中核对记录和当前料号，点击「更新并打开」后保留烧录器和编译参数。预览后型号、工程名或原清单改变会拒绝更新。普通导入 API 继续拒绝覆盖。

## 再次用 CubeMX 生成代码

打开已导入的工程，点击顶部“保存”旁的 **CubeMX**，即可用 STM32CubeMX 打开该工程的 `.ioc`。窄窗口大字号下显示为芯片图标。此操作不会自动生成代码。若有未保存的修改，选择保存全部或取消。编译和调试期间按钮不可用。

StudioX 会查找已安装的 STM32CubeMX。若未找到，请选择本机的 `STM32CubeMX.exe`，成功启动后路径保存在 StudioX 用户数据目录。若根目录有多个 `.ioc`，请先核对工程，确保根目录中只保留一份有效配置。

生成前保存文件并提交或备份工程。在 CubeMX 中开启 Keep User Code。标准主循环的 `END WHILE` 与 `BEGIN 3` 之间是非保留区。即使已经开启保留选项，也应把自定义语句放在 `USER CODE BEGIN 3` 之后、循环右花括号之前。复杂逻辑可放在单独维护的源文件里，从保留区调用。例子见[内置帮助](../src/StudioX.Application/Help/Articles/project-open.md)。

健康检查核对 `.ioc` 和标准主循环的标记间隙。打开 CubeMX 前若有风险，IDE 先跳到第一处并选中代码，再在警告框显示位置与总数。点击「返回修改」保留选区。IDE 为打开的入口文件、保存的 Core 标记文件及外部更新前已打开的标记文件记录有界本地历史。可在编辑菜单预览和恢复，不自动覆盖或拼接源码。第三方模板、未打开的其他文件、标记被删或关闭保留选项均可能造成遗漏，本地历史不能代替整工程备份。

生成完成再编译。配置指纹包含 `.ioc`、`.mxproject`、CMake、预设及工程内的 JSON、链接脚本。变化后刷新 CMake 和 Ninja 依赖缓存，避免继承旧预设或旧 HAL 对象。配置或编译中输入改变会撤销本次结果。更换芯片、配置文件名或工程名后，通过「文件 → 打开工程…」重新选择该目录，核对变化后再更新。无需删除 `.studiox`。

工程元数据使用 `kind: CubeMx` 与相对路径；开发环境组件固定 `arm.gnu 1.0.0` / `arm-gnu-15.2.rel1`。普通包工程保持 `kind: Pack`，历史格式 1 未写 kind 时仍按 Pack 处理。工程不记录安装目录的绝对工具路径。

构建使用内置 GCC、CMake、Ninja，独立输出到 `.build`，保留原有 `build/Debug` 等目录。读取 CMake File API 的真实可执行目标，检查实际编译器属于锁定开发环境组件；不会要求目标名为 firmware。原工程自带的 BIN/HEX 输出原样保留；缺少的格式由内置 objcopy 生成到 `.build/studiox-artifacts`。MAP 只报告已存在的文件。原始构建诊断、中文成功/失败结论和退出码保存在构建日志。

工程目录可以包含中文和空格。Windows 下，Ninja 使用本机代码页读取 GCC 的 UTF-8 依赖路径，可能无法配置工程或在每次编译时重建全部对象。遇到非 ASCII 工程路径，StudioX 在用户数据目录的 `cubemx` 下按工程复用一份私有构建副本。编译数据库、诊断和调试位置映回原工程。固件和构建凭据仍在原工程的 `.build`，配置、编译或发布失败后不能凭旧结果下载。

兼容目录适用于标准、自包含的 CubeMX 工程。使用 `../` 访问工程外的库、依赖原目录名的自定义脚本、工具无法表示的内部文件名仍需单独检查。原有第三方 SDK 和用户库须已存在，其他机器上硬编码的工具路径需要调整。

CubeMX 开发环境组件从内置开发环境组件的隔离 PATH 解析 `arm-none-eabi-`，配置时不再重复覆盖 C/C++/ASM 编译器路径，防止 Windows 路径大小写差异被 CMake 判定为更换编译器并丢失交叉编译设置。升级后首次配置自动重建旧版缓存；配置失败或取消后，下次也重新配置。成功配置继续复用缓存和增量编译，不修改原工程 CMake 文件。

首次打开只配置 CMake，使用 `.build/compile_commands.json` 中每个翻译单元的真实宏、包含目录、CPU 参数和语言标准建立 clangd 索引。编译成功后刷新。配置失败仍可编辑源码与 CMake，并在日志中查看具体原因；不会继续使用之前工程的语言会话。

再次打开时，StudioX 核对源码、工程和工具锁、额外配置文件及上次生成的编译数据库。确认一致后可直接启动代码提示。此记录只服务于编辑器，存放在用户数据目录。首次工具链完整性校验仍执行。显式配置、实际编译和 MCP 配置请求继续执行 CMake。打开工程不会借用旧固件的下载凭据。

外部 CMake 输入、引用其他预设文件、部分动态脚本和附加文件超过 128 MiB 的工程回到完整配置。自定义脚本若依赖外部环境，环境改变后请主动重新配置或编译。中文路径在需要重新配置时使用私有副本，按内容同步文件。CubeMX 批量写文件时，IDE 会合并重复通知，保留未保存的编辑内容及冲突提示。生成后仍需重新编译。

导入识别、开发环境组件检查、CMake 配置和代码索引在后台执行，避免异步文件读取命中缓存后又把目录扫描或解析留在界面线程。状态栏显示当前阶段，首次完整校验最多每 250 毫秒更新一次文件进度；开发环境组件版本与完整性检查仍保留。编辑器首次布局和工程树展开分两轮处理，让输入与绘制有机会执行。期间可使用工具栏「停止」取消。

## 器件识别与硬件入口

导入页、器件信息和健康检查都会显示识别结果。`RecognizedDevice` 表示识别到的基础型号，`TargetId` 仅在具备下载与调试配置时返回。`Mcu.CPN` 保留完整订货号，`Mcu.UserName`、`ProjectManager.DeviceId` 和 `Mcu.Name` 用于交叉核对。例如 `STM32G431CBT6`、`STM32G431CBTx` 和共享描述 `STM32G431C(6-8-B)Tx` 可同时出现。只有共享描述时无法确定容量。短型号只用于核对已确认的器件布局，封装以明确写出的字段为准。例如 STM32C031C6 可以和 Ux 封装的匹配描述同时出现，若另一个字段又指定 Tx 则拒绝导入。特殊后缀和封装参与匹配，禁止把 `STM32G431CBT6Z` 当作普通版。

| 对象 | CubeMX CMake 工程的能力 |
| --- | --- |
| F1、F4 | 沿用 244 个基础型号的既有配置 |
| C0、F0、F2、F3、F7、G0、G4、H7、L0、L1、L4（含 L4+）、L5、U0、U3、U5 | 共 1,793 个选型条目有下载和调试配置，覆盖 1,071 个基础型号。仅支持目录已核实的单核器件和单个应用 ELF |
| 仅识别 | 另外 313 个条目可显示型号及限制，包括 H5、无线系列、N6、多核 H7、资料缺失或程序区不一致的选型。普通单工程可继续配置和编译，复杂工程仍需满足上面的目录要求 |

遇到“能编译，无法下载或调试”时，先看导入页是否给出准确的目标型号。当前还有以下边界。

- F1/F4 的 244 个基础型号不能覆盖所有特殊后缀。核对本机 CubeMX 的 336 个 F1/F4 选型时，334 个匹配，`STM32F412REYxP` 和 `STM32F412RGYxP` 没有对应配置。请保留 P 后缀，避免套用其他版本的配置。
- STM32F405、F407、F415、F417 的早期 Rev A 可能返回与 F2 相同的器件 ID。遇到预期 `0x413`、读到 `0x411` 时，请核对丝印与修订版。当前保持拦截，切换探针不会绕过该检查。见 [ST ES0182 第 2.2.2 节](https://www.st.com/resource/en/errata_sheet/dm00037591.pdf#page=9)。

可用 ST-Link、CMSIS-DAP、J-Link 下载实际 CMake 目标 ELF。ST-Link、CMSIS-DAP 还支持源码调试。连接前先由内置 GDB 检查 ELF 源码信息，连接后核对目标和板上固件。中文工程的下载和调试会话各自在私有目录中校验 ELF 快照，OpenOCD 和 GDB 只接收相对文件名，调试断点对应原工程源码。L5、U3、U5 仅开放 TZEN 关闭、RDP 0 级的普通单映像。Flash 空洞及选项检查见[下载说明](DOWNLOAD.md)。

实现依据：[CMake 预设和命令行覆盖](https://cmake.org/cmake/help/latest/manual/cmake.1.html)、[CMake File API](https://cmake.org/cmake/help/latest/manual/cmake-file-api.7.html)。

## 验证

`tools/StudioX.CubeMxValidation` 只复制本地工程到新的隔离目录后测试：F103C8T6 HAL Debug、F407ZGT6 HAL + LVGL Release，均生成原目标名的固件并通过重复构建；927 / 2023 个原有文件哈希不变。实际 clangd 完成 HAL 函数补全、悬停、声明跳转。未连接或烧录硬件。

边界检查入口：`dotnet run --project tools/StudioX.CubeMxValidation -- --boundaries <runtime> <new-output>`。

中文路径检查使用 `--unicode-basic <runtime> <source> <new-output> Debug` 和 `--unicode <runtime> <source> <new-output> Debug`。后者包含扩展汉字 𠀀。两项检查均使用工程副本，覆盖重开、增量构建、HAL 补全和跳转、OpenOCD 离线读取快照、GDB 加载符号和按源码行绑定断点，并核对原文件哈希。使用 `--regeneration-unicode <runtime> <new-output>` 检查中文工程再次生成、构建期间输入变化、凭据失效与恢复。未连接硬件。

同一工具的 `--identity` 遍历 2,106 个扩展选型的合成 .ioc，检查具体型号、共享标识、能力和冲突。`--regeneration` 检查再生成、错误的 CPU 或 CMSIS 宏及旧固件失效。`--debug` 核对 2,037 个可用目录条目的下载和附加计划，分别检查 ST-Link 直连、HLA 和 CMSIS-DAP。20 个代表型号在中文含空格的路径下实编最小固件，分别保存 ST-Link 和 DAP 设置，再用 GDB 绑定源码断点。`--swd-mcp` 可单独检查 L476 的计划、切换探针和拒绝授权路径。`--guards` 对 28 个固定样本使用三套接口模拟正确和错误的寄存器读数、L5 和 U3 电压档位就绪及超时，`--layout` 验证 H7/G4 分段和越界。参数同上。所有 OpenOCD 检查使用 `noinit`，未验证实板擦写或断点。

本轮用 CubeMX 6.15 及本地 STM32CubeG4 1.6.1 生成 STM32G431CBT6 和 STM32G474RET6 两个 HAL Debug 工程。两份隔离副本均通过导入、重开、编译、增量构建、clangd 跳转、下载预览和 GDB 行号检查，每份 1,181 个原始文件哈希保持一致。
桌面检查入口：`MCU StudioX.exe --preview-cubemx <new-output> <isolated-imported-project>`。该入口会配置并编译传入工程，只应传入上述验证工具生成的副本。

响应检查：`MCU StudioX.exe --preview-import-performance <new-output> <isolated-imported-project>`。以 16 毫秒输入优先级计时器记录 UI 调度间隔，同时检查索引、跳转和从界面停止校验。F407 + LVGL 隔离副本的本机 Debug 对比：冷检查最长间隔约 114 → 40 毫秒，热检查约 110 → 33 毫秒，打开/配置/索引约 295 → 86 毫秒；首次识别总耗时约 11.85 → 7.29 秒。数据受文件缓存与机器负载影响，后台检查仍需等待，不代表瞬间完成。

自包含 Release 复核：冷检查最长 UI 间隔约 51 毫秒，打开/配置/索引约 111 毫秒；从 UI 请求停止至流程返回约 75 毫秒。桌面导入、编译、提示/跳转及关闭检查通过，开发环境组件缓存和失败边界 17 项通过。

2026-09-22 缓存回归：以全小写运行时路径复现旧版 F407 + LVGL 第二次配置失败；修复后 Debug 构建、跨会话重开、重复配置和 HAL 提示/跳转通过，隔离副本 2023 个原文件哈希不变。边界检查覆盖旧版 Windows 缓存自动迁移、失败后恢复和无需重编译的增量构建。通过桌面界面打开用户原工程，自动恢复配置并连续点击两次「编译」，均退出 0；第二次 Ninja 报告 `no work to do`，界面计时约 2 秒。未进行硬件下载。
