using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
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
            Importing,
            Installing,
            Updating,
            Uninstalling,
            Checking
        }

        private sealed class OperationFeedback(string action, LocalSoftwareResult? result, string? error = null,
            LocalRelease? retryRelease = null, string? originalVersion = null, string? builtInVersion = null,
            bool downloadCanceled = false)
        {
            internal string Action { get; } = action;
            internal LocalSoftwareResult? Result { get; } = result;
            internal string? Error { get; } = error;
            internal LocalRelease? RetryRelease { get; } = retryRelease;
            internal string? OriginalVersion { get; } = originalVersion;
            internal string? BuiltInVersion { get; } = builtInVersion;
            internal bool DownloadCanceled { get; } = downloadCanceled;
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
        private bool _localCheckFailed;
        private bool _confirmingUninstall;
        private CancellationTokenSource? _uninstallCheck;
        private HostUninstall? _uninstallRule;
        private Guid? _uninstallAttempt;
        private string? _uninstallVersion;
        private Func<string?, string?, CancellationToken, Task<HostUninstall>> _readUninstall = HostPipe.GetUninstallAsync;
        private bool _disposed;
        private string? _operationVersion;
        private OperationFeedback? _operationFeedback;
        private bool _recheckingCatalog;
        private bool _checkedPendingResult;
        private SoftwareUse? _softwareUse;
        private SoftwareUse? _pendingUse;
        private bool _renderingUseSelection;
        private string? _usePreferenceFile;

        private bool NeedsInspection => _operationFeedback?.Result?.Outcome == LocalSoftwareOutcome.NeedsInspection;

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
        internal string? RefreshHelpText => _confirmingUninstall
            ? BanjianCard.CanRefresh ? "NPEduTools 正在确认卸载，刷新只检查 NPEduConsole 和 Banjian。"
                : "NPEduTools 正在确认卸载，刷新只检查 NPEduConsole。"
            : _localCheckFailed ? "本机状态刷新失败"
            : _lastCheck is { } time ? $"上次核对本机 {time:HH:mm:ss}" : null;

        public SoftwareCenterView()
        {
            InitializeComponent();
            ConsoleCard.StateChanged += UpdateSharedStatus;
            SchoolUninstallPanel.ContinueRequested += ContinueManagedUninstall;
            SchoolUninstallPanel.CancelRequested += CancelManagedUninstall;
            BanjianCard.StateChanged += UpdateSharedStatus;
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
                int banjianIndex = classroom ? 1 : 2;
                if (ProductPanel.Children.IndexOf(BanjianCard) != banjianIndex)
                {
                    ProductPanel.Children.Remove(BanjianCard);
                    ProductPanel.Children.Insert(banjianIndex, BanjianCard);
                }
                BanjianCard.ApplyProductEmphasis(classroom);
                BanjianCard.Margin = classroom ? new Thickness(0, 16, 0, 0) : new Thickness(0);
                if (classroom)
                    BanjianCard.SetBinding(MinHeightProperty, new Binding(nameof(ActualHeight)) { Source = SoftwareCard });
                else
                    BindingOperations.ClearBinding(BanjianCard, MinHeightProperty);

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
            BanjianCard.IsChangingInstallation ||
            _operation is ActiveOperation.Installing or ActiveOperation.Updating or ActiveOperation.Uninstalling;

        internal bool HasActiveMaintenance => IsChangingInstallation || ConsoleCard.IsChangingInstallation;

        internal void Initialize(LocalSoftwareService service, ConsoleDownloadService consoleService,
            BanjianInstallService? banjianService = null, Uri? banjianPreviewPage = null)
        {
            if (service is null) throw new ArgumentNullException(nameof(service));
            if (consoleService is null) throw new ArgumentNullException(nameof(consoleService));
            if (_disposed) return;
            _service = service;
            ConsoleCard.Initialize(consoleService);
            BanjianCard.Initialize(banjianService, banjianPreviewPage);
            _ = ReadStateAsync();
        }

        internal void DisposeView()
        {
            _disposed = true;
            _uninstallCheck?.Cancel();
            CancelAndDispose(ref _readCts);
            CancelAndDispose(ref _downloadCts);
            DiscardLocalUpdate();
            ConsoleCard.DisposeView();
            BanjianCard.DisposeView();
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
            bool compact = width < 760;
            bool toolsFeatured = ToolsFeatureHeader.Visibility == Visibility.Visible;
            ToolsProductDescription.Visibility = toolsFeatured || compact ? Visibility.Collapsed : Visibility.Visible;
            double textInset = ToolsProductIcon.Visibility == Visibility.Visible ? ToolsProductIcon.Width + ToolsProductIcon.Margin.Right : 0;
            ApplyProductActionLayout(ActionPanel, ActionColumn, InfoPanel, width, toolsFeatured, textInset);
            ConsoleCard.ApplyHomeLayout(toolsFeatured ? width < 620 : compact, compact);
            BanjianCard.ApplyHomeLayout(width);
        }

        internal static void ApplyProductActionLayout(WrapPanel panel, ColumnDefinition column, FrameworkElement info,
            double width, bool featured, double textInset)
        {
            int actions = 0;
            foreach (UIElement action in panel.Children)
                if (action.Visibility == Visibility.Visible) actions++;
            panel.Visibility = actions > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool compact = width < 760;
            bool narrow = featured
                ? compact || width < 850 && actions > 2
                : width < 620 || compact && actions > 3;
            column.Width = narrow ? new GridLength(0) : GridLength.Auto;
            Grid.SetRow(panel, narrow ? 1 : 0);
            Grid.SetColumn(panel, narrow ? 0 : 1);
            panel.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            panel.FlowDirection = narrow ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
            panel.Margin = narrow ? new Thickness(textInset, 6, 0, 0) : new Thickness(0);
            info.Margin = narrow ? new Thickness(0) : new Thickness(0, 0, 18, 0);
        }

        internal async Task RefreshAsync()
        {
            if (_disposed) return;
            await Task.WhenAll(ReadStateAsync(), ConsoleCard.RefreshAsync(), BanjianCard.RefreshAsync());
        }

        private string? VisibleCatalogProblem =>
            !_reading && _snapshot?.CatalogProblem is { Length: > 0 } problem ? problem : null;

        private void UpdateSharedStatus()
        {
            string? toolsProblem = VisibleCatalogProblem;
            string? consoleProblem = ConsoleCard.CloudProblem;
            bool shared = toolsProblem is not null && consoleProblem is not null;
            string sharedProblem = toolsProblem == CloudRequestPolicy.RateLimitedMessage && consoleProblem == toolsProblem
                ? CloudRequestPolicy.RateLimitedMessage : "暂无法检查更新";
            CloudHeaderStatus = _localCheckFailed ? "本机状态刷新失败" : shared ? sharedProblem : "";
            CatalogNoticeText.Text = shared ? "" : VisibleCatalogProblem ?? "";
            CatalogNoticeBorder.Visibility = CatalogNoticeText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            ConsoleCard.SuppressCloudProblem(shared);
            bool toolsBusy = _reading || _confirmingUninstall || _operation != ActiveOperation.None;
            CanRefresh = !toolsBusy || !ConsoleCard.IsBusy || BanjianCard.CanRefresh;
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
                    _localCheckFailed = false;
                    Render();
                });
                var snapshot = await _service.ReadAsync(cts.Token, localReady);
                if (_disposed || _readCts != cts) return;
                _snapshot = snapshot;
                _lastCheck = DateTime.Now;
                _localCheckFailed = false;
            }
            catch (OperationCanceledException) when (_disposed || cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (_disposed || _readCts != cts) return;
                _snapshot = null;
                _localCheckFailed = true;
                if (_operationFeedback is null)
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

        private async void PrimaryActionClicked(object sender, RoutedEventArgs e) => await InstallCloudAsync();

        private async Task InstallCloudAsync()
        {
            if (_disposed || _service is null || _reading || _operation != ActiveOperation.None || NeedsInspection) return;
            var snapshot = _snapshot;
            if (snapshot is null || snapshot.Latest is not { } release || !snapshot.CanStartInstall) return;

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
            string action = isUpdate ? "更新" : "安装";
            _operationFeedback = null;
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
                        _operationFeedback = cts.IsCancellationRequested
                            ? new(action, null, "本次未启动 Windows 安装程序。", release, expectedInstalled, downloadCanceled: true)
                            : new(action, prepared, retryRelease: release, originalVersion: expectedInstalled);
                        return;
                    }
                }

                _operation = isUpdate ? ActiveOperation.Updating : ActiveOperation.Installing;
                SetProgress($"正在核对安装包 {release.Version}…", 0, indeterminate: true);
                Render();
                var result = await _service.InstallAsync(release, expectedInstalled, new Progress<int>(), CancellationToken.None,
                    ReportNativeProgress(action, release.Version));
                if (!_disposed) ShowResult(new(action, result, retryRelease: release, originalVersion: expectedInstalled));
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    _operationFeedback = new(action, null, SanitizeError(ex));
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

        private async void InstallBuiltInClicked(object sender, RoutedEventArgs e) => await InstallBuiltInAsync();

        private async Task InstallBuiltInAsync()
        {
            if (_disposed || _service is null || _readingLocal || _operation != ActiveOperation.None || NeedsInspection) return;
            var snapshot = _snapshot;
            string? builtInVersion = _service.BuiltInVersion;
            if (snapshot is not { InstallationState: "NOT_INSTALLED", BlockReason: null } ||
                builtInVersion is null)
                return;

            _confirmingUninstall = false;
            StopCatalogRead();
            _operation = ActiveOperation.Installing;
            _operationVersion = builtInVersion;
            _operationFeedback = null;
            SetFeedback(null);
            SetProgress($"正在读取内置安装包 {builtInVersion}…", 0, indeterminate: true);
            Render();

            var progress = new Progress<int>(percent =>
            {
                if (_disposed || !IsChangingInstallation) return;
                int value = ClampPercent(percent);
                SetProgress(
                    value == 100
                        ? $"正在校验内置安装包 {builtInVersion}…"
                        : $"正在读取内置安装包 {builtInVersion} · {value}%",
                    value,
                    indeterminate: value == 100);
            });

            try
            {
                var result = await _service.InstallBuiltInAsync(progress, CancellationToken.None,
                    ReportNativeProgress("安装", builtInVersion));
                if (!_disposed) ShowResult(new("安装", result, builtInVersion: builtInVersion));
            }
            catch (Exception ex)
            {
                if (!_disposed)
                    _operationFeedback = new("安装", null, SanitizeError(ex));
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
            if (_disposed || _service is null || _reading || _operation != ActiveOperation.None || NeedsInspection) return;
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
            _operationFeedback = null;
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
            if (_operation is not (ActiveOperation.Downloading or ActiveOperation.Importing) || _downloadCts is null) return;
            CancelDownloadButton.IsEnabled = false;
            ProgressText.Text = _operation == ActiveOperation.Importing ? "正在取消导入更新包…" :
                $"正在取消下载安装包 {_operationVersion}…";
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
            if (_disposed || _readingLocal || _confirmingUninstall || _operation != ActiveOperation.None || NeedsInspection) return;
            var snapshot = _snapshot;
            if (!CanBeginUninstall(snapshot)) return;

            _confirmingUninstall = true;
            _uninstallVersion = snapshot!.InstalledVersion;
            SetFeedback(null);
            Render();
            switch (snapshot.UninstallProtection)
            {
                case "UNMANAGED": CancelUninstallButton.Focus(); break;
                case "MANAGED": _ = ReadManagedUninstallAsync(null, null); break;
                case "LEGACY": SchoolUninstallPanel.ShowState("当前安装需要先升级，才能核对学校卸载策略。", null, null, null); break;
                default: SchoolUninstallPanel.ShowState("当前绑定待核对。请用原配对 Windows 账号打开 NPEduTools，再重新检查。", null, null, "重新核对"); break;
            }
        }

        private static bool CanBeginUninstall(LocalSoftwareSnapshot? snapshot) =>
            snapshot is { InstallationState: "INSTALLED" } && !string.IsNullOrWhiteSpace(snapshot.InstalledVersion) &&
            (snapshot.BlockReason is null || (snapshot.WaitingForToolsExit && snapshot.UninstallProtection != "UNMANAGED"));

        private void MoreActionsClicked(object sender, RoutedEventArgs e)
        {
            if (!MoreActionsButton.IsEnabled || MoreActionsButton.ContextMenu is not { } menu) return;
            menu.PlacementTarget = MoreActionsButton;
            menu.IsOpen = true;
        }

        private void CancelUninstallClicked(object sender, RoutedEventArgs e)
        {
            CancelManagedUninstall();
        }

        private void CancelManagedUninstall()
        {
            _uninstallCheck?.Cancel();
            _uninstallCheck = null;
            _uninstallRule = null;
            _uninstallAttempt = null;
            _uninstallVersion = null;
            _confirmingUninstall = false;
            SchoolUninstallPanel.ShowState("", null, null, null);
            Render();
            MoreActionsButton.Focus();
        }

        private async void ContinueManagedUninstall(string? password)
        {
            if (!_confirmingUninstall || _uninstallCheck is not null || _uninstallVersion is not { } version) return;
            if (_uninstallAttempt is { } attempt && _service is not null)
            {
                await PerformUninstallAsync(version, attempt);
                return;
            }
            await ReadManagedUninstallAsync(_uninstallRule?.PolicyVersion, password);
        }

        private async Task ReadManagedUninstallAsync(string? policy, string? password)
        {
            using var check = new CancellationTokenSource();
            _uninstallCheck = check;
            string? target = _uninstallRule?.Target;
            SchoolUninstallPanel.ShowState("正在联网核对学校规则…", target, null, null);
            try
            {
                var reply = await _readUninstall(policy, password, check.Token);
                if (!IsCurrentUninstallCheck(check)) return;
                if (reply is { State: "AUTHORIZED", Attempt: { } attempt } && attempt != Guid.Empty)
                {
                    _uninstallAttempt = attempt;
                    SchoolUninstallPanel.ShowState("验证已通过。保存课堂工作并从托盘完整退出 NPEduTools，再继续卸载。",
                        reply.Target, null, "继续卸载");
                }
                else if (reply is { State: "VERIFY", PolicyVersion: { Length: 64 }, Factor: "CLASS_PASSWORD" or "USB" or "ANY" or "ALL" })
                {
                    _uninstallRule = reply;
                    SchoolUninstallPanel.ShowState("Windows 开始卸载前会再次联网核对。", reply.Target, reply.Factor, "验证");
                }
                else
                {
                    _uninstallRule = null;
                    SchoolUninstallPanel.ShowState("学校当前规则禁止卸载，或尚未配置此项。", reply.Target, null, "重新核对");
                }
                SchoolUninstallPanel.FocusAction();
            }
            catch (OperationCanceledException) when (check.IsCancellationRequested) { }
            catch (UpdatePipeException failure)
            {
                if (!IsCurrentUninstallCheck(check)) return;
                bool retryFactors = failure.Code is "UNINSTALL_VERIFICATION_FAILED" or "UNINSTALL_TRY_LATER";
                string message = failure.Code switch
                {
                    "UNINSTALL_VERIFICATION_FAILED" => "验证未通过。请核对本班口令或学校登记的 U 盘。",
                    "UNINSTALL_TRY_LATER" => "验证失败次数过多，请稍后再试。",
                    "UNINSTALL_POLICY_CHANGED" => "学校策略已更新，请重新核对。",
                    "UNINSTALL_BINDING_DETACHED" => "本机仍受原学校保护。请联系原学校管理员核对卸载。",
                    "UNINSTALL_LEGACY_EVIDENCE_REQUIRED" => "升级前的原绑定无法确认。请切回原配对 Windows 账号并重新核对。若原账号也无法恢复，请联系原学校管理员核查设备记录。",
                    "HOST_UNAVAILABLE" or "HOST_ACCESS_DENIED" or "UNINSTALL_ORIGINAL_BINDING_REQUIRED" =>
                        "学校绑定仍受保护。请用原配对 Windows 账号打开 NPEduTools，同时保持联网。",
                    "UNINSTALL_NETWORK_UNAVAILABLE" => "暂时无法联网核对学校策略。连接恢复后可重试。",
                    "UNINSTALL_HTTPS_REQUIRED" => "该学校服务需要 HTTPS 才能验证卸载，请联系学校管理员。",
                    _ => "暂时无法确认学校卸载授权。请重试或联系学校管理员。"
                };
                if (!retryFactors) _uninstallRule = null;
                SchoolUninstallPanel.ShowState(message, target, _uninstallRule?.Factor, retryFactors ? "验证" : "重新核对");
                SchoolUninstallPanel.FocusAction();
            }
            finally { if (ReferenceEquals(_uninstallCheck, check)) _uninstallCheck = null; }
        }

        private bool IsCurrentUninstallCheck(CancellationTokenSource check) =>
            !_disposed && _confirmingUninstall && !check.IsCancellationRequested && ReferenceEquals(_uninstallCheck, check);

        private async void ConfirmUninstallClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || !_confirmingUninstall || _service is null || _readingLocal || _operation != ActiveOperation.None || NeedsInspection) return;
            var snapshot = _snapshot;
            if (snapshot is not { InstallationState: "INSTALLED", BlockReason: null, UninstallProtection: "UNMANAGED" } ||
                string.IsNullOrWhiteSpace(snapshot.InstalledVersion))
            {
                _confirmingUninstall = false;
                Render();
                return;
            }

            await PerformUninstallAsync(snapshot.InstalledVersion!, null);
        }

        private async Task PerformUninstallAsync(string installedVersion, Guid? attempt)
        {
            if (_disposed || _service is null || _operation != ActiveOperation.None || NeedsInspection) return;
            if (attempt is not null)
            {
                var local = await _service.ReadLocalAsync(CancellationToken.None);
                if (_disposed || !_confirmingUninstall || _uninstallAttempt != attempt || _operation != ActiveOperation.None) return;
                if (local.WaitingForToolsExit)
                {
                    SchoolUninstallPanel.ShowState("NPEduTools 仍在运行。请保存工作，并从托盘完整退出后继续。",
                        _uninstallRule?.Target, null, "继续卸载");
                    return;
                }
            }
            _confirmingUninstall = false;
            _uninstallAttempt = null;
            _uninstallRule = null;
            _uninstallVersion = null;
            StopCatalogRead();
            _operation = ActiveOperation.Uninstalling;
            _operationVersion = installedVersion;
            _operationFeedback = null;
            SetFeedback(null);
            SetProgress($"正在核对本机安装 {installedVersion}…", 0, indeterminate: true);
            Render();

            try
            {
                var result = await _service.UninstallAsync(installedVersion, CancellationToken.None,
                    ReportNativeProgress("卸载", installedVersion), attempt);
                if (!_disposed) ShowResult(new("卸载", result));
            }
            catch (Exception ex)
            {
                if (!_disposed) _operationFeedback = new("卸载", null, SanitizeError(ex));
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

            bool inProgress = _operation != ActiveOperation.None;
            bool showLocalUpdate = _localUpdatePreview is not null && !inProgress;
            if (snapshot?.InstallationState is not ("INSTALLED" or "REINSTALL")) _repairDetails = false;
            RenderRepair(snapshot, localBusy);
            bool showSchoolConfirm = _confirmingUninstall && snapshot?.UninstallProtection != "UNMANAGED";
            bool showConfirm = _confirmingUninstall && !showSchoolConfirm && !localBusy &&
                snapshot is { InstallationState: "INSTALLED", InstalledVersion: not null, BlockReason: null };
            // A previous successful operation must not hide newly detected damage.
            if (snapshot?.InstallationIssue is not null && _operationFeedback?.Result?.Succeeded == true)
                _operationFeedback = null;
            bool showResult = _operationFeedback is not null && !inProgress && !showConfirm && !showSchoolConfirm && !showLocalUpdate;
            bool hasOperationState = inProgress || showConfirm || showSchoolConfirm || showLocalUpdate || showResult;
            bool normalActions = !_repairDetails && !inProgress && !showConfirm && !showSchoolConfirm && !showLocalUpdate &&
                (!showResult || _operationFeedback?.Result?.Outcome == LocalSoftwareOutcome.Confirmed);

            ProgressPanel.Visibility = inProgress ? Visibility.Visible : Visibility.Collapsed;
            bool canCancelTransfer = _operation is ActiveOperation.Downloading or ActiveOperation.Importing;
            CancelDownloadButton.Visibility = canCancelTransfer ? Visibility.Visible : Visibility.Collapsed;
            CancelDownloadButton.IsEnabled = canCancelTransfer && _downloadCts is { IsCancellationRequested: false };
            CancelDownloadButton.Content = _operation == ActiveOperation.Importing ? "取消导入" : "取消下载";
            RenderLocalUpdate(showLocalUpdate);
            UninstallConfirmPanel.Visibility = ConfirmUninstallButton.Visibility = CancelUninstallButton.Visibility =
                showConfirm ? Visibility.Visible : Visibility.Collapsed;
            SchoolUninstallPanel.Visibility = showSchoolConfirm ? Visibility.Visible : Visibility.Collapsed;
            if (showConfirm)
                UninstallConfirmText.Text = $"卸载本机版本 {snapshot!.InstalledVersion}？将打开 Windows 卸载程序。";
            RenderOperationResult(showResult);
            InventoryStatus.Visibility = hasOperationState ? Visibility.Collapsed : Visibility.Visible;

            if (snapshot is null)
            {
                SetBadge(_reading ? "读取中" : "状态待核对", BadgeNeutralFg);
                VersionLineText.Text = "正在核对本机已安装版本与可用安装包…";
                StatusSummaryText.Visibility = hasOperationState ? Visibility.Collapsed : Visibility.Visible;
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
                ArrangeActions(ActualWidth);
                return;
            }

            bool isInstalled = snapshot.InstallationState == "INSTALLED" && !string.IsNullOrWhiteSpace(snapshot.InstalledVersion);
            bool isNotInstalled = snapshot.InstallationState == "NOT_INSTALLED";
            bool isUnknown = !isInstalled && !isNotInstalled && !snapshot.NeedsReinstall;
            bool blocked = !string.IsNullOrWhiteSpace(snapshot.BlockReason);
            var latest = snapshot.Latest;
            string? builtInVersion = _service?.BuiltInVersion;
            bool hasBuiltIn = !string.IsNullOrWhiteSpace(builtInVersion);
            var productAction = (Style)FindResource(_softwareUse != SoftwareUse.Administrator ? "TouchPrimary" : "TouchAction");
            VersionLineText.Text = FormatVersionLine(snapshot, builtInVersion, isInstalled, isUnknown);
            RenderBadgeAndSummary(snapshot, builtInVersion, isNotInstalled, isUnknown);
            StatusSummaryText.Visibility = !hasOperationState && StatusSummaryText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

            BlockNoticeBorder.Visibility = blocked && normalActions ? Visibility.Visible : Visibility.Collapsed;
            BlockNoticeText.Text = !blocked ? "" : snapshot.CanStartInstall && snapshot.HasUpdate
                ? "可直接更新。安装前会核对课堂占用和管理权限，交接成功后自动恢复原会话。"
                : snapshot.CanStartInstall ? "新版可申请交接并自动恢复原会话。同版修复前请保存工作并从托盘完整退出。"
                : snapshot.WaitingForToolsExit && snapshot.NeedsReinstall ? "请先退出 NPEduTools，再刷新并重新安装。"
                : snapshot.WaitingForToolsExit ? WindowsLocalSoftware.LegacyHint
                : $"当前暂不可安装、更新或卸载：{snapshot.BlockReason}";

            if (normalActions && isNotInstalled && latest is not null)
            {
                PrimaryActionButton.Content = hasBuiltIn ? "安装云端版" :
                    snapshot.PackageReady ? $"安装 {latest.Version}" : $"下载安装 {latest.Version}";
                PrimaryActionButton.Style = hasBuiltIn ? (Style)FindResource("TouchAction") : productAction;
                PrimaryActionButton.Visibility = Visibility.Visible;
                PrimaryActionButton.IsEnabled = !busy && !blocked;
            }
            else if (normalActions && isInstalled && snapshot.HasUpdate && latest is not null)
            {
                PrimaryActionButton.Content = $"更新到 {latest.Version}";
                PrimaryActionButton.Style = productAction;
                PrimaryActionButton.Visibility = Visibility.Visible;
                PrimaryActionButton.IsEnabled = !busy && snapshot.CanStartInstall;
            }
            else
            {
                PrimaryActionButton.Visibility = Visibility.Collapsed;
            }

            InstallBuiltInButton.Visibility = normalActions && isNotInstalled && hasBuiltIn ? Visibility.Visible : Visibility.Collapsed;
            InstallBuiltInButton.IsEnabled = !localBusy && !blocked;
            InstallBuiltInButton.Style = productAction;

            RepairDetailsButton.Visibility = normalActions && snapshot.InstallationIssue is not null ? Visibility.Visible : Visibility.Collapsed;
            RepairDetailsButton.Content = snapshot.NeedsReinstall ? "重新安装" : "查看详情";
            OpenButton.Visibility = normalActions && isInstalled && snapshot.InstallationIssue is null ? Visibility.Visible : Visibility.Collapsed;
            OpenButton.IsEnabled = !localBusy;
            OpenButton.Style = snapshot.HasUpdate ? (Style)FindResource("TouchAction") : productAction;

            DownloadOnlyButton.Visibility = normalActions && latest is not null ? Visibility.Visible : Visibility.Collapsed;
            DownloadOnlyButton.IsEnabled = !busy;

            MoreActionsButton.Visibility = normalActions && isInstalled ? Visibility.Visible : Visibility.Collapsed;
            UninstallMenuItem.IsEnabled = normalActions && !localBusy && !NeedsInspection && CanBeginUninstall(snapshot);
            MoreActionsButton.IsEnabled = !localBusy && (UninstallMenuItem.IsEnabled || CanImportLocalUpdate || RepairMenuItem.IsEnabled);

            ArrangeActions(ActualWidth);
        }

        private IProgress<LocalSoftwareStage> ReportNativeProgress(string action, string version)
        {
            var operation = _operation;
            return new Progress<LocalSoftwareStage>(stage =>
            {
                if (_disposed || _operation != operation || _operationVersion != version) return;
                string message = stage switch
                {
                    LocalSoftwareStage.VerifyingPackage => $"正在校验安装包 {version}…",
                    LocalSoftwareStage.WaitingForWindows => $"等待 Windows 确认{action} {version}…",
                    LocalSoftwareStage.Running when action == "卸载" => $"正在卸载 NPEduTools {version}。请按 Windows 程序的提示操作。",
                    LocalSoftwareStage.HandingOff => "正在核对原安装并请求停机。若出现管理验证窗口，请在原教室桌面完成验证。",
                    LocalSoftwareStage.CheckingHost => "正在核对原会话的后台连接与运行版本…",
                    LocalSoftwareStage.Running => $"正在{action} NPEduTools {version}…",
                    _ => "正在核对本机结果…"
                };
                SetProgress(message, 0, indeterminate: true);
            });
        }

        private void ShowResult(OperationFeedback feedback)
        {
            _operationFeedback = feedback;
            _checkedPendingResult = false;
            if (feedback.Result is { } result)
            {
                _snapshot = result.WithObservedInstallation(_snapshot);
                if (result.ObservedInstallationState is not null)
                {
                    _lastCheck = DateTime.Now;
                    _localCheckFailed = false;
                }
            }
        }

        private void RenderOperationResult(bool show)
        {
            var feedback = _operationFeedback;
            OperationResultPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show || feedback is null)
            {
                OperationResultAction.Visibility = OperationResultDismiss.Visibility = Visibility.Collapsed;
                return;
            }

            var outcome = feedback.Result?.Outcome;
            bool confirmed = outcome == LocalSoftwareOutcome.Confirmed;
            bool canceled = outcome == LocalSoftwareOutcome.CanceledBeforeNative || feedback.DownloadCanceled;
            bool interrupted = outcome == LocalSoftwareOutcome.DownloadInterrupted;
            bool pending = outcome == LocalSoftwareOutcome.NeedsInspection;
            OperationResultTitle.Text = outcome switch
            {
                LocalSoftwareOutcome.Confirmed when feedback.Result?.RestartUnconfirmed == true => "文件已更新，启动待核对",
                LocalSoftwareOutcome.Confirmed => $"已确认{feedback.Action}",
                LocalSoftwareOutcome.NeedsInspection => $"{feedback.Action}结果待核对",
                LocalSoftwareOutcome.DownloadInterrupted => $"下载中断，尚未开始{feedback.Action}",
                _ when canceled => $"本次{feedback.Action}已取消",
                _ => $"{feedback.Action}未完成"
            };
            OperationResultTitle.Foreground = pending || canceled || interrupted || feedback.Result?.RestartUnconfirmed == true
                ? BadgeWarnFg : confirmed ? BadgeNeutralFg : BadgeErrorFg;
            OperationResultText.Text = DescribeOperationResult(feedback, confirmed, interrupted);
            OperationResultText.Visibility = OperationResultText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            OperationResultTitle.ToolTip = feedback.Result?.UpgradeDiagnostic ?? (confirmed ? feedback.Result?.Message : null);
            bool checkHost = feedback.Result?.HostReady == false;
            OperationResultAction.Content = checkHost ? "重新核对后台" : pending ? "核对本机" : interrupted ? "重新下载" : "重试";
            bool retryBuiltIn = feedback.BuiltInVersion is not null &&
                _snapshot is { InstallationState: "NOT_INSTALLED", BlockReason: null };
            bool retry = !confirmed && (feedback.RetryRelease is not null || retryBuiltIn);
            OperationResultAction.Visibility = pending || checkHost || retry ? Visibility.Visible : Visibility.Collapsed;
            OperationResultAction.IsEnabled = !_recheckingCatalog && (pending || !_reading);
            OperationResultDismiss.Visibility = !confirmed && (!pending || _checkedPendingResult) ? Visibility.Visible : Visibility.Collapsed;
            OperationResultDismiss.Content = pending ? "返回软件操作" : "关闭提示";
        }

        private string DescribeOperationResult(OperationFeedback feedback, bool confirmed, bool interrupted)
        {
            if (feedback.Error is { } error) return error;
            if (interrupted && feedback.RetryRelease is { } target)
            {
                return _snapshot?.InstalledVersion is { } local
                    ? $"本机 {local} · 目标 {target.Version}"
                    : $"目标 {target.Version}";
            }
            var result = feedback.Result;
            if (!confirmed || result is null) return result?.Message ?? "";

            string observation = result.RestartUnconfirmed ? result.Message :
                result.ObservedVersion is { } version ? $"版本 {version}" : "";
            if (_snapshot is not { } snapshot || snapshot.InstallationState == result.ObservedInstallationState &&
                snapshot.InstalledVersion == result.ObservedVersion) return observation;

            string current = snapshot.InstallationState switch
            {
                "INSTALLED" => $"当前安装 {snapshot.InstalledVersion}",
                "NOT_INSTALLED" => "当前未安装",
                _ => "当前安装状态未知"
            };
            return observation.Length == 0 ? current : $"{observation} · {current}";
        }

        private async void OperationResultAction_OnClick(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _operation != ActiveOperation.None || _recheckingCatalog ||
                _operationFeedback is not { } feedback) return;

            if (feedback.Result is { } pending &&
                (pending.Outcome == LocalSoftwareOutcome.NeedsInspection || pending.HostReady == false))
            {
                StopCatalogRead();
                _operation = ActiveOperation.Checking;
                SetProgress("正在重新核对本机结果…", 0, indeterminate: true);
                Render();
                try
                {
                    var result = await _service.RecheckAsync(pending, CancellationToken.None);
                    if (!_disposed)
                    {
                        ShowResult(new(feedback.Action, result));
                        _checkedPendingResult = result.ObservedInstallationState is "INSTALLED" or "NOT_INSTALLED";
                    }
                }
                catch (Exception error)
                {
                    if (!_disposed)
                    {
                        _checkedPendingResult = false;
                        _localCheckFailed = true;
                        _operationFeedback = new(feedback.Action, pending, $"未能重新核对本机。{SanitizeError(error)}");
                    }
                }
                finally
                {
                    _operation = ActiveOperation.None;
                    if (!_disposed)
                    {
                        Render();
                        if (OperationResultPanel.IsVisible)
                        {
                            if (NeedsInspection) OperationResultAction.Focus();
                            else FocusNormalAction();
                        }
                    }
                }
                return;
            }

            if (_reading) return;
            if (feedback.BuiltInVersion is { } builtIn && builtIn == _service.BuiltInVersion)
            {
                await InstallBuiltInAsync();
                return;
            }

            if (feedback.RetryRelease is not { } target) return;
            _recheckingCatalog = true;
            try { await ReadStateAsync(); }
            finally { _recheckingCatalog = false; }
            if (_disposed || _operationFeedback != feedback) return;
            bool originalAvailable = _snapshot is { CanStartInstall: true } snapshot &&
                (feedback.OriginalVersion is null
                    ? snapshot.InstallationState == "NOT_INSTALLED"
                    : snapshot.InstallationState == "INSTALLED" && snapshot.InstalledVersion == feedback.OriginalVersion);
            if (originalAvailable && _snapshot?.Latest is { } latest && target.MatchesPackage(latest))
            {
                await InstallCloudAsync();
                return;
            }
            bool retryLater = originalAvailable && _snapshot?.Latest is null;
            bool localUnknown = _snapshot is null or { InstallationState: "UNKNOWN" };
            string reason = retryLater ? "暂时无法核对云端的原安装包，网络恢复后可重新下载。"
                : localUnknown ? "暂时无法核对本机安装，请先刷新状态。"
                : "本机状态或云端安装包已变化，请核对软件卡中当前可用的操作。";
            _operationFeedback = new(feedback.Action, feedback.Result, reason,
                retryLater || localUnknown ? target : null, feedback.OriginalVersion);
            Render();
        }

        private void OperationResultDismiss_OnClick(object sender, RoutedEventArgs e)
        {
            if (_operation != ActiveOperation.None || NeedsInspection && !_checkedPendingResult) return;
            _operationFeedback = null;
            Render();
            FocusNormalAction();
        }

        private void FocusNormalAction()
        {
            if (RepairDetailsButton.IsVisible && RepairDetailsButton.IsEnabled) RepairDetailsButton.Focus();
            else if (PrimaryActionButton.IsVisible && PrimaryActionButton.IsEnabled &&
                (_snapshot?.HasUpdate == true || _service?.BuiltInVersion is null)) PrimaryActionButton.Focus();
            else if (OpenButton.IsVisible && OpenButton.IsEnabled) OpenButton.Focus();
            else if (InstallBuiltInButton.IsVisible && InstallBuiltInButton.IsEnabled) InstallBuiltInButton.Focus();
            else if (Window.GetWindow(this) is MainWindow window) window.FocusSoftwareRefresh();
        }

        private void RenderBadgeAndSummary(LocalSoftwareSnapshot snapshot, string? builtInVersion, bool isNotInstalled, bool isUnknown)
        {
            if (snapshot.InstallationIssue is not null)
            {
                SetBadge("安装异常", BadgeErrorFg);
                StatusSummaryText.Text = snapshot.NeedsReinstall ? "原安装不完整，可直接重新安装，无需先卸载。" :
                    "部分程序文件缺失或无法读取，可能影响录课和课堂管理。";
                return;
            }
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
            if (snapshot.NeedsReinstall) parts.Add(snapshot.InstalledVersion == "0.0.0.0" ? "原安装已移除" : $"原版本 {snapshot.InstalledVersion}");
            else if (isUnknown) parts.Add("本机安装版本待核对");
            else if (isInstalled) parts.Add($"本机 {snapshot.InstalledVersion}");
            if (!string.IsNullOrWhiteSpace(builtInVersion)) parts.Add($"内置 {builtInVersion}");
            if (snapshot.Latest is { } latest)
                parts.Add(isInstalled || isUnknown || !string.IsNullOrWhiteSpace(builtInVersion)
                    ? $"云端 {latest.Version}"
                    : $"可下载 {latest.Version}");
            return string.Join("　·　", parts);
        }

        internal static string FormatSize(long bytes)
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
