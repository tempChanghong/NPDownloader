# NPDownloader

NPDownloader 是教室大屏上的 Windows 下载器。当前支持学校通过 NPEduConsole 给一台已绑定的大屏安排一次 NPEduTools 课后升级。桌面界面和更新程序使用 WPF / .NET Framework 4.8 和 Windows x64。

## 学校与教室各做什么

1. 在 NPEduConsole 打开目标大屏的「软件维护」，发起纳管邀请。教室第一次打开 NPDownloader 时，核对学校、班级和大屏，再确认本机纳管。已有学校互联绑定的大屏也要经过这一步。
2. 管理端为这台大屏选定目标版本。KV 保存此次批准的新版与原版恢复包。在开始安装前，学校可以取消这一次任务。
3. 大屏从 ClassIsland 取得当天有效课表和校时，等最后一节课结束。自习、录课、状态存疑，或 NPEduTools 主窗口仍打开时，留待下一次检查。两个包都下载通过验签，且当前安装与原版逐文件相符后，Host 再次核对学校批准与本机空闲状态，才退出 App 和后台。
4. 更新程序按原 Inno 安装路径覆盖，并核验安装文件。写入失败或新文件校验失败时，使用预先保存的原版安装包恢复。学校管理端在收到本次安装完成回执、且重启后的 Host 报告目标版本后显示成功。管理端可以看到回退或仍在等待的原因。

维护过程中若断电、安装器仍忙或应用未能重启，打开这台大屏已安装的 NPDownloader。它会在后台离线且有未完成记录时显示恢复入口。恢复只续办本机已获批准的那一次操作。现场修复所需记录位于 `%ProgramData%\NPDownloader\Managed`。

## 首次部署和制作发行包

- KV 需支持 NPEP 0.18 的软件维护接口，应用数据库迁移，配置 `NPEP_UPDATE_CATALOG_FILE`。目录格式及审批约定见 NPClassworksKV 仓库的 `docs/NPEP-SOFTWARE-UPDATE.md`。
- 首次由学校按原有受信任渠道安装含维护交接能力的 NPEduTools 和 NPDownloader。下载器的五个发布文件一起放入 `%ProgramFiles%\NPDownloader`，保留管理员写入的目录权限。NPEduTools 须为登记在本机的 x64 Inno 安装，维护沿用其 Windows 管理员上下文。此前发布的旧 Host 需要先完成这次引导部署。
- 发行方使用 RSA 3072 至 8192 位、指数 65537 的发布密钥。发布下载器时只需证书公钥；签名版本包时才需要对应私钥。常规开发构建没有预设可信发行方，不能用于正式升级。

以下命令在 PowerShell 7.2 或更高版本运行。`$publisher` 是发行方选定的证书对象；制包时使用可签名的证书。每个版本使用 NPEduTools 现有发布脚本产出的安装 EXE、旁边对应的 `.exe.json` 和同一份自包含载荷的 `package-manifest.json`。

```powershell
./scripts/Publish-Downloader.ps1 -PublisherCertificate $publisher -OutputDirectory ./dist/downloader
./scripts/New-ReleaseBundle.ps1 -Installer $setup -PackageManifest $manifest -SigningCertificate $publisher -OutputDirectory ./dist/packages
```

首次试点使用两个独立的候选版本。分别为初始版本和升级版本制作 ZIP，发布到学校可访问的 HTTPS 地址，将脚本输出的四段版本、SHA-256、字节数和相应 URL 填入 KV 发行目录。签包时会读取载荷内的 Host 程序集，核对实际版本、状态上报的版本文字和安装器版本。签名密钥由发行方保管。

## 开发验证

```powershell
dotnet build NPDownloader.slnx -c Release
./tests/NPDownloader.Core.Tests/bin/Release/net48/NPDownloader.Core.Tests.exe
./tests/Test-SignedInnoUpdate.ps1 -IsccPath $iscc
```

最后一项用临时签名密钥制作两个隔离的 Inno 安装包，实际执行升级、破坏新版文件后的回退，并核对原有用户文件与重复请求。正式证书、完整教室负载、物理大屏和真实课后时段需要使用学校安排的试点另行验收。
