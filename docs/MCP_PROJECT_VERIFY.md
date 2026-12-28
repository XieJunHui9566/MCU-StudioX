# 工程编译与 RTL 验证

`project_verify` 只对当前绑定的工程工作。它沿用工程锁定的工具和 Build 授权。编辑器保存仍需独立的文件写入授权。拒绝保存、仍有未保存改动、授权期间工程变化时不启动编译。该工具不调用模型，不修改工程配置，不连接设备，也不自行重试。

| 参数 | 执行范围 |
| --- | --- |
| `{}` | 请求一次工程编译。对启用了自定义逻辑的 AG32 工程，原有联合构建仍然生效。 |
| `{"simulate":true}` | 仅在编译成功、产物存在且输入检查有效后，使用 AG32 当前配置运行 Icarus RTL 仿真。不支持 RTL 的工程会保留编译结果并报告验证未完成。 |

使用 `project_operation_status` 查看同一会话的阶段、耗时和有界输出。取消时向 `project_operation_cancel` 传入准确的 `operationId`，等待终态。准备、构建和仿真共用操作跟踪器及 20 分钟上限，仿真另受工程实际运行超时和仿真时长限制。

状态中的 `logPath` 来自已完成的工具报告。如果本次操作在发布日志前取消，磁盘上的上一轮日志仍然保留，但本会话的 `project_build_log` 会拒绝把它当作新日志。该工具固定读取当前后端的日志，不在多个目录中选择时间最新的文件。

| 工程 | 工程内日志 | 编译成功后核对的证据 |
| --- | --- | --- |
| 原生工程、CubeMX | `.build/studiox-build.log` | 工程与输入签名、当前报告中的镜像和已记录的符号文件哈希，AG32 另查映射或自定义逻辑镜像 |
| Arduino | `.build/arduino/latest/build.log` | 已存在的依赖锁、源码、库及固件凭据，包括 ESP32 多镜像 |
| PIC | `.build/pic/latest/build.log` | 源码、工具和 HEX、ELF 凭据 |
| Zephyr | `.build/zephyr/build.log` | 本次构建的源码与板级配置签名、ELF 哈希，仅在本次报告中生效 |

## 判断结果

只有 `project_verify` 返回 `failed`、输入仍有效且包含诊断时，内置 Agent 才会安排自动复验。修复包括应用编辑计划、写入源码、应用 AG32 引脚或连连看方案，以及修改逻辑工作流配置。同一批里可以连续修改并接着查询文件，批次结束后按原来的 `simulate` 选项复验一次。结果附在最后一次成功修改的 `automaticVerification` 中，查询结果保持独立。复验照常经过授权和输入检查，不会自动烧录。

`ag32_logic_workflow_settings` 同时写入构建和仿真配置时会先检查整组输入，再成组提交。如果第二份写入失败，工具会核对并恢复第一份文件。遇到并发改动则保留冲突供人工核对。只读查询或重复写入相同配置均返回 `changed=false`，不新增检查点。

每轮最多自动复验两次。首条诊断重复、用户补充指令、恢复检查点或改用单独构建与仿真流程会中止原复验安排。外部 MCP 客户端自行决定何时再次调用 `project_verify`。

内置 Agent 给模型的验证摘要省略 `build.log` 原文，保留 `diagnostics`、`build.LogPath` 和仿真摘要。需要更多上下文时可用 `project_build_log` 分页读取。写入和复验回执合计过长时，`writeReceiptTruncated` 与 `summaryTruncated` 标出省略项，优先保留结果状态和诊断。

只用顶层 `Success` 判断请求范围是否通过。`build.Success` 仅表示底层编译结果。未请求仿真时 `simulation.status` 为 `not_requested`，编译失败或输入失效导致仿真未运行时为 `skipped`。

| 顶层 status | 含义 |
| --- | --- |
| `passed` | 请求的离线步骤完成。若要求仿真，还需有可定位的 `$finish`、非零时长、信号变化和可用日志、波形。 |
| `failed` | 构建失败或仿真报错，包括工具退出码为零时输出的 `$error`。 |
| `timed_out` | 编译或仿真进程达到实际运行超时。 |
| `incomplete` | RTL 不可用、仿真达到时长上限、`$stop` 或缺少可核对的仿真完成证据。 |
| `stale` | 编辑器、工程、仿真输入、固件或构建凭据发生变化或无法核实，结果不能作为当前工程的验证。 |

拒绝授权、会话取消、操作总超时和工具启动前的异常沿用 MCP 错误通道。RTL 结果反映当前 testbench 的一次运行。即使正常结束，也没有证明设计覆盖率、板上行为或布局后时序。

建议断言失败时使用 `$fatal` 或 `$error`。工具也会识别 `TEST FAILED`、`ASSERT_FAIL` 和非零失败计数等常见文本标记，并区分 `FAILURES: 0`。自定义的普通打印文本无法保证都能被识别。编译或仿真结果过期时，先检查 `staleReason`，不要沿用嵌套字段 `build.Success` 判断整体成功。

## 定位问题

1. `project_build` 与 `project_verify` 共享 `diagnostics`。诊断包含 `severity`、`path`、`line`、`column` 和 `message`，缺失的位置信息为 null。诊断优先展示错误，构建日志只解析首尾各 128 Ki 字符，最多列出 8 条源码诊断，另附必要的阶段错误。检查 `diagnosticsTruncated` 和 `summaryTruncated`。
2. 用 `project_build_log` 分页阅读当前工程最近一次构建的原始日志。仿真单独保留 `simulation.LogPath` 和可用的 `simulation.VcdPath`，摘要包括结束位置、时间单位、前 16 条信号的位宽与变化数。仿真时长不足时先用 `ag32_logic_workflow_settings` 核对设置与 testbench 结束条件。
3. 按 `nextSteps` 用 `editor_read` 或 `project_read_file` 检查源码。发现原因后提出最小修复，按授权应用。只在输入已更新且授权允许时按原范围重新验证。没有新证据时停止重试并说明阻塞原因。

## 离线回归

单独验证 Zephyr 时运行 `StudioX.ProjectVerifyValidation --zephyr <runtime目录> <器件包根目录> <全新输出目录>`。需已有锁定的 Zephyr 组件和 `studiox.stm32f407` 0.1.3。验证程序新建 STM32F407ZG 工程，通过只授予 `Build` 的会话核对 ELF、工程输入及后端日志，不要求连接开发板。

`tools/StudioX.ProjectVerifyValidation` 需要四个参数，依次为包含 `stc.sdcc` 和 `hdl.iverilog` 的隔离运行时、含 `src/main.c` 的可编译 SDCC 夹具、支持自定义逻辑的 AG32 工程夹具、全新输出目录。可选的第五个参数为含 `arduino.avr` 的隔离运行时，用于新增 UNO 工程并验证源码变化、依赖锁丢失和残余日志。测试在工程副本上执行，通过真实 MCP 会话分别运行 SDCC 编译与 Icarus 仿真。无需硬件、模型服务或 Supra 许可。该回归不覆盖带许可的 AG32 联合布线。
