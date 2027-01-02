namespace StudioX.Packages;

/// <summary>按已核对的包和模板匹配，只描述模板基线。工程里的初始化代码与库版本仍需现场确认。</summary>
internal static class SpecialGuideNotes
{
    private const string Ai8051 = "stc.ai8051u-mx251";
    private const string Stc32 = "stc.stc32g-mx251";
    private const string Pic877 = "microchip.pic16f877a";

    internal static string? Family(string packId) => packId switch
    {
        "stc.stc8" =>
            "本包同时覆盖 STC89、STC12、STC15、STC8G 和 STC8H。以入口包含的系列头和器件宏选择寄存器，先查对应的 SFR、位定义和中断号。SDCC 用 `<stdint.h>` 的定宽类型。分别核算内部栈、IDATA 和 XDATA，按工程选择的 small、medium 或 large 检查指针与对象所在的地址空间。启用 Mon51 时保留监控占用的程序区、RAM 和串口资源。使用定时器时先确认该系列的分频、计数模式和时钟来源，再计算重装值。",
        Ai8051 or Stc32 =>
            (packId == Ai8051 ? "AI8051U 的 32 位工程" : "STC32G 的寄存器工程") +
            "使用 MX251。根 `CMakeLists.txt` 管理用户源文件、宏与头文件搜索路径，器件接入见 `device/platform.cmake`，内存模型和 C 标准见 `mx251.json`。沿用工程的 `__xdata` 和兼容头，跨文件函数原型的地址空间须一致。模板入口 `void main(void)` 关闭总中断，添加中断时先配置外设和向量，清除待决标志后再按需开放。工程模型与运行库设置需匹配，调整内存模型时复查链接结果里的数据区、代码区和栈预算。",
        Pic877 or "microchip.pic16f5xx" or "microchip.pic16f6xx" or "microchip.pic16f7xx" or
            "microchip.pic16f8xx" or "microchip.pic16f9xx" or "microchip.pic16hv" =>
            "PIC 工程用 XC8 和 `<xc.h>`。检查实际目标料号与器件头中的寄存器、位名、配置字选项，不能凭 PIC16 前缀套用其他内核的中断或端口代码。时钟源、看门狗、低压编程和复位脚要与电路一致。先查已有 `#pragma config`，避免重复定义。规划缓冲区和调用深度时分别看数据 RAM、程序字和返回栈限制，不能把程序字数当作可用 RAM 字节数。修改配置位时逐项核对目标头支持的枚举与工程调试宏，明确哪些值只在调试构建生效。",
        "arduino.avr-boards" =>
            "ATmega328P 工程由 Arduino AVR 核心提供启动代码。核对工程记录的 FQBN 和板型，UNO R3 与经典 Nano 的可用程序容量不同，Nano 还区分新旧引导程序。用板型的数字引脚编号和 variant 映射核对原理图。SRAM 只有 2 KiB，估算全局量、局部数组、串口缓冲与栈的总占用。长日志常量可用 `F(…)`，收包优先用有界缓存，避免在循环内频繁拼接动态字符串。更换板卡后还要复查库中固定的中断源和定时器编号。",
        "raspberrypi.rp2040" or "raspberrypi.rp2350" =>
            (packId == "raspberrypi.rp2040"
                ? "RP2040-PICO 对应 Pico / Pico H。C 模板为双核 Cortex-M0+，默认 125 MHz、2 MiB 外置 QSPI Flash。"
                : "RP2350A-PICO2 对应 Pico 2。C 模板使用双核 Cortex-M33 的 Arm Secure 配置，默认 150 MHz、4 MiB 外置 QSPI Flash。") +
            "兼容板先核对晶振、Flash 和引脚分配。区分 GP 编号与排针脚号，输出前确认负载和有效电平。按当前模板选用 Pico SDK C 或 MicroPython，两者的入口、引脚接口和依赖分开处理。新增高频采样时分开采集与日志输出，先预算采样缓冲和处理时间，再选择轮询、中断或 DMA。不要把打印间隔当作采样周期。",
        "studiox.preview.ag32vf303" or "agm.ag32vf407" or "agm.ag32vh303" or "agm.ag32vh407" =>
            "AG32 使用 RISC-V 工具链，应用代码放在 `src/`。先查当前封装的引脚分配和资源冲突，模拟通道有固定引出脚。若工程接入 `StudioX_System.h`，ADC 通道使用 `ADC_CHANNEL0` 等枚举，不能直接传通道序号。涉及模拟 IP 或自定义逻辑时同时核对 MCU 端头文件、已生成的逻辑配置与寄存器映射。仅编译 MCU 不能证明逻辑镜像匹配或硬件连线有效。重新生成映射后，复核同一引脚是否同时被数字输出、模拟输入或自定义逻辑占用。",
        "wch.ch32v203" or "wch.ch32v307" =>
            (packId == "wch.ch32v203"
                ? "CH32V203 按准确型号查启动文件。CCT6 走 V205 独立库，GPIO 时钟宏形如 `RCC_PB2Periph_GPIOA`。其余 V20x 分支按 D6/D8 匹配，使用 `RCC_APB2Periph_GPIOA` 等定义。"
                : "CH32V307 的 V30x 模板使用 D8C 启动配置。当前裸机入口按 `WCH-Interrupt-fast` 属性声明硬件中断，新增向量要对照启动汇编、压栈配置和优先级分组。") +
            "使用 WCH RISC-V GCC。入口包含 `system_config.h` 并调用 `System_Init()`。查工程 `device/system` 下的时钟配置再计算波特率和定时器重装值。核对启动向量符号和中断属性，不套用 Arm 异常入口。排查外设无响应时分开检查时钟是否开启、复用是否正确、请求标志与中断控制器是否均已使能。",
        "wch.ch592" or "wch.ch595" =>
            (packId == "wch.ch592"
                ? "CH592 示例在应用初始化前调用 `SetSysClock(CLK_SOURCE_PLL_60MHz)`，模板可选裸机或本系列的 FreeRTOS 移植。"
                : "CH595 裸机示例使用 `SetSysClock(CLK_SOURCE_HSI_PLL_80MHz)`。核实 `SYSCLK_FREQ` 与工程初始化，按 `sdk/Ld/Link.ld` 的应用范围检查代码大小。") +
            "入口包含 `CH59x_common.h`。时钟改变后同步复核 `FREQ_SYS`、串口分频和延时基准。按实际封装查 GPIO 和中断映射。两系列头文件名称相近，启动文件、驱动与内存布局必须取自本工程。不要从 `CH59x_common.h` 的文件名推断无线协议栈、定时器资源或具体封装引脚已经配置可用。",
        "gigadevice.gd32vf103" =>
            "GD32VF103 使用 RISC-V 启动汇编、N200 支持代码与 ECLIC。按目标容量核对链接脚本，入口见 `sdk/riscv/start.S`、`entry.S` 和 `handlers.c`。新增中断时核对向量名、级别和优先级，勿直接移植 GD32F103 的 Arm NVIC 配置。示例走 `system_gd32vf103.c` 内部 IRC8M 时钟分支，仅看到 `HXTAL_VALUE` 宏不能认定已选外部晶振。改变时钟源时复查系统时钟变量和各总线分频。迁移另一封装的串口示例前核对复用选项和实际引出脚。",
        _ when EspIdfTarget(packId) is { } target =>
            $"该包的原生 ESP-IDF 目标为 `{target}`。同一器件可能安装多套 SDK，先核对当前工程的框架和版本。按目标头文件检查外设能力、可用核数与任务绑定，不从其他 ESP32 系列照搬双核、无线或 PSRAM 假设。核对模块型号、Flash 容量及分区表，预留启动、存储和升级所用空间。分配外设前先确认板上 Flash、USB 与启动配置脚的用途。使用原生 SDK 时检查工程 `sdkconfig` 和 `.studiox/espressif-module.json` 是否指定了不同的硬件配置，避免修改构建目录内的临时副本。",
        _ => null
    };

    private static string? EspIdfTarget(string id) => id switch
    {
        "espressif.esp32-wroom-32" => "esp32",
        "espressif.esp32c3" => "esp32c3",
        "espressif.esp32c5" => "esp32c5",
        "espressif.esp32c6" => "esp32c6",
        "espressif.esp32p4" => "esp32p4",
        "espressif.esp32s3" => "esp32s3",
        _ => null
    };

    internal static string? Library(string packId, string templateId) => (packId, templateId) switch
    {
        ("stc.stc8", "bare") =>
            "SDCC 裸机从 `void main(void)` 进入。示例用 `volatile __xdata uint16_t app_counter` 观察主循环，计数速率不能当作时基。若中断共享此计数，8 位核读写多字节对象要保护快照。保存并恢复原中断状态，避免退出临界区时意外开中断。",
        ("stc.stc8", "rt51") =>
            "RT51 模板由应用提供 tick。`timer_init` 依据 `STUDIOX_CLOCK_HZ` 配置 Timer0，`RT51_TICK_ISR(system_tick, 1)` 占用其向量。新增定时任务前核实节拍和资源冲突。检查 `rt51_task_create` 状态，保留 `rt51_start(timer_init, 0)`。软件定时器由任务调用 `rt51_timer_dispatch` 分派，回调中避免阻塞。",
        (Ai8051 or Stc32, "registers") =>
            (packId == Ai8051 ? "`ai8051u.h`" : "`stc32g.h`") +
            " 提供寄存器符号。示例置位 `P2M1` 的位 0、清除 `P2M0` 的位 0，把 P2.0 配成高阻输入，再读 `P2 & 0x01U`。迁移引脚时同步修改端口、模式位和掩码，保留其他引脚状态。高阻端悬空时不能依赖其读值。示例把采样位写入 `app_input`，用 `app_heartbeat` 记录循环次数。二者都位于 `__xdata`，可先在不驱动外部设备的条件下跟踪控制流。新增串口或时钟初始化时保留已使用的复用和控制位。",
        (Ai8051, "library") =>
            "STC 库函数用 `mx251_stc_sdk.h`。保留 `include/library_config.h`，在 CMake 的 `STC_COMPONENTS` 选择驱动。模板将 `GPIO_InitTypeDef` 的 Pin 和 Mode 设为 `GPIO_Pin_0`、`GPIO_HighZ`，调用 `GPIO_Inilize(GPIO_P2, &gpio)` 后检查 `SUCCESS`。沿用库中实际拼写。",
        (Pic877, "xc8-gpio-4mhz") =>
            "PIC16F877A GPIO 示例假定外部 4 MHz、XT 模式。`_XTAL_FREQ` 用于 `__delay_ms` 的计算，实际振荡方式由硬件和配置位决定。保留 `STUDIOX_PIC_DEBUG` 对 PWRTE 的分支。示例清空 PORTD 后设 `TRISDbits.TRISD0 = 0`，再翻转 RD0。移植时勿清掉同端口其他输出，也勿假定 RD0 已接 LED。",
        (_, "xc8-basic") when packId is Pic877 or "microchip.pic16f5xx" or "microchip.pic16f6xx" or
            "microchip.pic16f7xx" or "microchip.pic16f8xx" or "microchip.pic16f9xx" or "microchip.pic16hv" =>
            "XC8 基础模板只在 `void main(void)` 的循环里执行 `CLRWDT()` 和递增 `app_heartbeat`。它未设置晶振、配置位或外部引脚。扩展前核对看门狗策略，避免在卡死的轮询中持续清狗。新增 GPIO 时先在目标器件头里确认端口、模拟选择与方向控制方式，再按板级电路设置安全初值。修改端口的单个位时核对读改写行为，保护同端口其他输出。需要毫秒延时时，先核对目标指令时钟和编译器延时接口要求的振荡频率宏，不能直接用心跳计数估算。",
        ("arduino.avr-boards", "arduino-sketch") =>
            "Arduino AVR 使用与工程同名的 `.ino` 和 `<Arduino.h>`。在 `setup()` 里用 `pinMode(LED_BUILTIN, OUTPUT)` 初始化，确认实际板卡 LED 极性，按 `Serial.begin(115200)` 匹配串口工具。在 `loop()` 里用 `unsigned long` 保存时间戳，以 `now_ms - last_ms >= 500UL` 判断周期，可跨过 `millis()` 回绕。串口按可用字节数分批处理，每轮给按键和传感器留下执行时间。使用 PWM 或定时库前先检查与现有时基的资源冲突。按工程锁定的板卡核心和库版本复现编译。",
        (_, "hello-world") when EspIdfTarget(packId) != null =>
            "ESP-IDF 示例从 `main/hello_world_main.c` 的 `app_main` 进入。`esp_chip_info` 查询芯片，`esp_flash_get_size` 要检查 `ESP_OK`。示例末尾会 `esp_restart()`，改为常驻程序时检查此路径。新增源文件和依赖在组件 `CMakeLists.txt` 的 `idf_component_register` 登记。",
        (_, "freertos") when EspIdfTarget(packId) != null =>
            "ESP-IDF 任务统计例程依赖 `sdkconfig.defaults` 的跟踪与运行统计配置。`uxTaskGetSystemState` 采两次快照，核对数组容量、采样间隔与计数差。示例忙循环用于产生负载，改成实际业务后用队列或定时等待让出 CPU。",
        (_, "arduino-sketch") when EspIdfTarget(packId) is not (null or "esp32p4") =>
            "Arduino ESP32 使用 `.ino` 中的 `setup()` 和 `loop()`。模板用 `Serial.begin(115200)` 和 `millis()` 定期输出，保留调度机会。通用模块没有统一 LED 接线，先核对板型与引脚。",
        ("raspberrypi.rp2040" or "raspberrypi.rp2350", "minimal" or "blink") =>
            "Pico SDK C 从 `main` 进入，包含 `pico/stdlib.h`。最小模板只计数并 `sleep_ms`。闪灯示例依次用 `gpio_init`、`gpio_set_dir`、`gpio_put`，先核对 `LED_PIN` 的板级定义。",
        ("raspberrypi.rp2040" or "raspberrypi.rp2350", "multicore") =>
            "Pico SDK 双核先 `queue_init` 初始化请求和响应队列，再 `multicore_launch_core1(core1_entry)`。两核交换的数据大小和收发顺序须匹配，防止双方同时阻塞等待。",
        ("raspberrypi.rp2040" or "raspberrypi.rp2350", "micropython-minimal" or "micropython-blink") =>
            "MicroPython 入口在 `main.py`，先核对 `boot.py` 和板端解释器。`machine.freq()` 读取频率，`gc.mem_free()` 查看堆。闪灯模板用 `Pin(\"LED\", Pin.OUT)`，先确认固件有此别名，退出时恢复安全电平。",
        ("studiox.preview.ag32vf303", "editor-demo") =>
            "编辑器演示使用 `system.h` 和 `interrupt.h`。数据由内存模拟，`APP_SAMPLE_PERIOD` 是演示参数。接入真实采样时先确认引脚绑定、外设时钟与采样触发源，分开记录模拟值和实测值。",
        ("studiox.preview.ag32vf303" or "agm.ag32vf407" or "agm.ag32vh303" or "agm.ag32vh407", "minimal") =>
            "AG32 裸机在 `main` 中完成一次性初始化，再进入 `while (1)`。若已分配模拟 IP 和通道，可查 `StudioX_ADC_Read` 的超时参数和返回值，仅在 `STUDIOX_ANALOG_OK` 时使用结果。涉及软 IP 时先核对最新生成的寄存器偏移与访问方向。",
        ("studiox.preview.ag32vf303" or "agm.ag32vf407" or "agm.ag32vh303" or "agm.ag32vh407", "freertos-mcu") =>
            "AG32 FreeRTOS 在 `main` 用 `xTaskCreate` 创建任务，逐次检查 `pdPASS`，再调用 `vTaskStartScheduler`，保留异常返回断言。`Delay_ms` 和 `Delay_us` 是忙等，周期任务按 `FreeRTOSConfig.h` 的节拍使用 `vTaskDelay(pdMS_TO_TICKS(ms))`。多个任务访问同一外设时统一管理总线所有权。",
        ("wch.ch32v203" or "wch.ch32v307", "spl") =>
            "WCH SPL 裸机先按对应 RCC 头开启外设时钟，填好 `GPIO_InitTypeDef` 后调用 `GPIO_Init`。使用 EXTI 时还要检查端口映射、触发边沿和中断使能，在处理函数内确认来源并用 `EXTI_ClearITPendingBit` 清除对应线的挂起标志。",
        ("wch.ch32v203" or "wch.ch32v307" or "wch.ch592", "spl-freertos") =>
            "WCH SPL + FreeRTOS 沿用本模板的启动文件和中断移植，保留系统节拍和软件中断。`studiox_rtos_start_error` 为 1 表示创建任务失败，为 2 表示调度器返回。核对 `FreeRTOSConfig.h` 的堆与各任务栈预算，按 `pdMS_TO_TICKS` 换算周期。ISR 只用移植允许的 FromISR 接口。",
        ("wch.ch592" or "wch.ch595", "spl") =>
            "CH59x SPL 使用 `CH59x_gpio.h` 中按端口划分的接口。以 A 口为例，`GPIOA_ModeCfg` 的第一个参数是引脚掩码，输出用 `GPIOA_SetBits` 或 `GPIOA_ResetBits`，读取 `GPIOA_ReadPortPin(mask)` 后与零比较。外部中断检查 `GPIOA_ITModeCfg` 和 `GPIOA_ClearITFlagBit` 的位范围，不清除无关引脚。输入模式按电路选择 `GPIO_ModeIN_Floating`、`GPIO_ModeIN_PU` 或 `GPIO_ModeIN_PD`。上拉和下拉会改变空闲电平，设置中断边沿时同时检查外接电阻与按键的有效电平。",
        ("gigadevice.gd32vf103", "spl") =>
            "GD32VF103 SPL 从 `gd32vf103.h` 开始。最小模板只做内存计数，不初始化外设引脚。使用 GPIO 时先 `rcu_periph_clock_enable` 开启端口时钟，再按端口、模式、速率、掩码的参数顺序调用 `gpio_init`。工程默认包含 RCU 和 GPIO 驱动，新增 USART、定时器或 `eclic_irq_enable` 时还要核实 `device/sdk/peripheral/src/` 中对应源文件是否纳入构建。出现未定义引用时优先比对头文件声明、实现文件与实际链接输入。",
        _ => null
    };
}
