using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using NPDownloader.Core;

namespace NPDownloader.App
{
    public partial class SoftwareCenterView : UserControl
    {
        private enum ActiveOperation
        {
            None,
            Downloading,
            Installing,
            Updating,
            Uninstalling
        }

        private static readonly Brush BadgeNeutralFg = new SolidColorBrush(Color.FromRgb(23, 102, 76));
        private static readonly Brush BadgeWarnFg = new SolidColorBrush(Color.FromRgb(122, 79, 1));
        private static readonly Brush BadgeErrorFg = new SolidColorBrush(Color.FromRgb(180, 35, 24));
        private static readonly Brush FeedbackNormalFg = new SolidColorBrush(Color.FromRgb(82, 101, 90));
        private static readonly Brush FeedbackErrorFg = new SolidColorBrush(Color.FromRgb(180, 35, 24));

        private LocalSoftwareService? _service;
        private LocalSoftwareSnapshot? _snapshot;
        private CancellationTokenSource? _readCts;
        private CancellationTokenSource? _downloadCts;
        private ActiveOperation _operation;
        private DateTime? _lastCheck;
        private bool _reading, _readingLocal;
        private bool _confirmingUninstall;
        private bool _disposed;
        private string? _operationVersion;

        private SoftwareUse? _softwareUse;
        private SoftwareUse? _pendingUse;
        private bool _renderingUseSelection;
        private string? _usePreferenceFile;

        internal event Action? HeaderStateChanged;
        internal bool CanRefresh { get; private set; } = true;
        internal bool ChoosingUse { get; private set; }
        internal string? CurrentUseLabel => ChoosingUse ? null : _softwareUse switch
        {
            SoftwareUse.Classroom => "教室一体机",
            SoftwareUse.Administrator => "学校管理员",
            _ => null
        };
        internal string CloudHeaderStatus { get; private set; } = "";
        internal string? RefreshHelpText => _confirmingUninstall ? "NPEduTools 正在确认卸载，刷新只检查 NPEduConsole。"
            : _lastCheck is { } time ? $"上次核对本机 {time:HH:mm:ss}" : null;

        public SoftwareCenterView()
        {
            InitializeComponent();
            ConsoleCard.StateChanged += UpdateSharedStatus;
        }

        internal void LoadUse(string? preferenceFile)
        {
            _usePreferenceFile = preferenceFile;
            _softwareUse = SoftwareUsePreference.Read(preferenceFile);
            _pendingUse = _softwareUse;
            ChoosingUse = _softwareUse is null;
            RenderUse();
        }

        internal void ToggleUseChooser()
        {
            if (_softwareUse is null || ChoosingUse) return;
            _pendingUse = _softwareUse;
            ChoosingUse = true;
            RenderUse();
            (_softwareUse == SoftwareUse.Classroom ? ToolsRoleButton : AdminRoleButton).Focus();
        }

        private void ToolsRoleChecked(object sender, RoutedEventArgs e) => SelectUse(SoftwareUse.Classroom);
        private void AdminRoleChecked(object sender, RoutedEventArgs e) => SelectUse(SoftwareUse.Administrator);

        private void SelectUse(SoftwareUse use)
        {
            if (!ChoosingUse || _renderingUseSelection) return;
            _pendingUse = use;
            UseSaveNotice.Visibility = Visibility.Collapsed;
            RenderUseSelection();
        }

        private void ConfirmUseClicked(object sender, RoutedEventArgs e)
        {
            if (!ChoosingUse || _pendingUse is not { } use || use == _softwareUse) return;
            if (!SoftwareUsePreference.Save(_usePreferenceFile, use))
            {
                UseSaveNotice.Visibility = Visibility.Visible;
                return;
            }
            _softwareUse = use;
            CloseUseChooser();
            if (Window.GetWindow(this) is MainWindow window) window.FocusSoftwareRefresh();
        }

        private void CancelUseClicked(object sender, RoutedEventArgs e) => CancelUse();

        private void CancelUse()
        {
            if (!ChoosingUse || _softwareUse is null) return;
            CloseUseChooser();
            if (Window.GetWindow(this) is MainWindow window) window.FocusSoftwareRole();
        }

        private void CloseUseChooser()
        {
            _pendingUse = _softwareUse;
            UseSaveNotice.Visibility = Visibility.Collapsed;
            ChoosingUse = false;
            RenderUse();
        }

        private void UseChooserKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && _softwareUse is not null)
            {
                CancelUse();
                e.Handled = true;
                return;
            }

            if (e.Source is not RadioButton card || (card != ToolsRoleButton && card != AdminRoleButton)) return;
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
            {
                card = card == ToolsRoleButton ? AdminRoleButton : ToolsRoleButton;
                card.Focus();
            }
            else if (e.Key is not (Key.Enter or Key.Space)) return;

            card.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            e.Handled = true;
        }

        private void RenderUseSelection()
        {
            _renderingUseSelection = true;
            try
            {
                ToolsRoleButton.IsChecked = _pendingUse == SoftwareUse.Classroom;
                AdminRoleButton.IsChecked = _pendingUse == SoftwareUse.Administrator;
            }
            finally { _renderingUseSelection = false; }
            ToolsCurrentUseText.Visibility = _softwareUse == SoftwareUse.Classroom ? Visibility.Visible : Visibility.Collapsed;
            AdminCurrentUseText.Visibility = _softwareUse == SoftwareUse.Administrator ? Visibility.Visible : Visibility.Collapsed;
            CancelUseButton.Visibility = _softwareUse is null ? Visibility.Collapsed : Visibility.Visible;
            ConfirmUseButton.IsEnabled = _pendingUse is not null && _pendingUse != _softwareUse;
        }

        private void RenderUse()
        {
            RoleChooser.Visibility = ChoosingUse ? Visibility.Visible : Visibility.Collapsed;
            ProductPanel.Visibility = ChoosingUse ? Visibility.Collapsed : Visibility.Visible;
            RenderUseSelection();
            if (_softwareUse is { } use)
            {
                bool classroom = use == SoftwareUse.Classroom;
                UIElement primary = classroom ? SoftwareCard : ConsoleCard;
                if (ProductPanel.Children[0] != primary)
                {
                    ProductPanel.Children.Remove(primary);
                    ProductPanel.Children.Insert(0, primary);
                }
                SoftwareCard.Margin = classroom ? new Thickness(0) : new Thickness(0, 14, 0, 0);
                ConsoleCard.Margin = classroom ? new Thickness(0, 14, 0, 0) : new Thickness(0);
                SoftwareCard.Background = classroom ? Brushes.White : Brushes.Transparent;
                SoftwareCard.BorderThickness = classroom ? new Thickness(0) : new Thickness(0, 1, 0, 0);
                SoftwareCard.CornerRadius = classroom ? new CornerRadius(8) : new CornerRadius(0);
                ToolsProductBody.Margin = classroom ? new Thickness(24, 12, 24, 10) : new Thickness(12, 10, 12, 6);
                ToolsFeatureHeader.Visibility = classroom ? Visibility.Visible : Visibility.Collapsed;
                ToolsProductIdentity.Visibility = ToolsProductIcon.Visibility = ToolsProductDescription.Visibility =
                    classroom ? Visibility.Collapsed : Visibility.Visible;
                ConsoleCard.ApplyProductEmphasis(!classroom);
                Render();
            }
            HeaderStateChanged?.Invoke();
        }

        internal bool IsChangingInstallation =>
            _operation is ActiveOperation.Installing or ActiveOperation.Updating or ActiveOperation.Uninstalling;

        internal void Initialize(LocalSoftwareService service, ConsoleDownloadService consoleService)
        {
            if (service is null) throw new ArgumentNullException(nameof(service));
            if (consoleService is null) throw new ArgumentNullException(nameof(consoleService));
            if (_disposed) return;
            _service = service;
            ConsoleCard.Initialize(consoleService);
            _ = ReadStateAsync();
        }

        internal void DisposeView()
        {
            _disposed = true;
            CancelAndDispose(ref _readCts);
            CancelAndDispose(ref _downloadCts);
            ConsoleCard.DisposeView();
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

        private void OnViewSizeChanged(object sender, SizeChangedEventArgs e) => ArrangeActions(e.NewSize.Width);

        private void ArrangeActions(double width)
        {
            int actions = 0;
            foreach (UIElement action in ActionPanel.Children)
                if (action.Visibility == Visibility.Visible) actions++;
            ActionPanel.Visibility = actions > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool compact = width < 760;
            bool toolsFeatured = ToolsFeatureHeader.Visibility == Visibility.Visible;
            ToolsProductDescription.Visibility = toolsFeatured || compact ? Visibility.Collapsed : Visibility.Visible;
            bool narrow = toolsFeatured
                ? compact || width < 850 && actions > 2
                : width < 620 || compact && actions > 3;
            ActionColumn.Width = narrow ? new GridLength(0) : GridLength.Auto;
            Grid.SetRow(ActionPanel, narrow ? 1 : 0);
            Grid.SetColumn(ActionPanel, narrow ? 0 : 1);
            ActionPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            ActionPanel.FlowDirection = narrow ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            double textInset = ToolsProductIcon.Visibility == Visibility.Visible ? ToolsProductIcon.Width + ToolsProductIcon.Margin.Right : 0;
            ActionPanel.Margin = narrow ? new Thickness(textInset, 6, 0, 0) : new Thickness(0);
            InfoPanel.Margin = narrow ? new Thickness(0) : new Thickness(0, 0, 18, 0);
            ConsoleCard.ApplyHomeLayout(toolsFeatured ? width < 620 : compact, compact);
        }

        internal async Task RefreshAsync()
        {
            if (_disposed) return;
            await Task.WhenAll(ReadStateAsync(), ConsoleCard.RefreshAsync());
        }

        private string? VisibleCatalogProblem =>
            !_reading && _snapshot?.CatalogProblem is { Length: > 0 } problem ? problem : null;

        private void UpdateSharedStatus()
        {
            bool shared = VisibleCatalogProblem is not null && ConsoleCard.CloudProblem is not null;
            CloudHeaderStatus = shared ? "暂无法检查更新" : "";
            CatalogNoticeText.Text = shared ? "" : VisibleCatalogProblem ?? "";
            CatalogNoticeBorder.Visibility = CatalogNoticeText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            ConsoleCard.SuppressCloudProblem(shared);
            bool toolsBusy = _reading || _confirmingUninstall || _operation != ActiveOperation.None;
            CanRefresh = !toolsBusy || !ConsoleCard.IsBusy;
            HeaderStateChanged?.Invoke();
        }

        private async Task ReadStateAsync()
        {
            if (_disposed || _service is null || _reading || _confirmingUninstall || _operation != ActiveOperation.None) return;
            var cts = new CancellationTokenSource();
            _readCts = cts;
            _reading = _readingLocal = true;
            Render();
            try
            {
                var localReady = new Progress<LocalSoftwareSnapshot>(local =>
                {
                    if (_disposed || _readCts != cts) return;
                    _snapshot = local;
                    _readingLocal = false;
                    _lastCheck = DateTime.Now;
                    Render();
                });
                var snapshot = await _service.ReadAsync(cts.Token, localReady);
                if (_disposed || _readCts != cts) return;
                _snapshot = snapshot;
                _lastCheck = DateTime.Now;
            }
            catch (OperationCanceledException) when (_disposed || cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (_disposed || _readCts != cts) return;
                _snapshot = null;
                SetFeedback($"读取本机软件状态失败：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                if (_readCts == cts)
                {
                    _readCts = null;
                    cts.Dispose();
                    _reading = _readingLocal = false;
                    if (!_disposed) Render();
                }
            }
        }

        private void StopCatalogRead()
        {
            if (_reading)
            {
                CancelAndDispose(ref _readCts);
                _reading = _readingLocal = false;
            }
        }

        private async void PrimaryActionClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _reading || _operation != ActiveOperation.None) return;
            var snapshot = _snapshot;
            if (snapshot is null || snapshot.Latest is not { } release || snapshot.BlockReason is not null) return;

            bool isUpdate;
            string? expectedInstalled;
            if (snapshot.InstallationState == "NOT_INSTALLED")
            {
                isUpdate = false;
                expectedInstalled = null;
            }
            else if (snapshot.InstallationState == "INSTALLED" && snapshot.HasUpdate && !string.IsNullOrWhiteSpace(snapshot.InstalledVersion))
            {
                isUpdate = true;
                expectedInstalled = snapshot.InstalledVersion;
            }
            else
            {
                return;
            }

            _confirmingUninstall = false;
            _operationVersion = release.Version;
            SetFeedback(null);
            try
            {
                if (!snapshot.PackageReady)
                {
                    using var cts = new CancellationTokenSource();
                    _downloadCts = cts;
                    _operation = ActiveOperation.Downloading;
                    var progress = ShowDownload(release.Version, cts);
                    LocalSoftwareResult prepared;
                    try { prepared = await _service.DownloadAsync(release, null, progress, cts.Token); }
                    finally { if (_downloadCts == cts) _downloadCts = null; }
                    if (_disposed) return;
                    if (cts.IsCancellationRequested || !prepared.Succeeded)
                    {
                        SetFeedback(cts.IsCancellationRequested ? "已取消下载，未启动安装。" : prepared.Message, !cts.IsCancellationRequested);
                        return;
                    }
                }

                _operation = isUpdate ? ActiveOperation.Updating : ActiveOperation.Installing;
                SetProgress($"正在{(isUpdate ? "更新到" : "安装")} NPEduTools {release.Version}。请按 Windows 安装器提示操作。",
                    0, indeterminate: true);
                Render();
                var result = await _service.InstallAsync(release, expectedInstalled, new Progress<int>(), CancellationToken.None);
                if (!_disposed) SetFeedback(result.Message, isError: !result.Succeeded);
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    SetFeedback($"{(isUpdate ? "更新" : "安装")}未完成：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                _operation = ActiveOperation.None;
                _operationVersion = null;
                if (!_disposed)
                {
                    Render();
                    await ReadStateAsync();
                }
            }
        }

        private async void InstallBuiltInClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _readingLocal || _operation != ActiveOperation.None) return;
            var snapshot = _snapshot;
            string? builtInVersion = _service.BuiltInVersion;
            if (snapshot is not { InstallationState: "NOT_INSTALLED", BlockReason: null } ||
                string.IsNullOrWhiteSpace(builtInVersion))
                return;

            _confirmingUninstall = false;
            StopCatalogRead();
            _operation = ActiveOperation.Installing;
            _operationVersion = builtInVersion;
            SetFeedback(null);
            SetProgress($"正在安装内置版 NPEduTools {builtInVersion}…（请按 Windows 安装器提示操作）", 0, indeterminate: false);
            Render();

            var progress = new Progress<int>(percent =>
            {
                if (_disposed || !IsChangingInstallation) return;
                int value = ClampPercent(percent);
                SetProgress(
                    value == 100
                        ? $"正在完成内置版 NPEduTools {builtInVersion} 安装，请按 Windows 安装器提示操作。"
                        : $"正在准备并安装内置版 NPEduTools {builtInVersion}… {value}%",
                    value,
                    indeterminate: value == 100);
            });

            try
            {
                var result = await _service.InstallBuiltInAsync(progress, CancellationToken.None);
                if (!_disposed) SetFeedback(result.Message, isError: !result.Succeeded);
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    SetFeedback($"内置版安装未完成：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                _operation = ActiveOperation.None;
                _operationVersion = null;
                if (!_disposed)
                {
                    Render();
                    await ReadStateAsync();
                }
            }
        }

        private IProgress<int> ShowDownload(string version, CancellationTokenSource cts)
        {
            SetProgress($"正在下载安装包 {version}…", 0, indeterminate: false);
            Render();
            return new Progress<int>(percent =>
            {
                if (_disposed || _downloadCts != cts || cts.IsCancellationRequested) return;
                int value = ClampPercent(percent);
                SetProgress(value == 100 ? $"正在核对安装包 {version} 的签名…" : $"正在下载安装包 {version}… {value}%",
                    value, indeterminate: value == 100);
            });
        }

        private async void DownloadOnlyClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _reading || _operation != ActiveOperation.None) return;
            var release = _snapshot?.Latest;
            if (release is null) return;

            var dialog = new SaveFileDialog
            {
                Title = "保存 NPEduTools 安装包",
                FileName = $"NPEduTools-{release.Version}-win-x64-setup.exe",
                Filter = "Windows 安装程序 (*.exe)|*.exe",
                DefaultExt = ".exe",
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

            _confirmingUninstall = false;
            var cts = new CancellationTokenSource();
            _downloadCts = cts;
            _operation = ActiveOperation.Downloading;
            _operationVersion = release.Version;
            SetFeedback(null);
            var progress = ShowDownload(release.Version, cts);

            try
            {
                var result = await _service.DownloadAsync(release, dialog.FileName, progress, cts.Token);
                if (!_disposed)
                {
                    string saved = string.IsNullOrWhiteSpace(result.SavedPath) ? "" : $"\n保存位置：{result.SavedPath}";
                    SetFeedback(result.Message + saved, isError: !result.Succeeded);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (!_disposed) SetFeedback("已取消安装包下载，未改动本机已安装版本。", isError: false);
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    SetFeedback($"安装包下载未完成，已保留本机原状态：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                if (_downloadCts == cts) _downloadCts = null;
                cts.Dispose();
                _operation = ActiveOperation.None;
                _operationVersion = null;
                if (!_disposed)
                {
                    Render();
                    await ReadStateAsync();
                }
            }
        }

        private void CancelDownloadClicked(object sender, RoutedEventArgs e)
        {
            if (_operation != ActiveOperation.Downloading || _downloadCts is null) return;
            CancelDownloadButton.IsEnabled = false;
            ProgressText.Text = $"正在取消下载安装包 {_operationVersion}…";
            try { _downloadCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void OpenClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _readingLocal || _operation != ActiveOperation.None) return;
            var snapshot = _snapshot;
            if (snapshot is not { InstallationState: "INSTALLED" } || string.IsNullOrWhiteSpace(snapshot.InstalledVersion)) return;

            _confirmingUninstall = false;
            Render();
            try
            {
                var result = _service.OpenInstalled(snapshot.InstalledVersion!);
                SetFeedback(result.Message, isError: !result.Succeeded);
                if (!result.Succeeded) _ = ReadStateAsync();
            }
            catch (Exception ex)
            {
                SetFeedback($"未能打开已安装的 NPEduTools：{SanitizeError(ex)}", isError: true);
                _ = ReadStateAsync();
            }
        }

        private void UninstallClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _readingLocal || _confirmingUninstall || _operation != ActiveOperation.None) return;
            var snapshot = _snapshot;
            if (snapshot is not { InstallationState: "INSTALLED", BlockReason: null } ||
                string.IsNullOrWhiteSpace(snapshot.InstalledVersion))
                return;

            _confirmingUninstall = true;
            SetFeedback(null);
            Render();
            CancelUninstallButton.Focus();
        }

        private void MoreActionsClicked(object sender, RoutedEventArgs e)
        {
            if (!MoreActionsButton.IsEnabled || MoreActionsButton.ContextMenu is not { } menu) return;
            menu.PlacementTarget = MoreActionsButton;
            menu.IsOpen = true;
        }

        private void CancelUninstallClicked(object sender, RoutedEventArgs e)
        {
            _confirmingUninstall = false;
            Render();
            MoreActionsButton.Focus();
        }

        private async void ConfirmUninstallClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || !_confirmingUninstall || _service is null || _readingLocal || _operation != ActiveOperation.None) return;
            var snapshot = _snapshot;
            if (snapshot is not { InstallationState: "INSTALLED", BlockReason: null } ||
                string.IsNullOrWhiteSpace(snapshot.InstalledVersion))
            {
                _confirmingUninstall = false;
                Render();
                return;
            }

            string installedVersion = snapshot.InstalledVersion!;
            _confirmingUninstall = false;
            StopCatalogRead();
            _operation = ActiveOperation.Uninstalling;
            _operationVersion = installedVersion;
            SetFeedback(null);
            SetProgress($"正在卸载 NPEduTools {installedVersion}…（请勿关闭窗口，完成后将复核安装登记）", 0, indeterminate: true);
            Render();

            try
            {
                var result = await _service.UninstallAsync(installedVersion, CancellationToken.None);
                if (!_disposed) SetFeedback(result.Message, isError: !result.Succeeded);
            }
            catch (Exception ex)
            {
                if (!_disposed) SetFeedback($"卸载未完成：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                _operation = ActiveOperation.None;
                _operationVersion = null;
                if (!_disposed)
                {
                    Render();
                    await ReadStateAsync();
                }
            }
        }

        private void Render()
        {
            bool busy = _reading || _operation != ActiveOperation.None;
            bool localBusy = _readingLocal || _operation != ActiveOperation.None;
            var snapshot = _snapshot;
            UpdateSharedStatus();

            ProgressPanel.Visibility = _operation != ActiveOperation.None ? Visibility.Visible : Visibility.Collapsed;
            CancelDownloadButton.Visibility = _operation == ActiveOperation.Downloading ? Visibility.Visible : Visibility.Collapsed;
            CancelDownloadButton.IsEnabled = _operation == ActiveOperation.Downloading && _downloadCts is { IsCancellationRequested: false };

            if (snapshot is null)
            {
                SetBadge(_reading ? "读取中" : "状态待核对", BadgeNeutralFg);
                VersionLineText.Text = "正在核对本机已安装版本与可用安装包…";
                StatusSummaryText.Visibility = Visibility.Visible;
                StatusSummaryText.Text = _reading
                    ? "正在读取 Windows 安装登记和软件目录，请稍候。"
                    : "尚未获取本机软件状态，请点击「刷新状态」重试。";
                PrimaryActionButton.Visibility = Visibility.Collapsed;
                InstallBuiltInButton.Visibility = Visibility.Collapsed;
                OpenButton.Visibility = Visibility.Collapsed;
                DownloadOnlyButton.Visibility = Visibility.Collapsed;
                MoreActionsButton.Visibility = Visibility.Collapsed;
                BlockNoticeBorder.Visibility = Visibility.Collapsed;
                CatalogNoticeBorder.Visibility = Visibility.Collapsed;
                UninstallConfirmPanel.Visibility = Visibility.Collapsed;
                return;
            }

            bool isInstalled = snapshot.InstallationState == "INSTALLED" && !string.IsNullOrWhiteSpace(snapshot.InstalledVersion);
            bool isNotInstalled = snapshot.InstallationState == "NOT_INSTALLED";
            bool isUnknown = !isInstalled && !isNotInstalled;
            bool blocked = !string.IsNullOrWhiteSpace(snapshot.BlockReason);
            var latest = snapshot.Latest;
            string? builtInVersion = _service?.BuiltInVersion;
            bool hasBuiltIn = !string.IsNullOrWhiteSpace(builtInVersion);

            VersionLineText.Text = FormatVersionLine(snapshot, builtInVersion, isInstalled, isUnknown);
            RenderBadgeAndSummary(snapshot, builtInVersion, isNotInstalled, isUnknown);
            StatusSummaryText.Visibility = StatusSummaryText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            BlockNoticeBorder.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
            BlockNoticeText.Text = blocked ? $"当前暂不可安装、更新或卸载：{snapshot.BlockReason}" : "";

            string preferredAction = _softwareUse == SoftwareUse.Administrator ? "TouchAction" : "TouchPrimary";
            if (isNotInstalled && latest is not null)
            {
                PrimaryActionButton.Content = hasBuiltIn ? "安装云端版" :
                    snapshot.PackageReady ? $"安装 {latest.Version}" : $"下载安装 {latest.Version}";
                PrimaryActionButton.Style = (Style)FindResource(hasBuiltIn ? "TouchAction" : preferredAction);
                PrimaryActionButton.Visibility = Visibility.Visible;
                PrimaryActionButton.IsEnabled = !busy && !blocked;
            }
            else if (isInstalled && snapshot.HasUpdate && latest is not null)
            {
                PrimaryActionButton.Content = $"更新到 {latest.Version}";
                PrimaryActionButton.Style = (Style)FindResource(preferredAction);
                PrimaryActionButton.Visibility = Visibility.Visible;
                PrimaryActionButton.IsEnabled = !busy && !blocked;
            }
            else
            {
                PrimaryActionButton.Visibility = Visibility.Collapsed;
            }

            InstallBuiltInButton.Visibility = isNotInstalled && hasBuiltIn ? Visibility.Visible : Visibility.Collapsed;
            InstallBuiltInButton.IsEnabled = !localBusy && !blocked;
            InstallBuiltInButton.Style = (Style)FindResource(preferredAction);

            OpenButton.Visibility = isInstalled ? Visibility.Visible : Visibility.Collapsed;
            OpenButton.IsEnabled = !localBusy;
            OpenButton.Style = (Style)FindResource(!snapshot.HasUpdate ? preferredAction : "TouchAction");

            DownloadOnlyButton.Visibility = latest is not null ? Visibility.Visible : Visibility.Collapsed;
            DownloadOnlyButton.IsEnabled = !busy;

            MoreActionsButton.Visibility = isInstalled ? Visibility.Visible : Visibility.Collapsed;
            MoreActionsButton.IsEnabled = !localBusy && !blocked;

            ArrangeActions(ActualWidth);

            bool showConfirm = _confirmingUninstall && isInstalled && !localBusy && !blocked;
            UninstallConfirmPanel.Visibility = showConfirm ? Visibility.Visible : Visibility.Collapsed;
            if (showConfirm)
                UninstallConfirmText.Text = $"卸载本机的 NPEduTools {snapshot.InstalledVersion}？将打开 Windows 卸载程序。";
        }

        private void RenderBadgeAndSummary(LocalSoftwareSnapshot snapshot, string? builtInVersion, bool isNotInstalled, bool isUnknown)
        {
            if (isUnknown)
            {
                SetBadge("安装状态未知", BadgeErrorFg);
                StatusSummaryText.Text = "核对原安装后再刷新。";
                return;
            }

            if (isNotInstalled)
            {
                if (snapshot.PackageReady)
                {
                    SetBadge("已下载（未安装）", BadgeWarnFg);
                    StatusSummaryText.Text = "安装包已验签，可以从这里安装。";
                }
                else if (snapshot.Latest is { } available)
                {
                    SetBadge("未安装", BadgeNeutralFg);
                    StatusSummaryText.Text = !string.IsNullOrWhiteSpace(builtInVersion)
                        ? $"云端安装包 {FormatSize(available.SizeBytes)}。"
                        : $"安装包 {FormatSize(available.SizeBytes)}。";
                }
                else if (!string.IsNullOrWhiteSpace(builtInVersion))
                {
                    SetBadge("未安装", BadgeNeutralFg);
                    StatusSummaryText.Text = "";
                }
                else
                {
                    SetBadge("未安装", BadgeWarnFg);
                    StatusSummaryText.Text = "";
                }
                return;
            }

            if (snapshot.HasUpdate && snapshot.Latest is { } target)
            {
                SetBadge(snapshot.PackageReady ? "可更新（包已下载）" : "发现新版本", BadgeWarnFg);
                StatusSummaryText.Text = snapshot.PackageReady
                    ? "新版安装包已验签。"
                    : $"安装包 {FormatSize(target.SizeBytes)}。更新沿用现有安装位置。";
            }
            else if (_reading || !string.IsNullOrWhiteSpace(snapshot.CatalogProblem))
            {
                SetBadge("已安装", BadgeNeutralFg);
                StatusSummaryText.Text = _reading ? "正在核对云端版本。" : "";
            }
            else
            {
                SetBadge("已安装", BadgeNeutralFg);
                StatusSummaryText.Text = "暂无可用更新。";
            }
        }

        private void SetBadge(string text, Brush foreground)
        {
            StatusBadgeText.Text = text;
            StatusBadgeText.Foreground = foreground;
        }

        private void SetProgress(string text, int percent, bool indeterminate)
        {
            ProgressText.Text = text;
            OperationProgressBar.IsIndeterminate = indeterminate;
            if (!indeterminate) OperationProgressBar.Value = ClampPercent(percent);
        }

        private void SetFeedback(string? message, bool isError = false)
        {
            FeedbackText.Text = message ?? "";
            FeedbackText.Foreground = isError ? FeedbackErrorFg : FeedbackNormalFg;
            FeedbackText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private static string FormatVersionLine(LocalSoftwareSnapshot snapshot, string? builtInVersion, bool isInstalled, bool isUnknown)
        {
            var parts = new System.Collections.Generic.List<string>(3);
            if (isUnknown) parts.Add("本机安装版本待核对");
            else if (isInstalled) parts.Add($"本机 {snapshot.InstalledVersion}");
            if (!string.IsNullOrWhiteSpace(builtInVersion)) parts.Add($"内置 {builtInVersion}");
            if (snapshot.Latest is { } latest)
                parts.Add(isInstalled || isUnknown || !string.IsNullOrWhiteSpace(builtInVersion)
                    ? $"云端 {latest.Version}"
                    : $"可下载 {latest.Version}");
            return string.Join("　·　", parts);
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
