# 打开厂商图形配置工程和 Keil MDK 工程

在厂商软件里生成代码后，按 `Ctrl+O` 或选择「文件 → 打开工程…」，选中图形配置文件所在的工程根目录。不要选包含多个工程的工作区、SDK 根目录或单独的源码子目录。先核对输出区显示的器件和编译目标。

| 工程来源 | 根目录标记 | 构建条件 | 下载和调试 |
| --- | --- | --- | --- |
| StudioX | `.studiox/project.json` | 优先打开已有清单 | 按原工程配置 |
| Keil MDK | `.uvprojx` 或 ARM `.uvproj` | [标准 Cortex-M 目标](#打开-keil-mdk-老工程)，自动转换为 CMake | 依器件、启动文件、存储布局及探针开放 |
| STM32CubeMX | `.ioc` | [标准 ARM GCC / CMake 工程](CUBEMX_IMPORT.md) | 依具体料号和探针开放 |
| 雅特力 AT32 Work Bench | `.ATWP` | 标准 GCC CMake Debug、Makefile 或单目标 MDK5 | 126 个料号，使用内置 artery 驱动 |
| 兆易创新 GD32 Embedded Builder | `.gdc` | FileVersion 1，完整的 GD ARM MCU Debug 工程 | 171 个料号，需导入专用驱动，部分 F30x 需绑定实物 |
| 普冉 PY32Studio | `.pysprj` | 格式 6，单目标 MDK5 | F003、F030 各 24 个，F031 11 个，共 59 个料号，需导入驱动并绑定实物 |

后三项统计的是 **CMSIS-DAP / SWD 配置目录**，已做离线检查，尚未实板验收。显示「有限支持」时，可按提示继续编辑，符合导出条件的工程仍可编译。请用厂商工具完成下载和调试。

## 打开 Keil MDK 老工程

1. 按 `Ctrl+O` 选择同时包含源码、头文件和 MDK 工程文件的目录。例如 `Board/MDK-ARM/Board.uvprojx` 引用了 `Board/Core` 时，选择 `Board`。StudioX 检查根目录和 [MDK-ARM、Keil、Project/MDK_V5 等常用目录](../src/StudioX.Engine/LegacyMdkService.cs)，不会递归导入 SDK 下的所有例程。无需安装 Keil 或启用导入插件。
2. 单个目标直接转换。多个文件或 Target 时，按目标名、器件或相对路径筛选。StudioX 只转换选中的目标，在**工程根目录**创建可编辑的 `CMakeLists.txt`，例如 `Board/CMakeLists.txt`。转换保留原 MDK 文件、启动汇编和源码。根目录已有同名文件时不会覆盖或合并。遇到同名文件或要转换其他目标，请使用尚未转换、根目录没有 `CMakeLists.txt` 的原始 MDK 工程副本。
3. 打开根 `CMakeLists.txt`，在 `add_executable`、`target_include_directories` 和 `target_compile_definitions` 中维护源文件、包含目录和宏。请保留 `firmware` 目标和 `firmware.elf` 输出名。按 F7 使用内置 ARM GCC、CMake 和 Ninja 编译。转换后的 GNU 启动代码和链接布局写在根 CMake 里，配置时展开到构建目录，直接使用已有 GCC 启动文件和链接脚本的工程请保留这些文件。

**转换只做一次。** 再次打开、编译、下载和调试均不再读取 `.uvprojx` 或 `.uvproj`。修改 MDK 目标或用厂商软件重新生成后，请自行将新增文件和配置变化同步到根 CMake。使用 StudioX 时保留 `.studiox/project.json`，其中记录了器件和存储窗口。建议将它和根 CMake 一起纳入版本管理。根 CMake 丢失时请从备份恢复，IDE 不会自动重建。若源码、头文件或库仍在 `MDK-ARM`、`Keil` 等目录内，请勿删除整个目录。

**升级旧工程。** 旧版只在 `.studiox/mdk/CMakeLists.txt` 留下生成副本的工程，首次升级仍需原 MDK 工程文件和依赖。按 `Ctrl+O` 重新打开根目录，核对目标并完成转换，再按 F7 编译。旧副本不参与构建，曾经手改的内容请核对后合并到根 CMake。

**独立构建。** 在具备 CMake 3.21 或更高版本、Ninja 和 Arm GNU Toolchain（含 `arm-none-eabi-gcc`、`arm-none-eabi-objcopy`，C++ 工程还需 `arm-none-eabi-g++`）的终端中，从工程根目录运行以下命令。无需 StudioX、`.studiox` 或 Keil。

```sh
cmake -S . -B cmake-build-gcc -G Ninja
cmake --build cmake-build-gcc
```

输出位于 `cmake-build-gcc`，包括 `firmware.elf`、`firmware.map`、`firmware.bin` 和 `firmware.hex`。回到 StudioX 下载或调试前请按 F7 生成并校验 IDE 使用的固件。

**适用范围**　支持工程内自包含的 C 和 C++ 可执行目标，要求唯一 `main.c`、`main.cpp`、`main.cc` 或 `main.cxx`，可确认的 CPU、浮点配置和主 IROM / IRAM，以及标准 CMSIS ARMASM 弱中断向量表和 `SystemInit`、`__main` 启动顺序。使用目标选中的地址和容量，保留栈、堆预留量。独立 CCM 不并入主 SRAM。编译器和运行库改为 GNU 后，需重新核对固件大小、时序和板上行为。

**老工程兼容**　可以读取明确声明 GBK、GB2312 或 GB18030 的工程文件。支持与目标窗口一致的显式代码和数据基址，以及部分 F407 教学例程在复位入口启用 FPU 的启动序列。原工程没有调用 `SystemInit` 的这类启动模板不会被强行加入该调用。旧 ARMCC 的语言及多字节选项不传给 GCC，源文件保持原始字节，请复核非 ASCII 字符串。未启用的例程目录可能不存在，StudioX 会保留包含目录顺序，在构建日志中提示缺失项。

**共享 SDK**　旧 STM32 标准库请打开同时包含 `Project` 和 `Libraries` 的根目录。StudioX 在 `Project/*_Template/MDK-ARM` 和 `Project/*_Examples` 下最多两层分组的 `MDK-ARM` 目录查找工程，分别列出 Target。只打开某个例程时不会向上搜索或越界读取依赖。

**启动和分区**　支持 `startup*.s` 和 `startup*.asm` 的分行标签、标准直接分支和寄存器跳转。显式 Scatter 仅解析常量地址的单一 `LR_IROM1`、同址等长 `ER_IROM1` 和一个 `RW_IRAM1`，必须位于目标窗口内。额外选择器、动态地址、重叠区、UNINIT 或自定义复位代码需人工移植。F407 的分段 SRAM、独立 CCM 和仅装入 SRAM 的应用分别处理。原工程仅把当前 AXF 转为同名 BIN 的标准 `fromelf.exe --bin -o` 后处理由内置 objcopy 完成，输出到 `.build/firmware.bin`。StudioX 不执行 Keil 用户命令。

若 IROM1 完整落在已核对的 STM32 主 SRAM 内，健康检查会分别显示 SRAM 装载窗口和数据区。新生成的链接脚本将装载区命名为 `SRAM_LOAD`。这类程序由引导程序装入，普通 Flash 下载和硬件调试入口保持关闭。新脚本将构造和析构函数表标为[只读](https://sourceware.org/binutils/docs/ld/Output-Section-Type.html)，并用 [GNU ld 的 noexecstack 选项](https://sourceware.org/binutils/docs/ld/Options.html)标记栈。ELF 段标志不控制实板 MPU。

**跨目录构建**　MDK 转换使用 GCC 的 `-ffile-prefix-map` 同时处理文件名宏和调试信息。工程文件名相对工程根，转换生成的文件名相对构建目录，例如 `./Middlewares/FreeRTOS/queue.c` 和 `./mdk-freertos/port.c`。工具链头文件使用虚拟根 `/__studiox_arm_gcc__`，本地 GDB 按工程锁定的组件还原。旧版生成的固件需要按 F7 重新编译一次，之后继续使用增量构建。

若导入的 C/C++ 文件名或相对目录含中文，根 CMake 使用 `sx_source` 在构建目录内生成英文名编译副本。请编辑原始源码。移动文件时在 `sx_source` 中修改相对路径，移除文件时同时删除这条声明及 `add_executable` 中对应的引用。编译器沿用原文件附近的头文件，编辑器和调试器指回原始路径。

仅移动工程或私有构建目录时，保持输入、工具版本和构建参数一致即可比较 BIN、HEX 和 ELF。源码写死的路径、预编译库内的字符串和 `__DATE__`、`__TIME__` 等时间宏仍由工程决定。MAP、编译数据库和诊断日志保留本机路径，分享前请检查。Windows 下私有缓存父目录含 `=` 时，GNU 汇编器需要该目录有可用的短文件名。

可运行 `StudioX.CubeMxValidation --mdk-paths <runtime> <新输出目录>`，在两个独立目录实编 C/C++ 小工程，检查文件名宏、旧版工程升级、原始输入指纹和根 CMake、BIN、HEX、ELF 的逐字节一致性。

**中间件与库**

- uC/OS-II 的部分 Thumb-2 ARMASM 端口可自动转换。涉及浮点上下文时要求明确的硬浮点 ABI。静态内存池需由同一源码内 ARMCC 5/6 的声明相互印证。生成的 NOLOAD 区保留原地址，需应用初始化。请按实际板卡核对外部 SRAM 和控制器，片选窗口大小不能当作已安装容量。无法对应的绝对地址被实际引用时会中止链接。
- 工程内 `.lib`、`.a` 需要带索引的普通 ar 归档。转换时逐成员核对 ARM ELF32 EABI5、内核、Thumb 和浮点属性，根 CMake 注释记录导入时的 [Arm 文件属性](https://github.com/ARM-software/abi-aa/blob/main/addenda32/addenda32.rst)，包括 `wchar_t` 宽度和枚举容器。链接器发现冲突时，构建输出保留库与成员名，并提示核对接口。请检查参数、返回值和结构体布局。若接口跨库传递不兼容类型，请用同版本、同浮点约定的 GCC 库或源码替换。全工程改用 `-fshort-wchar` 会影响其他运行库调用。
- 旧硬浮点 CMSIS-DSP 使用的 `__hardfp_sqrtf` 由独立适配库 `mdk_fp` 提供，按需链接。沿用工程默认时，适配库使用 `-Os`，主程序使用原工程配置。在 IDE 中指定优化等级时，所有编译单元按指定等级构建。已转换工程的根 CMake 不会自动改写，若要采用新规则，可在新的原始工程副本上转换并对比 `SX_FP_OPTIMIZATION` 与 `mdk_fp` 两处配置。
- 若缺少 `cmsis_gcc.h`，仅在 `cmsis_compiler.h`、`cmsis_version.h`、`core_cm4.h` 三份内容均匹配时使用[随附原版头和许可](../src/StudioX.Engine/Resources/MdkCmsis/README.md)。不覆盖已有头。其他版本请补齐同版原厂 Core。对匹配的旧 USMART 重复 typedef 使用私有包含头。
- 内置 ARM GCC 在用户库后链接数学库。旧版串口空钩子、部分 ARMCC 紧凑结构体、FatFs 计数参数和 LVGL 8 的部分类型差异只在识别出对应声明时适配。日志会说明采用了哪些转换。原工程的串口输出重定向、存储器初始化及中断行为仍需上板核对。
- 对 FreeRTOS V10.4.6 原版 Cortex-M4F 硬浮点工程，核对内核、RVDS 端口、包含顺序和向量后，构建目录使用[同版官方 GCC 端口](../src/StudioX.Engine/Resources/MdkFreeRtos/README.md)。链接时检查 SVC、PendSV 和 SysTick 未落入默认处理程序。若自行接管 SysTick，请确认中断中实际转发内核时钟。其他版本或修改过的移植层需自行提供匹配的 GCC 文件。
- 单块片内固定缓冲区会把普通数据和堆栈分隔在两侧，分别核对容量。生成的复位例程清零片内 BSS 数组，外部 SRAM 由应用初始化。
- 已识别的探索者 F407 工程中，若 LVGL 8 固定堆和外部内存池从同址开始，StudioX 会核对板型、原厂 SRAM 驱动、初始化顺序和分配表布局。在可确认容量时，构建副本把 TLSF 堆放到管理表后首个 4 KiB 边界，保留池地址、分配表、堆大小和原始配置文件。实际位置以编译日志和 MAP 中的 `.mdk_lvgl_heap` 为准。重开旧工程时如提示更新目标，请核对后再编译。
- 上述板级布局依据探索者 V3.4 和 V3.5 原理图第 3 页 U15 的 512K × 16 位 SRAM，使用 NE3 起始地址 `0x68000000` 和 1 MiB 板级上限。50 KiB 池、32 字节块、16 位表项会占用 3,200 字节管理表，200 KiB 堆移至 `0x6800E000–0x6803FFFF`。链接器检查三段大小，下载和调试前检查 ELF 段表，要求这些区域不含装载数据、可读写且不可执行。若不能安全调整已检测到的冲突，保留编译、暂停下载和调试。请核对板载容量和应用自己访问的地址范围，特别是其他模块直接使用的指针和 DMA 缓冲区。
- 旧版触摸驱动的 `tp_scan` 采用 8 位 0/1 返回约定。确认状态字段为 16 位且按下掩码为 `0x8000` 后，构建副本在返回前先判非零。匹配的 GIF 解码器通过紧凑结构直接读取色表，只有该编译单元使用 `-mno-unaligned-access`。转换均保留原始源码、函数签名和结构体布局。
- C51、外部 RTE 中间件、任意构建命令、工程外依赖和无法映射的逐文件选项需单独处理。

**离线批量实编**　运行 `StudioX.CubeMxValidation --mdk-matrix <runtime> <新输出目录> <清单.tsv> <并发数>`。每行依次填写数字编号、源码根目录、相对工程文件路径，用制表符分隔，无表头。并发数为 1 至 6。每个工程使用独立源码副本，逐 Target 导入、编译、检查构建凭据、源码指纹、ELF、BIN、HEX、MAP 和复位向量。查看 `results.jsonl` 及 `logs` 下的原始诊断。仅在本机保存这些含工程路径的文件。该命令不连接探针。

**验证脱离 MDK 后的工程**　对于由转换器生成 GNU 启动代码的 ARM 老工程，使用同一份清单依次执行以下两步。两个输出目录都应是新目录，位于原工程之外。

```text
StudioX.CubeMxValidation --mdk-detached <runtime> <实编输出目录> <清单.tsv> <并发数>
StudioX.CubeMxValidation --mdk-offline <runtime> <检查输出目录> <实编输出目录> <并发数>
```

1. 每个 Target 单独复制、转换，再从副本移出 MDK 描述、选项、分散加载文件、汇编和旧对象文件。重新打开副本，从根 CMake 冷编译，核对输入和固件。移出清单见 `logs/*.removed.txt`。该测试会移出所有 `.s` 和 `.asm` 文件，直接依赖 GNU 汇编源文件的工程请用 `--mdk-matrix`。
2. 仅检查上一步编译成功的副本。在副本内切换 ST-Link 和 CMSIS-DAP，核对下载及调试准备、固件身份和分区，在本地 GDB 解析 `main` 的源码位置与地址。仅支持构建的目标会检查两个入口能否拒绝操作，单列为 `Unsupported`。请同时查看两步的 `results.jsonl`。本检查不连接探针，不能证明实板写入或断点命中。

若根目录有 `.ioc`，明确选择了 MDK-ARM 导出且没有根 CMake 入口，StudioX 还会核对 CubeMX 料号，保留工具栏的 CubeMX 按钮。AT32 和 PY32 带图形配置的工程走下方各自的导入检查。

### 转换后的器件、下载和调试

1. 首次使用新版转换器时按 F7 重新编译。核对工程详情显示的器件和目标。MDK 中的 `STM32F407ZG` 可以由匹配的 `.ioc` 补全为 `STM32F407ZGT6`。GD32F30x 的厂商 DFP 可能只记录 `GD32F303ZE`，仅在目录中相同短名的硬件配置唯一时匹配，保留原短名。需要绑定时请按实物从下拉框选择完整料号。
2. 设置探针。StudioX 按清单记录的原工程文件名、Target 和芯片区分探针选项。STM32 支持 ST-Link 和 CMSIS-DAP 下载与调试，旧版 ST-Link 可用 HLA，J-Link 仅供下载。AT32、GD32、PY32 使用下文的 CMSIS-DAP 配置、专用驱动和绑定规则。
3. 下载前核对实物、固件摘要和探针。StudioX 会复查工程记录、当前构建输入、已编译 ELF 的装载范围、初始栈和 Thumb 复位向量。调试复用同一份 ELF，连接后校验板上程序，不隐式写入。源码、CMake 配置或固件变动后请重新编译。

**按分区下载**　支持 STM32F103 的页边界和 STM32F405/407/415/417 的扇区边界，依据 [PM0075](https://www.st.com/content/ccc/resource/technical/document/programming_manual/10/98/e8/d4/2b/51/4b/f5/CD00283419.pdf/files/CD00283419.pdf/jcr%3Acontent/translations/en.CD00283419.pdf)、[PM0068](https://www.st.com/resource/en/programming_manual/pm0068-stm32f10xxx-xldensity-flash-programming-stmicroelectronics.pdf) 和 [RM0090](https://www.st.com/resource/en/reference_manual/rm0090-stm32f4xx-reference-manual-stmicroelectronics.pdf)。起点须对齐，末尾的残余扇区不参与擦写。例如 F407 的 `0x08010000 + 0x80000` 仍按原大小链接，下载仅允许落在 `0x08010000–0x0807FFFF` 的映像。探针核对物理芯片，下载与调试按窗口校验 ELF，含初始化数据的装载地址、运行地址和栈顶。请核对引导程序和向量重定位。StudioX 不改启动选项，不把 SRAM 应用烧进 Flash。

料号与厂商、启动组、器件宏或内存上限矛盾时需先修复。资料不足、无法确认启动文件或分区边界时，符合转换条件的项目仍可构建。不要为开启下载而删除预留分区。

## 再生成保护与源码管理

工具栏保留对应厂商的启动入口。**工具 → Git 与协作 → 快照与恢复** 和 Git 图谱上的同名按钮都在当前图谱内打开恢复视图。硬件配置、变更影响和独立源码登记保留在后台服务中。使用方法与限制见[离线帮助](../src/StudioX.Application/Help/Articles/graphical-project.md)。普通 MDK 工程没有厂商配置入口，带关联 .ioc 的 CubeMX MDK 导出保留该入口。

内置 Agent 与本地 MCP 共用 graphical_resources、graphical_changes、graphical_sources_preview 和 graphical_sources_apply。应用源码目录配置需要本会话最新预览和 FileWrite 授权，撤销用 project_checkpoint_restore 单独审批。恢复点属于本机用户目录，历史正文不通过这些工具返回。

## 从工具栏返回厂商软件

「保存」旁的按钮按当前工程显示 **CubeMX**、**AT32 Work Bench**、**GD32EB** 或 **PY32Studio**。若找不到软件，选择对应的可执行文件。StudioX 分别记住每款软件的位置。CubeMX、AT32 Work Bench、PY32Studio 启动时分别接收当前 `.ioc`、`.ATWP`、`.pysprj`，生成代码仍由用户在厂商软件内操作。

GD32EB 的图形编辑器要求配置属于工作区内的工程，因此按钮只启动软件。工程已在工作区中时，双击其中的 `.gdc`。未导入时，选择 **File → Import → General → Existing Projects into Workspace**，选原工程根目录，保持复制到工作区的选项未勾选。不要把工程目录选作新工作区。

## 导入、编译与再次生成

AT32 Work Bench 和 PY32Studio 的单目标 MDK5 导出通过检查后，也会[一次性转换到根 CMake](#打开-keil-mdk-老工程)。后续在根 CMake 维护构建配置。下面的私有构建入口和自动跟随厂商导出的说明适用于 AT32 的原厂 CMake、Makefile 和 GD32 的原厂工程。

1. 根目录只放一份图形配置。StudioX 核对图形配置与导出目标的完整料号、源码、宏、包含路径、内核、浮点 ABI、启动汇编与链接脚本。首次导入 AT32、GD32、PY32 时，在检查通过后写入 `.studiox/project.json`。清单损坏、多个标记、料号冲突或缺文件时，先在原工具里修复。不会用新导入覆盖损坏清单。
2. 这些工程使用内置 ARM GCC、CMake 和 Ninja。StudioX 在私有目录生成构建入口，不运行工程中的 Keil 命令、厂商 CMake、Makefile 或 OpenOCD 脚本。原源码、配置及 SDK 保持不变。点击「编译」后，`.build` 中可查看 `firmware.elf`、`.bin`、`.hex`、`.map` 和映回原目录的 `compile_commands.json`。中文及空格工程路径可用。
3. 再次生成前，保存草稿并备份用户代码。厂商软件维护导出的源码、宏和目标。可让内置 Agent 预览独立源码，确认后登记用户目录和宏。等生成完成后再编译。更换芯片、入口或配置文件名后，在当前工程按 `Ctrl+O` 重选该目录，核对新旧目标并确认更新。生成中断时可打开已有记录修复文件。
4. 编译、下载和调试各自重新核对导出内容。输入变动、构建失败或镜像不符会阻止使用旧固件。若出现 `VENDOR_CONFLICT`，检查所有目标与配置文件，保留完整容量、封装及版本后缀。出现 `VENDOR_MEMORY` 时核对链接脚本中的常量地址与容量。

### AT32 Work Bench 1.2.08

从 `Root/MCUInfo/MCUName` 读取料号。标准 CMake 模板需要根配置、`cmake/at32_workbench/CMakeLists.txt` 和配套工具链描述。也可导出根目录含 `Makefile` 的原厂 GCC 工程。StudioX 只读取静态源码表、宏、包含目录、CPU、优化选项与链接脚本，校验标准构建规则。遇到动态字段、自定义配方或同名对象文件时中止。CMake、Makefile、MDK 三者只保留一套。参见[雅特力用户手册](https://arterychip.com/download/TOOL/UM_AT32_Work_Bench_EN.pdf#page=7)。

**AT32 与 PY32 的 MDK5 导出要求**　工程内有唯一的 `.uvprojx` 和一个 C 目标。AT32 可放在 `project/MDK_V5`，PY32 可放在 `MDK-ARM` 或 `MDK`。不支持外部 RTE、分散加载、自定义命令及无法映射的逐文件选项。AT32 仅对 ArteryTek 目标兼容官方示例中的前导连字符。优先使用同名 GCC 启动汇编和地址、容量匹配的唯一 `.ld`，可放在 `GCC` 目录。缺少 GNU 配套文件时，若 MDK 启动文件符合上面的转换条件，可以自动生成并编译，按相同的器件和镜像检查开放硬件操作。已有脚本冲突时仍会停止。

### GD32 Embedded Builder 1.5.13

只有 `.gdc` 时，在 [GD32 Embedded Builder](https://www.gd32mcu.com/en/download/7) 里用 **File → Import → General → GD32 Project from an Existing GD32 Configuration File** 生成新工程，再选 **Project → Generate Code**。复制已有工程时带上 `.project`、`.cproject`、`.settings`、`firmware`、`gcc_startup`、`inc`、`src` 和 `ldscripts` 等实际引用的目录。StudioX 将 `MCUPartNo` 与偏好文件及 CDT 目标交叉核对，再读取 Debug 配置。当前构建表来自各系列 `mcu_selector.xml`，覆盖 GD32C2x1、E53x、F30x、F50x、F527 和 G5x3 共 171 个完整料号。详见[构建目录](../src/StudioX.Engine/VendorGdTarget.cs)。

这些目标使用 GD32EB 的专用 Flash 驱动。首次点击下载或调试、编译成功后，如果缺少专用驱动，按提示选择已安装且已取得使用许可的 **GD32 Embedded Builder 1.5.13** 根目录，目录中应有 `plugins`。StudioX 校验后导入独立副本，后续无需打开厂商软件。取消选择不会连接探针。

也可在源码根目录运行下列命令，路径替换为本机目录。

```powershell
pwsh -File tools/Import-Gd32OpenOcd.ps1 -BuilderDirectory 'D:\Tools\GD32EB'
```

组件保存在 StudioX 用户数据的 `vendor-tools/gd32-openocd` 下，可通过 `-DataDirectory` 指定同一用户数据根目录。不替换 ARM 工具集，不修改系统 PATH。导入和使用时按[固定清单](../src/StudioX.Engine/Resources/gd32-openocd.json)核对 EXE 及两个 DLL。缺失、被改写或混入额外文件均会报错。源码仓库不携带厂商二进制。

### PY32Studio 1.0.9

核对[普冉 PY32Studio](https://www.puyasemi.com/gongjuyuruanjian.html?keywords=PY32Studio) 的 `version`、`chip` 与 MDK 目标，若配置声明具体子系列、Flash 和 RAM，也会核对这些字段。对于已核实的型号，MDK 可以省略或更换 TR、TU 包装后缀，工程仍保留图形配置的原始订货号。当前用格式 6 的合成配置和真实 SDK 验证，尚未取得登录后生成的原生工程。暂未支持仅含 EIDE 或 GCC 描述的导出。

### StudioX 原生 PY32 工程

使用 CMSIS-DAP / SWD，沿用普冉专用驱动、完整料号目录和下方绑定步骤。当前支持 `puya.py32f003` 的 x6、x8，`puya.py32f030` 的 x6、x7、x8，以及 `puya.py32f031` 的 x8。x4 的片内 RAM 不足以容纳当前驱动工作区。容量组只用于编译和约束候选，不能填作实物料号。绑定信息只保存在用户数据目录。未绑定时可设置探针，不能启动下载和调试。

旧工程先按 F7 重新编译。下载与调试使用同一份 ELF，沿用构建时记录的 MAP 摘要。当前要求 GNU ld 输出从主 Flash 和片内 RAM 各自起始地址开始的两个区域。按完整 4 KiB 扇区向下收窄应用末端，逐一检查实际装载段、向量、初始栈和复位入口。例：64 KiB 的 F030 若链接脚本只给应用 60 KiB，写入上限就是 `0x0800EFFF`，芯片身份检查仍按 64 KiB 执行。MAP 被替换、旧 BIN 凭据、换板后沿用旧选择均会中止。

### PY32 与部分 GD32F30x 的首次绑定和换板

上述 PY32 料号，以及 Flash 为 1024 KiB、RAM 为 96 KiB 的 10 个 GD32F30x 料号需要绑定。

1. 先按实物丝印或可追溯的物料标签核对完整料号。打开「下载设置」，选择 CMSIS-DAP，连接多台时指定序列号。无可靠料号时请勿绑定。IDE 无法从容量或 UID 推断首次接入的准确型号。
2. 在「目标芯片」下拉框中选择实物型号。列表仅显示与工程匹配的完整料号，PY32 省略 TR、TU 包装后缀。点击「保存设置并读取绑定」。缺少驱动时，GD32 选择上文的 GD32EB 目录，PY32 选择[普冉 GCC DFP 1.0.2](https://www.puyasemi.com/en/gongjuyuruanjian.html?keywords=GCC) 解压后的内层 `openocd.zip`。导入 PY32 驱动时，StudioX 按[组件清单](../src/StudioX.Engine/Resources/py32-openocd.json)核验归档、EXE 和四个 DLL，连同许可证导入用户数据目录。也可用 `tools/Import-Py32OpenOcd.ps1 -OpenOcdArchive <openocd.zip>`。只点「保存设置」不会连接探针。
3. 绑定时通过 SWD 只读核对内核、容量和芯片身份，不发出复位、停机、擦写或解锁指令。GD32F30x 使用 96 位 UID，PY32 使用 128 位 UID 并核对调试 ID 与工厂镜像。用户目录持久化的是料号、芯片指纹及工程目录对应关系。界面显示 SHA-256 前 12 位。同一芯片不能改绑成其他料号。
4. 下载和调试在持有探针租约时重新读取 UID，在实际 OpenOCD 会话中再次比对。同容量换板也会被拦截。换板、移动工程或换电脑需在下载设置中重新绑定。工程文件、MCP 和 Agent 不能代替用户绑定。MCP 下载须复述预检的 `boundBoard` 并逐次授权。
5. 完整 UID 仅在读取进程输出和会话私有目录的临时文件间传递，供当前 Tcl 脚本核对。工程、命令行和常规日志中不包含完整 UID。绑定能识别同一颗芯片，首次核对料号仍由操作者负责。

### PY32 的容量与身份限制

[已核对料号表](../src/StudioX.Engine/VendorPyHardware.cs)保留硅片版本差异，不把 `-E` 和无后缀型号合并。以下容量按 Flash / RAM 列出。

- [F003 数据手册 V2.7](https://www.puyasemi.com/download_path/数据手册/MCU%20微处理器/PY32F003系列数据手册_V2.7.pdf#page=6) 对应 `py32f003` 驱动，支持 32/4、64/8 KiB。48/6 KiB 的 F17U6 存在厂商配置差异，暂不开放。
- [F030 数据手册 V2.9](https://www.puyasemi.com/download_path/数据手册/MCU%20微处理器/PY32F030系列数据手册_V2.9.pdf) 对应 `py32f030` 驱动，支持部分 32/4、48/6、64/8 KiB 型号。
- [F031 数据手册 V1.1 表 1-1、1-2](https://www.puyasemi.com/download_path/数据手册/MCU%20微处理器/PY32F031系列数据手册_V1.1.pdf) 中已接入的 11 个料号均为 64/8 KiB，使用 `PY32F031x8` 和 `py32f031` 驱动。末尾的 6、7 为版本，不能据此换算容量。

GCC DFP 1.0.2 从 `0x1FFF0FFC` 取容量。F003、F030 读取低三位，编码 3、5、7 分别代表 32、48、64 KiB。F031 读取低两位，编码 3 代表 64 KiB。读取失败或低 16 位全为 1 时中止。[F030 参考手册 V1.7 第 28 章](https://www.puyasemi.com/download_path/用户手册/MCU%20微处理器/PY32F030系列参考手册_V1.7.pdf#page=454)和 [F031 参考手册 V0.6 第 32 章](https://www.puyasemi.com/download_path/用户手册/MCU%20微处理器/PY32F031系列参考手册_V0.6.pdf#page=504)说明了 DBG_IDCODE 的工厂镜像来源。寄存器与镜像读数一致无法独立排除同容量的其他型号。

另核对了 [PY32F030 §4.3](https://www.puyasemi.com/download_path/用户手册/MCU%20微处理器/PY32F030系列参考手册_V1.7.pdf#page=30)、[PY32F003 §4.3](https://www.puyasemi.com/download_path/用户手册/MCU%20微处理器/PY32F003_Reference_Manual_V1.5.pdf#page=30) 与 [PY32F002A 的 UID 表](https://www.puyasemi.com/download_path/用户手册/MCU%20微处理器/PY32F002A_Reference_Manual_V1.4.pdf#page=26)。三者的 UID 偏移 12 均为 `0x78`。该字节只能辅助排错。[普冉 ISP 工具 1.1.2](https://www.puyasemi.com/download_path/工具/MCU%20微处理器/PY32_IspTool_V1.1.2.zip)手册表 1-1 中的 Bootloader PID 也相同，不能当作 SWD 的独立型号标识。[普冉 Keil DFP 1.2.21](https://www.puyasemi.com/download_path/工具/MCU%20微处理器/PY32F0xx_Keil_DFP_V1.2.21.zip) 的 PDSC 也为同容量的 F003 与 F030 指定了相同的 PY061 Flash 算法。

## 下载和调试边界

选择 **CMSIS-DAP / SWD**，速率最高 1000 kHz。下载前按实物丝印核对完整料号、探针和固件摘要。驱动在写入前检查内核、器件信息和 Flash 存储区，只按镜像范围擦写并校验。调试使用同一份带行号的 ELF，连接后核对板上程序，不隐式下载。不自动解锁、整片擦除或写选项字节。

- **AT32** 使用内置 [OpenOCD artery 驱动](https://github.com/openocd-org/openocd/blob/e5888bda3/src/flash/nor/artery.c) 与[完整 PID 表](../src/StudioX.Engine/Resources/artery-targets.json)。[身份检查](../src/StudioX.Engine/VendorAtHardware.cs)对部分共用 PID 的器件额外读取 UID 的系列字节，例如 A423 与 F423 的 `K8U7-4`。F413 与 F415 共用 PID 时还核对 MVFR0 浮点能力。读数不一致时中止，无需绑定单板。
- **GD32F30x** 的 40 个料号核对 SWD TAP、Cortex-M4、工厂 Flash/RAM 密度与驱动报告。[用户手册 Rev 3.0 §1.5](https://www.gd32mcu.com/data/documents/userManual/GD32F30x_User_Manual_Rev3.0.pdf#page=41)列出密度与 UID。1024/96 KiB 同时对应 XD 和 CL，涉及的 10 个料号还需核对实物丝印、绑定 UID 并检查保护状态。相同组别和容量的 F305、F307 以及不同封装仍须人工核对。
- **GD32F527** 的 10 个料号按[用户手册 Rev 1.5 第 47、68 页](https://www.gd32mcu.com/data/documents/userManual/GD32F527xx_User_Manual_Rev1.5.pdf#page=47)区分 4096/7680 KiB Flash，对应 1024/512 KiB 主 RAM，另有 `0x10000000` 的独立 64 KiB TCM。只接受 bank 0 启动、未交换且保护检查通过的布局。驱动须报告涵盖全部片内程序区的单个逻辑 Flash bank。
- **GD32G5x3** 的 G533 4 个料号依据 GD32EB 1.5.13 的器件选择表、启动汇编、FMC 头文件及 OpenOCD 配置接入。G533 支持主 RAM 44 KiB 加 TCMSRAM 20 KiB，或未单列 TCMSRAM 时使用连续 64 KiB。[G553](https://www.gd32mcu.com/data/documents/userManual/GD32G553_User_Manual_Rev1.4.pdf#page=90) 13 个料号对应 96 + 32 KiB 或连续 128 KiB。双区要求 bank 0 启动，选项与当前映射均为 bank 0 在前。
- **其余 GD32** 覆盖 [C221/C231](https://www.gd32mcu.com/data/documents/userManual/GD323C2x1_User_Manual_Rev1.1.pdf#page=40) 17 个、[E535](https://www.gd32mcu.com/data/documents/userManual/GD32E53x_User_Manual_Rev1.0.pdf#page=79) 15 个和 [F502/F503/F505](https://www.gd32mcu.com/data/documents/userManual/GD32F50x_User_Manual_Rev1.4.pdf#page=59) 72 个料号。[分系列校验](../src/StudioX.Engine/VendorGdHardware.cs)在 Flash 探测前读取 CPU、工厂容量及保护状态。

**GD32F527、G533、G553 的旧工程需重新编译。** 对单列 TCM 又把它重复计入主 RAM 的已知厂商布局，StudioX 仅在私有构建目录修正长度，保留原始 `.ld`。已正确分区的脚本沿用原值。无法确认的自定义布局会报 `VENDOR_MEMORY`。

上述范围仅针对图形配置工程。[原生器件包的下载能力](DOWNLOAD.md#cmsis-dap-下载能力)独立管理。以下验证均未枚举或连接探针，未做实板擦写、校验、附加或单步。

## 其他厂商的候选入口

下表为文档调研，未安装验证，也未加入目录自动识别。

| 工具 | 工程特征 | 接入前需核对的内容 |
| --- | --- | --- |
| [NXP MCUXpresso Config Tools](https://docs.mcuxpresso.nxp.com/configweb/latest/user_interface.html) | MEX 配置文件与同目录工具链工程 | 根据同目录唯一工程区分 ARM GCC 的 CMake、Keil 的 UVPROJX、IAR 的 EWP 等，再核对 SDK、板卡与准确料号 |
| [瑞萨 RA FSP](https://www.renesas.com/en/document/apn/security-design-arm-trustzone-using-cortex-m33?r=1353811#page=26) | 配置器使用 `configuration.xml` 生成工程内容 | 该文件名通用，须核实 FSP 元数据与实际构建目标。涉及 TrustZone 时还需区分安全域和对应的链接地址 |

## 离线复验

```text
dotnet run --project src/StudioX.Cli -- inspect-project <工程目录> <runtime/toolsets>
dotnet run --project src/StudioX.Cli -- import-vendor <首次导入目录> <runtime/toolsets>
dotnet run --project src/StudioX.Cli -- build <工程目录> <runtime/toolsets>
dotnet run --project tools/StudioX.CubeMxValidation -- --open-project <runtime> <新输出目录> [<官方样例目录> ...]
dotnet run --project tools/StudioX.CubeMxValidation -- --vendor-build <runtime> <新输出目录> <完整工程目录> [<其他工程目录> ...]
dotnet run --project tools/StudioX.CubeMxValidation -- --legacy-mdk <runtime> <新输出目录> <单目标 MDK 工程目录> [<其他工程目录> ...]
dotnet run --project tools/StudioX.CubeMxValidation -- --vendor-at32 <runtime> <新输出目录> <AT32DB/projectTemplate>
dotnet run --project tools/StudioX.CubeMxValidation -- --vendor-gd32 <runtime> <用户数据目录>
dotnet run --project tools/StudioX.CubeMxValidation -- --vendor-hardware <runtime> <用户数据目录> <已编译工程目录或 --offline>
```

`--legacy-mdk` 在单独的中文路径副本中测试首次转换、修改宏、切换 Target 和三次实编，核对编译数据库、初始栈指针、复位向量、旧固件失效和手改保护。STM32F103C8 标准库、F407ZG HAL、F103RB 示例、AT32F423VCT7 和一份 C/C++ 混编的旧版 `.uvproj` 样例通过。F103RB 示例已在测试副本内配齐外部依赖。另用去掉 GCC 配套文件的 AT32 Work Bench 工程副本验证了图形导出回退。以上均为离线验证。

转换后可对生成的工程副本运行 `--vendor-hardware`。验证器只准备下载和调试快照，在本地 GDB 加载符号并检查源码断点。STM32 检查 ST-Link、HLA、CMSIS-DAP 和仅供下载的 J-Link 参数，以及损坏栈指针或复位向量的拒绝行为。AT32 和 GD32 用禁用初始化的 OpenOCD 检查脚本。PY32 使用模拟 UID 和静态驱动检查，不启动普冉驱动。

这轮验证包含 GD32F303ZE 和 GD32F303ZET6 两份合成配置，使用 GD32EB SDK 和按原厂向量顺序制作的 ARMASM 测试文件。PY32F003、F030、F031 为合成配置配合原厂 SDK 和 DFP 启动文件。上述样本不是图形软件登录后直接导出的原生 MDK 工程。另有一份 F407 HAL 老例程需要在测试副本补齐同版本的 `cmsis_gcc.h`。验证不涉及烧写、板上启动或在线单步。

`--open-project` 包含 GBK 编码、固件偏移、分散加载、自定义复位和依赖越界检查。也可递归核对样例目录，统计的是配置声明。1 个 WK0007 与 824 个含同级 CDT 目标的 GD32 示例中，824 个声明一致，1 个冲突被拦截。冲突位于 `GD32F30x/SPI/I2S_master_transmit_slave_receive_dma`，其 `.gdc` 与 `.cproject` 分别声明 GD32F307VCT6、GD32F307ZGT6。

`--vendor-build` 在独立中文路径副本中验证导入、重开、健康检查、编译数据库、实际编译、产物和输入完整性。修改配置会使旧凭据失效，故意引入编译错误时撤下下载凭据。修复后以 `-Os -g2` 重建通过。`--vendor-hardware` 检查镜像一致性、驱动及命令顺序，AT32、GD32 使用 `noinit` 和模拟寄存器读数。带工程时还用本地 GDB 核对源码路径与断点。

PY32 的默认验证只检查静态参数、模拟绑定与本地符号。原厂 Cygwin 驱动不能在当前 Windows AppContainer 中初始化。经单独授权后，本轮显式使用 `--vendor-py32-noinit <runtime> <用户数据目录> <已编译工程目录> [内层 openocd.zip]` 在低完整性受限令牌沙箱内复验。验证器校验文件哈希，剔除实际操作命令，禁用初始化及全部服务端口。模拟读数覆盖同容量换板、绑定冲突、工厂镜像不符、异常容量和 Flash 区错误。此验证不代表成功连接实物。

| 输入 | BIN | 复验结果 |
| --- | ---: | --- |
| [AT32 WK0007 V2.0.0](https://www.arterychip.com/download/AT32%20Workbench/User%20Guide/WK0007_AT32_SysTick_Interrupt_Configuration_V2.0.0.zip) 原 MDK5 工程 | 5,352 B | AT32F423VCT7，驱动配置与错配拒绝通过，本地断点 `project/src/main.c:75` |
| 同例程与厂商模板重建的 AT32 CMake 工程 | 5,352 B | 导入与编译通过，未验证 GUI 直接导出 |
| WK0007 与官方模板重建的 AT32 Makefile 工程 | 3,864 B | 原厂 `-Og`，另用最小源码和官方模板验证 F011 CMake、F421 MDK5、F423 Makefile |
| AT32 Work Bench 模板与最小源码 | 708 / 708 / 820 B | F413RCT7、F415RCT7、A423VCT7 实编和本地断点通过，另测共享 PID、系列号与浮点能力错配 |
| GD32EB GUI 生成的 ADC 工程 | 11,668 B | GD32F307VCT6，驱动配置与错配拒绝通过，本地断点 `src/main.c:83` |
| GD32F30x ADC0_ADC1_routine_parallel 补齐官方库与启动文件的副本 | 17,176 B | 自动构建与官方命令行构建的 BIN 逐字节相同，ELF 哈希不同 |
| GD32C231C8T6、E535VET7、F503VGT6、G553QET7 隔离工程 | 18,696 / 19,884 / 18,512 / 22,584 B | 4 组专用驱动和本地 GDB 源码断点通过 |
| GD32F307VGT6、F303ZGT6 工程副本 | 11,668 / 9,544 B | CL 与 XD 同容量，模拟未绑定、料号冲突、UID 换板及旧授权拒绝通过 |
| GD32F527IST7 官方 ADC 工程副本及改为 IMT7 的测试变体 | 均为 18,164 B | 实编核对主 RAM 512/1024 KiB 和独立 TCM，原链接脚本未修改 |
| GD32G533RCT7 ADC 测试变体 | 22,584 B | 44 + 20 KiB 和连续 64 KiB 两种布局实编通过，另测 TCM 重复计数修正 |
| PY32F003F18P6 合成工程与官方 SDK | 1,156 B | 重新编译 `-Os -g2` 后 1,044 B，驱动导入、模拟身份与本地断点 `Src/main.c:4` 通过 |
| PY32F030K28U6TR 合成工程与官方 SDK | 1,228 B | 参数与组件静态检查通过，本地断点 `Src/main.c:4`，另以 `--vendor-py32-noinit` 验证驱动与模拟错配 |
| PY32F031F18P6 合成工程与官方 SDK | 1,280 B | 重新编译 `-Os -g2` 后 868 B，11 个料号的配置检查、模拟绑定、驱动 `noinit` 和本地断点 `Src/main.c:4` 通过 |

ADC 对照 BIN 的 SHA-256 为 `546173BA90023272B07281B365CEFC0E5E6D4F3F46FA99FD029806F4EFB3A286`，保留原链接脚本的 RWX LOAD 段警告。

补充的 GD32E535、F303、F503、F527 工程副本在配齐库后实编通过。另两个手工组装样例中，GD32C231C8T6 例程引用的旧时钟 API 与固件库不匹配，GD32G553QET7 混入未展开的模板。分别按匹配的官方时钟模板和库头文件修复隔离副本后，生成 18,696 B 与 22,584 B 的 BIN。两者保留 RWX LOAD 警告。遇到同类错误请用匹配的 SDK 重新生成，导入器不会改写源码。

下列 SHA-256 为本次使用的原始归档在本机计算的摘要，便于区分复验输入。

| 归档 | SHA-256 |
| --- | --- |
| [AT32 Work Bench](https://arterychip.com/en/support/tools.jsp) 1.2.08 Win x86_64 ZIP | `04A4E60F57838B4AAA17D84A4AAE31AE2E65A4FD1BDA14940B54C462EFD9862D` |
| WK0007 V2.0.0 ZIP | `6181BC267AB3B4BFC07392CD5EADA3C7FCC97B8B689080CC38F44BA7C47B5468` |
| PY32Studio 1.0.9 ZIP | `EFD33D0F1EEE96246BF4A30847D9EBCC0930B3D904B7BEB32200AF4169E3288C` |
| GD32EB 1.5.13 Rel 7z | `667884B1560F1B5B7EA055DB9D100D891881D574936034F0D6D8055C81B32CD8` |
