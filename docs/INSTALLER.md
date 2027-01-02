# Windows 安装与升级

版本从 `Directory.Build.props` 的 `ProductVersion` 读取；独立 IDE 当前源码与安装器目标版本为 **0.2.6.15**，可覆盖升级 0.2.6.14、0.2.6.13、0.2.6.12、0.2.6LTS、0.2.6.10、0.2.5.4B 及首版 0.1.0，与旧 VS Code 插件的 0.17 分开。关于窗口、欢迎页、状态栏、安装器、Windows 文件与程序集均使用 **0.2.6.15**。历史 `0.2.6LTS` 对应固定数字版本 `0.2.6.11`，数字相同时 LTS 名称高于无后缀版本；`0.2.6.15` 可覆盖升级这一历史版本。

## 构建

```powershell
.\tools\Prepare-InstallerCompiler.ps1
.\tools\Build.ps1
.\tools\Build-Installer.ps1
```

构建器固定使用 Inno Setup 7.1.0 x64，准备脚本检查下载 SHA-256 和 Pyrsys B.V. 的有效数字签名。只在开发机器准备安装编译器；最终用户不需要 Inno Setup、.NET、VS Code 或开发开发环境组件。

`Build-Installer.ps1` 调用自包含发布、检查工具和器件包、生成逐文件 SHA-256，再压缩生成安装器。完整版包含一个 EXE 和配套分卷 BIN，安装时须放在同一目录；轻量版通常为单个 EXE。默认输出 `artifacts/releases/<version>/`，包括安装器、SHA256SUMS.txt、使用说明、release.json 和单独的 device-packs。已成功发行的目录不允许覆盖。用户明确要求同版本修复发布时，保持产品版本，使用新的输出目录记录修复源码；仅在另有 Git 发布授权时创建新标签，不移动已有标签。

只有用户明确要求升级时才修改 `Directory.Build.props` 的产品版本。`Publish.ps1 -ReleaseVersion` 仅用于明确的发行构建；开发环境组件、器件包和插件版本分别管理，不随 IDE 版本强行改变。不要修改已经发行的开发环境组件版本内容，因为工程会锁定其指纹。

`Publish.ps1` 和 `Build-Installer.ps1` 支持 `-ExcludePlugins`：不构建或附带示例插件，保留插件宿主与通用扩展接口。已有 Payload 使用该参数时安装构建器会拒绝带有 `runtime/plugins` 的目录。安装器不会安装、更新或删除用户数据目录中的插件。

## 本机增量更新

维护本机开发安装时，在源码根目录使用 PowerShell 7。默认读取当前用户的安装记录，也可以用 `-InstallDirectory` 指定已有安装的绝对路径。

| 操作 | 命令 |
| --- | --- |
| 生成并查看差异，保持当前安装不变 | `pwsh -NoProfile -File tools/Update-Local.ps1` |
| 退出 IDE 后直接应用上次预览的补丁，跳过重新发布 | `pwsh -NoProfile -File tools/Update-Local.ps1 -ApplyPrepared` |
| 保存工作、退出 IDE 和相关宿主后，生成并应用 | `pwsh -NoProfile -File tools/Update-Local.ps1 -Apply` |
| 异常断电或更新器被中断后，单独恢复原版 | `pwsh -NoProfile -File tools/Update-Local.ps1 -Recover` |

开发机需要 Git 和 .NET 10 SDK。脚本发布自包含的桌面程序、MCP 命令行、插件宿主和独立更新器。仅把实际变化的第一方程序集、指定文档与发行信息打入 `.mcupdate`，按内容去重。预览结束会打印直接应用该补丁的命令，无需再编译。工作区 `.artifacts/local-update/` 保留最近两份补丁及其更新器。无变化时跳过写入和修订号递增。

仅支持已有完整发行清单的同产品版本、同发行类型、同一安装基线。每次成功递增 `release.json` 中的 `localRevision`，产品版本不变。新增或移除模块、改变运行时或第三方依赖、跨产品版本升级请走完整安装器。更新范围排除开发工具、器件包、插件内容、用户设置、工程和工程锁。不会强制终止正在工作的进程。

更新器在安装目录的 `.studiox-update` 中准备备份和待替换文件，写入恢复标记后逐项替换，最后更新发行文件清单。用临时数据目录运行桌面启动自检，要求 90 秒内正常退出，收到预期自检结果及深浅两套主题图像。失败自动恢复并核对原始摘要。进程中断后请保留该目录和原用户密钥，下次 `-Apply` 会先恢复，也可直接使用 `-Recover`。遇到无法确认的外部改动会保留现场并报错，禁止手动删除标记后混用模块。

本机补丁由当前 Windows 用户的本机密钥签发，密钥保存在 `%LOCALAPPDATA%\MCUStudioX\updates`，由 Windows 数据保护功能加密。本机补丁仅供本机使用，不要分发或把密钥打进安装包。

## IDE 在线更新

在 **帮助 → 检查 IDE 更新** 打开中央标签页。默认正常启动 15 秒后检查，成功后 24 小时内跳过自动请求，失败后至少间隔 6 小时。可关闭自动检查，自动下载默认关闭。手动检查不受间隔限制。可切换标签继续工作，下载可以取消。下载完成后，点击 **重启并更新**，确认工程操作、调试与设备会话都已结束，再按正常退出流程处理未保存文档和配置草稿。取消退出会取消本次重启。下次打开更新页可以查看上次结果。

IDE 仅请求固定的 [预发布目录](https://raw.githubusercontent.com/XieJunHui9566/MCU-StudioX/main/updates/preview.json) 和同目录下以摘要命名的补丁，不提交工程、设备、安装路径或组件清单。更新目录使用现有发行公钥和专用协议前缀验签，同时验证有效期及目录序号。离线、验签失败或目录过期不影响正常编辑与构建。已下载的补丁在签名目录有效期内可离线重启安装。

在线包限定 win-x64、同产品版本且核心内容匹配的安装。三个宿主的可执行文件、依赖与运行配置参与匹配，只允许更新既有第一方 DLL。个人组件、开发工具、器件包、插件内容和工程均排除在外。在线修订号由发行方分配，本机修订号逐次递增。独立更新进程从已校验的自包含 CLI 准备，等待原桌面真正退出，再次验证签名、补丁和基线后，在本机生成事务所需的发行信息。启动验证失败会先还原旧版，确认原文件一致后才重新打开。断电或文件被外部修改导致恢复未完成时请保留恢复标记，使用上面的恢复命令。

### 自动生成、签发和发布

在 Windows x64 发行机使用 PowerShell 7.6、Git 和项目指定的 .NET 10 SDK。先审查用于发布的本地提交及公开仓库 `origin/main`。两者可以有不同的历史。发布程序只向公开的 `main` 增加补丁和签名目录。请勿把本机开发分支推到公开仓库。

```powershell
# 在仓库根目录运行。$keyFile 指向仓库外、由当前 Windows 用户保护的发行密钥。
$job = Join-Path $PWD '.artifacts/ide-update-candidate'
git fetch --no-tags origin main
./tools/Invoke-IdeUpdateRelease.ps1 -OutputDirectory $job -EncryptedKeyFile $keyFile -Module StudioX.Application.dll

# 先核对 audit-*/preview/plan.json、补丁和隔离验收记录。取得发布授权后再运行。
./tools/Invoke-IdeUpdateRelease.ps1 -OutputDirectory $job -Resume -Publish
```

- 默认读取 `HEAD` 和当前用户注册的安装目录。可用 `-SourceCommit` 指定已审核的完整提交号，`-BaselineDirectory` 可传入多个只读旧版目录。应保留仍需支持的各个程序基线，省略其中一项会拒绝发布。同一基线的相同补丁会合并。目录序号及程序修订号根据上一份签名目录和安装记录递增，产品版本不变。
- 程序内容只来自指定提交的独立自包含构建。默认选取所有有变化的允许模块。示例的 `-Module` 仅更新应用层，会同时处理各宿主内该模块的所有变化副本。缩小范围前需确认模块间接口兼容。工具会核对归档、程序集标识、嵌入资源、敏感路径和构建摘要。缺少原有资源时停止签发，不能用本机组件补齐公开包。
- 第一次运行生成 `catalog/`，用发行公钥验签，再对每个基线用隔离副本做启动失败回滚和正常更新。仅加 `-Resume` 可重新验收。签名目录默认有效 30 天，`-ValidDays` 最长 45 天，到期前须重新签发。只有 `catalog/` 内已核对的 `<sha256>.mcupdate` 与 `preview.json` 可以公开，任务文件、密钥、工程、构建目录和验收记录都留在本机。
- `-Publish` 用独立裸仓库先发布补丁，经 HTTPS 回读校验后再发布目录，等待 IDE 固定地址刷新。再由 IDE 下载服务从公网验签并下载，验证实际获取的目录序号、修订和补丁摘要。遇到网络中断可用同一任务和原签名重试，远端有其他变更时停止。发布后验收失败不会重写公开历史。
- 隔离验收使用独立父进程和更新进程完成退出交接，调用实际更新事务和自包含桌面的后台启动检查。第一次独占副本入口，验证 Windows 拒绝启动后能恢复原文件并重启旧版。第二次正常更新并重启，检查程序摘要、修订、缓存和模拟工具链、插件、器件包、设置及工程文件。验收不关闭正式 IDE，也不操作用户窗口。

需要分机签发时，可分别使用 `Build-IdeUpdateCore.ps1`、`StudioX.Updater.exe create-online`、`New-IdeUpdateCatalog.ps1` 和 `Publish-IdeUpdate.ps1`。审核 JSON 数组的每项须含 `baseline`、`package` 两个绝对路径、`sourceCommit` 完整提交号、`sha256` 小写摘要和 `notes` 公开说明。首次创建空目录使用签发脚本的 `-Empty`。发布机无需发行私钥。

## 安装语义

发布脚本支持 `-DistributionProfile full|light`，默认 full。两种版本保留相同自包含 IDE、器件包、内置插件、clangd、Git 和独立宿主；完整版预装所有当前开发工具，轻量版不含 MCU/HDL/PC 开发环境组件和独立下载运行环境。完整安装器为 `MCU-StudioX-<version>-win-x64-Setup.exe`，轻量安装器为 `MCU-StudioX-<version>-win-x64-Light-Setup.exe`。旧 base 参数及 `Publish-Base.ps1` 是 light 的兼容入口。

`Publish-Light.ps1 -OutputDirectory <新目录>` 可直接生成轻量目录。`Build-Installer.ps1 -PayloadDirectory <目录> -DistributionProfile light -OutputDirectory <新目录>` 核对载荷配置后打包；配置不符或轻量目录带工具时拒绝。`-DistributionCatalogDirectory` 可带入校验过的离线工具/插件/组件目录；不会自动安装条目或启用插件。两种版本都支持“导入开发环境组件…”导入 `.mcutoolchain`，旧 `.studioxtools` 格式 1 仍受支持。流程及验证边界见 [产品工作流](PRODUCT_WORKFLOWS.md)。

- Windows 10/11 x64，按当前用户安装；默认 `%LOCALAPPDATA%\Programs\MCU StudioX`，可选择位置。
- 创建开始菜单的 IDE、器件包、使用说明和卸载入口，可选桌面快捷方式。
- 永久 AppId：`{B8050FBC-2DE2-43F4-B839-F0E90522E671}`。后续版本必须保留此值，否则无法正常识别旧版本。
- 新版安装包直接覆盖升级，同版本可以修复。比较版本后拒绝降级。升级禁止改变安装目录；迁移时先卸载再安装。
- 完整版和轻量版在同一安装位置互换，程序文件按正常升级处理。工具按 `ID/版本` 整个目录保留；只有目录不存在时才安装预装版本。损坏、内容不同或不完整的已有目录也不会被合并或覆盖，应进入 IDE 的“工具校验与修复”。后来导入的版本、恢复目录、工程版本与内容锁保持不变。
- 预装及后来导入的开发工具、旧 HDL/STC 下载运行环境由组件管理负责，卸载 IDE 不删除它们。目的地运行目录或组件路径含目录链接时拒绝安装，避免写入别处。
- IDE 运行期间保留 `MCUStudioX.Desktop.InstallLock` 命名互斥量，安装器要求先关闭 IDE；不强杀有未保存修改的窗口。
- 支持离线安装器、开发机本地增量更新和 IDE 内在线更新。无需常驻系统服务。
- 不修改全局 PATH、不安装 USB 驱动、不关联 `.mcupack` 默认打开程序、不修改用户工程。

## 数据和器件包

用户数据保存在 `%LOCALAPPDATA%\MCUStudioX`，包括主题、背景配置、编辑器设置、最近工程和已导入器件包。安装器不访问这些文件；卸载仅删除当前安装记录的程序文件，没有递归清空安装目录的规则。工程仍位于用户选择的位置。

为迁移旧安装器对工具文件的卸载所有权，新安装使用 `UninstallLogMode=overwrite`，组件文件使用 `uninsneveruninstall`。旧完整版升级到轻量版后再卸载，旧工具文件也会保留。该方式会让已从新载荷移除的历史程序文件不再被新卸载记录管理，卸载后可能留下这些文件；本轮不递归清理它们。规则依据 [Inno Setup UninstallLogMode](https://jrsoftware.org/ishelp/topic_setup_uninstalllogmode.htm) 和 [Files flags](https://jrsoftware.org/ishelp/topic_filessection.htm)。

随附 `.mcupack` 按厂商位于安装目录的 `device-packs/` 下；另在发行输出目录保存一份，便于单独发送或更新。0.2.2 安装包收录 STM32、AGM、WCH、Puya、GigaDevice、STC 和 Raspberry Pi 的当前包，具体清单及 SHA-256 见 `device-packs/index.json`。器件包版本独立于 IDE 版本；各型号的实板验收范围见对应文档。

本机完整环境安装包还须核对实际安装目录及用户仓库，不能只收集默认发行目录。以已安装组件清单和文件指纹为准，保留用户实际安装的器件包版本、独立 `zephyr-device-packs/` 目录，以及预装和用户插件。Zephyr 专用包在首次选择工程时由同一后台入口导入独立仓库，不混入普通器件包清单。同 ID 插件按现有管理器的版本选择规则预装，原始版本归档单独随包保存；插件信任仍按用户和内容指纹管理，不复制账户密钥或插件私人数据。本次个人环境包按用户要求排除 ESP-IDF 6.x，保留 5.5.4；器件包本身不因依赖被排除的 SDK 而丢弃。此个人快照不把独立研发候选提升为已安装或已验收版本。

本机 Local-Full 安装器的 `[Files] Check` 回调可能在 `PrepareToInstall` 前执行。用户组件目录快照尚未创建时，`ShouldInstallLocalUserDirectory` 必须显式返回 `True`；不得调用空 `TStringList` 的 `IndexOf`。正式复制前仍由 `PrepareToInstall` 一次性保存已存在目录，后续整目录保留，不能在每个文件的回调中重新读取目录是否存在。做隔离检查时可替换产品身份、互斥量和用户组件根目录，并关闭压缩，保持安装脚本及完整载荷一致。

完整版预装 Windows PC C/C++ 开发环境组件和 ESP-IDF 5.5.4。两种版本都随附六个 ESP32 系列器件包。轻量版导入对应开发环境组件后使用共享 SDK，不向每个工程复制。

## 验证

`tools/Test-Installer.ps1 -Installer <setup.exe> -OutputDirectory <new-directory>` 使用同 AppId 的 0.1.0 模拟旧安装，验证覆盖升级、同版本修复、降级拒绝、运行中拒绝、目录更换拒绝、逐文件完整性、自包含桌面启动和卸载保留数据。目标版本从安装器读取，可用 `-PreviousVersion` 指定模拟旧版本。如果当前用户已经安装了正式产品，必须传入 `-PayloadDirectory <完整发行目录>`：测试以相同安装脚本及完整 Payload 编译唯一测试 AppId 的安装器，不修改正式安装和卸载项。无后缀、A..Z 按顺序排列，数字部分优先比较；字母版本额外验证相同数字版本的降级拦截。

正式分发 EXE 的来宾工作流由 `tools/acceptance/Test-ShippingInstaller.ps1` 验证，采用明确的输入清单、指定 VMware 来宾和私有目录；发现已有产品安装即停止。当前矩阵覆盖 0.2.6.10 轻量首装、离线 ARM 选装、首个工程 WPF 引导、完整/轻量切换、同版本修复、安装保护、卸载保留，以及实际 0.2.5.4B 完整版升级到 0.2.6.10。ARM 与 ESP32-C3 构建调用安装目录中的真实程序集和工具，不依赖工作区编译出的产品核心；验证程序自身为独立自包含程序。

`Start-ShippingInstallerGuest.ps1` 在 Windows PowerShell 5.1 下从共享目录核对 SHA-256 后复制到来宾磁盘运行，保存已完成阶段并接收宿主的续跑或清理请求。`Verify-ShippingInstallerEvidence.ps1` 在宿主逐文件核验回传 ZIP 的清单、哈希、阶段结果、程序集来源、构建和数据保留证据；通过后才能发送匹配该 ZIP 哈希的清理请求。来宾 ZIP 已删除时仍可通过宿主保留证据继续清理，不覆盖旧证据或重复计算已删除字节。这套入口需要明确准备的计划与载荷清单，不作为普通用户的安装步骤。

2026-10-05 上述 14 阶段已在指定 Windows 11 来宾全部通过，234 个证据文件经宿主独立 SHA-256 核验，8 份安装服务报告和 16 份保留报告均通过。F407、F103 与 ESP32-C3 首次构建实际编译；升级后的旧工程再次执行配置和增量构建，Ninja 报告无需重编。三项安装保护已核对原始拒绝原因，持久 PATH 与所检查的开发环境变量保持一致。证据和范围见 [P0 验收说明](P0_ACCEPTANCE.md)。

## 分发状态

`tools/Test-DistributionProfiles.ps1 -OutputDirectory <新目录> -DesktopExe <实际桌面EXE>` 用相同安装脚本、唯一测试 AppId 和微型工具载荷检查完整/轻量互换、组件整目录保留、不完整版本、目录链接拒绝、卸载和旧卸载所有权迁移。不会执行测试工具；正式安装及其注册项保持不变。`Test-DistributionPayloads.ps1` 对真实发行目录核对共同文件、器件包、组件清单及轻量版裁剪边界；轻量启动另行验证。0.2.6.10 以完整和轻量两种安装包发行，验证记录随 GitHub Release 提供。

完整 Payload 的隔离验收可加 `-NoCompression`，避免重复压缩 SDK；测试安装器使用旁置数据文件，仍验证相同安装逻辑和逐文件哈希，不能作为正式发行包上传。正式安装包保持默认压缩。旁置文件处理参照 [Inno Setup DiskSpanning](https://jrsoftware.org/ishelp/topic_setup_diskspanning.htm)。

目前未配置产品代码签名证书，成品安装包为未签名文件；SHA-256 可检查传输完整性，不能代替发布者数字签名。

现有 `runtime/THIRD-PARTY-NOTICES.txt` 明确记录：开发环境组件来自本地既有发行副本，公开发行前还需要归档供应商的对应源码及再分发材料，尤其 AGM 修改版 GCC/OpenOCD。安装包保留现有许可证和来源记录，但制作安装器不等于补齐这些材料，也没有生成或冒充供应商源码承诺。正式对外分发前需补齐对应材料。

安装器参考：[Inno Setup 官方下载](https://jrsoftware.org/isdl.php)、[升级时保留 AppId](https://jrsoftware.org/isfaq.php)、[AppMutex](https://jrsoftware.org/ishelp/topic_setup_appmutex.htm)。

## 基础版首次工程

基础版用户先从新建工程页导入或同步所需器件包，明确选型并创建工程，然后进入“工具 → 开发环境组件 → 准备工程开发环境组件”安装工程锁定的开发环境组件。发布流程可用 Publish-Base.ps1 准备基础 Payload；此入口不自动建立公共目录、下载 SDK 或升级 IDE。工作流和验证见 [准备工程开发环境组件](ON_DEMAND_TOOLS.md)。
