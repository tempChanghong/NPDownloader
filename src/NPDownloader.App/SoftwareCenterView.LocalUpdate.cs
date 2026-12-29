using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using NPDownloader.Core;

namespace NPDownloader.App
{
    public partial class SoftwareCenterView
    {
        private LocalUpdatePreview? _localUpdatePreview;
        private bool _repairDetails;

        private void RenderRepair(LocalSoftwareSnapshot? snapshot, bool busy)
        {
            RepairDetailsButton.Visibility = Visibility.Collapsed;
            RepairDetailsButton.IsEnabled = !busy;
            RepairMenuItem.IsEnabled = !busy && !NeedsInspection && snapshot?.InstalledVersion is not null;
            RepairPanel.Visibility = _repairDetails ? Visibility.Visible : Visibility.Collapsed;
            if (!_repairDetails || snapshot?.InstalledVersion is not { } version) return;
            bool cloud = snapshot.CanRepairWith(snapshot.Latest?.Version);
            bool bundled = snapshot.CanRepairWith(_service?.BuiltInVersion) &&
                (!cloud || Version.Parse(_service!.BuiltInVersion!) >= Version.Parse(snapshot.Latest!.Version));
            RepairDetailsText.Text = (snapshot.InstallationIssue ?? "主程序、后台和文件清单均存在。") +
                Environment.NewLine + (snapshot.BlockReason ?? (_service?.SupportsLocalUpdate != true
                    ? "发布者配置不可用，请联系管理员。"
                    : snapshot.NeedsReinstall ? "使用同版或新版签名包在原目录重新安装，保留现有配置。"
                    : $"用 {version} 的签名包核对全部安装文件。发现异常后，由你确认是否修复。"));
            RepairSourceButton.Visibility = bundled || cloud ? Visibility.Visible : Visibility.Collapsed;
            RepairSourceButton.Content = bundled ? "核对内置包" : snapshot.PackageReady ? "核对已下载的包" : "下载并核对";
            RepairFileButton.IsEnabled = RepairSourceButton.IsEnabled =
                !busy && snapshot.BlockReason is null && _service?.SupportsLocalUpdate == true;
        }

        private void RepairDetailsClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || !RepairMenuItem.IsEnabled || _confirmingUninstall || _localUpdatePreview is not null ||
                _operation != ActiveOperation.None || _readingLocal || NeedsInspection) return;
            _operationFeedback = null;
            SetFeedback(null);
            _repairDetails = true;
            Render();
            CloseRepairButton.Focus();
            RepairPanel.BringIntoView();
        }

        private void CloseRepairClicked(object sender, RoutedEventArgs e)
        {
            _repairDetails = false;
            Render();
            (RepairDetailsButton.IsVisible ? RepairDetailsButton : MoreActionsButton).Focus();
        }

        private async void RepairSourceClicked(object sender, RoutedEventArgs e) =>
            await PreparePackageAsync(null, repair: true);

        private async void RepairFileClicked(object sender, RoutedEventArgs e)
        {
            if (!_repairDetails || Window.GetWindow(this) is not { } owner) return;
            var picker = new OpenFileDialog
            {
                Title = _snapshot?.NeedsReinstall == true ? "选择 NPEduTools 重装包" : $"选择 NPEduTools {_snapshot?.InstalledVersion} 的修复包",
                Filter = "NPEduTools 签名更新包 (*.npupdate.zip)|*.npupdate.zip",
                CheckFileExists = true
            };
            if (picker.ShowDialog(owner) == true) await PreparePackageAsync(picker.FileName, repair: true);
        }

        private bool CanImportLocalUpdate => !_disposed && !_readingLocal && !NeedsInspection &&
            _operation == ActiveOperation.None && !_confirmingUninstall && _localUpdatePreview is null &&
            _service is { SupportsLocalUpdate: true } &&
            _snapshot is { InstallationState: "INSTALLED" or "REINSTALL", InstalledVersion: not null, CanStartInstall: true };

        private async void ImportLocalUpdateClicked(object sender, RoutedEventArgs e)
        {
            if (!CanImportLocalUpdate || Window.GetWindow(this) is not { } owner) return;
            var picker = new OpenFileDialog
            {
                Title = "选择 NPEduTools 本地更新包",
                Filter = "NPEduTools 签名更新包 (*.npupdate.zip)|*.npupdate.zip",
                CheckFileExists = true
            };
            if (picker.ShowDialog(owner) == true) await ImportLocalUpdateAsync(picker.FileName);
        }

        private Task ImportLocalUpdateAsync(string path) => PreparePackageAsync(path, repair: false);

        private async Task PreparePackageAsync(string? path, bool repair)
        {
            if (!CanImportLocalUpdate || _service is not { } service || _snapshot is not { InstalledVersion: { } installed } snapshot ||
                repair != _repairDetails || (repair && snapshot.BlockReason is not null))
                return;
            _repairDetails = false;
            StopCatalogRead();
            var cts = new CancellationTokenSource();
            _downloadCts = cts;
            _operation = ActiveOperation.Importing;
            SetFeedback(null);
            SetProgress(repair ? "正在核对安装包和本机状态…" : "正在从所选位置读取更新包…", 0, indeterminate: true);
            Render();
            try
            {
                var progress = new Progress<int>(percent =>
                {
                    if (_disposed || _downloadCts != cts || cts.IsCancellationRequested) return;
                    SetProgress(percent == 100 ? (repair ? "正在核对签名和本机文件…" : "正在核对更新包的签名…") : $"正在暂存更新包 · {percent}%",
                        percent, indeterminate: percent == 100);
                });
                var result = repair
                    ? await service.PreviewRepairAsync(snapshot, path, progress, cts.Token)
                    : await service.PreviewLocalUpdateAsync(path!, installed, progress, cts.Token);
                if (_disposed || cts.IsCancellationRequested)
                {
                    result.Preview?.Dispose();
                    if (!_disposed) SetFeedback("已取消导入，未启动安装。");
                    return;
                }
                _localUpdatePreview = result.Preview;
                if (result.Preview is null) SetFeedback(result.Message, isError: !result.FilesMatch);
            }
            catch (Exception error)
            {
                if (!_disposed) SetFeedback(SanitizeError(error), isError: true);
            }
            finally
            {
                if (_downloadCts == cts) _downloadCts = null;
                cts.Dispose();
                _operation = ActiveOperation.None;
                if (!_disposed)
                {
                    Render();
                    if (_localUpdatePreview is not null) CancelLocalUpdateButton.Focus();
                    else MoreActionsButton.Focus();
                }
            }
        }

        private void RenderLocalUpdate(bool show)
        {
            var menuVisibility = _snapshot is { InstallationState: "INSTALLED" } &&
                _service is { SupportsLocalUpdate: true } ? Visibility.Visible : Visibility.Collapsed;
            LocalUpdateMenuItem.Visibility = LocalUpdateMenuSeparator.Visibility = menuVisibility;
            LocalUpdateMenuItem.IsEnabled = CanImportLocalUpdate;
            LocalUpdateConfirmPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show || _localUpdatePreview is not { } preview) return;
            ConfirmLocalUpdateButton.Content = preview.IsReinstall ? "重新安装" : preview.IsRepair ? "修复安装" : "安装更新";
            LocalUpdateVersionText.Text = preview.IsReinstall ? $"重新安装 {preview.TargetVersion}" : preview.IsRepair ? $"同版修复 {preview.TargetVersion}" :
                $"{preview.InstalledVersion} → {preview.TargetVersion}";
            LocalUpdateFileText.Text = preview.FileName;
            bool automaticExit = !preview.IsReinstall && !preview.IsRepair && _snapshot is { WaitingForToolsExit: true, CanStartInstall: true } && preview.SupportsRunningUpgrade;
            ConfirmLocalUpdateButton.IsEnabled = !_readingLocal && !NeedsInspection &&
                _snapshot is { InstallationState: "INSTALLED" or "REINSTALL", CanStartInstall: true } &&
                preview.IsReinstall == _snapshot.NeedsReinstall &&
                (_snapshot.BlockReason is null || automaticExit) &&
                _snapshot.InstalledVersion == preview.InstalledVersion;
            LocalUpdateHintText.Text = ConfirmLocalUpdateButton.IsEnabled ? preview.IsReinstall
                ? "已核对安装包签名。将以管理员权限在原目录重新安装，保留现有学校配对、录像和设置。"
                : preview.IsRepair
                ? $"{preview.FailedFile} 未通过核对。将以管理员权限在原目录修复，保留学校配对、录像、课程安排和个人设置。"
                : automaticExit
                ? "Windows 确认后会自动请求交接。请留意 NPEduTools 的管理验证窗口。"
                : "更新包已暂存到本机，拔出 U 盘也可继续。" :
                _readingLocal ? "正在核对本机安装状态…" :
                _snapshot is { WaitingForToolsExit: true } && (preview.IsRepair || preview.IsReinstall)
                    ? "修复或重新安装前请保存工作并从托盘完整退出，再刷新重试。" :
                _snapshot is { WaitingForToolsExit: true, CanStartInstall: false } ? WindowsLocalSoftware.LegacyHint :
                _snapshot is { WaitingForToolsExit: true } && !preview.SupportsRunningUpgrade ? WindowsLocalSoftware.LegacyPackageHint :
                _snapshot?.BlockReason ?? "本机安装状态已变化，请取消后重新核对。";
        }

        private void DiscardLocalUpdate()
        {
            _localUpdatePreview?.Dispose();
            _localUpdatePreview = null;
        }

        private void CancelLocalUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_localUpdatePreview is null) return;
            DiscardLocalUpdate();
            Render();
            MoreActionsButton.Focus();
        }

        private async void ConfirmLocalUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is not { } service || _localUpdatePreview is not { } preview ||
                _operation != ActiveOperation.None || !ConfirmLocalUpdateButton.IsEnabled) return;

            _localUpdatePreview = null;
            StopCatalogRead();
            string action = preview.IsReinstall ? "重新安装" : preview.IsRepair ? "修复" : "更新";
            _operation = ActiveOperation.Updating;
            _operationVersion = preview.TargetVersion;
            _operationFeedback = null;
            SetFeedback(null);
            SetProgress("正在复核签名和本机安装位置…", 0, indeterminate: true);
            Render();
            try
            {
                var result = await service.InstallLocalUpdateAsync(preview, CancellationToken.None,
                    ReportNativeProgress(action, preview.TargetVersion));
                if (!_disposed) ShowResult(new(action, result));
            }
            catch (Exception error)
            {
                if (!_disposed) _operationFeedback = new(action, null, SanitizeError(error));
            }
            finally
            {
                preview.Dispose();
                _operation = ActiveOperation.None;
                _operationVersion = null;
                if (!_disposed)
                {
                    Render();
                    if (NeedsInspection) OperationResultAction.Focus();
                    else if (OperationResultDismiss.IsVisible) OperationResultDismiss.Focus();
                    else if (OpenButton.IsVisible) OpenButton.Focus();
                }
            }
        }
    }
}
