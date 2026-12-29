# NPDownloader

NPDownloader 安装在教室端 Windows 大屏上，与本机 NPEduTools 同机运行。现场人员在本机确认纳管、查看升级进度或恢复原任务。学校管理员在 NPEduConsole 对这块屏发邀请和批准目标版本。NPDownloader 使用 WPF / .NET Framework 4.8 和 Windows x64。

当前预览版本为 [27H1Pv2 · A（壹）](docs/release-27h1pv2-a.md)，安装版本为 `1.0.1.7`。

## 学校与教室各做什么

1. 在 NPEduConsole 打开目标大屏的「软件维护」，发起纳管邀请。教室第一次打开 NPDownloader 时，核对学校、班级和大屏，再确认本机纳管。已有学校互联绑定的大屏也要经过这一步。
2. 管理端为这台大屏选定目标版本。KV 保存此次批准的新版与原版恢复包。在开始安装前，学校可以取消这一次任务。
3. 大屏从 ClassIsland 取得当天有效课表和校时，等最后一节课结束。自习、录课、状态存疑，或 NPEduTools 主窗口仍打开时，留待下一次检查。两个包都下载通过验签，且当前安装与原版逐文件相符后，Host 再次核对学校批准与本机空闲状态，才退出 App 和后台。
4. 更新程序按原 Inno 安装路径覆盖，并核验安装文件。写入失败或新文件校验失败时，使用预先保存的原版安装包恢复。学校管理端在收到本次安装完成回执、且重启后的 Host 报告目标版本后显示成功。管理端可以看到回退或仍在等待的原因。

维护过程中若断电、安装器仍忙或应用未能重启，打开这台大屏已安装的 NPDownloader。它会在后台离线且有未完成记录时显示恢复入口。恢复只续办本机已获批准的那一次操作。现场修复所需记录位于 `%ProgramData%\NPDownloader\Managed`。

若页面显示「正在等待安装器释放」，等本机安装程序结束后刷新。显示「安装器已报告回退」时，请等 NPEduTools 后台重新连回学校。学校收到本次任务的新进程运行原版本的回执后，页面显示「学校已确认原版本重新运行」。上方的「本机运行」始终来自本次连接的教室后台。

## 教室第一次使用

1. 通过学校提供的安装包安装 NPDownloader，在 Windows 开始菜单打开「NPDownloader」。本机需要 Windows x64 和 .NET Framework 4.8。
2. 打开这台大屏原有的 NPEduTools。在下载器点「刷新状态」。此前发布的 1.1.10 需要由学校使用原有渠道更新到支持软件维护的版本，才能收到纳管邀请。安装下载器本身只完成下载器的部署。
3. 看到学校邀请后，再核对学校、班级和大屏，决定是否同意。后台尚未连接时，页面可以显示 Windows 登记的安装版本；连接后才显示后台实际运行的版本。

## 发行方准备

- KV 需支持 NPEP 0.18 的软件维护接口，应用数据库迁移，配置 `NPEP_UPDATE_CATALOG_FILE`。目录格式及审批约定见 NPClassworksKV 仓库的 `docs/NPEP-SOFTWARE-UPDATE.md`。
- 下载器安装到 `%ProgramFiles%\NPDownloader`。NPEduTools 须为已在本机登记、支持维护交接的 x64 Inno 安装。
- 发行方使用 RSA 3072 至 8192 位、指数 65537 的发布密钥。发布下载器时只需证书公钥；签名版本包时才需要对应私钥。常规开发构建没有预设可信发行方，不能用于正式升级。

为维护目录构建 Tools 的原版和目标版时，分别在 Tools 仓库用 `scripts/package-npedutools.ps1 -Installer -ManagedUpdate`，并指定各自的 `-ReleaseVersion`、`-ReleaseNotesPath` 和规范四段 `-InstallerVersion`。此模式用同一个四段版本生成安装登记、Host 程序集和设备状态上报值。签名以前先核对两个版本均能从 Installer 和 Host 文件回读。

以下命令在 PowerShell 7.2 或更高版本运行。`$publisher` 是发行方的公钥证书对象，`$iscc` 是本机 Inno Setup 编译器的路径。首装脚本从源码构建下载器，再生成 Windows 安装 EXE。

```powershell
./scripts/New-DownloaderSetup.ps1 -PublisherCertificate $publisher -IsccPath $iscc -OutputDirectory ./dist/downloader
```

对已有的两份签名发行 ZIP，可用下列命令生成 KV 目录。`$releaseBaseUri` 为学校提供的 HTTPS 下载目录，文件名来自本地 ZIP。脚本只在本地写出 JSON。基线包和升级包会逐一核对发行方签名、安装文件摘要和四段版本。学校部署时需将两份 ZIP 放到对应地址，并使 KV 读取这份目录。

```powershell
./scripts/New-PilotCatalog.ps1 -BaselineBundle $baselineZip -TargetBundle $targetZip -PublisherCertificate $publisher -BaseUri $releaseBaseUri -OutputFile ./dist/updates.json
```


## NPDownloader 自身离线升级

首装 EXE 用于新机器。已登记的 Windows x64 安装使用独立的
`NPDownloader-<四段版本>-win-x64-upgrade.exe`。退出 NPDownloader，再从本机或 U 盘运行升级 EXE。Windows 会照常要求管理员授权。升级沿用原来的 Inno AppId、安装目录及卸载入口，更新主程序、Worker 和 Core。配置、个人用途、学校预设、内置软件和学校维护记录按原字节保留。

按下面的方式构建。使用与已安装版本相同的更新包验证证书，并在发行机器上用受 Windows 信任的代码签名证书签署整个升级 EXE。新版本必须使用四段 Windows 版本号。脚本在验签通过后才输出 EXE、SHA-256 和构建记录。

```powershell
./scripts/New-DownloaderUpgrade.ps1 -Version $version -PublisherCertificate $packagePublisher `
    -CodeSigningCertificate $windowsCodeSigner -IsccPath $iscc -OutputDirectory ./dist/downloader-upgrade
```

遇到运行中的升级 Worker、维护锁占用或未处理的维护记录，先完成原维护再重试。升级器在改文件前保存本次原版本、目标版本和文件校验值。中断后可重开同一个升级 EXE，核对原版本完好、目标已应用或仍需核对。只有该包和记录匹配且本机各文件都可核实为原版或目标版时，才提供继续原操作的确认。遇到未知文件，保留现状和原安装日志，交管理员核对。

主窗的「学校维护 → NPDownloader 更新」也可以导入本地升级 EXE。首装构建时在
`New-DownloaderSetup.ps1` 指定 `-SelfUpgradeSignerCertificates`，提供计划信任的 Windows
签名证书。升级构建会内置自身的代码签名证书，也可用
`-NextSelfUpgradeSignerCertificates` 预置下一张证书。此信任名单随程序分发，安装目录中的设置与学校预设不会改变它。
主窗仅导入带接力标识的新版 EXE，早期对应版本可继续按独立升级 EXE 的用法运行。

确认时 Windows 请求管理员授权。升级器接手后，主窗退出，安装器再核对原进程和本机维护锁。
重开可在更新卡点「核对原操作」，按同一个编号查询机器回执和实际文件。中断待核对时，选择当次
EXE 后再次确认，才能继续。Windows 本地证书链或撤销缓存不足时，程序会保留原版本并提示核对签名。

给隔离测试或支持人员使用的 `/VERIFYUPGRADE=1` 只核对并退出。配合 `/LOG=文件` 可读到 `APPLIED`、`ORIGINAL_INTACT`、`NEEDS_REVIEW` 或 `NO_RECORD`。进入安装前核对并退出会沿用 Inno 的退出码 1，请以核对结果为准。

## 开发验证

用 Visual Studio 2026 打开 [NPDownloader.slnx](NPDownloader.slnx)，选 **Debug** 和 **NPDownloader · 离线界面**，按 **F5**。使用「.NET 桌面开发」工作负载及 .NET Framework 4.8 目标包。界面在标准 Windows 用户下运行，适合在 `MainWindow`、`SoftwareCenterView` 或 `ConsoleDownloadCard` 下断点。用途选择保存在 App 的 Debug 输出目录下的 `vs-profile`；清理该目录可重现首次启动。

离线调试可以检查主窗、用途选择、软件卡布局和换页，使用空的本机软件清单，跳过发行站、真实安装登记、教室 Host 和学校预设交付。需要排查本机状态或对接发行目录时，从同一启动列表显式选择 **NPDownloader · 本机联调**。该入口使用正常应用行为。实际安装、更新和卸载测试仍使用下文的隔离 Windows 流程。

```powershell
dotnet build NPDownloader.slnx -c Release
./tests/NPDownloader.Core.Tests/bin/Release/net48/NPDownloader.Core.Tests.exe
./tests/Test-DownloaderSetup.ps1 -IsccPath $iscc
./tests/Test-PilotCatalog.ps1
./tests/Test-SignedInnoUpdate.ps1 -IsccPath $iscc
```

首装回归默认只编译专用夹具。在独立 Windows 测试客机内加 `-RunInIsolatedWindows`，执行干净安装、卸载登记、再次安装保护和卸载。测试保留 Windows 安全检查，使用客机的标准程序启动流程。结果状态 `COMPILED` 表示只完成编译，`PASSED` 才表示运行用例通过。

发行目录测试使用本地 NPClassworksKV 的目录读取器。安装演练在临时目录中使用专用测试载荷，核对从 1.1.10.0 迁移到 1.1.10.1、再升级到 1.1.10.2 以及失败恢复。可加 `-OutputDirectory` 指定一个新目录，保留用于复核的 ZIP、公钥和示例目录。演练包只用于本地测试。实际教室的配对、课堂占用与课后升级仍需试点验收。
