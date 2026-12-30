# NP 软件中心

NPDownloader 在教室 Windows 大屏默认打开「NP 软件」。NPEduTools 可在本机下载、安装、手动更新和卸载。学校管理员可保存 NPEduConsole 的 Windows x64 便携 ZIP。两条下载路径均无需连接学校 KV。原「学校维护」单独保留。

## 云端发行地址

标准构建从 R2 自定义域名直接读取两个公开目录。学校设备无需登录，也无需配置 S3 凭据或经学校 KV 转发。目录尚未上传或已撤下时，软件中心只显示现有的本机与内置来源。连接失败时仍提示网络问题。

运行中的同一清单检查会合并。发布站返回 HTTP 429 后，同一 HTTPS 源的后续请求暂缓，收到有效 `Retry-After` 时按它执行。客户端提示稍后再试，由用户发起下一次操作。本地安装、下载自内置资源和本机回执不依赖此状态。Cloudflare 侧规则见 [R2 下载防护](R2-DOWNLOAD-PROTECTION.md)。

| 软件 | 默认地址 |
| --- | --- |
| NPEduTools | [npedutools/software.json](https://storage.newfires.top/npedutools/software.json) |
| NPEduConsole | [npeduconsole/console-release.json](https://storage.newfires.top/npeduconsole/console-release.json) |

Tools 目录使用 `New-PilotCatalog.ps1` 的 `releases` 格式，包含四段版本、HTTPS 下载地址、SHA-256 和字节数。使用 `New-ReleaseBundle.ps1` 生成已签名的 Windows x64 包。向 R2 发布时，生成目录可使用 `-BaseUri https://storage.newfires.top/npedutools/`。构建过程把发行证书的公钥嵌入 NPDownloader 和 Worker。签名私钥留在发行端。

Console 目录须以 `console-release.json` 命名。清单与其声明的 Windows x64 ZIP 放在同一发行目录。软件下载时使用 HTTPS、核对 ZIP 的字节数和 SHA-256，并保留 Internet 来源标记。

需要独立试点或校方镜像时，可向 `New-DownloaderSetup.ps1` 或 `Publish-Downloader.ps1` 分别传入 `-SoftwareCatalogUri` 和 `-ConsoleReleaseManifestUri` 覆盖地址。给任一参数传空字符串，会在生成的配置中写入 `disabled` 以关闭该来源。安装升级时保留本机原配置。新版读取旧配置的空值时会采用默认 R2 地址，自定义地址和 `disabled` 按原值生效。离线组合仍可内置两款软件，云端目录在网络可用时提供后续更新。

### NPDownloader 自身更新

从「学校维护 → NPDownloader 更新」检查云端版本或选择本地签名升级 EXE。云端下载会核对发行签名、字节数、SHA-256 和 Windows 安装器签名，下载完还需要在主窗确认。确认时会重新读取发行状态。撤包、清单过期或网络不可用时，可回到本地入口。「核对原操作」按本机记录读取原编号，断网也能继续核对。同一未决操作可明确选择原包继续。

发行人员先用 `New-DownloaderUpgrade.ps1` 构建最终签名 EXE，再用与现有客户端内置公钥配对的发行证书生成单文件清单。

```powershell
./scripts/New-DownloaderUpgradeManifest.ps1 -UpgradeExe $upgradeExe -CodeSigningCertificate $codeSigningCertificate -Revision 1 -PublisherCertificate $publisherCertificate -OutputFile ./latest.json
```

把 EXE 上传到 `npdownloader/stable/releases/<四段版本>/<EXE 文件名>`，通过公开域名读回核对 SHA-256，最后发布 [npdownloader/stable/latest.json](https://storage.newfires.top/npdownloader/stable/latest.json)。为 `latest.json` 配置绕过边缘缓存及 `Cache-Control: no-store`。相同版本的 EXE 对象保持字节不变。清单默认有效 14 天，可用 `-ValidDays` 调整为 1 到 31 天。续期、更换版本和撤包都使用比历史值更大的 `-Revision`。撤包时用 `-Withdrawn` 替代 EXE 与代码签名证书参数，先发布撤包清单，再处理旧对象。发布私钥留在发行端，客户端只访问公开 HTTPS。学校离线分发仍可直接使用签名 EXE。

## 检查与修复 NPEduTools

Windows 登记与原安装目录可核实时，软件卡检查主程序、Host 和安装文件清单。缺失、为空或不可读时显示「安装异常」，点「查看详情」核对文件名。其他文件也可通过「更多 → 检查与修复…」主动核对。正常卸载仍沿用原有学校授权和 Windows 卸载器。

1. 先保存录课和自习，完整退出 NPEduTools，确认没有进行中的学校维护。
2. 使用与 Windows 登记的四段版本完全一致的内置包或软件目录包。断网时可选择同版签名 `.npupdate.zip`。其他版本仍走原有更新流程。软件中心先验签并按发行清单核对文件，文件一致时不会安装。
3. 核对异常时检查文件名、版本和来源，选择「修复安装」并按 Windows 提示授权。软件中心复查安装位置和包身份，在原目录运行同版完整安装器，不先卸载、不传入新的学校预设，不清理配对、录像、课程安排或用户设置。
4. 完成后按签名清单复核登记版本、目录和实际文件。结果待核对时先点「核对本机」，该操作不会再次安装。修复不恢复已经删除的个人数据。

### 卸载不完整时重新安装

若仅剩部分安装登记、程序目录被移除或新版的守护和维护组件缺失，选择「重新安装」。可用同版或新版签名包，支持软件目录、内置包和本地更新包。核对来源和版本后确认，按 Windows 提示授权，无需先卸载。已安装版本优先读取安装器登记，登记丢失时核对主程序和后台的文件版本。两者都不存在时显示原安装已移除。

重装只用于已退出的程序，不发起运行中交接，不传递新学校预设。发布者不符、目录冲突、路径不安全或学校维护未结束时停止。重装后重新核对登记和签名清单。学校自动维护继续使用严格的完整安装识别。

## Banjian 安装与发布准备

教室一体机用途依次展示 NPEduTools、Banjian 和 NPEduConsole。前两张使用相同尺寸的主卡，小窗口可纵向浏览。学校管理员用途仍以 NPEduConsole 为首，Banjian 显示为简洁的一行。

软件中心默认读取 R2 的 `banjian/preview/banjian-installer.json`。提供有效的签名目录后，卡片开放下载安装和更新。下载器用内置发行公钥验证清单，再核对 EXE 的大小、SHA-256、产品和四段文件版本。安装后核对 HKLM 64 位登记及程序和程序集的 SHA-256。安装到 `%ProgramFiles%\Banjian`，Windows 附件安全检查和管理员授权照常。班笺在使用中时先关闭对应窗口。中断或无法确认结果时，从卡片核对本机状态。

未安装且公开签名目录还没有可用发行件时，卡片的「获取预览版」打开官方 GitHub 发布页，用户下载后手动安装并刷新。已安装的电脑可以从卡片打开本机班笺。定向镜像和明确禁用的配置只使用原范围。发布流程如下。

1. 从 Banjian 的干净提交构建 Windows x64 安装包，保留同目录的 `banjian-release.json`。常规发行需有效的 Authenticode 签名和时间戳。经确认的无 Authenticode 预览包可以使用 `-UnsignedCandidate` 构建。
2. 用与 NPDownloader 内置公钥匹配的发行证书运行 `./scripts/New-BanjianInstallerManifest.ps1 -ReleaseDirectory $banjianOutput -PublisherCertificate $publisher`，得到 `banjian-installer.json` 和 `banjian-installer.json.sig`。为已核对的预览候选包生成清单时，显式加 `-AllowUnsignedPreview`。脚本仍会核对安装包身份、大小和散列。
3. 在 R2 的 `novark-newfires` 桶下使用独立的 `banjian/` 前缀，上传同一渠道目录内的版本化安装包和签名清单。通过 `storage.newfires.top` 完整回读并比对长度和 SHA-256。
4. 默认预览目录按兼容版本随客户端刷新生效。针对独立镜像，可在 `Publish-Downloader.ps1` 或 `New-DownloaderSetup.ps1` 传入固定 HTTPS `-BanjianInstallerManifestUri`，显式空值写成 `disabled`。保留上一版归档，按发行版 Downloader 验收。

## 现场操作

- 「仅下载安装包」验签后另存原安装器，保留 Windows 的 Internet 来源标记。相同路径的既有文件会保留。下载完成时，界面仍显示原有安装状态。
- 「安装内置版」「下载安装」和「更新」跳过 NPEduTools 安装向导，等待授权、安装和核对结果均显示在 NPDownloader 主窗。Windows 的管理员授权与安全检查照常执行。首装采用默认目录，更新沿用原登记目录。安装器退出后，软件中心核对 Windows 安装登记、签名清单和落盘文件。取消或失败后由用户明确选择是否重试。
- 断网时，在已安装的 NPEduTools 卡片选择「更多 → 从本地更新包安装…」，从 U 盘或本地磁盘选择发布方签名的 `.npupdate.zip`。界面显示当前版本、目标版本和文件名后，可拔掉 U 盘再确认安装。只接受更高版本。确认安装沿用 Windows 登记的原目录，不重新写入学校接入预设。Windows 安全检查、管理员确认和安装后验证照常执行。
- 「卸载」经本机确认后使用该安装登记的卸载器。安装或卸载涉及 Windows 授权时，使用正常提示。程序或后台仍占用时，请保存工作并从托盘完整退出。软件中心保留原安装器的守护检查。
- 软件目录离线时仍读取本机登记，并允许符合条件的本机打开与卸载。已运行的未登记便携副本或不完整的安装登记会提示现场核对。关闭中的便携文件不纳入安装盘点。

### 运行中更新 NPEduTools

在线更新和本地导入都先复核签名、目标版本和原安装目录。旧安装已登记交接协议且新版安装包带有对应标记时，软件中心传入 `/NPLOCALUPGRADE=1`。请在原教室桌面留意管理验证窗口。录课保存中、自习占用或验证未通过时，先处理提示再重试。旧版缺少协议时需要从托盘完整退出一次。直接双击支持交接的新版安装器也会检查原安装。旧安装器的行为不会随软件中心更新而改变。

软件中心先检查桌面与后台是否各有一个实例、路径是否属于原安装、是否位于当前会话。单边运行、重复实例、异目录副本或无法读取路径时先核对原桌面。安装器再核对进程账户和任务登记。新版可细分路径草稿、窗口、录制、自习和其他课堂操作占用。旧版仍可能仅报告忙碌。

同版修复和残损重装前仍需退出。签名清单发现文件不一致时，不能仅凭安装登记证明正在运行的文件及回滚条件都可靠。跨版更新成功后，软件中心在桌面与后台均可核实时查询目标版本。退出超时、释放检查或恢复失败且仍登记在原目录时，按原版本核对后台。后台响应不会将失败的更新改判为成功，也不会撤销安装器对会话或任务登记的警告。重新核对不会发起安装。

安装器的准备失败码 `7` 可能有多种原因。支持诊断的安装器在原安装登记的 `LastLocalUpgrade` 中只保留最近一次的随机请求编号和阶段码。软件中心仅匹配本次编号，忽略未知值。悬停结果标题可查看来源、版本、目录核对结果、协议和结果码。缺少回执时保留通用提示。诊断不参与授权或成功判定。

软件中心允许一套桌面、主 Host 和其直接子进程进入安装器复核。进程目录或会话不匹配、检测到多个主进程、无法核实进程时停止。维护助手还会核对工作进程的实际角色和账号，软件中心的预检查本身不授权停机。

软件中心先核对安装登记和已签名清单中的文件。更新前正在运行时，再通过当前 Windows 会话的已验证管道检查后台运行版本。若后台无响应或版本不符，可选择「重新核对后台」。它重新读取安装登记、文件和后台版本，不下载或执行安装包。安装器返回 `201` 时，即使后台稍后连通，仍须在原桌面核对启动状态与登录任务。「核对本机」只复核结果。

同一用户的普通软件中心连接提权后台时，Windows 可能拒绝访问控制管道。只有该错误才改用只读版本管道，仍核对服务进程、受保护的安装路径与会话。旧版不支持、回复无效或未能确认时，保留「重新核对后台」。交接后发现文件仍被占用时也会核对原版本，原版恢复不代表更新成功。

新版安装器分别报告文件占用或变化、原桌面未回应、准备时间过长、退出超时、恢复待核对。只有关联号匹配本次更新才采用具体原因。原桌面未回应时请先查看验证窗口，准备超时后需重新发起更新。若恢复待核对，请先检查维护记录，避免连续安装。

## 验证

单独检查 Tools 操作界面可使用 `NPDownloader.DesktopChecks.exe --tools-operations <新证据目录>`。测试使用隔离安装替身，不会停止真实后台。

`NPDownloader.Core.Tests` 覆盖签名、下载、损坏缓存重试、版本与落盘核对、取消和离线卸载。用例使用不执行的安装载荷与专用临时目录。真实首装、手动更新和卸载须在获准的隔离 Windows 环境走正常界面，并保留 Windows 安全检查。

`tests/Test-ConsoleDownloadHttps.ps1 -ReleaseDirectory <含清单与 ZIP 的发行目录> -OutputDirectory <新证据目录>` 使用回环 HTTPS 验证实际发行 ZIP、校验失败、取消和撤包。证书只在测试进程中按摘要校验，测试不会修改 Windows 信任存储。

`NPDownloader.Core.Tests.exe --self-upgrade-https localhost` 使用回环 HTTPS 核对 Downloader 自身更新的签名清单、截断和篡改下载、撤包及重放。用 `Test-DownloaderCloudUpgradeGuest.ps1` 在无已有 Downloader 状态的 Win10 来宾核对真实主窗和安装交接。联验使用专属测试证书及本机回环地址，结束后回收测试信任和安装。

## 离线组合安装包

NPDownloader 使用 Windows x64 和 .NET Framework 4.8。使用 `scripts/New-DownloaderSetup.ps1` 构建离线版。保留原命令的发布者证书、ISCC 路径和新输出目录，再同时指定 `-ToolsBundle` 和 `-ConsoleManifest`。构建输入为支持学校接入预填的 NPEduTools Windows x64 签名 `.npupdate.zip`，以及同目录的 NPEduConsole Windows x64 ZIP 和 `console-release.json`。构建时核对 Tools 包的签名和内部安装器散列，核对 Console ZIP 的长度和散列。产物文件名含 `-offline-setup.exe`，随附 SHA-256 和内置件版本记录。复用公开发布件时应从可信发布源取得原始清单和 ZIP。

安装 NPDownloader 后，在「NP 软件」里选择「安装内置版」或「保存内置 ZIP」。NPEduTools 走 Windows 安装器并复核安装登记和文件。已安装或安装状态不明时，不用内置版覆盖。NPEduConsole 保存后完整解压使用。两件都可在没有 GitHub 和软件目录连接时取得。后续更新从构建时指定的学校可访问 HTTPS 目录读取，内置版本始终单独标明。

### 安装与更新 NPEduConsole

NPEduConsole 仍提供固定的 `console-release.json` 和便携 ZIP。另由发行人员在同一份发布目录生成签名安装清单。目录中应已有同次构建的安装 EXE、ZIP 和 ZIP 清单。

```powershell
./scripts/New-ConsoleInstallerManifest.ps1 -ReleaseDirectory $consoleRelease -PublisherCertificate $publisherCertificate
```

生成的 `console-installer.json` 和 `console-installer.json.sig` 由 Downloader 内置公钥验证。清单包含四段 Windows 文件版本、安装 EXE 的长度和 SHA-256，以及同一构建的主程序 SHA-256。将安装 EXE 和安装清单两文件放在已有 `console-release.json` 的同一 HTTPS 目录。签名私钥留在发行端。若对 EXE 做 Windows Authenticode 签名，请先签 EXE，再生成安装清单。

Downloader 把下载的真实 HTTPS 地址交给 Windows 附件管理器，沿用当前用户的 Windows 安全策略。

构建新的离线组合包时，在 `-ToolsBundle`、`-ConsoleManifest` 之外，将 `-ConsoleInstallerManifest` 指向签名清单。组包会交叉核对签名、EXE 和 ZIP，把 Console EXE 和 ZIP 同时带入。旧组合包仍可保存已有的便携 ZIP。

从当前 Windows 用户桌面正常打开 NPDownloader。Console 一键安装按当前用户写入 `%LOCALAPPDATA%\Programs\NPEduConsole`。已装版本可打开，有更高的已验证云端版本时可手动更新。升级前关闭安装版。结果以当前用户的登记和实际主程序为准，重开后可点「核对本机」。便携 ZIP 从软件卡的次级入口获取。

在软件卡点「卸载安装版」，核对当前 Windows 用户和原版本后确认。卸载前关闭安装版。程序只调用该用户登记的 Inno 卸载器，保留 `%LOCALAPPDATA%\NPEduConsole` 下的学校连接与待核对记录，以及内置、已保存和已解压的便携 ZIP。关闭 Downloader 或结果中断后，重开点「核对本机」读取原操作。Inno 第二阶段仍在执行、需重启或安装登记与文件不一致时，界面会保留待核对。

### 学校接入预配置

学校管理员可在 NPEduConsole 的「教室设备 → 教室接入配置」核对当前学校并导出。Console 从已登录的 KV 读取当前账号有权管理的学校，使用原后端地址，支持无启用学期的学校。教室端在 NPDownloader「学校维护 → 学校接入」选择「新建配置」或「导入配置」。填写和核对不要求联网。导出与「用于本机」是两个独立操作。切换页签或收起表单后，在本次运行中可以继续同一份草稿。「取消」会放弃当前编辑。

同一离线包可以配发不同学校的 UTF-8 `*.np-school.json`。如果需要手工编辑，文件只接受版本和以下三个字段，`schoolCode` 可省略或为 `null`。

```json
{
  "schemaVersion": 1,
  "backendUrl": "https://kv.school.example",
  "schoolName": "示例学校",
  "schoolCode": "SCHOOL01"
}
```

`backendUrl` 使用 NPEduTools「检查服务」所接受的学校后端源地址，可含端口，不能含子路径、账号密码、参数或片段。同源学校可填站点源地址，分域部署应填实际 KV 源。先在 NPDownloader 导入并核对来源，再点「用于本机」。未安装时文件先按当前 Windows 用户暂存。由 NPDownloader 发起首装时，支持设备级预填的新安装包会在本次 Windows 安装授权下交付到 `%ProgramData%\NPEduTools\Provisioning\school-access-v1.json`。已安装同等能力的版本时可在学校维护页显式重新交付，Windows 可能要求管理员确认。只有读取并核对实际设备文件后，Downloader 才显示「已交付到本机」。

重新打开 NPEduTools 首次设置的「连接学校」步骤。本机后台确认尚未配对且未填写原服务时，才会应用预设。先检查设备级文件，缺少时兼容旧的同用户文件。校码可作为班级查询输入。仍由现场核对服务和具体大屏，并按原流程确认配对。使用旧版安装包时，以实际可读范围和 Downloader 状态为准。用于学校分发前须核对 Windows 安装器签名及隔离 Windows 跨账号首装。

### 首页回归验收

构建解决方案后，可直接运行 `tests/NPDownloader.DesktopChecks/bin/Release/net48/NPDownloader.DesktopChecks.exe <新的证据目录>`。用例渲染 700×500 和 1024×640 DIP 窗口，校验离线操作、双来源、更新优先级和草稿返回，并保存 96/144 DPI 的图。另用 `--window-commands` 在独立、未切换到的 Windows 桌面上核对真实窗口三键与安装时的关窗保护。用例不启动安装器。
