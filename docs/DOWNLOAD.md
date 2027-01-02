# 下载与烧录

CH32V203 新增独立包和 WCH-Link / SDI 下载配置，按具体型号核对 Flash/RAM，不套用 V307 内存划分。C8T6 + WCH-LinkE 已完成最小固件下载、校验和物理 Flash 回读，其他型号仍为软件验证，见 V203 实板记录（本地记录）。IDE 遇到读保护仍拒绝自动解锁。

工程共用顶部「烧录器」下拉栏。已适配的 STM32 提供 ST-Link、DAP-Link (CMSIS-DAP)、J-Link。器件包工程优先采用包声明的烧录器、传输协议和默认速度，CubeMX 导入工程采用 IDE 中匹配具体型号的下载目录。HAL、标准库及带 FreeRTOS 的模板使用相同入口。

## CMSIS-DAP 下载能力

**新建工程**时查看型号下方的下载提示。编译器能生成固件，板上写入还需要正确的接口、Flash 驱动和目标检查。选择不同模板后以当前模板的提示为准。已有工程可以直接重新打开。工具栏出现“暂无下载配置”时，将鼠标停在下载按钮上查看准确料号和包版本。可用厂商烧录工具加载当前工程的固件。不要通过选择相似料号、扩大容量或关闭身份检查来尝试写入。

器件包已有配置时沿用原探针列表和目标脚本。未声明 OpenOCD 的部分原生 Arm 工程由 IDE 的[精确目录](../src/StudioX.Engine/Resources/dap-targets.json)补充 CMSIS-DAP / SWD。目录要求包 ID、器件 ID、架构、内核、Flash 与 SRAM 地址及大小、开发组件和编译器匹配。该路径仅开放下载，在线调试仍按独立的调试目录判断。CubeMX、Zephyr、WCH-Link、串口和专用编程器沿用各自的入口。补充配置不修改已安装包、工程源码或组件锁。

| 目录范围 | 条目 | 写入前的硬件检查 |
| --- | ---: | --- |
| 新唐 NuMicro M0 / M4 | 296 | 根据 [numicro 驱动](https://github.com/openocd-org/openocd/blob/e5888bda3/src/flash/nor/numicro.c) 的准确 PDID 与 APROM 容量匹配。仅注册主程序区。共享 Data Flash 型号额外检查随包头文件定义的 FMC 数据区基址。边界不明或与标称程序区重叠时停止。 |
| 兆易创新 GD32E23x、GD32F1x0、GD32F3x0 | 92 | 按 [stm32f1x 驱动的 GD32 分支](https://github.com/openocd-org/openocd/blob/e5888bda3/src/flash/nor/stm32f1x.c) 同时核对 DEV_ID、REV_ID、内核与出厂 Flash 容量。相同 DEV_ID 无法单独确认系列。 |
| Microchip SAMD21 / SAMD51 | 40 | 对照 [at91samd](https://github.com/openocd-org/openocd/blob/e5888bda3/src/flash/nor/at91samd.c) 与 [atsame5](https://github.com/openocd-org/openocd/blob/e5888bda3/src/flash/nor/atsame5.c) 的 DSU.DID 器件表，核对 NVM 页数和页大小。 |
| Nordic nRF52 | 8 | 按 [nrf5 驱动](https://github.com/openocd-org/openocd/blob/e5888bda3/src/flash/nor/nrf5.c) 核对 FICR 中的 PART、RAM 和 Flash。遇到保护不执行 recover。 |

上述条目还需核对 CPUID 和 OpenOCD 探测到的主 Flash 基址及字节数。身份读失败、容量或地址不符会在擦写前停止。硅片标识未必能区分封装、引脚和同组同容量的衍生型号，下载前仍需按丝印确认准确料号。保留底部 OpenOCD 原始日志。当前证据为离线配置与模拟读数检查，未覆盖所有板卡、保护状态和硬件版本。

### 离线复验

使用 `arm.gnu/1.0.0` 内的 xPack OpenOCD 和配套器件包。在新的结果目录运行 `StudioX.DownloadValidation`。第一项逐项检查补充目录和错误路径，用 `noinit` 解析脚本并模拟目标，不连接设备。第二项按指定料号真实编译并准备下载快照，到此结束。

```text
--dap <runtime> <packs> <new-output>
--dap-build <runtime> <packs> <new-output> GD32E230C8 M451LG6AE ATSAMD21G18A nRF52840_xxAA
```

[生成工具](../tools/New-DapTargetCatalog.ps1) 只读取明确指定的器件包仓库及匹配 OpenOCD 提交 `e5888bda3` 的 `src/flash/nor` 目录，校验驱动源文件 SHA-256。更新前核对厂商 SDK 寄存器、驱动的容量与分区约束，检查生成差异并复验。目录中的数量只覆盖表内准确料号。

## 使用与诊断

选择保存在当前工程 `.studiox/download.json`。旁边齿轮和「构建 → 下载设置」可以设置速度（通常为 100–15000 kHz）及可选烧录器序列号；WCH SDI 限定为 400、4000、6000 kHz，仅支持单台连接、序列号留空。更换烧录器会清除旧序列号并恢复新烧录器的默认速度。设置对话框只保存设置，不连接硬件。关闭工程清空下拉栏，忙碌期间禁用选择和再次下载。

点击「下载」依次保存已打开的源文件、编译、检查构建结果、连接目标、核对目标身份、按映像范围擦写、校验、复位运行。底部显示原始 OpenOCD 输出以及中文成功/失败和退出码。停止操作会终止工具进程树；中途停止不能视为烧录成功，应重新下载。日志保存在 `.build/download-<会话>/openocd.log`，取消也保留已收到的输出。

失败摘要会区分 USB 通信、找不到 CMSIS-DAP、DAP 与目标通信失败、OpenOCD 异常退出和目标检查失败，原始工具文本仍完整保留。`cannot read IDR` 表示 DAP 未读到目标调试端口，不能仅由退出码 1 推断是固件编译问题；应检查目标供电、SWD 接线和下载速度。

AG32 内置双映像下载记录连接与写入阶段。仅在已指定探针序列号、OpenOCD 明确以退出码 1 停在 `init`、日志完整且错误属于 DAP 连接或设备枚举失败时，按相同参数重连一次。两次输出保存在同一日志；未绑定序列号、已完成连接、开始擦写、超时、取消、日志截断或工具崩溃均不自动重试。此机制不替代实板稳定性验证。

AG32VF303KCU6、AG32VF303CCT6、AG32VF303VCT6、AG32VH303RCT6、AG32VF407RGT6、AG32VF407VGT6 和 AG32VH407VGT6 支持 CMSIS-DAP 或 J-Link SWD 下载。请按芯片丝印选准确料号，AG32 的 DEVICE_ID 不能区分同容量器件的封装。写入前读取芯片系列 ID、物理 Flash 容量、读保护和未压缩逻辑布局。256 KiB 器件的逻辑起始地址为 `0x80027000`，1 MiB 器件为 `0x800E7000`。旧器件包和已创建工程保留原配置，由新版引擎识别原厂目标配置及旧包原始占位脚本。实板下载记录为 AG32VF303CCT6 / CMSIS-DAP，其余型号的下载支持目前为离线验证。

AI/MCP 的 OpenOCD 入口使用 `firmware_download_plan` 只读预检已成功编译的唯一固件，再使用 `firmware_download` 指定预检返回的芯片型号、完整 SHA-256、探针与速度。宿主会对本次真实烧录单独请求授权，审批后仍重新核对固件与芯片；不自动编译、不接受任意文件路径。内置 Agent 和外部 stdio 客户端使用同一套工具。

STC 串口 ISP 在 MCP 中使用独立的 `stc_isp_plan` 与 `stc_isp_download`；预检不创建快照或打开 COM 口。下载工具要求复述 HEX 哈希、准确型号、COM 口、波特率与时钟选项，并明确承认原程序会按芯片协议被擦除（可能整片擦除）、没有原程序备份和 Flash 读回校验。授权后才创建单份固件快照并再次核对，详情见 [STC ISP](STC-ISP.md)。

## 构建产物

- 每次成功构建产生 `.build/studiox-build-receipt.json`，记录工程配置、开发环境组件指纹、真实固件路径与 SHA-256。开始构建/配置时作废旧凭据，失败和取消不能继续使用旧固件。
- 器件包工程沿用其 `.build/firmware.bin` 和清单 Flash 地址。CubeMX 使用 CMake File API 实际报告的 ELF 目标，不要求命名为 firmware，也不采用可能经过用户签名/填充的 BIN 文件。
- ELF 必须是与目标匹配的 ARM / RISC-V 32 位小端可执行映像，所有非空 PT_LOAD 段的物理装载地址都要落在已知芯片的应用 Flash 内；不允许段重叠。RAM `.data` 使用 Flash 装载地址，BSS 不下载。保留原链接脚本地址，传给 OpenOCD 的额外偏移为 0。
- 下载前核对工具锁、构建凭据和产物哈希，再创建独立映像快照。目标脚本在任何擦写之前校验硅片组和标称 Flash 容量；不自动解锁、不写选项字节、不执行整片擦除。
- 存在多个可执行目标时明确报错，不擅自选择其中一个。目前要求工程保留一个可下载的应用目标；外部 Flash、RAM 下载及签名镜像工作流尚未适配。

OpenOCD 擦写/校验语义参考：[Flash Commands](https://openocd.org/doc/html/Flash-Commands.html)、[Image loading commands](https://openocd.org/doc/html/General-Commands.html#Image-loading-commands)。

## 支持范围与维护

CubeMX 下载目录包含已有 F1/F4 包中的 244 个基础型号。容量、HAL 模板的 CMSIS 宏和目标保护脚本来自固定版本的 StudioX 器件包。`tools/New-Stm32DownloadCatalog.ps1` 生成 Engine 嵌入资源 `Resources/stm32-download.json`，其中记录来源包 SHA-256。包的 SDK/Keil PDSC 来源见 `examples/packs/st.stm32-series/*-provenance.json`。

其余系列用 [CubeMX 扩展目录](CUBEMX_IMPORT.md#器件识别与硬件入口)。离线维护时用 Python 3.10+ 运行下列命令，传入 CubeMX MCU 数据库、Keil DFP 描述文件目录、STM32CubeProgrammer 的 Data_Base 和随附 OpenOCD 的 scripts/target。生成结果记录输入摘要。IDE 运行时只读取内嵌资源，无需安装上述生成工具。

```text
python tools/New-CubeMxDeviceCatalog.py --mcu <db/mcu> --pdsc <pdsc-dir> --programmer <Data_Base> --targets <scripts/target> --output src/StudioX.Engine/Resources/stm32-cubemx.json
```

导入、构建、下载和调试共用 `.ioc` 的 `Mcu.CPN`、`Mcu.UserName`、`ProjectManager.DeviceId` 和 `Mcu.Name`。例如 STM32F407ZGT6 和 STM32F407ZGTx 都能确定到 STM32F407ZG。仅有 `Z(E-G)Tx` 这类容量组时禁用硬件入口。字段冲突或与已记录的目标不一致时，先回到 CubeMX 核对、生成，再用「文件 → 打开工程…」重新选择该目录并确认更新。若 CMake 报告的应用目标有冲突的 CMSIS 器件宏或 `-mcpu`，配置阶段就停止。即使宏一致也不据此推断精确容量。

扩展系列在写入前检查 CPUID、DEV_ID 和容量，读取失败即停止。不同封装可能共享这些值，仍需核对板上料号。L5、U3、U5 还要求 TZEN 关闭和 RDP 0 级。调试复用这些条件，连接后校验 ELF。CubeMX 的 OpenOCD 在私有目录启动，避免工程内同名脚本遮蔽随附目标脚本。

- 对有空洞的 1 MiB H7，分别接受从 `0x08000000` 和 `0x08100000` 开始的两个 512 KiB 区间。按每个 ELF 装载段的物理地址检查，跨空洞拒绝。参见 [OpenOCD H7 驱动](https://github.com/openocd-org/openocd/blob/e5888bda3/src/flash/nor/stm32h7x.c)。
- G4 的 `0x469` 小容量版本在双银行模式下第二段从 `0x08040000` 开始。全部装载段必须能在同一个布局内成立。只用首半段时允许两种模式，涉及后半段则检查实板 DBANK。不会修改选项字节。参见 [OpenOCD G4/L4 驱动](https://github.com/openocd-org/openocd/blob/e5888bda3/src/flash/nor/stm32l4x.c#L2120-L2138)。
- U0 的旧版编程器 XML 与容量寄存器定义不一致，采用随附驱动和 ST CMSIS 相符的地址。见 [U031](https://github.com/STMicroelectronics/cmsis-device-u0/blob/5fca202fc2c5c5273238cfd27943dd95759a44a6/Include/stm32u031xx.h)、[U073](https://github.com/STMicroelectronics/cmsis-device-u0/blob/5fca202fc2c5c5273238cfd27943dd95759a44a6/Include/stm32u073xx.h) 和 [U083](https://github.com/STMicroelectronics/cmsis-device-u0/blob/5fca202fc2c5c5273238cfd27943dd95759a44a6/Include/stm32u083xx.h)。
- L5 和 U3 的普通下载完成身份、保护和容量检查后，在擦写前选择电压档位 Range 1 并限时等待就绪。未就绪则停止擦写，尝试复位并保留诊断。普通调试附加不执行电压准备。参见 [ST RM0438 第 181 页](https://www.st.com/resource/en/reference_manual/rm0438-.pdf#page=181) 和 [ST RM0487 第 205 页](https://www.st.com/resource/en/reference_manual/rm0487-stm32u3-series-armbased-32bit-mcus-stmicroelectronics.pdf#page=205)。

### STM32 SWD

调试与下载使用同一份 ELF 凭据。调试在启动 OpenOCD 前由本地 GDB 加载符号并确认有源码信息。ST-Link 和 CMSIS-DAP 可用于 STM32 源码调试，J-Link 仅开放下载。

ST-Link 和 CMSIS-DAP 使用工程设定与随包目标脚本初始速度中的较小值，工程保存的数值不变。下表是传给 OpenOCD 的上限，探针可能选用更低的档位。

| 系列 | SWD 上限（kHz） |
| --- | ---: |
| L0、L1 | 300 |
| L4、L5、U3、U5 | 500 |
| F0、F1、F2、F3 | 1000 |
| H7 | 1800 |
| C0、F4、F7、G0、G4、U0 | 2000 |

旧版 ST-Link 固件明确要求 HLA 时，可在下载设置中按工程启用。调试连接单独选择。换用其他探针会清除旧序列号、兼容模式并采用新探针的默认值。MCP 的 `firmware_download_plan` 分别返回设定值 `requestedSpeedKhz` 和连接上限 `speedKhz`。执行时复述后者和 `useStLinkHla`，授权提示会显示驱动及速度。低速大映像按有效字节数和速度延长等待，普通下载为 5 至 30 分钟，调试校验为 2 至 30 分钟，支持取消。

### 其他器件包

### 其他器件包

框架向所有工程类型开放，但并非任意芯片都支持三种烧录器。没有 `openOcd` 定义的器件包保持下载不可用，包括旧 `studiox.preview.ag32vf303 0.1.0` 包。已核实的 AG32VF303CCT6 提供 DAP-Link (CMSIS-DAP) 与 J-Link（V9 及以上）两种 SWD 入口，继续使用 AGM 专用 OpenOCD、156 KiB 应用区和 100 KiB 未压缩逻辑布局。旧工程保存的 `agm-blaster` 选择在读取时兼容为 `cmsis-dap`，不改写工程内的器件包。其余六款 AG32 的下载范围和当前验证记录见上文。

AG32 的 J-Link 通路使用 AGM OpenOCD 的 `interface/jlink.cfg`；Windows 须让 libusb 能访问 J-Link 对应接口。V9 标注表示支持的选择范围，软件不会从 USB 名称猜测实物版本。探针配置与命令解析已离线检查，新增 J-Link 通路仍需实板验收。

CH32V307 的 `wch.ch32v307/0.1.1` 包提供 WCH-Link / WCH-LinkE（RISC-V / SDI）入口，使用独立的沁恒开发环境组件。接口脚本随器件包提供，显式打开厂商 `page_erase` 模式，避免其默认全代码区擦除。写入前核对具体型号、读保护状态和 256 KiB Flash / 64 KiB RAM 划分；不自动改变选项字节。下载后执行 `reset halt; resume`：当前沁恒 OpenOCD 的 `reset run` 在实测中会停留在复位入口。下载配置不代表已支持交互式调试；旧 0.1.0 工程不会自动更换器件配置。实机范围与证据见 CH32V307 验证记录（本地记录）。

上述 STM32 下载目录的初始验证为离线检查；后续 ST-Link / DAP 实机记录见对应调试验收文档。设备在 Windows 上需要其对应 USB 驱动，J-Link 型号/固件也须支持目标使用的 SWD/JTAG 协议。

## 可重复验证

`dotnet run --project tools/StudioX.DownloadValidation -- <runtime> <new-output> <isolated-CubeMX-F103> <isolated-CubeMX-F407> <artifacts/packs>`

该工具复制隔离副本，真实编译 F103/F407 CubeMX 及原生 SPL、HAL+FreeRTOS 工程，通过三种接口解析 OpenOCD 配置；用模拟读数检查型号/容量拒绝分支，不执行 `init`。另检查选项保存、产物替换、坏 ELF、地址越界、CPU 错误、地址偏移、多目标拒绝、不明确型号、失败/取消后拒绝旧固件，以及 AG32 官方烧录器和应用区限制。

`MCU StudioX.exe --preview-download <new-output> <validation-output>`

桌面检查选择持久化、工程切换、速度/序列号恢复、关闭/忙碌状态，以及深浅主题和最小宽度工具栏。不会点击下载按钮或访问硬件。

WCH 离线检查：`dotnet run --project tools/StudioX.WchValidation -c Release -- --download <runtime> <wch.ch32v307-0.1.1.mcupack> <new-output>`。实际编译三个封装模板，并以模拟寄存器执行包内 Tcl 型号、内存划分、读保护拒绝分支；此命令不执行 `init`、不访问硬件。
