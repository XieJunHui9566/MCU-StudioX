namespace StudioX.Packages;

/// <summary>按包的启动代码和模板区分库。相同厂商也可能采用不同的寄存器布局和时基。</summary>
internal static class ArmGuideNotes
{
    internal static string? Family(string packId)
    {
        if (Matches(packId, "studiox.stm32f1"))

        {
            return "STM32F1 的 GPIO 时钟在 APB2。先查端口的 CRL/CRH，复用重映射还要核对 AFIO 时钟和 MAPR。"
                            + "同一重映射可能牵涉多根引脚，保留工程所需的调试接口。检查启动文件与容量宏是否配套。" + Stm32Startup;
        }
        if (Matches(packId, "studiox.stm32f4"))

        {
            return "STM32F4 的 GPIO 时钟在 AHB1。按封装表确定引脚与 AF 编号，分别检查 MODER 和 AFR。"
                            + "定时器输入时钟需结合 APB 分频及该型号时钟树计算。放置 DMA 缓冲区前核对目标 RAM 是否可达。" + Stm32Startup;
        }
        if (Matches(packId, "puya.py32f0"))

        {
            return "PY32F0 通过 py32f0xx.h 和工程的容量宏选择寄存器定义。型号中的通配位没有给出实际封装，"
                            + "需对照完整丝印核对引脚、复用表及外设实例。同容量芯片也可能共用识别码，不能由识别码推断引脚。"
                            + "CMSIS 和 LL 入口的 SystemCoreClockUpdate() 只更新频率变量。调整时钟源或分频后要重算外设时钟、串口波特率和时基。"
                            + "空白模板的计数循环不能计时，添加输出前先确认调试脚和板上电路。";
        }
        if (packId is "puya.py32f403" or "puya.py32f410" or "puya.py32f420")

        {
            return "PY32F4 由 py32f4xx.h 配合型号和容量宏选择具体头文件。先读 sdk/system 中的 SystemInit，模板采用内部时钟。"
                            + "若要切换外部晶振，先确认实物电路及频率，再按当前型号核对等待周期、分频和切换状态，预留超时退出路径。"
                            + "检查封装对应的复用表，不能仅按系列名选择端口。"
                            + (packId == "puya.py32f403"
                                ? "F403 从汇编启动文件核对向量符号，外设定义取本包的 py32f403 驱动。"
                                : "查看 sdk/startup/startup.c 的向量表及弱定义。F410 与 F420 的外设驱动分开提供，按当前编译清单引用。");
        }
        if (Gd32Gpio(packId) is { } gpio)

        {
            return "GD32 的启动文件、系统源文件和链接脚本随器件选择。保留清单的系列及容量宏，先从 sdk/system 确认实际时钟源。"
                            + "配置串口或定时器前按 RCU 分频核对外设输入频率，不能用内核频率直接代入。"
                            + "中断函数名逐字匹配 sdk/startup 中的向量，区分外设标志和 NVIC 挂起位。"
                            + gpio;
        }
        return CmsisFamily(packId);
    }

    internal static string? Library(string packId, string templateId)
    {
        if (Matches(packId, "studiox.stm32f1") || Matches(packId, "studiox.stm32f4"))
        {
            var f1 = Matches(packId, "studiox.stm32f1");
            return templateId switch
            {
                "hal" or "hal-freertos" =>
                    "HAL 使用 USE_HAL_DRIVER，System_Init() 已调用 HAL_Init()。先启用端口时钟再调用 HAL_GPIO_Init。"
                    + "按对应外设检查 MSP 初始化、句柄寿命和 HAL 返回值。启用中断时将向量接到同一实例的 HAL IRQ 处理函数。",
                "spl" or "spl-freertos" =>
                    "SPL 使用 USE_STDPERIPH_DRIVER，保留标准库的型号宏。"
                    + (f1 ? "经 RCC_APB2PeriphClockCmd 开启 GPIO 时钟，重映射查 GPIO_PinRemapConfig。"
                        : "经 RCC_AHB1PeriphClockCmd 开启 GPIO 时钟，复用查 GPIO_PinAFConfig。")
                    + "用 GPIO_StructInit 设默认值，再填引脚、模式等字段并调用 GPIO_Init。",
                "ll" or "ll-freertos" =>
                    "LL 使用 USE_FULL_LL_DRIVER，按模块包含 ll_bus 和 ll_gpio 头。GPIO 时钟看 "
                    + (f1 ? "LL_APB2_GRP1_EnableClock" : "LL_AHB1_GRP1_EnableClock")
                    + "。用 LL_GPIO_Init 前填全结构体，按外设要求自行处理就绪标志、超时和中断清除。",
                _ => null
            };
        }
        if (Matches(packId, "puya.py32f0") || packId is "puya.py32f403" or "puya.py32f410" or "puya.py32f420")

        {
            return Py32Library(packId, templateId);
        }
        if (Gd32Gpio(packId) != null)

        {
            return templateId switch
            {
                "spl" => "SPL 的常用入口在 sdk/peripheral。按当前子系列包含 `*_rcu.h` 和 `*_gpio.h`，先调 rcu_periph_clock_enable 开启端口时钟。"
                    + "设置输出前核对初始电平、上下拉及驱动能力，优先用本库的按位置位和复位接口，避免读改写整组输出。"
                    + "检查清单中的 `*_rcu.c`、`*_gpio.c`、`*_misc.c`。新增串口等模块时再核对对应驱动源是否已收录并参与链接。"
                    + (packId == "gigadevice.gd32e51x"
                        ? "示例用 rcu_clock_freq_get(CK_SYS) 读取系统时钟。"
                        : "示例 app_counter 只表明主循环运行。若程序卡在初始化前，从复位入口、系统文件的时钟等待点和默认中断处理函数依次定位。"),
                "cmsis" when packId == "gigadevice.gd32e51x" =>
                    "CMSIS 入口包含 gd32e51x.h，示例读取 SystemCoreClock。沿用寄存器位定义操作，检查时钟切换后频率变量是否已更新。"
                    + "本模板与 SPL 共用部分底层源，不能从链接列表推断应用使用了标准库初始化。",
                _ => null
            };
        }
        return templateId == "cmsis" && CmsisFamily(packId) != null ? CmsisStartup : null;
    }

    private const string Stm32Startup =
        "入口包含 system_config.h，先调 System_Init()，对照 device/system 的 board_clock.c 与板上晶振。"
        + "裸机可在主循环调 System_Delay(ms)。FreeRTOS 模板在 System_Start() 前创建任务并检查结果。"
        + "启动调度后仅在任务中调用 System_Delay，ISR 用适用的 FromISR 接口并核对优先级。";

    private static string? Py32Library(string packId, string templateId) => templateId switch
    {
        "cmsis" => "CMSIS 入口直接包含器件头。先开 RCC 外设时钟，再配置端口模式与复用。读写使用本型号的位掩码，"
            + "先核实标志位的清除规则，再编写中断处理函数。不要依赖 HAL 时基。"
            + (packId == "puya.py32f420" ? "F420 模板只给出寄存器和 HAL 两条入口。移植例程时逐项映射寄存器及向量，不能假定包内存在 LL 源文件。" : ""),
        "hal" => "HAL 入口使用 USE_HAL_DRIVER 和 HAL_Init()。核对配置头中的模块使能与 sdk/driver/src 下参与编译的驱动。"
            + "在使用 HAL_Delay 或带超时的外设操作前，检查时基中断能否推进 HAL_GetTick()，默认时基需核对 HAL_IncTick() 的调用。"
            + (packId == "puya.py32f420" ? "例如操作 GPIOA 时先核对 __HAL_RCC_GPIOA_CLK_ENABLE()，再用 HAL_GPIO_Init 设置引脚、上下拉和速度。避免在中断中阻塞等待。" : ""),
        "ll" when packId != "puya.py32f420" =>
            "LL 使用 USE_FULL_LL_DRIVER，按模块包含对应的 LL 头。"
            + (packId switch
            {
                "puya.py32f403" => "查 py32f403_ll_rcc.h 的 HSI 就绪条件。GPIOA 时钟掩码为 LL_AHB2_GRP1_PERIPH_GPIOA。",
                "puya.py32f410" => "查 py32f410_ll_rcc.h 的 HSI 就绪条件。GPIOA 时钟掩码为 LL_AHB1_GRP1_PERIPH_GPIOA。",
                _ => "例如 GPIOA 时钟掩码见 ll_bus.h 中 LL_IOP_GRP1_PERIPH_GPIOA。确认端口可用后再配置模式、速度和复用。"
            })
            + "等待就绪时设置超时并处理失败。",
        _ => null
    };

    // 同为 GD32 的 SPL，端口初始化接口分为两组。仅在已核对的包上给出对应函数名。
    private static string? Gd32Gpio(string id) => id switch
    {
        "gigadevice.gd32c10x" or "gigadevice.gd32e10x" or "gigadevice.gd32e50x" or "gigadevice.gd32e51x"
            or "gigadevice.gd32f10x" or "gigadevice.gd32f20x" or "gigadevice.gd32f30x" or "gigadevice.gd32f403" =>
            "该系列标准库用 gpio_init 配置端口，重映射参考 gpio_pin_remap_config。核对重映射所需时钟及对其他引脚的影响。",
        "gigadevice.gd32e23x" or "gigadevice.gd32f1x0" or "gigadevice.gd32f3x0"
            or "gigadevice.gd32f4xx" or "gigadevice.gd32l23x" =>
            "该系列标准库用 gpio_mode_set 设置模式和上下拉，gpio_output_options_set 设置输出类型和速度，复用编号查 gpio_af_set。",
        _ => null
    };

    private const string CmsisStartup =
        "CMSIS 基础工程从 main.c 引入 StudioX_System.h，由 StudioX_Device.h 选中厂商头。复位流程已执行系统初始化，"
        + "入口调用 StudioX_System_Init() 建立毫秒时基。修改主频后同步更新 SystemCoreClock 和 SysTick，"
        + "如定义 STUDIOX_CLOCK_FROM_SYSTEM_INIT，先查系统文件支持的更新方式。\n"
        + "主循环默认执行 __WFI()，先确认唤醒中断。可用 (uint32_t)(StudioX_Millis() - start) >= timeout_ms 判断超时，"
        + "StudioX_DelayMs() 只用于中断开启的线程上下文。system/StudioX_System.c 已实现 SysTick_Handler，接入 RTOS 前先决定时基归属。"
        + "查清单的编译源，驱动头中的声明不保证对应实现已链接。";

    private static string? CmsisFamily(string id)
    {
        if (Matches(id, "artery.at32"))

        {
            return "AT32 的系统文件使用 system_core_clock 和 system_core_clock_update，包内编译宏已为 CMSIS 名称建立映射。"
                            + "查当前型号的 CRM 时钟源、总线分频和外设门控，修改前检查启动代码依赖，避免重复定义时钟变量。"
                            + "GPIO 复用按封装逐脚核对，不能从相近系列复制枚举。"
                            + (id is "artery.at32f403a" or "artery.at32f407" ? "按当前链接脚本使用默认 RAM，不能直接采用可选扩容值。"
                                : "若系统源引用 CRM 驱动，保留对应源文件，并单独核对应用需要的外设驱动。");
        }
        if (Matches(id, "geehy.apm32"))

        {
            return "APM32 先查工程的系列选择宏及目标容量宏。系统文件与器件头需指向同一子系列，包含目录中可能同时存在其他系列的标准库头。"
                            + "从本型号系统源检查 RCM 选择的振荡源、总线预分频和外设门控，使用当前头文件定义的寄存器字段。"
                            + "接入外设前对照封装表核实端口复用。若引入标准库，连同对应配置头、模块宏和实现文件一起核对。";
        }
        if (Matches(id, "hdsc.hc32"))

        {
            return "HC32 先通过 StudioX_Device.h 确认实际使用的器件头。若存在 config 下的封装转接头，保留其包含顺序。"
                            + "同系列也可能有不同的端口布局和系统控制器。查 M0P_GPIO 的端口字段及当前时钟控制定义，按外设说明核实写保护和时钟开启顺序。"
                            + "复用编号、上下拉和中断通道要按完整料号核对。修改时基前核查系统源对 SystemCoreClock 的赋值。";
        }
        if (Matches(id, "mindmotion.mm32"))

        {
            return "MM32 的部分 SDK 由 HAL_device.h 引入寄存器定义。核对当前型号的实际包含路径，不要仅凭头文件名调用其他厂商的 HAL。"
                            + "若原厂只在 SystemInit 中设置频率变量，切换 RCC 时钟后自行按实际分频同步，不能凭空声明缺失的更新函数。"
                            + "核对 GPIO 的时钟位、端口配置寄存器与复用表。移植中断例程时，对照向量表检查符号及共用中断来源。";
        }
        if (Matches(id, "nordic.nrf"))

        {
            return "nRF 的 nrf.h 根据型号宏选择寄存器定义。TIMER 等外设分开处理 TASKS、EVENTS 和中断使能。"
                            + "启用中断前检查上一次事件是否残留，处理中断时按对应实例的手册确认清除顺序。使用 PPI 前先登记通道和端点归属。"
                            + "本包提供裸机入口。引入 SoftDevice 或 BLE 协议栈前需核实兼容版本、保留的中断优先级、Flash 和 RAM 起点以及实际低频时钟源。";
        }
        if (Matches(id, "nsing.n32"))

        {
            return "N32 先查工程的器件宏、系统源和实际包含的系列头。以当前头文件的 RCC、GPIO 类型与掩码为准，"
                            + "核对外设总线使能、复位释放及引脚重映射。相同外设名并不保证跨系列寄存器顺序或位定义相同。"
                            + "检查系统变量和频率更新函数是否已通过编译宏适配。若例程引用标准外设库，需逐项确认模块源码、配置头、系列宏和 IRQ 名称。";
        }
        if (Matches(id, "nuvoton."))

        {
            return "NuMicro 先查 SYS、CLK 的受保护寄存器和模块时钟。若当前 SDK 使用 SYS_UnlockReg() 与 SYS_LockReg()，"
                            + "只在必要的配置区间解锁并确保失败路径也重新上锁。按模块核对时钟源、分频及多功能脚选择，避免改写同一寄存器上其他引脚的字段。"
                            + "系统初始化可能单独依赖 clk.c 或 sys.c，保留这些实现并对照清单确认其余 StdDriver 依赖。";
        }
        if (Matches(id, "nxp.lpc"))

        {
            return "LPC 保留启动向量校验和及链接脚本规定的段位置。变更启动入口或中断表后重新检查固件映像。"
                            + (Matches(id, "nxp.lpc8") ? "LPC8 系列核对 SWM 的可移动功能与固定功能，再查 IOCON 的电气属性和实际封装引脚。"
                                : Matches(id, "nxp.lpc17") ? "LPC17 系列按当前头文件核对 PINCON 或 IOCON，并从系统控制器检查外设供电和分频。"
                                : "LPC11 系列先检查 SYSCON 模块时钟和复位，按具体引脚核对 IOCON 功能及电气属性。")
                            + "迁移串口例程时以外设输入时钟计算分频，区分共享中断源，优先保留调试和启动相关引脚。";
        }
        if (id is "nxp.mk64f12" or "nxp.mkl26z4")

        {
            return "Kinetis 由 CPU 型号宏及 fsl_device_registers.h 选择寄存器。检查 SIM 的 PORT 时钟门控，再按封装表设置 PORT_PCR_MUX，"
                            + "GPIO 方向与数据寄存器单独配置。串口、定时器按具体模块的时钟源和分频计算。"
                            + "保留启动文件和链接脚本在 0x400 放置的 Flash 配置字段及原始默认值，避免普通常量段与配置区重叠。核对启动向量和实际 IRQ 名。";
        }
        if (id is "microchip.samd21" or "microchip.samd51")

        {
            return "SAMD 用 sam.h 和准确的器件宏选中头文件，保留厂商 GCC 启动代码。"
                            + (id == "microchip.samd21" ? "D21 分别检查 PM 总线掩码与 GCLK 的 CLKCTRL 通道选择。"
                                : "D51 分别检查 MCLK 总线掩码与 GCLK 的 PCHCTRL 外设通道。")
                            + "按模块要求等待同步完成并设置超时。分配 SERCOM 前核对实例、PAD、PORT 复用及封装引脚，"
                            + "更新 PMUX 时保留同一字节中相邻引脚的字段。切换时钟后复核系统频率变量与串口时钟来源。";
        }
        if (Matches(id, "studiox.stm32"))

        {
            return "STM32 的 CMSIS 基础模板按子系列与器件宏选择原厂启动文件和寄存器头。检查当前系统源设定的时钟源、"
                            + "RCC 分频和电源配置，逐项确认目标外设的总线时钟、复位及独立时钟选择。按封装表核对复用编号与调试脚占用。"
                            + "使用 DMA 前确认缓冲区所在的存储区可达。目标若启用了数据缓存，还需核实缓冲区对齐及缓存维护。";
        }
        return null;
    }

    private static bool Matches(string id, string prefix) => id.StartsWith(prefix, StringComparison.Ordinal);
}
