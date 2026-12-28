# 工具链隔离

Windows 发行版随 IDE 提供编译器、SDK、解释器和构建工具。工程记录组件版本和内容指纹。普通用户无需向系统 PATH 添加目录，也无需安装全局 Python、Java 或 Node。系统驱动、操作系统服务和用户主动选择的外部程序有各自的依赖。

## 启动与存储

- 短命令使用 `ProcessRunner`，语言服务、调试器和插件使用 `ToolProtocolProcess.Launch`。Git 凭据管理、伪终端和 Windows 离线工具使用同一份 `ToolProcessEnvironment`。工具路径必须为绝对路径。启动环境从空集合构建，包含系统基础项和当前后端声明的组件目录、SDK 变量及参数。禁止把调用者的环境或 PATH 拼回来。
- `ToolWorkspace` 在应用数据目录的 `tool-sessions` 下为每次调用创建独立目录。HOME、用户配置、临时文件、Python 缓存、NuGet、.NET CLI 和 PowerShell 分析缓存随进程释放。下次启动仅回收标记匹配且可取得独占租约的会话。工具使用锁位于用户本地应用数据目录的 `MCUStudioX/locks/toolsets`，不同 TEMP 及不同数据目录的实例共用。升级维护前应关闭沿用旧临时锁目录的 IDE。
- 构建产物、工程 SDK 状态和可复用的 Arduino 副本保留在工程构建区或应用数据目录。PIC Java 通过 `PicJavaRuntime` 指定用户、日志和临时目录。发现发行目录新增文件时保留诊断，禁止通过改写发行清单或放宽校验修复。
- CMake 配置统一关闭[用户包注册表查找](https://cmake.org/cmake/help/latest/variable/CMAKE_FIND_USE_PACKAGE_REGISTRY.html)、系统包注册表查找和[包注册表导出](https://cmake.org/cmake/help/latest/variable/CMAKE_EXPORT_NO_PACKAGE_REGISTRY.html)。MX251 的构建复用依据实际传入的稳定配置计算，排除临时租约。
- Git 使用内置程序，忽略系统和用户全局配置。工程终端仅额外提供系统命令解释器。仓库配置、用户明确发起的凭据管理和交互式命令仍可产生持久效果。STC 只检查明确保存的路径与内置运行时。AG32 的外部交接只检查明确配置的绝对路径。

## Windows 权限边界

启动方式按实际操作选择，同一组件的版本探测、编译和设备访问可以采用不同权限。隔离启动失败时保留原始错误，禁止提高权限重试。

| 操作 | Windows 权限及可写位置 |
| --- | --- |
| Yosys 预览、端口读取、AG32 原生映射，内置 STC 模块自检，SDCC 与 Ninja 单文件探测 | [AppContainer](https://learn.microsoft.com/en-us/windows/win32/secauthz/implementing-an-appcontainer)，不声明网络等额外能力。只对本次私有副本授予容器访问权。 |
| CMake、Ninja、GCC、MX251、SDCC、PIC、ESP、Arduino、Zephyr、AG32、Icarus、其他离线分析与探测 | [受限令牌](https://learn.microsoft.com/en-us/windows/win32/api/securitybaseapi/nf-securitybaseapi-createrestrictedtoken)和[低完整性级别](https://learn.microsoft.com/en-us/windows/win32/secauthz/mandatory-integrity-control)。IDE 为本次临时目录和指定的构建、缓存目录设置低完整性标签。 |
| clangd、插件、串口脚本、Git 图中的状态和历史等只读查询 | 低完整性。clangd 持久写入范围限于分析缓存下的 `.cache`，Git 查询关闭可选索引锁。插件通过宿主接口发起的操作仍由宿主判断。 |
| 烧录、上传、OpenOCD、硬件 GDB 和 MDB | 禁用非必要令牌特权，保留调用者完整性级别和驱动访问。设备授权、会话租约和固件检查仍独立生效。 |
| 显式 Git 写操作、交互登录、工程终端和用户选择的外部程序 | 保留当前用户权限。仓库钩子和用户命令可以修改用户可写文件。 |

### 执行和回收

Windows 隔离启动在执行首条指令前绑定 Job Object，只继承标准输入、输出和错误三个句柄。受限令牌进程使用独立桌面。父端以异步管道支持阻塞取消，子端保持普通同步标准流。

Yosys 在容器内查询短名时可能无法枚举上级目录。IDE 校验暂存路径和工具副本哈希后，在父进程用 [GetShortPathNameW](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-getshortpathnamew) 解析程序和工作目录。映射器按组件清单保留 Tcl 和数据布局。AG32 原生映射另外设置 [`abc.nocleanup`](https://github.com/YosysHQ/yosys/blob/main/passes/techmap/abc.cc)，让 ABC 在容器工作目录生成中间文件，避免再查询系统临时目录的短名。中间文件随会话一起回收。只取回约定的网表、端口或映射文件和日志。不会为了兼容性开放工程父目录或放宽已安装组件权限。没有可用短名的卷仍可能不兼容该版本的 Yosys。

普通构建使用 `ProcessRequest.WriteDirectories` 明确列出 IDE 管理的输出目录，只读任务传空数组。未设置该属性且未指定设备模式的通用进程接口仍按当前用户权限运行。禁止传入用户源码根目录、安装目录或任意来自工程的输出路径。ESP-IDF 在 Windows 使用工程副本。Arduino 首次查询为私有数据生成安装标识，编译时只开放构建缓存和产物目录，库更新使用独立权限。新增硬件入口必须显式传递 `RequiresDeviceAccess` 或设备会话的进程组。

设置目录标签前检查所有者、目录身份、路径链接和多重硬链接。相同目录身份的授权互斥。若当前用户拥有目录但缺少写入标签的权限，短暂为该用户添加 `WRITE_OWNER` 并在设置后还原访问规则，不更改所有者。正常退出、超时或取消时还原目录标签。卷必须支持所需的 Windows 权限操作。若 IDE 被强制终止或目录在执行期间遭到替换，持久输出区的标签可能未还原。应先检查受影响的构建或缓存目录，不应递归重置工程权限。

clangd 退出时，临时索引可能仍在等待最后一个文件句柄关闭，此时 Windows 可能返回拒绝访问。[Windows 文件删除说明](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-deletefilew)
仅在撤回写权限前，对这类短暂的文件访问失败做有限重试。每个输出目录共用最多 630 毫秒的退避等待，最多追加两次完整扫描。只有目录身份、重解析点和文件链接数全部通过检查后才还原标签。持续无法访问的文件仍会报告错误，文件名和后缀不构成豁免。

### 使用限制

低完整性可拦截对默认中完整性文件的写入，仍能读取部分用户文件、访问网络、写入其他已允许低完整性写入的位置。设备进程也保留常规用户写入能力。只打开可信工程、脚本和插件。Linux 预览使用环境隔离和系统基础程序目录，未实现以上 Windows 权限机制。

## 离线复验

以下参数交给 `StudioX.EnvironmentReliabilityValidation`，每次使用新的结果目录。

```text
--sandbox <output>
--output-close <output>
--appcontainer <runtime> <output>
--yosys <runtime> <output>
--sandbox-tools <runtime> <output> arm.gnu/1.0.0 stc.sdcc/1.0.0 espressif.idf/5.5.4 agm.pin-mapping/1.0.0 agm.logic/1.0.0
```

- `--sandbox` 检查宿主变量干扰、并发、启动失败和回收。
- `--output-close` 在 Windows 模拟关闭工程时仍有待删除的索引，验证撤权后受限进程无法写入、目录可重新授权、持续拒绝访问和多重硬链接仍会报错。
- `--appcontainer` 在 Windows 验证私有写入、外部拒写与内置工具自检。
- `--yosys` 在 Windows 使用中文路径工程生成真实网表，另测受限令牌越界写入、权限恢复、超时、取消、互斥和硬链接拒绝。
- `--sandbox-tools` 只运行指定组件的离线操作，并比较前后组件指纹。验证 AG32 时先指定引脚映射组件，再指定原生逻辑组件，使用随包的 `af_map.tcl` 对最小电路执行映射。版本探测、目标文件编译、仿真和完整工程验收需要分别记录。

维护者从源码构建 IDE 仍需 .NET SDK。运行时制作与 RT51 脚本通过 `Invoke-StudioXPrivateTool.ps1` 向子进程传递私有环境。制作 STM32 包时提供独立 Python 路径，另见 [STM32 系列制包](STM32_SERIES.md)。
