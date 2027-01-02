# MDK 工程配套的 CMSIS GCC 头

`cmsis_gcc.h` 为 Arm CMSIS Core(M) 的 GCC 适配层，文件版本 V5.0.4，日期 2018-04-09。原始来源为 [STM32CubeF1 v1.8.7](https://github.com/STMicroelectronics/STM32CubeF1/tree/v1.8.7/Drivers/CMSIS/Include)，取自已核对的 StudioX 器件包 `studiox.stm32f103` 0.1.3 的 `sdk/cmsis-core`。该目录也包含与所支持 MDK 工程相同的 Cortex-M4 头。保留文件版权声明及随附的 [Apache 2.0 许可文本](CMSIS-LICENSE.txt)。

仓库采用 LF 换行。构建时在私有目录恢复原文件的 CRLF 换行，避免改写用户工程。两份原始文件的 SHA-256 如下。

| 文件 | SHA-256 |
| --- | --- |
| `cmsis_gcc.h` | `8C16D51F7884A9FC07C5CBE6F2BCD24E5E092DDC519F71D36740C2D2E2FF6A27` |
| `CMSIS-LICENSE.txt` | `E03BA41D7FAB20700769FE4118BAB50D800CB74F990353A05D2F5FFF1C228363` |

仅在全部包含目录均缺少 `cmsis_gcc.h` 且工程中 `cmsis_compiler.h`、`cmsis_version.h`、`core_cm4.h` 同目录匹配时启用。用于核对的 LF 内容哈希见 [LegacyMdkCmsis.cs](../../LegacyMdkCmsis.cs)。
