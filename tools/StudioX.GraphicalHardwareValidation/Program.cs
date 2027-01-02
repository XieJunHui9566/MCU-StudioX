using StudioX.Application;
using StudioX.Foundation;

if (args.Length < 1 || Directory.Exists(args[0]))

{
    throw new ArgumentException("Supply a new test directory, followed by optional read-only configuration samples.");
}
var root = Path.GetFullPath(args[0]);
var checks = 0;
void Check(bool expected, string name)
{
    if (!expected)
    {
        throw new InvalidOperationException(name);
    }
    Console.WriteLine("PASS " + name);
    checks++;
}

void Write(string relative, string text)
{
    var path = PathBoundary.Resolve(root, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text);
}

async Task RejectAsync(string path, string code)
{
    try
    {
        _ = await GraphicalHardwareService.AnalyzeAsync(root, path);
    }
    catch (StudioXException ex) when (ex.Code == code)
    {
        Check(true, code + " rejected");
        return;
    }
    throw new InvalidOperationException(path);
}

const string ioc = """
    Mcu.CPN=STM32F103C8T6
    Mcu.IP0=USART1
    Mcu.IP1=TIM2
    Mcu.IP2=SPI1
    PA9.Signal=USART1_TX
    PB9.Signal=GPIO_Output
    PB9.GPIO_Label=LED
    PC14-OSC32_IN.Signal=RCC_OSC32_IN
    Dma.USART1_TX.0.Instance=DMA1_Channel4
    NVIC.USART1_IRQn=true\:1\:0\:false\:false
    NVIC.TIM2_IRQn=false\:1\:0
    RCC.SYSCLKFreq_VALUE=72000000
    RCC.APB1Freq_Value=36000000
    USART1.BaudRate=115200
    USART1.Parity=PARITY_NONE
    TIM2.Prescaler=71
    TIM2.Period=999
    PA10.Signal=USART1_RX
    """;
Write("测试.ioc", ioc);
Write("Core/Src/main.c", """
    // MX_SPI1_Init();
    /* hspi1
       SPI1_IRQHandler(); */
    printf("hspi1");
    UART_HandleTypeDef huart1;
    void MX_USART1_UART_Init(void) {}
    void USART1_IRQHandler(void) {}
    void app(void) {
        HAL_GPIO_WritePin(GPIOB, GPIO_PIN_9, 0);
        LED_Pin;
        HAL_UART_Transmit(&huart1, buf, 10, 100);
        HAL_Delay(1000);
        hspi10;
        GPIO_InitStruct.Pin = GPIO_PIN_10;
        GPIO_InitStruct.Mode = GPIO_MODE_AF_PP;
        HAL_GPIO_Init(GPIOA, &GPIO_InitStruct);
    }
    """);
Write(".build/main.c", "SPI1_IRQHandler();");
Write("Drivers/usart.c", "hspi1;");
var saved = await GraphicalHardwareService.ReadConfigurationAsync(root, "测试.ioc");
Check(saved.Resources.All(r => r.Locations.Count == 0), "quick read skips source scan");
Check(saved.Find("huart1").Single() is { Name: "USART1", Value: var settings } && settings.Contains("115200"), "handle to peripheral parameters");
Check(saved.Find("huart1").Single().Value.Contains("PA9 TX、PA10 RX"), "handle reports configured pins");
Check(saved.Find("PC14").Single().Value == "RCC_OSC32_IN", "dedicated oscillator pin name");
Check(saved.Find("DMA1_Channel4").Single().Value == "USART1_TX", "DMA mapping");
Check(saved.Resources.Count(r => r.Kind == "中断") == 1, "disabled interrupt excluded");
Check(saved.Find("SYSCLK").Single() is { Line: 12, Value: "72 MHz" }, "clock with source line");
var current = await GraphicalHardwareService.AnalyzeAsync(root, "测试.ioc", ioc);
var uart = current.Find("huart1").Single();
Check(uart.Locations.Select(l => l.Line).SequenceEqual([5, 6, 7, 11]) && uart.Locations.All(l => l.Path == "Core/Src/main.c"),
    "handle, init, IRQ and call navigation");
Check(current.Find("SPI1").Single().Locations.Count == 0, "no comments, strings, generated directories or longer identifier hits");
Check(current.Find("LED_Pin").Single().Locations.Count == 2 && current.Find("PA9").Single().Locations.Count == 0, "pin and GPIO port match");
Check(current.Find("PA10").Single().Locations.Single() is { Symbol: "GPIO_PIN_10", Line: 14 }, "CubeMX split pin and port initializer");
Check(current.Impacts.Count == 0, "unchanged configuration");
Write("测试.ioc", ioc.Replace("Mcu.IP0=USART1", "Mcu.IP0=USART3").Replace("PA9.Signal=USART1_TX", "PA9.Signal=GPIO_Output")
    .Replace("72000000", "64000000"));
var updated = await GraphicalHardwareService.AnalyzeAsync(root, "测试.ioc", ioc);
Check(updated.Impacts.Any(c => c is { Name: "PA9", Potential: false } && c.Description.Contains("USART1_TX")), "pin reassignment");
Check(updated.Impacts.Any(c => c is { Name: "USART1", Potential: true } && c.Locations.Any(l => l.Symbol == "huart1")), "removed peripheral references");
Check(updated.Impacts.Any(c => c.Potential && c.Description.Contains("TIM2") && c.Locations.Any(l => l.Symbol == "HAL_Delay")),
    "clock change flags delay and timer for review");
Write("compact.ioc", "USART1.BaudRate=9600\nPA9.Signal=USART1_TX");
var compact = await GraphicalHardwareService.ReadConfigurationAsync(root, "compact.ioc");
Check(compact.Find("huart1").Single().Value.Contains("9600") && updated.Find("huart1").Count == 0,
    "explicit IP list takes precedence over residual settings");
Write("project.ATWP", """
    <Root><PINInfo><PinSub pinname="PA1" signalname="GPIO_Output"/></PINInfo>
    <ClockConfiguration><apb1div>2</apb1div></ClockConfiguration><NVIC><SysTick_Handler>1;15;0;0;0</SysTick_Handler></NVIC></Root>
    """);
var at = await GraphicalHardwareService.AnalyzeAsync(root, "project.ATWP");
Check(at.Find("PA1").Count == 1 && at.Find("apb1div").Single().Value == "2" && at.Find("SysTick_Handler").Count == 1, "Work Bench explicit fields only");
Write("board.gdc", """
    FileVersion=1
    [<PeriandPinContent>]
    PINOUT.PERIPHERAL.NODE.USART0.Mode=Asynchronous
    PIN.PA9.Signal=USART0_TX
    [<ClockContent>]
    RCU.PLLN=*108
    [<DMAConfigContent>]
    DMA.ADC0.DMA0_CH0.DMA Request=ADC0
    [<NVICConfigContent>]
    NVIC.System Tick Timer##Enabled=true
    [<ProjectManagerSettingContent>]
    PIN.PA9.Signal=IRRELEVANT
    """);
var gd = await GraphicalHardwareService.AnalyzeAsync(root, "board.gdc");
Check(gd.Resources.Count == 5 && gd.Find("PA9").Single().Value == "USART0_TX" && gd.Find("DMA0_CH0").Single().Value == "ADC0",
    "GD32 section boundaries");
Write("probe.pysprj", """{"version":6,"chip":"PY32F031F18P6","ramSize":"0x2000","flashSize":"0x10000"}""");
var py = await GraphicalHardwareService.AnalyzeAsync(root, "probe.pysprj");
Check(py.Resources.Count == 0 && py.Warnings.Count != 0, "unknown PY32 pin mappings remain unknown");
Write("unsafe.atwp", """<!DOCTYPE Root [<!ENTITY test "unsafe">]><Root/>""");
await RejectAsync("unsafe.atwp", "GRAPHICAL_CONFIG");
await RejectAsync("../other.ioc", "PATH_UNSAFE");
Write("duplicate.ioc", "PA9.Signal=A\nPA9.Signal=B\n");
await RejectAsync("duplicate.ioc", "GRAPHICAL_CONFIG");
using (var stop = new CancellationTokenSource())
{
    stop.Cancel();
    try
    {
        _ = await GraphicalHardwareService.AnalyzeAsync(root, "测试.ioc", token: stop.Token);
        throw new InvalidOperationException();
    }
    catch (OperationCanceledException)
    {
        Check(true, "cancelled scan");
    }
}
foreach (var path in args.Skip(1))
{
    var report = await GraphicalHardwareService.AnalyzeAsync(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileName(path));
    var counts = string.Join(", ", report.Resources.GroupBy(r => r.Kind).Select(g => g.Key + "=" + g.Count()));
    var limited = Path.GetExtension(path).Equals(".pysprj", StringComparison.OrdinalIgnoreCase);
    Check(limited ? report.Warnings.Count > 0 : report.Resources.Any(r => r.Locations.Count > 0),
        $"{Path.GetFileName(path)} {counts} sourceLinks={report.Resources.Sum(r => r.Locations.Count)}, warnings={report.Warnings.Count}");
}
Console.WriteLine($"PASS {checks} checks");
