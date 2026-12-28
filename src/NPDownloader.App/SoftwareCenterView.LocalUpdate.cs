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

        private bool CanImportLocalUpdate => !_disposed && !_readingLocal && !NeedsInspection &&
            _operation == ActiveOperation.None && !_confirmingUninstall && _localUpdatePreview is null &&
            _service is { SupportsLocalUpdate: true } &&
            _snapshot is { InstallationState: "INSTALLED", InstalledVersion: not null, CanStartInstall: true };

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

        private async Task ImportLocalUpdateAsync(string path)
        {
            if (!CanImportLocalUpdate || _service is not { } service || _snapshot?.InstalledVersion is not { } installed)
                return;
            StopCatalogRead();
            var cts = new CancellationTokenSource();
            _downloadCts = cts;
            _operation = ActiveOperation.Importing;
            SetFeedback(null);
            SetProgress("正在从所选位置读取更新包…", 0, indeterminate: true);
            Render();
            try
            {
                var progress = new Progress<int>(percent =>
                {
                    if (_disposed || _downloadCts != cts || cts.IsCancellationRequested) return;
                    SetProgress(percent == 100 ? "正在核对更新包的签名…" : $"正在暂存更新包 · {percent}%",
                        percent, indeterminate: percent == 100);
                });
                var result = await service.PreviewLocalUpdateAsync(path, installed, progress, cts.Token);
                if (_disposed || cts.IsCancellationRequested)
                {
                    result.Preview?.Dispose();
                    if (!_disposed) SetFeedback("已取消导入，未启动安装。");
                    return;
                }
                _localUpdatePreview = result.Preview;
                if (result.Preview is null) SetFeedback(result.Message, isError: true);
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
            LocalUpdateVersionText.Text = $"{preview.InstalledVersion} → {preview.TargetVersion}";
            LocalUpdateFileText.Text = preview.FileName;
            bool automaticExit = _snapshot is { WaitingForToolsExit: true, CanStartInstall: true } && preview.SupportsRunningUpgrade;
            ConfirmLocalUpdateButton.IsEnabled = !_readingLocal && !NeedsInspection &&
                _snapshot is { InstallationState: "INSTALLED", CanStartInstall: true } &&
                (_snapshot.BlockReason is null || automaticExit) &&
                _snapshot.InstalledVersion == preview.InstalledVersion;
            LocalUpdateHintText.Text = ConfirmLocalUpdateButton.IsEnabled ? automaticExit
                ? "Windows 确认后会自动请求交接。请留意 NPEduTools 的管理验证窗口。"
                : "更新包已暂存到本机，拔出 U 盘也可继续。" :
                _readingLocal ? "正在核对本机安装状态…" :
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
            _operation = ActiveOperation.Updating;
            _operationVersion = preview.TargetVersion;
            _operationFeedback = null;
            SetFeedback(null);
            SetProgress("正在复核签名和本机安装位置…", 0, indeterminate: true);
            Render();
            try
            {
                var result = await service.InstallLocalUpdateAsync(preview, CancellationToken.None,
                    ReportNativeProgress("更新", preview.TargetVersion));
                if (!_disposed) ShowResult(new("更新", result));
            }
            catch (Exception error)
            {
                if (!_disposed) _operationFeedback = new("更新", null, SanitizeError(error));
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
