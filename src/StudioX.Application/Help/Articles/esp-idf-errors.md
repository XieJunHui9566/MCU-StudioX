# ESP-IDF 常见配置与编译故障

## 新建后提示缺少 SDK
查看新建页的 ESP-IDF 版本和组件状态。IDE 优先选择已就绪版本。手动选择“组件未安装”可先离线建工程，编译前需要在“准备工程开发环境组件”中补齐工程锁定的版本。安装其他版本不会自动更改现有工程。

## 上次能编译，重新打开后提示缓存目录不一致
Windows 上的 IDF 在私有目录编译。旧版缓存若指向当前工程自己的私有目录，重新编译就会更新。私有目录丢失也可以直接编译。如果工程曾移动，提示仍指向其他工程，请在健康检查中预览并重建配置缓存，保留源码、`sdkconfig` 和版本锁。

## GCC 内部错误
遇到 `internal compiler error: Segmentation fault` 时，IDE 会在符合条件的单个 Xtensa 编译任务崩溃后串行续建一次。看最后的构建结果。若再次失败，请保留首条错误、崩溃所在文件、编译命令和完整构建日志。普通源码错误仍应按第一条编译诊断修复。

## Xtensa 动态配置冲突
典型诊断包含 `XTENSA_GNU_CONFIG`、`-dynconfig` 和 `pointed different files`。Windows 下把目标启动器文件名缩成 `XT34AB~1.EXE` 等 8.3 别名，会影响 Xtensa 的配置选择。
1. 使用已更新的 IDE 构建引擎，重新打开工程并编译。
2. 查看真实编译命令。目录可以是短路径，编译器文件名要完整。例如 ESP32-S3 可使用 `xtensa-esp-elf-gcc.exe` 配合 `-mdynconfig=xtensa_esp32s3.so`。
3. 到开发环境组件页校验所需 SDK 与工具。IDE 会隔离继承的相关环境变量，并在应用和 bootloader 配置中绑定同一组锁定工具。
4. 保留原始命令和配置日志，避免手工改 SDK 或生成的 Ninja 文件。

## Git 尚无首次提交
出现 `CMakeFiles/git-data/head-ref` 不存在，可能是刚初始化 Git 的工程还没有任何提交。当前构建处理会把这一状态交回 IDF 的版本选择逻辑：用户 `PROJECT_VER`、`version.txt`、`project(VERSION)` 继续有效，无版本来源时沿用 IDF 默认值 1。重新用更新后的引擎构建，无需为此删除 `.git` 或制造提交。

## “not a git repository” 提示
分发 SDK 不一定包含 Git 仓库，版本探测可能输出此信息。看它之后是否还有真正的配置或编译错误，不能只凭这一行判断整个开发环境组件损坏。最终退出码与首条实际错误决定本次结果。

## target、缓存和 sdkconfig
核对工程锁定 target 与日志一致，例如 S3 对应 `esp32s3`。不要拿其它芯片的 `sdkconfig` 和编译器混用。工具或环境变化时 IDE 重建原生 CMake 缓存，保留源码和 SDK 配置；第一次可能耗时较长。无法获得有效短路径时按错误提示选择受支持的存放路径。

## 哪里找完整日志
先查看 `.build/studiox-build.log`。在 Windows 上，构建失败时工程内 `.build/log` 可能仍是上次成功构建的内容。保留本次构建窗口中的原始输出，按首条实际 CMake 或编译器诊断定位问题。

## SDK 改动了工程输入
如果日志列出 `managed_components` 下被 SDK 移除的文件，请先核对依赖声明与锁文件，将已经停用的托管组件备份到工程外再编译。若自定义 `SDKCONFIG` 指向需要改写的 `.studiox` 文件，请保留原配置并使用工程根目录的 `sdkconfig`。IDE 不会替你删除依赖源码或覆盖工程元数据。

## 下载或串口问题
配置和编译成功后，下载还需要匹配的设备、COM 和 Flash 设置。先结束占用同一端口的终端或 MicroPython 会话，再执行专用 ESP 下载，并查看本次完整多映像写入结果。
