# AG32 基础引脚映射与自定义逻辑

AG32 的 C 代码操作内部 MCU GPIO、外设功能；`.ve` 决定这些信号与实际封装引脚之间的连接。只用 GPIO 也需要正确的映射镜像。StudioX 新建工程时默认生成 `logic/pins.ve`，并在工程清单的 `pinMapping` 字段记录基础映射工具与目标。可选的 `logic` 字段只代表自定义 Verilog。

当前按厂商 2026-06-01 手册支持七款精确型号：VF303 的 KCU6、CCT6、VCT6，VF407 的 RGT6、VGT6，以及 VH303RCT6、VH407VGT6。分别使用 QFN32、LQFP48/64/100 和 VH 专用逻辑目标，不能互换引脚表。四个分系列包、完整料号、容量、来源与历史型号边界见 [AG32 系列包说明](../examples/packs/agm.ag32-series/README.md)。

## 图形化引脚与时钟配置

点击左侧功能栏的 **AG32 引脚分配** 打开配置页。入口仅在已核实的 AG32 工程中显示；未打开工程或打开其它厂商工程时隐藏。基础映射页包含引脚分配、中断 / PLIC、时钟 / 时序和约束文件页签。ADC / DAC / 比较器位于引脚分配的“模拟外设”分组，可与封装图同时查看。模拟硬核的启用、固定引脚、完整驱动和示例见 [AG32 外设说明](AG32_PERIPHERALS.md)。

1. 左键点击封装脚，在旁边弹出的菜单中选择内部 GPIO 或外设功能；菜单支持搜索，选择“清除分配（Reset_State）”可释放该脚。打开或关闭菜单本身不修改分配，选择新功能只替换当前物理脚的功能。封装图按顶视图、逆时针编号呈现，并标记一号脚。引脚格内显示物理编号，格外显示功能名。灰色为可分配 IO，橙色为电源，蓝色为地，浅黄色为参考或其他保留脚。已分配与冲突分别使用工作台的运行色和错误色。固定电气引脚按手册原名显示，悬停或点击可看电气用途。VF 和 VH 的电源、地和参考脚按各自逻辑目标查表，详见 2026-06-01 参考手册第 23–29 页及 [AG32VH 系列应用指南第 6 页](https://www.ag32mcu.com/wp-content/uploads/2025/06/MANUAL_AG32VH_HyperRAM.pdf)。悬停可查看完整说明。可以拖动参数区右侧的分隔条调整宽度，用图下方的加减按钮缩放，也可按住 Ctrl 滚动滚轮围绕指针缩放。任何缩放比例下，按住鼠标左键拖动芯片、引脚、脚名或图内空白即可平移。单击引脚仍打开功能菜单。点击 **适应窗口** 可将整个封装重新居中。点击 **收起底栏** 可腾出终端占用的高度，**展开底栏** 恢复原标签和高度。固定脚与 VH 的保留资源以锁定的厂商转换器为准，不能分配。
2. 图形修改先保留为草稿；后台刷新不会丢弃草稿。同一功能分配给不同物理脚时，两条分配都保留，并提示涉及的功能与引脚，例如 `GPIO4_4` 同时分配给 `PIN_21` 和 `PIN_2`。用户须选择并移除多余的一条，才能保存。重复占脚、功能复用冲突与非法方向同样会拒绝保存，不覆盖已有分配。
3. 填写 HSECLK、SYSCLK、BUSCLK，单位 MHz。留空表示未显式设置，不将猜测值写入文件。系统与总线频率不得超过已核实的 248 MHz；PLL、分频与 VCO 组合交厂商转换器校验。
4. 可给引脚填写唯一英文名称（例如 `LED1`），GPIO 可选择输入或输出方向，设置浮空、上拉、下拉或总线保持。输出可设推挽 / 开漏、启动高低电平和转换速率控制。系统先设置输出锁存值，再使能输出。输入可选择上升沿、下降沿、双边沿、高或低电平中断。系统为每个启用的脚生成事件计数（例如 `StudioX_GPIO4_5_InterruptCount`）。电平中断首次触发后屏蔽该脚，应用在电平解除后调用 `GPIO_EnableInt` 重新使能。已分配列表可按脚号、功能或名称筛选。点击 **保存并生成**，实际运行内置 VE 转换器，同步生成 VEX、`studiox-clocks.sdc`、`studiox-gpio.asf`、`device/studiox/StudioX_System.h` 和 `.c`，成功后更新原 `.ve`。保存全部或顶部编译也会先保存图形草稿。已打开的 VE 和系统文件立即同步，语言服务重新读取生成声明。
5. 在 **约束文件** 页查看实际生成文件。顶部编译进一步生成最终 ASF 与映射 BIN。图形保存和约束生成本身不调用 Supra，也不访问硬件。

转换结果存放在 `.build/ag32-pin-plan/`，仅保留最近成功的预览。原文件的 UTF-8 BOM、换行、注释及未修改的简单扩展配置保留。复杂共享功能、自定义逻辑或无法无损表达的 VE 显示只读诊断，可继续使用文本编辑；图形配置不重写这些内容。VE 编辑器与图形草稿同时有未保存改动时要求先处理冲突；磁盘文件或工程目标已变化时拒绝旧草稿提交。

内置及外部 Agent 可调用 `ag32_pin_plan_read` 获取真实引脚与功能目录，调用 `ag32_pin_plan_apply` 提交完整分配和时钟。读取免写授权；应用需要 FileWrite 授权，并核对源文件 SHA-256、工程身份及未保存修改。成功响应提供写入路径，供编辑器实时同步。

### 统一系统文件、命名引脚与延迟

新建最小工程的 `main.c` 仅引用 `StudioX_System.h` 并保留应用循环。系统头文件通过原厂 `alta.h` 统一引用全部 SDK 外设头文件，包括 GPIO、UART、SPI、I²C、CAN、DMA、定时器、USB、RTC、Flash 和看门狗等；这是头文件入口，不把厂商驱动源文件复制进主函数。

引脚名随映射保存在 VE 注释中；封装脚必须保留厂商语法中的下划线：

```text
GPIO4_4 PIN_2 #LED1
```

如果同时选择输出，生成 `GPIO4_4 PIN_2:OUTPUT #LED1`。原有说明注释保留在名称后，例如 `#LED1 # 板上指示灯`。名称使用唯一的 C 标识符，保留字、重复名称及 `LED1` / `LED1_Port` 等生成符号冲突会阻止保存。

GPIO 电气选项随 VE 保存，例如上拉开漏：

```text
GPIO4_4 PIN_2:OUTPUT #LED1 #@StudioX:GPIO pull=UP output=OPEN_DRAIN
```

未声明时使用无上下拉、推挽；回到这两个默认值时移除受管电气注释，保留名称和用户说明。`pull` 接受 `NONE / UP / DOWN`，`output` 接受 `PUSH_PULL / OPEN_DRAIN`；未知值或输入加开漏被拒绝，不静默改成默认值。图形界面与 MCP 使用相同规则。

这些属性位于 AG32 的逻辑 IO 单元，不是 MCU GPIO 寄存器。依据[厂商 GPIO 说明](https://www.ag32mcu.com/dev-docs/doc_ag32_driver_use/)及锁定工具中的 `alta_sim.v` IO 参数，生成 ASF 的 `CFG_KEEP`（00 无上下拉、10 上拉、01 下拉）和 `CFG_OPEN_DRAIN` 扩展约束。当前锁定工具在网表读入后未应用通用 `AUTO_OPEN_DRAIN_PINS` 设置，因此直接设置其 IO 原语参数，并检查最终布线网表确实匹配请求，才建立下载凭据。基础映射和自定义 FPGA 联合构建都会带入此 ASF。`src/GPIO.c` 负责 GPIO 时钟、软件模式、方向和所选的初始电平，并注明对应电气配置；不生成不存在的 GPIO 上下拉 API。**电气设置须编译并下载映射镜像后生效**，保存配置本身不改变板上引脚。

```c
#include "StudioX_System.h"
#include "GPIO.h"

int main(void)
{
    SX_GPIO_Init();
    while (1)
    {
        GPIO_SetHigh(LED1_Port, LED1_Bit);
        Delay_ms(500);

        GPIO_SetLow(LED1_Port, LED1_Bit);
        Delay_ms(500);
    }
}
```

完整示例见 [main-named-led.c](../examples/packs/agm.ag32-series/main-named-led.c)，需在界面中把 LED1 明确配置为 **输出（初始低）**。`LED1_Port` 为内部 `GPIO4`，`LED1_Bit` 为位掩码 `GPIO_BIT4`，`LED1_Pin` 为封装脚号 `2`；也可使用 `LED1.Port`、`LED1.Bit`、`LED1.Pin`。物理脚号不参与 GPIO 位掩码计算。只分配功能而未选择方向时，不自动驱动引脚；输出方向的时钟使能、软件 GPIO 模式与启动电平由 `src/GPIO.c` 实现。

`StudioX_SystemInit()` 通过已锁定 SDK 支持的启动构造器，在 `main()` 前执行。未显式配置 SYSCLK 时保留模板的内部 HSI 行为；要配置外部晶振和 PLL，须同时填写真实 HSECLK 和 SYSCLK，BUSCLK 由实际转换结果计算分频。当前自动初始化支持 HSE→PLL 与整数总线分频。先设置 Flash 时钟分频，再提高系统频率；HSE 或 PLL 等待超过 100 ms 时回退 HSI，并通过 `StudioX_SystemStatus` 报告原因。模板不会把转换器的默认外部晶振值当作已确认的板级接线。

`Delay_us(uint32_t)`、`Delay_ms(uint32_t)` 和 `Delay_1ms()` 使用 RISC-V 硬件 `mcycle`，根据当前时钟源的频率换算，不占用 `mtime` 中断或外设定时器。采用 RV32 高/低/高一致性读取、64 位乘法、向上取整及无符号差值，支持计数回绕和长毫秒参数。它们是阻塞延迟；中断会延长实际等待，晶振精度和调用开销仍影响短延迟，不能据编译或模拟结果宣称实板微秒精度。不要在等待中切换时钟或在 ISR 中长时间阻塞。

保存或编译时，图形配置生成的外设实现放在 `src/`，公共头文件放在 `include/`，例如 `src/UART.c` 和 `include/UART.h`。已有工程按生成记录迁移旧头文件，器件 CMake 登记源文件和公共包含目录。生成器在入口文件包含对应头文件，并在 `main()` 中加入 `SX_GPIO_Init();` 和 `SX_UART_Init();`。再次生成保留用户业务代码。已有代码若自行改变时钟，会覆盖启动配置，延迟按当前时钟源计算。文本编辑 `.ve` 后，IDE 编译 MCU 前重新运行转换器并更新系统文件。系统 `.h/.c` 在 IDE 中只读；外部修改或同名文件占用会明确拒绝覆盖。取消或写入失败回滚本次文件修改，名称清除或重命名同步移除旧别名。

2026-09-28 系统层验证：`artifacts/validation/ag32-system-complete/result.txt` 的 61 项检查通过，覆盖七款精确型号的实际 RISC-V GCC 编译链接、实际 clangd 成员与延迟补全、名称冲突、文本改名、用户主函数与外部系统文件修改保护；宿主寄存器模型另覆盖 RV32 / 64 位回绕、非整数 MHz、零延迟、大毫秒参数和启动超时。`artifacts/validation/ag32-system-pin-plan-final/result.json` 的 73 项引脚规划回归通过；`artifacts/validation/ag32-system-ui-final/result.json` 的 58 项 WPF 检查通过，命名界面截图为同目录 `named-pin-system.png`。基础构建日志 `artifacts/validation/ag32-system-build-release-check.txt`；未连接或烧录硬件，未测量实板延迟精度。

### 基础映射的时序约束与报告

基础映射从厂商 `pins.hx` 读取频率，并从 `pins.vx` 核对实际连接，再生成精确端点的 `set_max_delay`。GPIO 输入、输出数据和输出使能采用一个 BUS 周期的片内传播预算；SYS 分配及固定 PLL 反馈连接采用一个最快已声明系统源时钟周期，PLL→BUS 分配采用 BUS 周期。例如 200/100 MHz 对应 5/10 ns，160/80 MHz 对应 6.25/12.5 ns。BUS 未启用时按系统频率计算。

这是 StudioX 的默认片内布线预算，不是厂商给出的外部接口时序规格。不会自动生成全局 `set_false_path`，也不猜测 SPI、SDRAM 或外部采样器件的建立/保持时间；尚未建模的连接仍会报告未覆盖。自定义 Verilog/IP 模式继续使用工程提供的 SDC，不套用基础 GPIO 的预算。可参考[厂商 Supra 手册](https://www.ag32mcu.com/wp-content/uploads/2025/06/MANUAL_Supra_6.2.pdf)关于完整时序约束和 IO 时序的说明。

Supra 完成后，IDE 检查实际建立/保持余量；出现负余量时拒绝成功凭据并移除候选映射 BIN，保留原始报告。成功报告导出到 `.build/ag32-mapping/studiox-timing.json`、`coverage.rpt`、`setup_summary.rpt`、`hold_summary.rpt`；覆盖率、未覆盖端点、最小余量和报告散列均可核对，报告内容与下载凭据绑定。无可分析保持路径会明确显示，不等同于保持时序通过。已有工程下次编译自动更新，无需编辑受管 SDC。

2026-09-28 的 LED1 输出示例重新执行厂商 VE 转换与 Supra，覆盖 10/10 条连接，0 警告，最小建立余量 2.030 ns；见 `artifacts/validation/ag32-timing-existing-preview.json.build.log` 及示例工程时序报告。独立回归覆盖 GPIO 双向路径、PIN2/PIN21、200/100 和 160/80 MHz、报告与预算篡改，以及真实 Supra 负余量拒绝。结果位于 `artifacts/validation/ag32-timing-mapping-complete`，不代表实板测量或外部接口验收。

## 在工程之间复用配置

在 **AG32 引脚分配 → 导出配置** 保存专用的 `.ag32cfg` 文件，默认名称为 `工程名_器件型号.ag32cfg`。文件默认保存到当前工程目录，工程树用 AG 图标显示。导出保存当前图形参数，可以携带尚未应用的图形草稿。

在另一个 AG32 工程中选择 **导入配置 → 从 AG32 配置文件**，也可选择 **从已有 AG32 工程** 读取对方已经保存的配置。预览列出引脚、时钟、外设新增、替换和清除的项目。确认后用目标工程的器件包和代码生成器更新 `pins.ve`、对应的外设初始化文件和 `main` 的生成区域。

首版要求相同器件、封装和逻辑目标。默认保留目标原有的 Verilog 绑定。勾选同时导入 Verilog 后，所有源绑定都必须匹配目标顶层端口的名称、方向和位范围。配置文件包含引脚、电气属性、时钟、外设和关联的中断及 DMA 参数。导入时目标工程仍使用自身的业务源码、Verilog 实现和工程工具锁定。

在 **新建工程 → 从 .ag32cfg 导入** 也可选择配置文件。IDE 自动选择匹配的器件型号，工程模板仍由用户选择。创建时在暂存目录内验证引脚、运行转换器并生成外设初始化代码，成功后打开新工程。工程根目录保留一份按新工程名和器件型号命名的 `.ag32cfg`，记录本次实际应用的配置。新工程采用所选模板的 Verilog 配置；现有工程可通过引脚分配页单独导入接口匹配的 Verilog 绑定。

## 基础 MCU 引脚映射

基础映射使用内置的 AGM VE 转换器和 Supra，从厂商默认 MCU 逻辑网表生成独立 BIN，**不需要外部 Quartus，也不需要编写 Verilog**。MCU GCC、基础映射工具各自锁定：`agm.agrv` 用于 C 固件，`agm.pin-mapping/1.0.0`、编译器标识 `agm.ve` 用于 `.ve`。内置工具保留厂商版本来源、许可证与 SHA-256，不以用户脚本替代默认网表。

普通工程的 `logic/pins.ve` 是可编辑配置文件，初始内容为三行时钟配置，外部输入 8 MHz、系统 200 MHz、总线 100 MHz。可在“时钟 / 时序”修改。用户按原理图填写 MCU 功能与封装引脚，例如：

```text
# C 中仍操作 GPIO4 / GPIO_BIT4；此处根据实际接线选一个封装脚。
GPIO4_4 PIN_21
```

将该行改为 `GPIO4_4 PIN_2` 会改变物理连接，C 代码不用随之改成另一个内部 GPIO。应确认二号脚是该封装可使用的用户 IO、电气连接正确，而且实际观察电路已接到二号脚。固定电源、地、配置等引脚不能当作通用 IO。厂商允许部分输入、输出外设共享一个功能行，但 GPIO 与该行的外设有复用关系，必须同时核对固件中的 AF 设置。

StudioX 基础模式已经接入普通 **编译 / 下载**，无需来回复制配置到 PlatformIO：

1. 新建已支持型号的普通工程后打开 `logic/pins.ve`；已有工程先点击左侧功能栏的 **AG32 引脚分配**，在页面选择 **启用基础映射**，原 `.ve` 会保留。
2. 在同一页面选择 **配置 Supra 许可**，导入本人已有、适用于本机的厂商 `license.txt`。无需安装外部 Quartus；许可有效性由 Supra 实际编译检查。
3. 编写 C 代码，按实际连线填写 `.ve`，保存全部文件。未启用模拟 IP 且没有任何数字映射的骨架不能作为可下载映射；纯 ADC / DAC / CMP 配置允许没有数字 IO。不能在基础模式加入任意自定义 IP 连线或 `ASSIGN` 逻辑。
4. 按 **F7 / 顶部编译**，IDE 先检查本机 Supra 许可文件和 VE 引脚配置；缺许可、空映射或越界引脚等基础配置问题会在生成系统代码、配置 CMake 和编译 MCU 固件前报错。检查通过后编译 MCU 固件，再用内置转换器和 Supra 生成 `.build/ag32-mapping/pins.bin`。两步都成功才建立完整 MCU 构建凭据。许可预检只确认文件存在、可读取且大小合法，有效性仍由 Supra 实际编译检查；仅配置 CMake 不要求许可。
5. 点击顶部 **下载**。IDE 保存并编译后，直接写入 MCU 应用和映射镜像，分别回读校验，最后复位运行；当前编辑标签保持不变。目标、烧录器、两段镜像的地址、大小、SHA-256 与布局散列写入构建输出，不再重复弹出确认窗口。停止操作、关闭主窗口或工程上下文失效仍会取消下载；源码或镜像变化会拒绝旧下载计划。
6. 观察实际连接到所选封装脚的 LED 或外设。开始硬件调试时，IDE 另外校验板上映射 BIN 与当前 `.ve` 构建产物一致；不会在调试附加时隐式下载。

映射镜像仍是独立产物；如果绕过这个双镜像流程、只用外部工具下载 MCU BIN，不会更新旧映射。每次 `.ve` 修改都应重新构建，源码、工具和镜像均以内容散列校验，不用文件时间戳证明旧镜像有效。

### 烧录器选择

七款已收录的 AG32 器件可在工具栏选择 **DAP-Link（CMSIS-DAP）** 或 **J-Link（V9 及以上）**，MCU 固件和 VE 映射共用所选探针与序列号，默认速度 1000 kHz。旧工程中的 `agm-blaster` 设置按 CMSIS-DAP 兼容读取，继续使用原器件包锁定。

两种探针都使用内置 AGM 专用 OpenOCD 的 SWD 通路。J-Link 在 Windows 上需要可供 OpenOCD 访问的 USB 驱动。现有实板验收为 AG32VF303CCT6 / CMSIS-DAP。其它六款的下载准备、布局检查和探针配置已离线验证。硬件调试仍由 AG32VF303CCT6 的调试配置提供。[AGM 下载与调试指南](https://www.ag32mcu.com/dev-docs/doc_ag32_vscode_start/) [SEGGER V9 规格](https://kb.segger.com/J-Link_BASE_V9)

AG32VF303CCT6 新系列包使用 `debug/ag32vf303cct6.cfg`，旧包使用 `debug/ag32vf303.cfg`。下载和调试按包声明的路径读取，只接受这两个已验证名称；双镜像流程继续逐字核对内置目标检查脚本，缺失或被修改时拒绝执行，不回退到另一个路径。2026-09-28 路径兼容的 54 项回归见 `artifacts/validation/ag32-target-name-compat/result.txt`；原 `ag32_led_blink` 工程的真实构建产物已通过下载预览与调试准备，结果为 `artifacts/validation/ag32-target-name-existing-preview.json`，未访问硬件。

其它六款旧包中的下载占位文件由 IDE 按完整料号和原始文件内容核对，实际执行由引擎生成的目标检查。1 MiB 器件的 MCU 应用区为前 924 KiB，256 KiB 器件为前 156 KiB，末尾 100 KiB 存放未压缩逻辑镜像。写入前核对板上系列 ID、容量、读保护和逻辑起始地址。封装由工程料号和构建配置决定，请对应板上丝印选择。[AG32 MCU 参考手册](https://www.agm-micro.com/upload/userfiles/files/AG32%20MCU%20Reference%20Manual%2820250415%E4%BF%AE%E8%AE%A2%E7%89%88%EF%BC%89%E6%9C%AC.pdf)

### 本机 Supra 许可

Supra 的 `license.txt` 是厂商节点授权数据，**不随 StudioX 工具发行、不放进工程或 GitHub，也不记录许可内容**。导入后存储在当前用户的 `%LOCALAPPDATA%/MCUStudioX/licenses/ag32-pin-mapping/`，构建时只在该私有目录的临时运行环境组合许可与已锁定工具资源，结束后清理临时副本。发行包只带工具、资源与开源许可声明；换一台电脑须配置那台电脑自己的有效厂商许可。

已有 AG32 工程不会自动改写。可显式启用基础映射：应用服务 `ProjectService.EnableAg32PinMappingAsync` 验证当前器件元数据后保存 `pinMapping`。原来存在的 `logic/pins.ve` 保留全部原始字节；不存在时才创建注释骨架。无需重新创建工程、覆盖 SDK 或复制原来的 `platformio.ini`。已有自定义 Verilog 模式不能由此操作隐式切换到基础默认网表。

### 时钟配置

`HSECLK`、`SYSCLK`、`BUSCLK` 等字段交给已锁定的厂商 VE 转换器处理，编辑器原样保存；不存在字段时不由 IDE 填入猜测值。当前已锁定转换器默认 HSE 为 8 MHz、SYSCLK 为 100 MHz，未指定 BUSCLK 时使用 SYSCLK；这是厂商源码默认，不证明开发板采用了 8 MHz 晶振。外部晶振值和频率组合需要按实际板卡与当前 SDK 支持范围填写；BUSCLK 必须能由 SYSCLK 分频得到，PLL 输入与输出必须能满足转换器的 VCO 规则，非法组合保留厂商原始诊断并停止构建。接入 `StudioX_System.h/.c` 的工程从实际转换结果同步频率与总线分频；尚未接入的旧工程仍须自行保持 MCU 时钟代码与映射镜像一致。

## 自定义 Verilog 联合构建

自定义模式已经接入顶部 **编译 / F7**：MCU GCC 编译 → VE 生成顶层 → 内置 AGM 原生 mapper 综合 → Supra 布局布线 → 时序报告与位流。整个流程不需要外部 Quartus；Supra 仍使用本机用户目录中的有效厂商许可。只有两部分都成功才建立完整构建凭据。

1. 创建 AG32 工程并勾选 Verilog 逻辑模式，编辑 `logic/user_logic.v` 与 `logic/pins.ve`。VE 可以定义 MCU 功能到逻辑信号、逻辑信号到封装脚等连接；模板不猜测实际接线。
2. 点击左侧 **AG32 引脚分配**，打开 **联合构建与仿真**。联合构建配置包含设计源文件、包含目录、宏及附加 SDC，均为工程相对路径。配置保存到 `.studiox/ag32-logic-build.json`。testbench 不应加入硬件综合源文件。
3. 配置本机 Supra 许可后按 F7。在固定的 `.build/ag32-logic/latest/` 使用独立源码快照，生成顶层、接口模板、VQM、布局后的 Verilog、未压缩 `pins.bin` 和完整工具日志；下一次构建替换旧输出并清理历史随机目录，同工程构建持有跨进程租约。VE 的接口变化后须按生成模板合并用户模块端口；构建不覆盖原始 Verilog。
4. 时钟 SDC 从实际 VE 转换结果生成，再合并配置中的附加 SDC。`setup.rpt`、`hold.rpt`、`fmax.rpt`、`coverage.rpt` 保存厂商原始静态时序结果，在联合构建配置中选择报告并点击“打开时序报告”查看。构建成功表示位流生成成功，不自动证明所有时序路径已约束或收敛；须同时检查违例及覆盖率。
5. 顶部下载重新联合构建，在构建输出记录两段镜像的地址、大小、SHA-256 和布局散列，随后直接分别写入、分别校验，再复位运行。源码、SDC、工具锁定或产物变化会拒绝旧下载凭据；调试附加同样校验逻辑镜像，不隐式下载。

构建分析器在 MCU 存储占用下显示 **FPGA → 逻辑单元 (LE)** 的已用数量、总量和百分比。数据读取本次成功联合构建的 Supra 日志，优先采用 `Route Design Statistics / Logic Slices`，旧日志可回退到布局或打包阶段的逻辑统计；容量也来自同一报告，不按型号猜测。LUT 和寄存器可能共享单元，不能相加为 LE；位流大小也不代表 LE 占用。只有基础 GPIO/时钟映射的设计可能占用 0 个逻辑单元。缺少有效统计时显示未知；重新编译失败会清除旧统计，重开工程则保留上次成功构建结果。

256 KiB Flash 型号保留前 156 KiB 给 MCU，逻辑地址为 `0x80027000`；1 MiB 型号保留前 924 KiB，逻辑地址为 `0x800E7000`。末尾 100 KiB 保留未压缩逻辑配置；禁止由工程设置改变此布局或选项字节。当前实板下载身份检查只开放已验证的 AG32VF303CCT6，其它型号不能据此宣称实板验收。

## RTL 波形仿真

在 **联合构建与仿真 → 工程配置与 testbench → RTL 仿真** 中指定设计源文件、testbench 文件、顶层模块、包含目录和宏。点击 **保存并运行 RTL 仿真**，内置 Icarus Verilog 编译并执行 testbench。成功后自动打开独立的 **RTL 仿真波形** 标签。配置页保留警告和日志，关闭波形后可点击 **查看 RTL 波形** 返回上次查看的位置。

**仿真时长上限** 可选 ns、µs、ms 或 s，支持小数，最小步长为 1 ns。新配置默认为 1 ms，最长可设为 1 小时。工程已有的时长会继续沿用。**运行超时（秒）** 控制仿真器在电脑上实际运行多久。

testbench 执行 `$finish` 或 `$stop` 会结束本次仿真。波形页显示结束时间和设置上限。点击 **定位结束语句** 可修改相应源码里的延时或结束条件；仿真由 IDE 的时长上限结束时，点击 **调整仿真时长** 可直接修改上限。

测量分频输出等低频信号时，可在 **记录信号** 中每行填写一个相对 testbench 顶层的名称，例如 `led` 或 `dut.divided_clock`。点击 **选择信号** 可以筛选并勾选当前 testbench 中的信号。名字无效时，该字段旁会列出找不到的信号。留空会记录全部信号。记录范围只影响 VCD，仿真器仍执行每个时钟事件。

波形默认显示全程。可从 **时基** 选择每格时间，也可点击波形放置光标，再用 **放大** 或 **缩小** 查看该处细节。按住 Ctrl 滚动滚轮可围绕指针缩放。放大后，在图下方 **时间平移** 一行拖动滑块或点击轨道可定位到整段记录中的其他位置。**上一格** 和 **下一格** 按当前时基微调位置，**显示全程** 恢复总览。

- 特殊模式的新工程包含空白的 `sim/tb_user_logic.v`，默认仿真顶层为 `tb_user_logic`。`user_logic.v` 已列出 AGM 自动接入的 `sys_clock`、`bus_clock`、`resetn` 和 `stop`。RTL 仿真需在 testbench 中驱动使用的时钟和复位输入。
- **生成 testbench 模板**可填充空文件或创建新文件。模板包含一个待替换的失败断言；用户需要实例化 DUT、连接端口、编写时钟/复位/数据激励及检查条件。所有断言完成后调用 `$finish`。
- 测量脉宽时，先选 **A** 并点击信号的第一个边沿，再选 **B** 并点击同一信号的第二个边沿。**参考** 选 A，底部 **Δt** 显示 B 与 A 的时间差。默认开启 **吸附边沿**，靠近跳变时吸附到该信号的原始 VCD 时间。关闭吸附可取任意原始 tick。可拖动标尺上的光标标签调整位置。
- 点击 **添加** 可连续增加光标，使用 **光标** 和 **参考** 两个列表选择任意一对。密集的标尺标签会避让，仍可用列表选择对应光标。缩放和筛选保留已放置的光标，**删除** 移除当前光标，**清除全部** 重置测量。
- 点击总线名称左侧的三角可展开或收起各位。例如展开 `led[7:0]` 后，点击 `led[3]` 的波形即可在这一位上吸附边沿、读取值和测量脉宽。在 **筛选信号** 中输入 `led[3]` 可直接查看该位。位号沿用 Verilog 的声明顺序，逐位保留未知态 X 和高阻态 Z。
- 浅蓝色带表示同一像素内有多次跳变，放大可分辨各个边沿。金色的 Z 表示高阻态。
- 支持 `#delay` 与当前 Icarus 前端可执行的 Verilog / SystemVerilog。需要厂商 IP 仿真模型时，须自行加入设计依赖；不会把缺失模型当作已验证逻辑。
- `$fatal`、编译失败、超时及运行中输入变化都返回失败。testbench 调用 $stop 时，IDE 会结束本次运行并保存波形。顶部停止取消进程。达到模拟时间上限会明确警告，不能把它当作 testbench 已执行全部断言。
- `.studiox/hdl-simulation.json` 保存配置；`.build/hdl-simulation/<运行编号>/` 保存输入快照、编译产物、`simulation.log`、`wave.vcd` 和结果索引。编辑源码或配置后，界面标记历史波形。
- 单次 VCD 最多记录 32 MiB、2048 条数字信号、一百万次变化。展开总线直接读取已有波形。查看慢速输出时，可只勾选输出和复位，避免高频时钟占满记录空间。

**本次实现 RTL 事件仿真和布局布线后的静态时序报告，尚未实现带 SDF 的布局后延时仿真。** 目前内置 Supra 的已核实命令不提供 `write_sdf`；不能用 RTL 的 `#delay` 或静态 Fmax 代替物理时序仿真。后续需要完成厂商延时导出、对应仿真单元库和 SDF 反标校验。

Agent 共用应用服务：`project_build` 联合编译 MCU 与 FPGA，`ag32_logic_workflow_settings` 读取或保存配置（写入需要 FileWrite 授权），`ag32_logic_simulate` 执行 RTL testbench（Build 授权）并返回 VCD、原始日志、信号列表和警告。仿真不建立硬件会话。

开发环境使用 `tools/Prepare-HdlWorkflowRuntime.ps1 -SupraDirectory <已有 Supra> -IcarusDirectory <已有 Icarus>` 整理已核实工具；最终程序使用内置开发环境组件，不从用户 PATH 查找。mapper、仿真器、资源文件均有 SHA-256 索引，Supra 私人许可不会进入工具树。

## 验收边界

- 七款型号的新模板默认生成基础 `logic/pins.ve`，不猜测板级映射，不要求 Quartus。自定义 Verilog 可选项默认关闭。
- 旧工程不自动生成或启用映射；显式启用保留既有 `.ve` 的 BOM、编码、换行、注释和全部配置，不覆盖 MCU 源码与 SDK。
- 启用后，工程元数据持久记录该选择；重新打开工程仍能找到 `.ve` 与 Verilog 文件。含空格和中文的工程路径应可用。
- 构建使用内置工具及内容指纹；厂商失败、未分配 IO、镜像越界会拒绝下载凭据。MCU 编译成功不能替代逻辑构建成功。
- 静态检查使用准确封装范围及厂商可分配脚表；不能将 48 脚器件的编号沿用到 32、64 或 100 脚器件。文本模式的复杂复用仍需人工核对；图形模式只接受可无损表达和验证的基础分配。
- `.ve`、器件、工具或固件改动后，旧构建凭据失效。内容散列用于核对镜像与源码，文件时间戳不能代替这一检查。
- 当前仅 AG32VF303CCT6 保留已核实的硬件下载和调试身份检查。新增六款可以创建工程、编译和生成图形约束，硬件入口在完成各自实板身份验证前拒绝操作，不复用 CCT6 的探针配置。
- 软件构建成功不代表实板验收。实际下载、引脚电气行为和 MCU 与逻辑通信需要在目标板上单独验证。

离线工程验收可运行 `dotnet run --project tools/StudioX.DebugValidation -- --ag32-logic <AG32 包文件> <新的输出目录>`。它创建默认基础映射和自定义模式两种工程，检查旧工程无隐式启用、显式启用保留原字节、幂等和取消、LQFP48 引脚边界及复用提示、非法器件/厂商/工具组合与被篡改的 100 脚目标；不会启动逻辑工具或访问硬件。

### VE 编辑器回归

`.ve` 中的 `SYSCLK`、`BUSCLK`、`HSECLK` 和引脚映射必须作为原始配置文本保留。语法高亮不能重写配置、调整频率或重新生成逻辑文件。AvalonEdit 的 XSHD 正则使用 `IgnorePatternWhitespace`；注释前缀必须写为 `\#`。未转义的 `#` 会被当作正则注释，产生零长度匹配，并在实际绘制文本时抛出异常。仅加载语法定义无法发现该错误。

`dotnet run --project tools/StudioX.DesktopArchitectureChecks --no-restore` 会执行真实逐行高亮，覆盖深浅主题、空行、中文与行尾注释、时钟字段和引脚方向。编辑器在高亮失败时延后切换为纯文本，并记录完整异常；不在 WPF 正在遍历着色器时修改集合，也不全局忽略界面异常。

实际窗口回归可运行 `MCU StudioX.exe --preview-ve <输出目录> <现有工程目录> logic/pins.ve`。该模式只复制必要的小型工程文件，不复制 SDK 或编译链。它验证真实 VE 文本的深浅主题渲染、C/Verilog/VE 标签切换、编辑保存和重新打开，比较副本的编码、BOM、换行及全部配置字节，并核对真实文件的 SHA-256 未变。所有写操作发生在输出目录的夹具中，不启动逻辑工具或访问硬件。

图形与 MCP 离线验收入口为 `tools/StudioX.Ag32PinPlanningValidation`：参数是开发环境组件根目录、新输出目录和真实器件包 `manifest.json`。完整检查使用含 CCT6 的 VF303 包；其它包增加 `--profiles-only`，逐型号运行实际转换器。真实窗口入口为 `MCU StudioX.exe --preview-ag32-mapping <新输出目录> <CCT6 工程目录>`，覆盖图形保存、冲突着色与提示、保存全部、SDC 打开和编辑同步。所有测试写入独立夹具，均不连接硬件。

## Verilog 电路图预览

AG32 的 **MCU+FPGA 自定义逻辑工程** 可从左侧 **AG32 引脚分配 → Verilog 电路图** 进入。点击 **生成电路图**，保存编辑器内容后，用内置 Yosys 0.61 处理实际 Verilog，显示优化后的 RTL 网表。普通 MCU 基础映射工程和其它系列隐藏此入口。

- 支持组合逻辑、算术单元、MUX、寄存器、锁存器、存储器和子模块；总线按位连接，点击信号线可检查切片与扇出。
- 双击子模块查看内部电路，使用“返回上层”或模块列表导航；点击元件后“定位源码”跳到真实 Verilog 行。优化掉的逻辑不会在网表中出现。
- Ctrl + 滚轮或工具栏缩放，滚动条移动视图；当前模块可导出为独立 SVG。
- 配置存放在 `.studiox/hdl-schematic.json`，可指定源文件、包含目录、宏、顶层模块和展开子模块。首次进入自动发现入口所在目录及子目录的 `.v/.sv`，请移除 testbench 并补齐实际依赖；来源路径均相对当前工程，不保存开发者工具路径。
- `include` 与 `$readmemh/$readmemb` 的字面依赖使用快照内的相对路径；外部依赖应先放入工程，再配置包含目录。绝对路径及 `../` 引用明确报错。空格目录通过快照别名处理；支持的附加输入扩展名是 `.vh/.svh/.mem/.hex/.mif/.dat`。
- 每次生成使用 `.build/hdl-schematic/<运行编号>/source` 快照，保存 `netlist.json`、`report.json`、`preview.ys`、`yosys.log` 和 `process.log`。记录输入 SHA-256、开发环境组件版本和结果时效；源码或配置变化提示重新生成，失败会清空当前图并保留原始诊断，可用顶部停止按钮取消。
- 显式声明的厂商黑盒显示端口与黑盒标记，不能据此推断内部电路；未知模块直接报错。综合警告在界面提示，详细内容保留在日志。

该入口提供 **RTL 电路结构预览**，不生成 AGM 位流，不估算物理 LE 占用，不执行布局布线、时序分析或波形仿真。Verilog-2005 与部分 SystemVerilog 以所锁定 Yosys 前端的实际支持为准；完整 SystemVerilog、VHDL 和厂商加密 IP 不在本次范围内。实际 FPGA 镜像由顶部联合构建的厂商原生工具流程生成。

Yosys 运行时位于 `runtime/hdl/yosys`，发行构建自动包含它；预览无需用户安装 Quartus、Node 或配置 Supra 许可。开发环境用 `tools/Prepare-HdlRuntime.ps1 -YosysExecutable <已有 yosys.exe>` 从已核验本机分发包整理，保留 ISC 许可、来源、版本与 SHA-256。IDE 启动综合前校验哈希，不复制厂商私人许可。参考 [Digital IDE 网表功能](https://nc-ai.cn/en/article/x29n1v76/) 与 [Yosys 上游](https://github.com/YosysHQ/yosys)，图形显示由 StudioX 的 C# / WPF 实现。

Agent 共用应用服务：`ag32_logic_schematic_settings` 只读配置，`ag32_logic_schematic_generate` 通过已有 Build 授权流程生成网表和 SVG，返回模块、端口、警告及原始日志路径；不获取下载授权。

软件验证：`dotnet run --project tools/StudioX.HdlValidation -- <源码根目录> <验证输出目录> <现有 CCT6 工程>` 创建独立测试夹具；`MCU StudioX.exe --preview-hdl <界面输出目录> <上述 fixture>` 验证真实窗口、综合按钮、层级、源码跳转和深浅主题。测试不连接硬件。

## 厂商资料

2026-09-28 已使用 AG32VF303CCT6 实板完成同源 Verilog 的 MCU↔FPGA 内部回环，并在 IDE 生成对应 RTL 图。硬件位流由本机 Supra 2026.03 原生流程生成，本次没有调用 Quartus；完整证据及未覆盖范围见 [实板验收记录](AG32-LOGIC-HARDWARE-ACCEPTANCE-20260928.md)。后续已接入 IDE 联合构建、双镜像下载及 RTL 仿真，验收见 [联合工作流记录](AG32-HDL-WORKFLOW-ACCEPTANCE-20260928.md)。

- [AG32 参考手册，2026-06-01](https://www.agm-micro.com/upload/userfiles/files/AG32%20MCU%20Reference%20Manual%2820260601%E4%BF%AE%E8%AE%A2%E7%89%88%EF%BC%89.pdf)：当前七款订货型号、容量和封装。
- [AG32VH 系列应用指南](https://www.ag32mcu.com/wp-content/uploads/2025/06/MANUAL_AG32VH_HyperRAM.pdf)：VH 逻辑目标、HyperRAM 和保留引脚。
- [AG32 下 FPGA/CPLD 使用入门](https://www.ag32mcu.com/dev-docs/doc_ag32_fpga_cpld_start/)：MCU 与逻辑独立构建和下载、Quartus II Full / Supra 流程。
- [AGRV2K 逻辑设置](https://www.ag32mcu.com/dev-docs/doc_ag32_logic_setup/)：48 脚器件选择、`.ve` 映射、默认逻辑区与自定义模块生成。

基础映射的内置工具来自本机 AGM SDK 的 `tool-agrv_logic`，运行原始转换和 Supra 编译，保留原始厂商诊断。自定义 Quartus II 综合与任意板级连线不属于基础映射的软件验收；实际下载、电气行为和用户外设配置仍须在准确目标板上验证。
