using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using NPDownloader.Core;

namespace NPDownloader.App
{
    public partial class ConsoleDownloadCard : UserControl
    {
        private bool _featured;
        private static readonly Brush FeedbackNormalFg = new SolidColorBrush(Color.FromRgb(82, 101, 90));
        private static readonly Brush FeedbackErrorFg = new SolidColorBrush(Color.FromRgb(180, 35, 24));

        private ConsoleDownloadService? _service;
        private ConsoleDownloadListing? _listing;
        private ConsoleSetupListing? _installerListing;
        private ConsoleInstallState? _installed;
        private ConsoleSetupRelease? _bundledSetup;
        private CancellationTokenSource? _zipReadCts;
        private CancellationTokenSource? _setupReadCts;
        private CancellationTokenSource? _downloadCts;
        private bool _readingZip;
        private bool _readingSetup;
        private bool _downloading;
        private bool _disposed;
        private bool _installing;
        private bool _nativeInFlight;
        private bool _checking;
        private bool _uninstalling;
        private ConsoleUninstallTarget? _uninstallTarget;
        private string? _downloadingVersion;

        public ConsoleDownloadCard()
        {
            InitializeComponent();
        }

        internal event Action? StateChanged;

        internal bool IsChangingInstallation => _installing || _uninstalling;
        internal bool IsBusy => _readingZip || _readingSetup || _downloading || _checking || _uninstalling;
        internal string? CloudProblem
        {
            get
            {
                var problem = (_readingSetup ? null : _installerListing?.Problem) ?? (_readingZip ? null : _listing?.Problem);
                return _uninstallTarget is not null || _installed?.Pending == true ||
                    problem == FeedbackText.Text ? null : problem;
            }
        }

        internal void SuppressCloudProblem(bool suppress)
        {
            ProblemText.Text = suppress ? "" : CloudProblem ?? "";
            ProblemBorder.Visibility = ProblemText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void Initialize(ConsoleDownloadService service)
        {
            if (service is null) throw new ArgumentNullException(nameof(service));
            if (_disposed) return;
            _service = service;
            _ = RefreshAsync(clearFeedback: false);
        }

        internal Task RefreshAsync(bool clearFeedback = true)
        {
            if (!_downloading && !_uninstalling)
            {
                _installed = _service?.Installer?.ReadLocal();
                _bundledSetup = _service?.Installer?.BuiltIn;
                Render();
            }
            return ReadListingAsync();
        }

        internal void DisposeView()
        {
            _disposed = true;
            CancelListingRead();
            CancelAndDispose(ref _downloadCts);
        }

        internal void ApplyResponsiveLayout(bool narrow)
        {
            ActionColumn.Width = narrow ? new GridLength(0) : GridLength.Auto;
            Grid.SetRow(ActionPanel, narrow ? 1 : 0);
            Grid.SetColumn(ActionPanel, narrow ? 0 : 1);
            ActionPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            double textInset = _featured ? 0 : ConsoleProductIcon.Width + ConsoleProductIcon.Margin.Right;
            ActionPanel.Margin = narrow ? new Thickness(textInset, 6, 0, 0) : new Thickness(0);
            InfoPanel.Margin = narrow ? new Thickness(0) : new Thickness(0, 0, 18, 0);
        }

        internal void ApplyHomeLayout(bool narrow, bool compact)
        {
            ApplyResponsiveLayout(narrow);
            ConsoleProductDescription.Visibility = _featured || compact ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void ApplyProductEmphasis(bool primary)
        {
            _featured = primary;
            ConsoleSurface.Background = primary ? Brushes.White : Brushes.Transparent;
            ConsoleSurface.BorderThickness = primary ? new Thickness(0) : new Thickness(0, 1, 0, 0);
            ConsoleSurface.CornerRadius = primary ? new CornerRadius(8) : new CornerRadius(0);
            ConsoleProductBody.Margin = primary ? new Thickness(24, 12, 24, 10) : new Thickness(12, 10, 12, 6);
            ProgressPanel.Margin = ProgressPanel.Padding = new Thickness(0, primary ? 10 : 5, 0, 0);
            ConsoleFeatureHeader.Visibility = primary ? Visibility.Visible : Visibility.Collapsed;
            ConsoleProductIdentity.Visibility = ConsoleProductIcon.Visibility = ConsoleProductDescription.Visibility =
                primary ? Visibility.Collapsed : Visibility.Visible;
            PrimaryActionButton.Style = (Style)FindResource(primary ? "ConsolePrimaryAction" : "TouchAction");
            DownloadProgressBar.Foreground = (Brush)FindResource("ConsoleActionBrush");
            Render();
        }

        private static void CancelAndDispose(ref CancellationTokenSource? source)
        {
            var current = source;
            source = null;
            if (current is null) return;
            try { current.Cancel(); }
            catch (ObjectDisposedException) { }
            finally { current.Dispose(); }
        }

        private void CancelListingRead()
        {
            CancelAndDispose(ref _zipReadCts);
            CancelAndDispose(ref _setupReadCts);
            if (_readingZip) _listing = null;
            if (_readingSetup) _installerListing = null;
            _readingZip = _readingSetup = false;
        }

        private Task ReadListingAsync() => Task.WhenAll(
            ReadZipListingAsync(),
            ReadListingPartAsync(zip: false, "安装版",
                (service, ct) => service.Installer?.ReadCloudAsync(ct) ?? Task.FromResult(new ConsoleSetupListing(null, null)),
                result => _installerListing = result));

        private Task ReadZipListingAsync() => ReadListingPartAsync(zip: true, "便携 ZIP",
            (service, ct) => service.ReadAsync(ct), result => _listing = result);

        private async Task ReadListingPartAsync<T>(bool zip, string kind,
            Func<ConsoleDownloadService, CancellationToken, Task<T>> read, Action<T?> publish) where T : class
        {
            if (_disposed || _service is not { } service || _downloading || _uninstalling ||
                (zip ? _zipReadCts : _setupReadCts) is not null) return;
            var cts = new CancellationTokenSource();
            var token = cts.Token;
            if (zip)
            {
                _zipReadCts = cts;
                _readingZip = true;
            }
            else
            {
                _setupReadCts = cts;
                _readingSetup = true;
            }
            Render();

            T? result = null;
            string? problem = null;
            try { result = await read(service, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) { problem = $"读取 NPEduConsole {kind}清单失败：{SanitizeError(error)}"; }

            if (_disposed || (zip ? _zipReadCts : _setupReadCts) != cts) return;
            cts.Dispose();
            if (zip)
            {
                _zipReadCts = null;
                _readingZip = false;
            }
            else
            {
                _setupReadCts = null;
                _readingSetup = false;
            }
            publish(result);
            if (problem is not null && !_downloading && string.IsNullOrEmpty(FeedbackText.Text))
                SetFeedback(problem, isError: true);
            Render();
        }

        private enum PrimaryAction { None, Inspect, Open, InstallBuiltIn, InstallCloud, Update }

        private (PrimaryAction Action, ConsoleSetupRelease? Release, string Text) CurrentAction()
        {
            if (_installed?.Pending == true) return (PrimaryAction.Inspect, null, "核对本机");
            var cloud = _readingSetup ? null : _installerListing?.Release;
            if (_installed?.State == "INSTALLED")
            {
                if (cloud is not null && cloud.FileVersion > _installed.FileVersion)
                    return (PrimaryAction.Update, cloud, $"更新到 {cloud.Version}");
                return (PrimaryAction.Open, null, "打开");
            }
            if (_installed?.State == "NOT_INSTALLED")
            {
                if (_bundledSetup is { } builtIn) return (PrimaryAction.InstallBuiltIn, builtIn, "安装内置版");
                if (cloud is not null) return (PrimaryAction.InstallCloud, cloud, "安装云端版");
            }
            return (PrimaryAction.None, null, "");
        }

        private async void PrimaryActionClicked(object sender, RoutedEventArgs e)
        {
            var installer = _service?.Installer;
            if (_disposed || _downloading || _checking || _uninstalling || _uninstallTarget is not null || installer is null) return;
            var action = CurrentAction();
            if (action.Action == PrimaryAction.Open)
            {
                var opened = installer.OpenInstalled();
                if (!opened.Succeeded) SetFeedback(opened.Message, isError: true);
                return;
            }
            if (action.Action == PrimaryAction.Inspect)
            {
                _checking = true;
                Render();
                try
                {
                    var inspected = await Task.Run(installer.InspectPending);
                    if (_disposed) return;
                    _installed = installer.ReadLocal();
                    SetFeedback(inspected.Message, isError: !inspected.Succeeded);
                }
                finally
                {
                    _checking = false;
                    if (!_disposed) Render();
                }
                return;
            }
            if (action.Release is not { } target) return;

            await RunInstallAsync(target, (progress, token) =>
                installer.InstallAsync(target, action.Action == PrimaryAction.InstallBuiltIn, progress, token));
        }

        private async Task RunInstallAsync(ConsoleSetupRelease target,
            Func<IProgress<ConsoleInstallProgress>, CancellationToken, Task<ConsoleInstallResult>> install)
        {
            // An offline install may start while cloud/ZIP inventory is still loading.
            CancelListingRead();
            var cts = new CancellationTokenSource();
            _downloadCts = cts;
            _downloading = _installing = true;
            _downloadingVersion = target.Version;
            SetFeedback(null);
            SetProgress("正在校验安装包…", 0, indeterminate: true);
            Render();
            var progress = new Progress<ConsoleInstallProgress>(step =>
            {
                if (_disposed || _downloadCts != cts) return;
                bool nativeStage = step.Stage is "INSTALL" or "CHECK";
                if (!nativeStage && (cts.IsCancellationRequested || _nativeInFlight)) return;
                _nativeInFlight |= nativeStage;
                string message = step.Stage switch
                {
                    "DOWNLOAD" => $"正在下载 {target.Version} · {step.Percent ?? 0}%",
                    "INSTALL" => $"正在安装 {target.Version}…",
                    "CHECK" => "正在核对本机安装…",
                    _ => "正在校验安装包…"
                };
                SetProgress(message, step.Percent ?? 0, indeterminate: step.Percent is null);
                CancelDownloadButton.Visibility = _nativeInFlight ? Visibility.Collapsed : Visibility.Visible;
            });
            try
            {
                var result = await install(progress, cts.Token);
                if (!_disposed) SetFeedback(result.Message, isError: !result.Succeeded);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (!_disposed) SetFeedback("已取消准备，尚未启动安装。");
            }
            catch (Exception ex)
            {
                if (!_disposed) SetFeedback($"安装需要核对：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                if (_downloadCts == cts) _downloadCts = null;
                cts.Dispose();
                _downloading = _installing = _nativeInFlight = false;
                _downloadingVersion = null;
                if (!_disposed) await RefreshAsync(clearFeedback: false);
            }
        }

        private async void UninstallActionClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _downloading || _checking || _uninstalling || _uninstallTarget is not null ||
                _service?.Installer is not { } installer) return;
            MoreToggle.IsChecked = false;
            _checking = true;
            SetFeedback(null);
            Render();
            try
            {
                var preview = await Task.Run(installer.PreviewUninstall);
                if (_disposed) return;
                _installed = installer.ReadLocal();
                _uninstallTarget = preview.Target;
                if (preview.Target is { } target)
                    UninstallTargetText.Text = $"卸载 {target.WindowsUser} 的 NPEduConsole {target.Version}？";
                else
                    SetFeedback(preview.Problem, isError: true);
            }
            finally
            {
                _checking = false;
                if (!_disposed)
                {
                    Render();
                    if (_uninstallTarget is not null)
                    {
                        CancelUninstallButton.BringIntoView();
                        CancelUninstallButton.Focus();
                    }
                    else if (MoreToggle.IsVisible && MoreToggle.IsEnabled) MoreToggle.Focus();
                }
            }
        }

        private void CancelUninstallClicked(object sender, RoutedEventArgs e)
        {
            _uninstallTarget = null;
            Render();
            if (MoreToggle.IsVisible && MoreToggle.IsEnabled) MoreToggle.Focus();
            else if (PrimaryActionButton.IsVisible && PrimaryActionButton.IsEnabled) PrimaryActionButton.Focus();
        }

        private void PortableChecked(object sender, RoutedEventArgs e)
        {
            if (MoreToggle is not null) MoreToggle.IsChecked = false;
        }

        private void MoreChecked(object sender, RoutedEventArgs e)
        {
            if (PortableToggle is not null) PortableToggle.IsChecked = false;
        }

        private async void ConfirmUninstallClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _downloading || _checking || _uninstalling ||
                _uninstallTarget is not { } target || _service?.Installer is not { } installer) return;
            _uninstallTarget = null;
            _uninstalling = true;
            SetFeedback(null);
            SetProgress("正在核对原安装…", 0, indeterminate: true);
            Render();
            var progress = new Progress<ConsoleInstallProgress>(step =>
            {
                if (_disposed || !_uninstalling) return;
                SetProgress(step.Stage == "CHECK" ? "正在核对本机卸载结果…" : $"正在卸载 {target.Version}…", 0, indeterminate: true);
            });
            try
            {
                var result = await installer.UninstallAsync(target, progress);
                if (!_disposed) SetFeedback(result.Message, isError: !result.Succeeded);
            }
            finally
            {
                _uninstalling = false;
                if (!_disposed) await RefreshAsync(clearFeedback: false);
            }
        }

        private async void DownloadZipClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _readingZip || _checking || _downloading || _uninstalling || _uninstallTarget is not null) return;
            var release = _listing?.Release;
            if (release is null) return;

            string defaultFileName = string.IsNullOrWhiteSpace(release.FileName)
                ? $"NPEduConsole-{release.Version}-win-x64.zip"
                : release.FileName;
            var dialog = new SaveFileDialog
            {
                Title = "保存 NPEduConsole 压缩包",
                FileName = defaultFileName,
                Filter = "ZIP 压缩包 (*.zip)|*.zip",
                DefaultExt = ".zip",
                AddExtension = true,
                OverwritePrompt = false
            };
            var owner = Window.GetWindow(this);
            bool? chosen = owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
            if (chosen != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;
            if (System.IO.File.Exists(dialog.FileName))
            {
                SetFeedback("保存位置已有文件，请另选文件名。", isError: true);
                return;
            }

            await DownloadZipAsync(release, dialog.FileName);
        }

        private async Task DownloadZipAsync(ConsoleReleaseInfo release, string destination)
        {
            if (_disposed || _service is not { } service || _readingZip || _checking || _downloading ||
                _uninstalling || _uninstallTarget is not null || _listing?.Release != release) return;
            var cts = new CancellationTokenSource();
            _downloadCts = cts;
            _downloading = true;
            _downloadingVersion = release.Version;
            SetFeedback(null);
            SetProgress($"正在下载 NPEduConsole {release.Version} 压缩包…", 0, indeterminate: false);
            Render();

            var progress = new Progress<int>(percent =>
            {
                if (_disposed || _downloadCts != cts || cts.IsCancellationRequested) return;
                int value = ClampPercent(percent);
                SetProgress(
                    value == 100
                        ? $"正在校验 NPEduConsole {release.Version} 压缩包…"
                        : $"正在下载 NPEduConsole {release.Version} 压缩包… {value}%",
                    value,
                    indeterminate: value == 100);
            });

            try
            {
                var result = await service.DownloadAsync(release, destination, progress, cts.Token);
                if (!_disposed)
                {
                    string saved = string.IsNullOrWhiteSpace(result.SavedPath) ? "" : $"\n保存位置：{result.SavedPath}";
                    SetFeedback(result.Message + saved, isError: !result.Succeeded);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (!_disposed) SetFeedback("已取消下载 NPEduConsole 压缩包。", isError: false);
            }
            catch (Exception ex)
            {
                if (!_disposed) SetFeedback($"压缩包下载未完成：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                if (_downloadCts == cts) _downloadCts = null;
                cts.Dispose();
                _downloading = false;
                _downloadingVersion = null;
                if (!_disposed) await ReadZipListingAsync();
            }
        }

        private async void SaveBuiltInZipClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _checking || _downloading || _uninstalling || _uninstallTarget is not null) return;
            var release = _service.BuiltInRelease;
            if (release is null) return;

            string defaultFileName = string.IsNullOrWhiteSpace(release.FileName)
                ? $"NPEduConsole-{release.Version}-win-x64.zip"
                : release.FileName;
            var dialog = new SaveFileDialog
            {
                Title = "保存内置 NPEduConsole 压缩包",
                FileName = defaultFileName,
                Filter = "ZIP 压缩包 (*.zip)|*.zip",
                DefaultExt = ".zip",
                AddExtension = true,
                OverwritePrompt = false
            };
            var owner = Window.GetWindow(this);
            bool? chosen = owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
            if (chosen != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;
            if (System.IO.File.Exists(dialog.FileName))
            {
                SetFeedback("保存位置已有文件，请另选文件名。", isError: true);
                return;
            }

            var cts = new CancellationTokenSource();
            _downloadCts = cts;
            _downloading = true;
            _downloadingVersion = release.Version;
            SetFeedback(null);
            SetProgress($"正在保存内置 NPEduConsole {release.Version} 压缩包…", 0, indeterminate: false);
            Render();

            var progress = new Progress<int>(percent =>
            {
                if (_disposed || _downloadCts != cts || cts.IsCancellationRequested) return;
                int value = ClampPercent(percent);
                SetProgress(
                    value == 100
                        ? $"正在校验内置 NPEduConsole {release.Version} 压缩包…"
                        : $"正在保存内置 NPEduConsole {release.Version} 压缩包… {value}%",
                    value,
                    indeterminate: value == 100);
            });

            try
            {
                var result = await _service.SaveBuiltInAsync(dialog.FileName, progress, cts.Token);
                if (!_disposed)
                {
                    string saved = string.IsNullOrWhiteSpace(result.SavedPath) ? "" : $"\n保存位置：{result.SavedPath}";
                    SetFeedback(result.Message + saved, isError: !result.Succeeded);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (!_disposed) SetFeedback("已取消保存内置 NPEduConsole 压缩包。", isError: false);
            }
            catch (Exception ex)
            {
                if (!_disposed) SetFeedback($"保存内置压缩包未完成：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                if (_downloadCts == cts) _downloadCts = null;
                cts.Dispose();
                _downloading = false;
                _downloadingVersion = null;
                if (!_disposed) Render();
            }
        }

        private void CancelDownloadClicked(object sender, RoutedEventArgs e)
        {
            if (!_downloading || _downloadCts is null || _nativeInFlight) return;
            CancelDownloadButton.IsEnabled = false;
            ProgressText.Text = _installing ? "正在取消安装准备…" : $"正在取消 NPEduConsole {_downloadingVersion} 压缩包操作…";
            try { _downloadCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void Render()
        {
            var release = _readingZip ? null : _listing?.Release;
            var builtIn = _service?.BuiltInRelease;
            bool confirming = _uninstallTarget is not null;
            bool pending = _installed?.Pending == true;
            bool busy = _checking || _downloading || _uninstalling || confirming;

            ProgressPanel.Visibility = _downloading || _uninstalling ? Visibility.Visible : Visibility.Collapsed;
            CancelDownloadButton.IsEnabled = _downloading && _downloadCts is { IsCancellationRequested: false };
            CancelDownloadButton.Visibility = _nativeInFlight || _uninstalling ? Visibility.Collapsed : Visibility.Visible;
            CancelDownloadButton.Content = _installing ? "取消准备" : "取消下载";

            if (release is not null && builtIn is not null)
            {
                VersionLineText.Text = $"云端 {release.Version}（{FormatSize(release.SizeBytes)}） · 内置 {builtIn.Version}（{FormatSize(builtIn.SizeBytes)}）";
            }
            else if (release is not null)
            {
                VersionLineText.Text = $"版本 {release.Version} · {FormatSize(release.SizeBytes)}";
            }
            else if (builtIn is not null)
            {
                VersionLineText.Text = $"内置 {builtIn.Version} · {FormatSize(builtIn.SizeBytes)}";
            }
            else if (_readingZip)
            {
                VersionLineText.Text = "Windows x64 · 正在读取可用压缩包…";
            }
            else
            {
                VersionLineText.Text = "Windows x64 · 暂无可下载压缩包";
            }
            bool hasPackage = _listing?.Release is not null || builtIn is not null;
            var action = CurrentAction();
            if (_installed is not null)
                VersionLineText.Text = _installed.State switch
                {
                    "INSTALLED" => $"已安装 {_installed.Version}",
                    "UNKNOWN" when pending => "",
                    "UNKNOWN" => "本机安装待核对",
                    _ when _bundledSetup is { } setup => $"未安装 · 内置 {setup.Version}",
                    _ => "未安装"
                };
            else if (hasPackage && !_featured) VersionLineText.Text += " · x64 便携版";
            VersionLineText.Visibility = VersionLineText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            SummaryText.Text = pending ? (_installed!.PendingAction == "uninstall" ? "上次卸载结果待核对。" : "上次操作结果待核对。") :
                _installed?.Problem ?? (
                _installed is null && hasPackage && _featured ? "Windows x64 便携版，解压即可使用。" : "");
            SummaryText.Visibility = SummaryText.Text.Length == 0 || pending && (_downloading || _uninstalling)
                ? Visibility.Collapsed : Visibility.Visible;
            bool repeatedPending = pending &&
                FeedbackText.Text.EndsWith("请用「核对本机」查看原操作。", StringComparison.Ordinal);
            FeedbackText.Visibility = repeatedPending || string.IsNullOrWhiteSpace(FeedbackText.Text)
                ? Visibility.Collapsed : Visibility.Visible;

            bool hasProblem = !string.IsNullOrWhiteSpace(CloudProblem);
            ProblemBorder.Visibility = hasProblem ? Visibility.Visible : Visibility.Collapsed;
            ProblemText.Text = hasProblem ? CloudProblem : "";

            PrimaryActionButton.Content = _checking && action.Action == PrimaryAction.Inspect ? "正在核对…" : action.Text;
            PrimaryActionButton.Visibility = action.Action == PrimaryAction.None ? Visibility.Collapsed : Visibility.Visible;
            PrimaryActionButton.IsEnabled = !busy;
            bool canShowUninstall = _installed?.State == "INSTALLED" && !pending;
            bool showActions = !confirming && !_uninstalling && !_downloading;
            MoreToggle.Visibility = canShowUninstall ? Visibility.Visible : Visibility.Collapsed;
            MoreToggle.IsEnabled = showActions && !_checking;
            UninstallActionButton.IsEnabled = MoreToggle.IsEnabled && canShowUninstall;
            if (!canShowUninstall || !showActions) MoreToggle.IsChecked = false;
            ActionPanel.Visibility = showActions ? Visibility.Visible : Visibility.Collapsed;
            UninstallConfirmationPanel.Visibility = confirming ? Visibility.Visible : Visibility.Collapsed;
            bool cloudUsable = release is not null;
            bool hasPortableAction = builtIn is not null || cloudUsable;
            PortableToggle.Style = (Style)FindResource(_featured && action.Action == PrimaryAction.None
                ? "FeaturedPortableToggle" : "TouchToggle");
            PortableToggle.Visibility = hasPackage ? Visibility.Visible : Visibility.Collapsed;
            PortableToggle.IsEnabled = showActions && !_checking && hasPortableAction;
            PortableToggle.ToolTip = _readingZip && !hasPortableAction ? "正在检查可用的便携 ZIP…" : null;
            if (!PortableToggle.IsEnabled) PortableToggle.IsChecked = false;

            DownloadZipButton.Content = builtIn is null ? "下载 ZIP" : "下载云端 ZIP";
            DownloadZipButton.Visibility = cloudUsable ? Visibility.Visible : Visibility.Collapsed;
            DownloadZipButton.IsEnabled = !busy && cloudUsable;
            SaveBuiltInZipButton.Visibility = builtIn is not null ? Visibility.Visible : Visibility.Collapsed;
            SaveBuiltInZipButton.IsEnabled = showActions && !_checking && builtIn is not null;

            StateChanged?.Invoke();
        }

        private void SetProgress(string text, int percent, bool indeterminate)
        {
            ProgressText.Text = text;
            DownloadProgressBar.IsIndeterminate = indeterminate;
            if (!indeterminate) DownloadProgressBar.Value = ClampPercent(percent);
        }

        private void SetFeedback(string? message, bool isError = false)
        {
            FeedbackText.Text = message ?? "";
            FeedbackText.Foreground = isError ? FeedbackErrorFg : FeedbackNormalFg;
            FeedbackText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "大小未知";
            if (bytes >= 1024L * 1024L * 1024L)
                return string.Format(CultureInfo.InvariantCulture, "{0:0.##} GB", bytes / (1024d * 1024d * 1024d));
            if (bytes >= 1024L * 1024L)
                return string.Format(CultureInfo.InvariantCulture, "{0:0.#} MB", bytes / (1024d * 1024d));
            if (bytes >= 1024L)
                return string.Format(CultureInfo.InvariantCulture, "{0:0.#} KB", bytes / 1024d);
            return $"{bytes} B";
        }

        private static int ClampPercent(int value) => value < 0 ? 0 : value > 100 ? 100 : value;

        private static string SanitizeError(Exception ex)
        {
            var message = ex.Message?.Trim();
            return string.IsNullOrEmpty(message) ? "操作发生异常，请刷新状态后重试。" : message!;
        }
    }
}
