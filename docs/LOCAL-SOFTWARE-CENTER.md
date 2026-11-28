# NP 软件中心

NPDownloader 在教室 Windows 大屏默认打开「NP 软件」。NPEduTools 可在本机下载、安装、手动更新和卸载。学校管理员可保存 NPEduConsole 的 Windows x64 便携 ZIP。两条下载路径均无需连接学校 KV。原「学校维护」单独保留。

## 配置试点目录

使用独立测试签名材料构建候选时，给 `New-DownloaderSetup.ps1` 增加 `-SoftwareCatalogUri`，传入发布方提供的固定 HTTPS 目录地址。便携构建也可将这个参数传给 `Publish-Downloader.ps1`。构建过程把发布证书的公钥嵌入 NPDownloader 和 Worker，把目录地址写入程序配置。签名私钥留在发行端。

目录沿用 `New-PilotCatalog.ps1` 的 `releases` 格式，包含四段版本、HTTPS 下载地址、SHA-256 和字节数。每项指向由 `New-ReleaseBundle.ps1` 生成的 NPEduTools Windows x64 签名包。目录配置和证书可以在隔离试点独立提供，也可使用正常的发行方静态下载服务。

构建时传入 `-ConsoleReleaseManifestUri` 指向学校部署方的固定 HTTPS `console-release.json`。该清单和 Windows x64 ZIP 必须位于同一个发行目录，可复用学校网页的 `/downloads/npeduconsole/`。软件中心从清单读取版本、文件名、大小和 SHA-256，校验同目录 ZIP 后保存，保留 Internet 来源标记。该路径由 HTTPS 发行地址提供信任，SHA-256 用于内容核对。

## 现场操作

- 「仅下载安装包」验签后另存原安装器，保留 Windows 的 Internet 来源标记。相同路径的既有文件会保留。下载完成时，界面仍显示原有安装状态。
- 「下载安装」和「更新」进入 NPEduTools 原安装程序。更新沿原登记的安装目录。安装器退出后重新读取 Windows 安装登记并核对签名清单与落盘文件。
- 「卸载」经本机确认后使用该安装登记的卸载器。安装或卸载涉及 Windows 授权时，使用正常提示。程序或后台仍占用时，请保存工作并从托盘完整退出。软件中心保留原安装器的守护检查。
- 软件目录离线时仍读取本机登记，并允许符合条件的本机打开与卸载。已运行的未登记便携副本或不完整的安装登记会提示现场核对。关闭中的便携文件不纳入安装盘点。

## 验证

`NPDownloader.Core.Tests` 覆盖签名、下载、损坏缓存重试、版本与落盘核对、取消和离线卸载。用例使用不执行的安装载荷与专用临时目录。真实首装、手动更新和卸载须在获准的隔离 Windows 环境走正常界面，并保留 Windows 安全检查。

`tests/Test-ConsoleDownloadHttps.ps1 -ReleaseDirectory <含清单与 ZIP 的发行目录> -OutputDirectory <新证据目录>` 使用回环 HTTPS 验证实际发行 ZIP、校验失败、取消和撤包。证书只在测试进程中按摘要校验，测试不会修改 Windows 信任存储。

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

学校管理员可在 NPEduConsole 的「教室设备 → 教室接入配置」核对当前学校并导出。Console 从已登录的 KV 读取当前账号有权管理的学校，使用原后端地址，支持无启用学期的学校。教室端也可在 NPDownloader 首页的「学校接入」选择「新建配置」，填写后端根地址、学校名称和可选校码，再导出文件。手工录入不要求联网。导出和「用于设置 NPEduTools」是两个独立操作。切换页签或收起表单后，在本次运行中可以继续同一份草稿。「取消」会放弃当前草稿。

同一离线包可以配发不同学校的 UTF-8 `*.np-school.json`。如果需要手工编辑，文件只接受版本和以下三个字段，`schoolCode` 可省略或为 `null`。

```json
{
  "schemaVersion": 1,
  "backendUrl": "https://kv.school.example",
  "schoolName": "示例学校",
  "schoolCode": "SCHOOL01"
}
```

`backendUrl` 使用 NPEduTools「检查服务」所接受的学校后端源地址，可含端口，不能含子路径、账号密码、参数或片段。同源学校可填站点源地址，分域部署应填实际 KV 源。先在 NPDownloader 导入并核对来源，再点「用于设置 NPEduTools」。两程序使用同一个 Windows 用户。打开或重新打开 NPEduTools 初始设置的「连接学校」步骤，本机后台确认尚未配对、且没有原服务草稿时才预填。校名和校码供现场核对及班级查询，学校、班级与具体大屏仍由标准配对流程核对和确认。

在另一个 Windows 用户打开 NPEduTools、仍在使用不支持预填的旧版本、或现场暂时无法核对本机后台时，按 NPEduTools 的正常入口继续。准备用于学校分发的候选时，同时核对 Windows 安装器的正式签名和隔离 Windows 首装。

### 首页回归验收

构建解决方案后，可直接运行 `tests/NPDownloader.DesktopChecks/bin/Release/net48/NPDownloader.DesktopChecks.exe <新的证据目录>`。用例渲染 700×500 和 1024×640 DIP 窗口，校验离线操作、双来源、更新优先级和草稿返回，并保存 96/144 DPI 的图。另用 `--window-commands` 在独立、未切换到的 Windows 桌面上核对真实窗口三键与安装时的关窗保护。用例不启动安装器。
