using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NPDownloader.Core;

namespace NPDownloader.App
{
    public partial class BanjianReservationCard : UserControl
    {
        private enum CardAction { None, Open, Install, Update, Preview, Inspect, RefreshLocal }

        private BanjianInstallService? _service;
        private readonly Action<Uri> _launchPreviewPage;
        private Uri? _previewPage;
        private BanjianInstallState? _installed;
        private BanjianSetupListing? _listing;
        private CancellationTokenSource? _readCts;
        private CancellationTokenSource? _installCts;
        private bool _localActionRunning;
        private bool _nativeInFlight;
        private bool _featured;
        private bool _disposed;
        private double _layoutWidth;
        private string? _feedback;

        public BanjianReservationCard() : this(LaunchPreviewPage) { }

        internal BanjianReservationCard(Action<Uri> launchPreviewPage)
        {
            _launchPreviewPage = launchPreviewPage;
            InitializeComponent();
        }

        internal event Action? StateChanged;
        internal bool CanRefresh => _service is not null && _readCts is null && _installCts is null && !_localActionRunning;
        internal bool IsChangingInstallation => _nativeInFlight;

        internal void Initialize(BanjianInstallService? service, Uri? previewPage)
        {
            if (_disposed || service is null || _service is not null) return;
            _service = service;
            _previewPage = previewPage;
            _ = RefreshAsync();
        }

        internal void DisposeView()
        {
            _disposed = true;
            _readCts?.Cancel();
            if (!_nativeInFlight) _installCts?.Cancel();
        }

        internal void ApplyProductEmphasis(bool featured)
        {
            _featured = featured;
            BanjianFeatureHeader.Visibility = BanjianFeaturedStatus.Visibility = Show(featured);
            BanjianProductStatus.Visibility = BanjianIdentity.Visibility = BanjianProductIcon.Visibility = Show(!featured);
            BanjianSurface.Background = featured ? Brushes.White : Brushes.Transparent;
            BanjianSurface.CornerRadius = new CornerRadius(featured ? 8 : 0);
            BanjianSurface.BorderThickness = new Thickness(0, featured ? 0 : 1, 0, 0);
            BanjianProductBody.Margin = featured ? new Thickness(24, 12, 24, 10) : new Thickness(12, 10, 12, 6);
            PrimaryButton.Style = (Style)FindResource(featured ? "BanjianPrimaryAction" : "BanjianAction");
            ApplyHomeLayout(_layoutWidth);
        }

        internal void ApplyHomeLayout(double width)
        {
            _layoutWidth = width;
            BanjianProductDescription.Visibility = Show(!_featured && width >= 760);
            double textInset = _featured ? 0 : BanjianProductIcon.Width + BanjianProductIcon.Margin.Right;
            SoftwareCenterView.ApplyProductActionLayout(ActionPanel, ActionColumn, ProductInfo, width, _featured, textInset);
        }

        internal async Task RefreshAsync()
        {
            if (_disposed || !CanRefresh || _service is not { } service) return;
            using var cts = new CancellationTokenSource();
            _readCts = cts;
            Render();
            try
            {
                var local = await Task.Run(service.ReadLocal, cts.Token);
                if (_disposed || cts.IsCancellationRequested) return;
                _installed = local;
                Render();
                var listing = await service.ReadCloudAsync(cts.Token);
                if (!_disposed && !cts.IsCancellationRequested) _listing = listing;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!_disposed && !cts.IsCancellationRequested)
                {
                    _listing = null;
                    _feedback ??= "暂时无法核对 Banjian 安装，请刷新后重试。";
                }
            }
            finally
            {
                _readCts = null;
                if (!_disposed) Render();
            }
        }

        private (CardAction Action, BanjianSetupRelease? Release, string Text) CurrentAction()
        {
            if (_installed?.Pending == true) return (CardAction.Inspect, null, "核对本机");
            if (_installed?.State == "UNKNOWN") return (CardAction.RefreshLocal, null, "核对本机");
            var release = _readCts is null ? _listing?.Release : null;
            if (_installed?.State == "INSTALLED")
                return release is not null && release.FileVersion > _installed.FileVersion
                    ? (CardAction.Update, release, $"更新到 {release.Version}") : (CardAction.Open, null, "打开软件");
            if (_installed?.State == "NOT_INSTALLED" && release is not null)
                return (CardAction.Install, release, $"下载安装 {release.Version}");
            if (_readCts is null && _installed is { State: "NOT_INSTALLED", Problem: null } && _previewPage is not null)
                return (CardAction.Preview, null, "获取预览版");
            return (CardAction.None, null, "");
        }

        private async void PrimaryClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _installCts is not null || _localActionRunning || _service is not { } service) return;
            var action = CurrentAction();
            if (action.Action == CardAction.Open) await RunLocalAsync(service.OpenInstalled);
            else if (action.Action == CardAction.Preview && _previewPage is { } page) OpenPreviewPage(page);
            else if (action.Action == CardAction.Inspect) await RunLocalAsync(service.InspectPending);
            else if (action.Action == CardAction.RefreshLocal && CanRefresh)
            {
                _feedback = null;
                await RefreshAsync();
            }
            else if (action.Release is { } release && _installed?.Problem is null)
                await RunInstallAsync(release, (progress, token) => service.InstallAsync(release, progress, token));
        }

        private void OpenPreviewPage(Uri page)
        {
            try
            {
                _launchPreviewPage(page);
                _feedback = "安装完成后，回到下载器刷新。";
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                _feedback = "无法打开浏览器。请从 Banjian 官方 GitHub 发布页下载安装包。";
            }
            Render();
        }

        private static void LaunchPreviewPage(Uri page)
        {
            using var browser = Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
        }

        private async void OpenClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _installCts is not null || _localActionRunning || _service is not { } service ||
                _installed?.State != "INSTALLED" || _installed.Pending) return;
            await RunLocalAsync(service.OpenInstalled);
        }

        private async void CloseUnverifiedClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _installCts is not null || _localActionRunning || _nativeInFlight ||
                _service is not { } service || _installed?.Unverified != true) return;
            await RunLocalAsync(service.CloseUnverifiedPending);
        }

        private async Task RunLocalAsync(Func<BanjianInstallResult> action)
        {
            _readCts?.Cancel();
            _localActionRunning = true;
            _feedback = null;
            Render();
            try
            {
                var result = await Task.Run(action);
                if (!_disposed) _feedback = result.Message;
                if (!_disposed && _service is { } service) _installed = await Task.Run(service.ReadLocal);
            }
            catch (Exception)
            {
                if (!_disposed) _feedback = "暂时无法完成操作，请刷新后核对本机安装。";
            }
            finally
            {
                _localActionRunning = false;
                if (!_disposed) Render();
            }
        }

        private async Task RunInstallAsync(BanjianSetupRelease release,
            Func<IProgress<BanjianInstallProgress>, CancellationToken, Task<BanjianInstallResult>> install)
        {
            _readCts?.Cancel();
            using var cts = new CancellationTokenSource();
            _installCts = cts;
            _feedback = null;
            SetProgress("正在校验安装包…", null);
            Render();
            var progress = new SetupProgress(this, step =>
            {
                if (_disposed || _installCts != cts) return;
                bool native = step.Stage is "INSTALL" or "CHECK";
                if (step.Stage == "INSTALL" && cts.IsCancellationRequested) return;
                if (!native && (cts.IsCancellationRequested || _nativeInFlight)) return;
                _nativeInFlight |= native;
                SetProgress(step.Stage switch
                {
                    "DOWNLOAD" => $"正在下载 {release.Version} · {step.Percent ?? 0}%",
                    "INSTALL" => $"正在安装 {release.Version}…",
                    "CHECK" => "正在核对本机安装…",
                    _ => "正在校验安装包…"
                }, step.Percent);
                CancelButton.Visibility = Show(!_nativeInFlight);
            });
            try
            {
                var result = await install(progress, cts.Token);
                if (!_disposed) _feedback = result.Message;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !_nativeInFlight)
            {
                if (!_disposed) _feedback = "已取消准备，未启动安装。";
            }
            catch (Exception)
            {
                if (!_disposed) _feedback = "安装结果待核对，请刷新本机状态。";
            }
            finally
            {
                _installCts = null;
                _nativeInFlight = false;
                if (!_disposed)
                {
                    Render();
                    await RefreshAsync();
                }
            }
        }

        private sealed class SetupProgress(BanjianReservationCard card, Action<BanjianInstallProgress> update)
            : IProgress<BanjianInstallProgress>
        {
            private readonly Progress<BanjianInstallProgress> _queue = new(update);

            public void Report(BanjianInstallProgress step)
            {
                // Hide cancellation and block window close before the service starts Windows Setup.
                if (step.Stage == "INSTALL") card.Dispatcher.Invoke(() => update(step));
                else ((IProgress<BanjianInstallProgress>)_queue).Report(step);
            }
        }

        private void CancelClicked(object sender, RoutedEventArgs e)
        {
            if (_nativeInFlight || _installCts is not { IsCancellationRequested: false } cts) return;
            CancelButton.IsEnabled = false;
            ProgressText.Text = "正在取消安装准备…";
            cts.Cancel();
        }

        private void SetProgress(string text, int? percent)
        {
            ProgressText.Text = text;
            DownloadProgress.IsIndeterminate = percent is null;
            if (percent is int value) DownloadProgress.Value = Math.Max(0, Math.Min(100, value));
        }

        private void Render()
        {
            var action = CurrentAction();
            bool installing = _installCts is not null;
            bool pending = _installed?.Pending == true;
            bool unverified = _installed?.Unverified == true;
            BanjianProductStatus.Text = BanjianFeaturedStatus.Text = installing ? "正在处理" :
                unverified ? "未核实" : pending ? "待核对" : action.Action switch
            {
                CardAction.Open => "已安装",
                CardAction.RefreshLocal => "待核对",
                CardAction.Install => "可安装",
                CardAction.Update => "可更新",
                CardAction.Preview when _listing?.Problem is null => "预览版已发布",
                _ when _readCts is null && _listing?.Problem is not null => "渠道暂不可用",
                _ when _readCts is not null => "正在检查",
                _ => "暂无安装渠道"
            };
            VersionLineText.Text = action.Action switch
            {
                CardAction.Update => $"本机 {_installed!.Version}　·　云端 {action.Release!.Version}",
                CardAction.Install => $"可下载 {action.Release!.Version}",
                CardAction.RefreshLocal => "本机安装版本待核对",
                _ when unverified => "本机安装版本未核实",
                _ when _installed?.Version is { } version => $"本机 {version}",
                _ => ""
            };
            VersionLineText.Visibility = Show(VersionLineText.Text.Length > 0);
            StatusSummaryText.Text = unverified
                ? "安装程序已退出，但本机未确认目标版本。请核对本机；如文件仍未更新，可关闭未核实记录，安装日志会保留。"
                : pending ? "上次安装结果待核对。" : action.Action switch
            {
                CardAction.Update => $"安装包 {SoftwareCenterView.FormatSize(action.Release!.SizeBytes)}。更新沿用现有安装位置。",
                CardAction.Install => $"安装包 {SoftwareCenterView.FormatSize(action.Release!.SizeBytes)}。整机安装，需管理员授权。",
                CardAction.Preview => "在官方发布页下载安装包，下载后手动运行。",
                CardAction.Open when _readCts is not null => "正在核对云端版本。",
                CardAction.Open when _listing?.Problem is null => "暂无可用更新。",
                _ => ""
            };
            StatusSummaryText.Visibility = Show(StatusSummaryText.Text.Length > 0);
            FeedbackText.Text = _feedback ?? (unverified ? _installed?.UnverifiedMessage :
                pending ? null : _installed?.Problem) ??
                (_readCts is null ? _listing?.Problem : null) ?? "";
            FeedbackText.Visibility = Show(FeedbackText.Text.Length > 0);
            PrimaryButton.Visibility = Show(!installing && action.Action != CardAction.None);
            OpenButton.Visibility = Show(!installing && action.Action == CardAction.Update);
            OpenButton.IsEnabled = !_localActionRunning;
            CloseUnverifiedButton.Visibility = Show(!installing && unverified);
            CloseUnverifiedButton.IsEnabled = !_localActionRunning && !_nativeInFlight && _installCts is null;
            PrimaryButton.Content = _localActionRunning && action.Action == CardAction.Inspect ? "正在核对…" : action.Text;
            PrimaryButton.IsEnabled = !_localActionRunning &&
                (action.Action != CardAction.RefreshLocal || _readCts is null) &&
                (action.Action is not (CardAction.Install or CardAction.Update) || _installed?.Problem is null);
            ProgressPanel.Visibility = Show(installing);
            CancelButton.Visibility = Show(!_nativeInFlight);
            CancelButton.IsEnabled = _installCts is { IsCancellationRequested: false };
            ApplyHomeLayout(_layoutWidth);
            StateChanged?.Invoke();
        }

        private static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    }
}
