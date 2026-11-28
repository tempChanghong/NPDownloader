using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using NPDownloader.Core;

namespace NPDownloader.App
{
    public partial class MainWindow
    {
        private sealed class UpgradeSelection
        {
            internal Guid Id;
            internal string Original = "", Target = "", Digest = "", Path = "", Name = "";
        }

        private UpgradeSelection? _selfSelection;
        private UpgradeSelection? _selfPending;
        private bool _selfBusy, _selfClosing, _selfNeedsReview;
        private string? _selfFeedback;
        private string? _selfVersion;
        private static string SelfState => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NPDownloader", "SelfUpgrade");
        private string PendingFile => Path.Combine(SelfState, "pending.txt");
        private bool OtherMaintenanceRunning => SoftwareCenter.IsChangingInstallation || _recovering || _consenting;

        private void SetupSelfUpgrade()
        {
            SelfUpdate.ImportRequested += ImportSelfUpgradeClicked;
            SelfUpdate.ConfirmRequested += ConfirmSelfUpgradeClicked;
            SelfUpdate.CancelRequested += (_, _) =>
            {
                if (_selfBusy) return;
                DiscardSelfSelection();
                _selfFeedback = null;
                DrawSelfUpgrade();
            };
            SelfUpdate.ReviewRequested += (_, _) => ReviewSelfUpgrade();
            Loaded += (_, _) =>
            {
                if (!_offlineDebug)
                {
                    try { _selfPending = LoadSelfPending(); _selfVersion = ReadSelfVersion(); }
                    catch (Exception error) when (!(error is OutOfMemoryException)) { _selfFeedback = "无法核对本机的更新状态。"; }
                    if (_selfPending != null) ReviewSelfUpgrade();
                }
                DrawSelfUpgrade();
            };
            DrawSelfUpgrade();
        }

        private UpgradeSelection? LoadSelfPending()
        {
            if (!File.Exists(PendingFile)) return null;
            var fields = FileSafety.Utf8.GetString(FileSafety.Read(PendingFile, 512)).Split('|');
            if (fields.Length != 4 || !Guid.TryParseExact(fields[0], "N", out var id) ||
                !FileSafety.ValidVersion(fields[1]) || !FileSafety.ValidVersion(fields[2]) || !FileSafety.ValidHash(fields[3]))
                throw new UpdateException("SELF_STATE_INVALID");
            return new UpgradeSelection { Id = id, Original = fields[1], Target = fields[2], Digest = fields[3] };
        }

        private void SaveSelfPending(UpgradeSelection pending)
        {
            Directory.CreateDirectory(SelfState);
            FileSafety.Write(PendingFile, FileSafety.Utf8.GetBytes(string.Join("|",
                pending.Id.ToString("N"), pending.Original, pending.Target, pending.Digest)));
        }

        private string? ReadSelfVersion()
        {
            string? version = SelfUpgrade.VersionOnDisk();
            if (version != null || _selfPending is not { } pending || Outcome(pending) != "NEEDS_REVIEW") return version;
            string? installed = SelfUpgrade.RegisteredVersion();
            return installed == pending.Original || installed == pending.Target ? installed : null;
        }

        private static string Outcome(UpgradeSelection pending) =>
            SelfUpgrade.ReadOutcome(pending.Id, pending.Digest, pending.Original, pending.Target);

        private void ReviewSelfUpgrade()
        {
            if (_selfBusy || _selfPending is not { } attempt) return;
            string? state;
            try { state = Outcome(attempt); _selfVersion = ReadSelfVersion(); }
            catch (Exception error) when (!(error is OutOfMemoryException)) { state = null; }
            string message = state switch
            {
                "APPLIED" => "已核对升级完成。",
                "ORIGINAL_INTACT" => "原版本完好。可选择原升级包，确认后继续。",
                "BLOCKED" => "升级被维护状态或本机检查拦住。先完成维护，再选择原包核对。",
                "IN_PROGRESS" => "升级器正在处理本次操作，请稍后核对。",
                "ABORTED" => "本次交接或安装已结束。可选择原包再次核对。",
                _ => "结果待核对。若升级器仍打开，请先完成或关闭它，再核对原操作。"
            };
            _selfNeedsReview = state != "APPLIED";
            _selfFeedback = $"{attempt.Original} → {attempt.Target} · {message}\n操作编号 {attempt.Id:N}";
            DrawSelfUpgrade();
        }

        private void DrawSelfUpgrade()
        {
            bool available = !_offlineDebug && SelfUpgrade.HaveSigners && _selfVersion != null;
            string version = _selfSelection is { } selection
                ? $"{selection.Original} → {selection.Target}" : _selfVersion ?? "未核对安装版本";
            string? message = _selfFeedback;
            if (!available && message == null && !_offlineDebug)
                message = "当前安装尚未配置受信的本地升级入口。可联系管理员核对发行版本。";
            SelfUpdate.Render(version, message, _selfSelection?.Name,
                available && !_selfBusy && _selfSelection == null, available && !_selfBusy && _selfSelection != null,
                !_selfBusy && _selfPending != null, !_selfBusy && _selfSelection != null);
            SelfUpgradeReviewLink.Visibility = _selfPending == null || !_selfNeedsReview ? Visibility.Collapsed : Visibility.Visible;
            SelfUpgradeReviewLink.IsEnabled = !_selfBusy;
        }

        private void JumpToSelfUpgrade(object sender, RoutedEventArgs args)
        {
            DownloaderTabs.SelectedIndex = 1;
            SelfUpdate.BringIntoView();
            ReviewSelfUpgrade();
        }

        private async void ImportSelfUpgradeClicked(object? sender, EventArgs args)
        {
            if (_selfBusy || _selfSelection != null || _selfVersion == null || !SelfUpgrade.HaveSigners) return;
            var picker = new OpenFileDialog
            {
                Title = "选择 NPDownloader 本地升级 EXE",
                Filter = "Windows 升级程序 (*.exe)|*.exe",
                CheckFileExists = true
            };
            if (picker.ShowDialog(this) != true) return;
            var selected = new UpgradeSelection
            {
                Id = Guid.NewGuid(), Original = _selfVersion, Name = Path.GetFileName(picker.FileName)
            };
            _selfBusy = true;
            _selfFeedback = "正在暂存并验证签名…";
            DrawSelfUpgrade();
            try
            {
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(SelfState);
                    selected.Path = FileSafety.Member(SelfState, "candidate-" + selected.Id.ToString("N") + ".exe");
                    SelfUpgrade.CopyPackage(picker.FileName, selected.Path);
                    selected.Digest = SelfUpgrade.CheckPackage(selected.Path, null, out selected.Target);
                    if (_selfPending is { } prior && Outcome(prior) != "APPLIED")
                    {
                        if (prior.Digest != selected.Digest || prior.Target != selected.Target)
                            throw new UpdateException("SELF_PENDING_OTHER");
                        selected.Id = prior.Id;
                        selected.Original = prior.Original;
                    }
                    else if (Version.Parse(selected.Target) <= Version.Parse(selected.Original))
                        throw new UpdateException("SELF_NOT_NEWER");
                });
                _selfSelection = selected;
                _selfFeedback = "签名已验证。确认后将退出 Downloader，由 Windows 请求管理员授权。";
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                RemoveSelfCandidate(selected);
                _selfFeedback = SelfError(error);
            }
            finally { _selfBusy = false; DrawSelfUpgrade(); }
        }

        private async void ConfirmSelfUpgradeClicked(object? sender, EventArgs args)
        {
            if (_selfBusy || _selfSelection is not { } selected) return;
            if (OtherMaintenanceRunning)
            {
                _selfFeedback = "本机有维护操作正在进行，请先完成维护。";
                DrawSelfUpgrade();
                return;
            }
            _selfBusy = true;
            _selfFeedback = "正在等待 Windows 授权和升级器接手…";
            DrawSelfUpgrade();
            var previous = _selfPending;
            try
            {
                string worker = Path.Combine(SelfUpgrade.Home, SelfUpgrade.Worker);
                if (ReadSelfVersion() != _selfVersion || !WindowsInstallAccess.IsProtectedFile(worker))
                    throw new UpdateException("SELF_BASELINE_CHANGED");
                await Task.Run(() => SelfUpgrade.CheckPackage(selected.Path, selected.Digest, out _));
                using var app = Process.GetCurrentProcess();
                if (!FileSafety.SamePath(app.MainModule?.FileName, Path.Combine(SelfUpgrade.Home, SelfUpgrade.Exe)))
                    throw new UpdateException("SELF_BASELINE_CHANGED");
                SaveSelfPending(selected);
                _selfPending = selected;
                _selfNeedsReview = true;
                Guid launch = Guid.NewGuid();
                string cmd = $"--launch-self-upgrade {selected.Id:N} {app.Id} {SelfUpgrade.ProcessStamp(app)} " +
                    $"{selected.Original} {selected.Target} {selected.Digest} \"{selected.Path}\" {launch:N}";
                using var helper = Process.Start(new ProcessStartInfo(worker, cmd) { UseShellExecute = true, Verb = "runas" });
                if (helper == null) throw new UpdateException("SELF_LAUNCH_FAILED");
                var elapsed = Stopwatch.StartNew();
                while (elapsed.Elapsed < TimeSpan.FromSeconds(30))
                {
                    string state = SelfUpgrade.ReadOutcome(selected.Id, selected.Digest, selected.Original, selected.Target, launch);
                    if (state == "READY")
                    {
                        if (OtherMaintenanceRunning) throw new UpdateException("SELF_BUSY");
                        DiscardSelfSelection();
                        _selfClosing = true;
                        Close();
                        return;
                    }
                    if (state == "ABORTED" || state == "BLOCKED" ||
                        (helper.HasExited && helper.ExitCode != 0 && state != "STARTING"))
                        throw new UpdateException("SELF_LAUNCH_FAILED");
                    await Task.Delay(175);
                }
                throw new UpdateException("SELF_LAUNCH_UNKNOWN");
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223)
            {
                _selfPending = previous;
                try
                {
                    _selfNeedsReview = previous != null && Outcome(previous) != "APPLIED";
                    if (previous == null) File.Delete(PendingFile);
                    else SaveSelfPending(previous);
                    _selfFeedback = "已取消 Windows 授权。可重新确认或取消本次选择。";
                }
                catch (Exception failure) when (!(failure is OutOfMemoryException)) { _selfFeedback = SelfError(failure); }
            }
            catch (Exception error) when (!(error is OutOfMemoryException)) { _selfFeedback = SelfError(error); }
            finally
            {
                _selfBusy = false;
                if (!_selfClosing) DrawSelfUpgrade();
            }
        }

        private static string SelfError(Exception error) => (error as UpdateException)?.Code switch
        {
            "SELF_SIGNATURE_INVALID" => "Windows 无法验证此文件的签名或本机信任链。",
            "SELF_PUBLISHER_INVALID" => "此签名并非 NPDownloader 更新信任的发布者。",
            "SELF_PRODUCT_INVALID" => "请选择支持主窗接力的 NPDownloader 原位升级 EXE。",
            "SELF_PACKAGE_CHANGED" => "升级文件已变化，请重新选择。",
            "SELF_NOT_NEWER" => "请选择高于当前安装版本的升级包。",
            "SELF_PENDING_OTHER" => "还有待核对的原操作。请先核对并选择原来的升级包。",
            "SELF_BASELINE_CHANGED" => "原安装状态已变化，请重开后再核对。",
            "SELF_BUSY" => "本机有维护任务，Downloader 将保留打开。",
            _ => "无法确认升级器接手。请核对原操作后再处理。"
        };

        private void DiscardSelfSelection()
        {
            if (_selfSelection is { } keep) RemoveSelfCandidate(keep);
            _selfSelection = null;
        }

        private static void RemoveSelfCandidate(UpgradeSelection chosen)
        {
            try { if (chosen.Path.Length > 0) File.Delete(chosen.Path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
