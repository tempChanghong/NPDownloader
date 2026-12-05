# NPDownloader RC A

Windows x64 发行候选版，适用于教室一体机和学校管理员电脑。安装包版本为 `1.0.1.2`，运行需要 .NET Framework 4.8。

## 教室一体机的软件中心

- 教室用途首页依次展示 NPEduTools、Banjian 和 NPEduConsole。Banjian 与 NPEduTools 采用同尺寸主卡，窄窗可纵向浏览。管理员用途仍优先显示 NPEduConsole。
- Banjian Beta A 提供独立安装包。安装后可从软件卡打开班笺。卡片中的下载安装与升级需等带可信 Windows 签名的发行包接入。
- Console 安装版、便携 ZIP 和更多操作各有入口。安装版按当前 Windows 用户登记，便携 ZIP 供另存并解压使用。

## 安装、升级与恢复

- 下载安装 NPEduTools 时，具备维护交接能力的新包可以自动协调退出正在运行的应用、后台和守护进程，随后执行安装并核对结果。操作需要 Windows 授权时仍会提示。遇到取消、安装结果不明或程序仍被占用，可以回软件卡核对本机状态。
- 离线组合附件带 NPEduTools v1.1.15c 的签名更新包、NPEduConsole RC A 安装版和便携 ZIP。没有软件站连接时可使用内置版本。Banjian 通过自己的 Beta A 安装包分发。
- 软件目录请求合并复用，遇到站点限流会遵守重试间隔。下载途中发现目标发行件撤下时，停止准备该次维护操作。
- 「学校维护 → NPDownloader 更新」提供签名升级包的核对和恢复入口。RC A 通过下方的普通安装器或离线组合安装器手动安装，自身云更新包须具备 Windows 受信任的代码签名与发布清单。

## 如何选附件

| 需要 | 附件 |
| --- | --- |
| 软件站可用，下载较小 | `NPDownloader-1.0.1.2-win-x64-setup.exe` |
| 教室网络受限，带两款软件 | `NPDownloader-1.0.1.2-win-x64-offline-setup.exe` |
| 核对附件内容 | `SHA256SUMS.txt` |

旧版用户先退出正在运行的 NPDownloader，再运行相应安装器。发行证书附件仅包含校验发布件所用的公钥。安装和更新请保留 Windows 正常的授权与文件校验流程。
