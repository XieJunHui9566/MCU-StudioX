# FreeRTOS Kernel V10.4.6 的 Cortex-M4F 移植层

文件取自 FreeRTOS 官方仓库的 [V10.4.6 发行版](https://github.com/FreeRTOS/FreeRTOS-Kernel/releases/tag/V10.4.6)，标签对象 `31e601deec53480ccbba3cddfaf6510e28994b69`，提交 `a4b28e35103d699edf074dfff4835921b481b301`。保留 Amazon 的原始版权声明和 [MIT 许可](LICENSE.md)。

[原始源码归档](https://codeload.github.com/FreeRTOS/FreeRTOS-Kernel/zip/a4b28e35103d699edf074dfff4835921b481b301) 的 SHA-256 为 `4A2E1F6C5218AA26A750F00F534B4A0AEBFD44285EEAB7D01BE702087470F85A`。下表为压缩包内原始文件的 SHA-256。仓库检出时 C 源码和头文件可使用 LF，生成时恢复上游 CRLF。

| 文件 | SHA-256 |
|---|---|
| [portable/GCC/ARM_CM4F/port.c](https://github.com/FreeRTOS/FreeRTOS-Kernel/blob/a4b28e35103d699edf074dfff4835921b481b301/portable/GCC/ARM_CM4F/port.c) | `8AA709759655B1711B28EA943B232A8C7F3DDBBB06F6C05F4328C681B223A734` |
| [portable/GCC/ARM_CM4F/portmacro.h](https://github.com/FreeRTOS/FreeRTOS-Kernel/blob/a4b28e35103d699edf074dfff4835921b481b301/portable/GCC/ARM_CM4F/portmacro.h) | `A0CC3996AB10E9DCE31B6665502E7A1328D134383D467B16E0AAB205A7B07CCB` |
| [LICENSE.md](https://github.com/FreeRTOS/FreeRTOS-Kernel/blob/a4b28e35103d699edf074dfff4835921b481b301/LICENSE.md) | `508A77D2E7B51D98ADEED32648AD124B7B30241A8E70B2E72C99F92D8E5874D1` |

[转换器](../../LegacyMdkFreeRtos.cs) 按 LF 规范化后的哈希匹配原版 [RVDS 端口](https://github.com/FreeRTOS/FreeRTOS-Kernel/tree/a4b28e35103d699edf074dfff4835921b481b301/portable/RVDS/ARM_CM4F) 与所需内核源码、头文件。确认目标为 Cortex-M4F 硬浮点和默认中断向量后，CMake 仅在构建目录生成配对的 GCC 源码、头文件与许可证，保留用户配置、定时器和 SysTick 路由。使用独立 SysTick 处理程序时须自行转发内核时钟。未确认匹配时保持原有构建路径和编译诊断。
