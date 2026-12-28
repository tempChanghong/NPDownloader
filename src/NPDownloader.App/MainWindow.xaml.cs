using System;
using System.ComponentModel;
using System.Configuration;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NPDownloader.Core;

namespace NPDownloader.App
{
    public partial class MainWindow : Window
    {
        private static readonly Brush Waiting = new SolidColorBrush(Color.FromRgb(246, 204, 121));
        private static readonly Brush Ready = new SolidColorBrush(Color.FromRgb(147, 225, 179));
        private static readonly Brush Attention = new SolidColorBrush(Color.FromRgb(255, 180, 168));
        private const string VerifiedIdPrefix = "已验证编号 ";
        private const string ServiceAddressPrefix = "学校服务地址 ";
        private readonly CancellationTokenSource _lifetime = new();
        private readonly CloudRequestPolicy _cloudRequests = new();
        private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromSeconds(5) };
        private HostUpdate? _current;
        private string? _error;
        private string? _installedVersion;
        private DateTime? _lastCheck;
        private bool _reading, _consenting, _recovering;
        private bool _checkingConsent;
        private bool _receiptExpanded;
        private Guid? _receiptPlanId;
        private readonly bool _offlineDebug;

        public MainWindow() : this(OfflineDebugRequested
            ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vs-profile", "software-use-v1.txt")
            : SoftwareUsePreference.UserFile(), OfflineDebugRequested) { }

        internal MainWindow(string? preferenceFile) : this(preferenceFile, false) { }

        private static bool OfflineDebugRequested
        {
            get
            {
#if DEBUG
                return Array.IndexOf(Environment.GetCommandLineArgs(), "--vs-offline-ui") >= 0;
#else
                return false;
#endif
            }
        }

        private MainWindow(string? preferenceFile, bool offlineDebug)
        {
            _offlineDebug = offlineDebug;
            InitializeComponent();
            SoftwareCenter.HeaderStateChanged += RenderSoftwareHeader;
            SoftwareCenter.LoadUse(preferenceFile);
            SetupSelfUpgrade();
            _poll.Tick += async (_, _) => await ReadAsync();
#if DEBUG
            if (_offlineDebug)
            {
                Title = "NPDownloader · 离线界面调试";
                SchoolPresetCard.IsEnabled = RefreshButton.IsEnabled = false;
                SidebarDevice.Text = "离线界面调试";
                LastCheck.Text = "未连接教室后台";
                Loaded += (_, _) => SoftwareCenter.Initialize(
                    OfflineDebugSoftware.Tools(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "vs-profile", "cache")),
                    OfflineDebugSoftware.Console());
            }
            else
#endif
            {
                Loaded += (_, _) =>
                {
                    var publisher = ReadPublisherKey();
                    var banjianChannel = Setting("BanjianInstallerManifestUri");
                    SoftwareCenter.Initialize(CreateLocalSoftwareService(),
                        new ConsoleDownloadService(ReleaseAddresses.ConsoleManifest(Setting("ConsoleReleaseManifestUri")), publisher, _cloudRequests),
                        new BanjianInstallService(ReleaseAddresses.BanjianManifest(banjianChannel), publisher),
                        ReleaseAddresses.BanjianPreviewPage(banjianChannel));
                };
            }
            Closing += (_, args) =>
            {
                if (SoftwareCenter.IsChangingInstallation || (_selfBusy && !_selfClosing)) args.Cancel = true;
            };
            Closed += (_, _) =>
            {
                _poll.Stop();
                SoftwareCenter.DisposeView();
                DiscardSelfSelection();
                _lifetime.Cancel();
                _lifetime.Dispose();
            };
        }

        private async void DownloaderTabChanged(object sender, SelectionChangedEventArgs args)
        {
            if (_offlineDebug || !ReferenceEquals(args.Source, DownloaderTabs) || !IsLoaded) return;
            if (DownloaderTabs.SelectedIndex != 1) { _poll.Stop(); return; }
            SchoolPresetCard.RefreshSavedPreset();
            _poll.Start();
            await ReadAsync();
        }

        private void MinimizeWindowClicked(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

        private void MaximizeRestoreWindowClicked(object sender, RoutedEventArgs e)
        {
            if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
            else SystemCommands.MaximizeWindow(this);
        }

        private void CloseWindowClicked(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

        private async void RefreshSoftwareClicked(object sender, RoutedEventArgs e) => await SoftwareCenter.RefreshAsync();
        private void ChangeSoftwareRoleClicked(object sender, RoutedEventArgs e) => SoftwareCenter.ToggleUseChooser();

        private void RenderSoftwareHeader()
        {
            string? use = SoftwareCenter.CurrentUseLabel;
            string useHelp = use is null ? "" : $"当前用途：{use}";
            SoftwareRoleButton.Visibility = use is null ? Visibility.Collapsed : Visibility.Visible;
            SoftwareRoleButton.ToolTip = use is null ? "更改用途" : $"更改用途（{useHelp}）";
            AutomationProperties.SetHelpText(SoftwareRoleButton, useHelp);
            SoftwareHeaderRefreshButton.Visibility = SoftwareCenter.ChoosingUse ? Visibility.Collapsed : Visibility.Visible;
            SoftwareHeaderRefreshButton.IsEnabled = SoftwareCenter.CanRefresh;
            string? refreshHelp = SoftwareCenter.RefreshHelpText;
            SoftwareHeaderRefreshButton.ToolTip = refreshHelp is null ? "刷新状态" : $"刷新状态\n{refreshHelp}";
            AutomationProperties.SetHelpText(SoftwareHeaderRefreshButton, refreshHelp ?? "");
            SoftwareHeaderCloudStatus.Text = SoftwareCenter.CloudHeaderStatus;
            SoftwareHeaderCloudStatus.Visibility = !SoftwareCenter.ChoosingUse && SoftwareCenter.CloudHeaderStatus.Length > 0
                ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void FocusSoftwareRefresh() => SoftwareHeaderRefreshButton.Focus();
        internal void FocusSoftwareRole() => SoftwareRoleButton.Focus();

        private LocalSoftwareService CreateLocalSoftwareService()
        {
            string cacheRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NPDownloader", "SoftwareCenter", "cache");
            return new LocalSoftwareService(ReleaseAddresses.ToolsCatalog(Setting("LocalSoftwareCatalogUri")), ReadPublisherKey(), cacheRoot,
                _cloudRequests) { ReadHostVersionAsync = HostPipe.ReadRestoredVersionAsync };
        }

        private static string? ReadPublisherKey()
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("NPDownloader.Publisher.xml");
            using var reader = stream is null ? null : new StreamReader(stream);
            return reader?.ReadToEnd();
        }

        private static string? Setting(string key)
        {
            try { return ConfigurationManager.AppSettings[key]; }
            catch (ConfigurationErrorsException) { return null; }
        }

        private async void RefreshClicked(object sender, RoutedEventArgs e) => await ReadAsync();

        private async Task ReadAsync()
        {
            if (_offlineDebug || _reading || _consenting) return;
            var token = _lifetime.Token;
            _reading = true;
            RenderStatus();
            try
            {
                _current = await HostPipe.GetAsync(null, token);
                _error = null;
                _installedVersion = null;
                if (_checkingConsent)
                {
                    SetFeedback(_current.LocalConsent ? null : "已重新读取本机状态，未看到有效的本机同意。");
                    _checkingConsent = false;
                }
            }
            catch (UpdatePipeException ex)
            {
                _current = null;
                _error = ex.Code;
                _installedVersion = null;
                if (ex.Code is "HOST_UNAVAILABLE" or "UnknownCapability" or "SOFTWARE_UPDATE_UNSUPPORTED")
                {
                    // The Inno marker describes the installation, not a running Host or school consent.
                    try
                    {
                        var installed = InnoInstallation.Detect();
                        _installedVersion = installed?.Version;
                        if (installed is null && ex.Code == "HOST_UNAVAILABLE") _error = "HOST_NOT_INSTALLED";
                    }
                    catch (Exception error) when (error is UpdateException or IOException or UnauthorizedAccessException or
                        SecurityException or ArgumentException or NotSupportedException) { }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            finally
            {
                _reading = false;
                if (!token.IsCancellationRequested)
                {
                    _lastCheck = DateTime.Now;
                    RenderStatus();
                }
            }
        }

        private async void ConsentClicked(object sender, RoutedEventArgs e)
        {
            if (_consenting || _reading || _current is not { EnrollmentId: { } id } update || !CanConsent(update))
                return;
            var token = _lifetime.Token;
            _consenting = true;
            SetFeedback(null);
            RenderStatus();
            try
            {
                var accepted = await HostPipe.GetAsync(id, token);
                if (accepted.EnrollmentId != id || !accepted.LocalConsent) throw new UpdatePipeException("CONSENT_CHANGED");
                _current = accepted;
                _error = null;
            }
            catch (UpdatePipeException error)
            {
                _current = null;
                _error = error.Code == "HOST_UNVERIFIED" ? error.Code : null;
                _checkingConsent = _error is null && error.Code != "INVITATION_CHANGED";
                SetFeedback(_error is not null ? "未发送纳管同意。请核对已安装的 NPEduTools 后刷新。"
                    : _checkingConsent ? "本机同意结果尚待核对，正在重新读取学校邀请。"
                    : "学校邀请可能已变化，请在已安装的 NPDownloader 中核对后再试。");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            finally
            {
                _consenting = false;
                if (!token.IsCancellationRequested) RenderStatus();
            }
            if (!token.IsCancellationRequested) await ReadAsync();
        }

        private async void RecoveryClicked(object sender, RoutedEventArgs e)
        {
            if (_recovering || _reading || _error != "HOST_UNAVAILABLE" || RecoveryWorker() is not { } worker) return;
            var token = _lifetime.Token;
            _recovering = true;
            RenderStatus();
            try
            {
                using var process = Process.Start(new ProcessStartInfo(worker, "--recover")
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = Path.GetDirectoryName(worker)
                }) ?? throw new InvalidOperationException();
                SetFeedback("已启动恢复程序，正在等待后台恢复。");
                await Task.Run(process.WaitForExit);
                if (!token.IsCancellationRequested)
                    SetFeedback(process.ExitCode == 0 ? "恢复程序已结束，正在核对教室后台状态。"
                        : "恢复程序未确认完成，请现场检查后刷新状态。");
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223)
            {
                SetFeedback("已取消 Windows 管理员确认。");
            }
            catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                SetFeedback("无法启动恢复程序，请检查 NPDownloader 的安装。");
            }
            finally
            {
                _recovering = false;
                if (!token.IsCancellationRequested) RenderStatus();
            }
            if (!token.IsCancellationRequested) await ReadAsync();
        }

        private static string? RecoveryWorker()
        {
            var install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NPDownloader");
            if (!string.Equals(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                install, StringComparison.OrdinalIgnoreCase))
                return null;
            var journal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "NPDownloader", "Managed", "active.json");
            var worker = Path.Combine(install, "NPDownloader.Worker.exe");
            return File.Exists(journal) && File.Exists(worker) ? worker : null;
        }

        private void RenderStatus()
        {
            bool busy = _reading || _consenting;
            var update = _current;
            var school = ScopeLabel(update?.SchoolName, allowServiceAddress: true);
            var classroom = ScopeLabel(update?.ClassName);
            var device = ScopeLabel(update?.DeviceName);
            var scopeAvailable = school is not null && classroom is not null && device is not null;
            LastCheck.Text = _lastCheck is { } time ? $"上次读取 {time:HH:mm:ss}" : "读取本机教室后台";
            RefreshButton.IsEnabled = !busy;
            SidebarDevice.Text = classroom is not null && !classroom.StartsWith(VerifiedIdPrefix, StringComparison.Ordinal) ? classroom : "本机";
            VersionLine.Text = update?.TargetVersion is { } target && target != update.RunningVersion
                ? $"本机运行 {update.RunningVersion ?? "待核对"}　任务目标 {target}"
                : update?.RunningVersion is { } running ? $"当前运行版本 {running}"
                : _installedVersion is not null ? $"安装登记版本 {_installedVersion}" : "当前版本待核对";
            ManagementBadge.Text = update?.Reason == "STATE_UNKNOWN" ? "待核对" : update?.Enrollment switch
            {
                "MANAGED" when update.LocalConsent && update.State is "APPROVED" or "DEFERRED" or "WAITING_DESKTOP" or "INSTALLING" or "AWAITING_RESTART" =>
                    "学校已批准",
                "MANAGED" when update.LocalConsent => "已纳管",
                "INVITED" => "学校邀请",
                "UNMANAGED" => "未纳管",
                _ => ""
            };
            ScopeCard.Visibility = scopeAvailable ? Visibility.Visible : Visibility.Collapsed;
            var schoolLine = school?.StartsWith(ServiceAddressPrefix, StringComparison.Ordinal) == true ? school : $"学校　{school}";
            ScopeLine.Text = scopeAvailable ? $"{schoolLine}\n班级　{classroom}\n大屏　{device}" : "";
            ScopeHint.Text = update?.Reason == "STATE_UNKNOWN" ? "本机配对范围。学校维护状态待核对。"
                : "学校可为本机批准指定版本的 NPEduTools 升级。";
            ConsentButton.Visibility = update is not null && CanConsent(update) ? Visibility.Visible : Visibility.Collapsed;
            ConsentButton.IsEnabled = !busy;
            RecoveryCard.Visibility = _error == "HOST_UNAVAILABLE" && RecoveryWorker() is not null ? Visibility.Visible : Visibility.Collapsed;
            RecoveryButton.IsEnabled = !busy && !_recovering;

            var (title, detail, tone) = Describe(update, _error, scopeAvailable);
            UpdateTitle.Text = _consenting ? "正在确认本机纳管…" : title;
            UpdateDetails.Text = RecoveryCard.Visibility == Visibility.Visible
                ? "本机留有上次升级记录。可在下方打开「恢复上次升级」，完成后这里会重新读取运行版本。" : detail;
            StateIndicator.Fill = tone;
            RenderReceipt(update?.MaintenanceReceipt);
        }

        private void ToggleReceiptClicked(object sender, RoutedEventArgs e)
        {
            _receiptExpanded = !_receiptExpanded;
            RenderReceipt(_current?.MaintenanceReceipt);
        }

        private void CopyReceiptClicked(object sender, RoutedEventArgs e)
        {
            if (_current?.MaintenanceReceipt is not { } receipt || receipt.PlanId == Guid.Empty) return;
            try
            {
                Clipboard.SetText(FormatReceiptCopy(receipt));
                SetReceiptCopyFeedback("已复制对账摘要（不含校班名称与服务地址）。");
            }
            catch (Exception error) when (error is ExternalException or InvalidOperationException or ThreadStateException)
            {
                SetReceiptCopyFeedback("无法写入剪贴板，请稍后重试。");
            }
        }

        private void RenderReceipt(HostMaintenanceReceipt? receipt)
        {
            if (receipt is null || receipt.PlanId == Guid.Empty)
            {
                _receiptPlanId = null;
                _receiptExpanded = false;
                ReceiptCard.Visibility = Visibility.Collapsed;
                ReceiptBody.Visibility = Visibility.Collapsed;
                SetReceiptCopyFeedback(null);
                return;
            }
            if (_receiptPlanId != receipt.PlanId)
            {
                _receiptPlanId = receipt.PlanId;
                _receiptExpanded = false;
                SetReceiptCopyFeedback(null);
            }
            ReceiptCard.Visibility = Visibility.Visible;
            ReceiptHeading.Text = receipt.IsHistorical ? "本次维护详情 · 上次已确认" : "本次维护详情";
            string updated = FormatUtcTime(receipt.UpdatedAt);
            ReceiptMeta.Text = receipt.IsHistorical
                ? $"上次已确认 · 更新于 {updated}（历史记录，不参与当前状态或恢复）"
                : $"更新于 {updated} · {FormatReceiptStage(receipt.State, receipt.Reason, receipt.RollbackConfirmedAt)}";
            ToggleReceiptButton.Content = _receiptExpanded ? "收起详情" : "展开详情";
            ReceiptBody.Visibility = _receiptExpanded ? Visibility.Visible : Visibility.Collapsed;
            ReceiptDetailsText.Text = FormatReceiptDisplay(receipt);
        }

        private void SetReceiptCopyFeedback(string? message)
        {
            ReceiptCopyFeedback.Text = message ?? "";
            ReceiptCopyFeedback.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private static string FormatReceiptDisplay(HostMaintenanceReceipt receipt) => string.Join("\n",
        [
            $"记录性质：{(receipt.IsHistorical ? "上次已确认（历史记录，不参与当前状态、纳管或恢复）" : "本次维护")}",
            $"任务编号：{receipt.PlanId:D}",
            $"原屏：{FormatOptional(receipt.SchoolName)} / {FormatOptional(receipt.ClassName)} / {FormatOptional(receipt.DeviceName)}",
            $"设备编号：{FormatOptional(receipt.DeviceId)}",
            $"阶段与代码：{FormatReceiptStage(receipt.State, receipt.Reason, receipt.RollbackConfirmedAt)}",
            $"原版本：{FormatOptional(receipt.PreviousVersion)}",
            $"目标版本：{FormatOptional(receipt.TargetVersion)}",
            $"运行版本：{FormatOptional(receipt.RunningVersion)}",
            $"状态更新时间：{FormatUtcTime(receipt.UpdatedAt)}",
            $"最近上报时间：{FormatUtcTime(receipt.ObservedAt)}",
            $"回退确认时间：{FormatUtcTime(receipt.RollbackConfirmedAt, "未确认")}"
        ]);

        private static string FormatReceiptCopy(HostMaintenanceReceipt receipt) => string.Join("\r\n",
        [
            $"记录类型：{(receipt.IsHistorical ? "上次已确认" : "本次维护")}",
            $"任务编号：{receipt.PlanId:D}",
            $"设备编号：{FormatOptional(receipt.DeviceId)}",
            $"阶段与代码：{FormatReceiptStage(receipt.State, receipt.Reason, receipt.RollbackConfirmedAt)}",
            $"原版本：{FormatOptional(receipt.PreviousVersion)}",
            $"目标版本：{FormatOptional(receipt.TargetVersion)}",
            $"运行版本：{FormatOptional(receipt.RunningVersion)}",
            $"状态更新时间：{FormatUtcTime(receipt.UpdatedAt)}",
            $"最近上报时间：{FormatUtcTime(receipt.ObservedAt)}",
            $"回退确认时间：{FormatUtcTime(receipt.RollbackConfirmedAt, "未确认")}"
        ]);

        private static string FormatOptional(string? value, string missing = "未提供")
        {
            var text = value?.Trim();
            return string.IsNullOrEmpty(text) ? missing : text!;
        }

        private static string FormatUtcTime(string? value, string missing = "未提供")
        {
            var text = value?.Trim();
            if (string.IsNullOrEmpty(text)) return missing;
            if ((text!.EndsWith("Z", StringComparison.Ordinal) || text.EndsWith("+00:00", StringComparison.Ordinal)) &&
                DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) &&
                parsed.Offset == TimeSpan.Zero)
                return parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            return "时间格式无效";
        }

        private static string FormatReceiptStage(string? state, string? reason, string? rollbackConfirmedAt)
        {
            var normalizedState = state?.Trim();
            var normalizedReason = reason?.Trim();
            if (string.IsNullOrEmpty(normalizedState)) return "未提供";
            bool hasRollbackConfirm = FormatUtcTime(rollbackConfirmedAt, "") is { Length: > 0 } formatted && formatted != "时间格式无效";
            string label = normalizedState switch
            {
                "APPROVED" => "学校已批准更新",
                "DEFERRED" => "等待安全时机",
                "WAITING_DESKTOP" => "等待教室桌面空闲",
                "INSTALLING" => "正在安装更新",
                "AWAITING_RESTART" => "等待新版后台运行上报",
                "SUCCEEDED" => "升级成功",
                "FAILED" when normalizedReason is "ROLLED_BACK" or "ROLLBACK_SUCCEEDED" && hasRollbackConfirm => "升级失败（已确认原版本重新运行）",
                "FAILED" when normalizedReason is "ROLLED_BACK" or "ROLLBACK_SUCCEEDED" => "升级失败（安装器已报告回退）",
                "FAILED" => "升级失败",
                "CANCELLED" => "学校已取消更新",
                _ => "维护状态待核对"
            };
            string code = string.IsNullOrEmpty(normalizedReason) ? normalizedState! : $"{normalizedState} / {normalizedReason}";
            return $"{label}（{code}）";
        }

        private void SetFeedback(string? message)
        {
            ActionFeedback.Text = message ?? "";
            ActionFeedback.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private static bool CanConsent(HostUpdate update) =>
            update.Enrollment == "INVITED" && !update.LocalConsent && update.EnrollmentId is { } id && id != Guid.Empty &&
            update.Reason is null && ScopeLabel(update.SchoolName, allowServiceAddress: true) is not null && ScopeLabel(update.ClassName) is not null &&
            ScopeLabel(update.DeviceName) is not null;

        private static string? ScopeLabel(string? value, bool allowServiceAddress = false)
        {
            var text = value?.Trim();
            if (text is null || text.Length == 0 || text.Any(char.IsControl) ||
                text.ToUpperInvariant() is "UNKNOWN" or "UNAVAILABLE" or "UNPAIRED" or "UNBOUND" or "NOT_PAIRED" or "UNMANAGED" or
                    "NONE" or "NULL" or "未知" or "未配对" or "未绑定" or "暂无" or "—" or "-")
                return null;
            if (Guid.TryParse(text, out var id))
                return id == Guid.Empty ? null : $"{VerifiedIdPrefix}{id:D}";
            if (Regex.IsMatch(text, @"\Ac[0-9a-z]{24}\z", RegexOptions.CultureInvariant))
                return VerifiedIdPrefix + text;
            if (text.IndexOf("://", StringComparison.Ordinal) >= 0)
                return allowServiceAddress && Uri.TryCreate(text, UriKind.Absolute, out var service) &&
                    service.Scheme is "https" or "http" && service.UserInfo.Length == 0 &&
                    service.Query.Length == 0 && service.Fragment.Length == 0
                    ? ServiceAddressPrefix + service.AbsoluteUri : null;
            return text;
        }

        private static (string Title, string Details, Brush Tone) Describe(HostUpdate? update, string? error, bool hasScope)
        {
            if (error is not null) return error switch
            {
                "HOST_UNAVAILABLE" => ("未连接教室后台", "请启动 NPEduTools 后刷新状态。", Attention),
                "HOST_NOT_INSTALLED" => ("未检测到 NPEduTools 安装登记", "请核对这台大屏是否已安装学校提供的 NPEduTools，然后刷新状态。", Attention),
                "UnknownCapability" or "SOFTWARE_UPDATE_UNSUPPORTED" => ("当前教室后台不支持软件维护", "请先通过学校原有渠道更新 NPEduTools。新版启动后在这里刷新，核对学校邀请即可。", Attention),
                "HOST_ACCESS_DENIED" => ("当前账号无法连接教室后台", "请从运行 NPEduTools 的 Windows 会话打开。", Attention),
                "HOST_UNVERIFIED" => ("无法验证教室后台身份", "请核对本机正式安装的 NPEduTools 后刷新状态。", Attention),
                "UPDATE_UNAVAILABLE" or "SOFTWARE_UPDATE_UNAVAILABLE" => ("教室后台暂未提供软件维护", "请核对本机是否已接入学校。", Waiting),
                _ => ("无法读取教室后台状态", "请稍后刷新并核对 NPEduTools 是否正在运行。", Attention)
            };
            if (update is null) return ("正在读取本机状态…", "", Waiting);
            if (update.Reason == "SOFTWARE_UPDATE_UNSUPPORTED") return ("学校服务尚不支持软件维护", "请联系学校核对服务版本。", Waiting);
            if (update.Reason is "UNPAIRED" or "NOT_PAIRED") return ("设备尚未接入学校", "请先在 NPEduTools 完成本大屏的学校配对。", Waiting);
            if (update.Reason is "STATE_UNKNOWN" or "STATUS_UNKNOWN" && update.State is not "DEFERRED")
                return hasScope ? ("等待确认学校状态", "教室后台暂不能核对学校状态，会在恢复连接后继续。", Waiting) :
                    ("学校配对状态待核对", "请在 NPEduTools 的学校互联中核对本机配对和连接状态。", Waiting);
            if (update.Enrollment == "UNMANAGED")
                return ("设备尚未纳管", "请先在 NPEduTools 核对学校配对，再由学校为本大屏发出纳管邀请。", Waiting);
            if (update.Enrollment == "INVITED")
            {
                if (update.LocalConsent) return ("本机已同意纳管", "正在等待学校服务确认。", Waiting);
                return hasScope ? ("学校邀请本设备纳管", "请核对维护范围后确认。", Waiting) :
                    ("纳管范围待核对", "尚未读到学校、班级和大屏的完整信息，请刷新或联系学校。", Waiting);
            }
            if (update.Enrollment != "MANAGED" || !update.LocalConsent)
                return ("设备纳管状态待确认", "请刷新并核对本机的学校维护授权。", Waiting);
            return update.State switch
            {
                null => ("暂无学校批准的更新", "这台设备将等待学校批准指定版本。", Ready),
                "APPROVED" => ("学校已批准更新", "当前可正常上课使用。终端会在放学且确认空闲后自动准备并安装，无需手动操作。", Waiting),
                "DEFERRED" => update.Reason switch
                {
                    "RECORDING_ACTIVE" or "RECORDING_BUSY" => ("等待录课结束", "当前正在录课，请正常使用。录像安全保存后，终端会自动再次核对能否更新。", Waiting),
                    "STUDY_ACTIVE" or "STUDY_BUSY" => ("等待自习结束", "请继续使用。本场自习结束后，终端会重新核对能否更新。", Waiting),
                    "CLASS_IN_SESSION" => ("等待当天课程结束", "请正常上课。当天最后一节课结束后，终端会重新核对课堂状态。", Waiting),
                    "UPCOMING_ACTIVITY" => ("临近自习或录课，暂缓更新", "约 10 分钟内有计划自习或自动录课，为避免中断本次暂不安装。当前可正常使用，活动结束后会自动再次核对。", Waiting),
                    "DOWNLOADER_UNAVAILABLE" => ("等待更新组件就绪", "教室后台暂未找到或无法启动已安装的更新组件。当前可正常上课；请核对本机 NPDownloader 安装是否完整后刷新，必要时联系学校管理员。", Waiting),
                    "WORKER_UNAVAILABLE" => ("等待更新程序响应", "更新程序准备阶段未正常响应或已超时，本次暂未开始安装。当前可正常使用，终端会稍后重试；若多次出现请刷新或联系学校管理员。", Waiting),
                    "DOWNLOAD_FAILED" => ("等待重新下载更新包", "更新包暂未下载完成，本次未开始安装。当前可正常使用，网络恢复后终端会自动重试，也可稍后刷新查看。", Waiting),
                    "BUSY" => ("等待另一项更新准备结束", "本机更新程序正忙，本次暂缓执行。当前可正常使用，请稍后刷新查看状态。", Waiting),
                    "STATE_UNKNOWN" or "STATUS_UNKNOWN" => ("课堂或校时状态尚待确认", "暂无法确认本机已完全空闲（可能课表校时未就绪、课堂模式未结束，或桌面窗口尚未关闭）。当前可正常使用；若已放学且无需操作，请先关闭 NPEduTools 窗口并稍后刷新。", Waiting),
                    _ => ("等待确认课堂空闲", "暂无法确认当前可安全开始更新。当前可正常使用，终端确认空闲后会自动继续，也可稍后刷新查看。", Waiting)
                },
                "WAITING_DESKTOP" => ("等待教室桌面空闲", "教室端可能仍有窗口打开或交互尚未结束，暂未开始安装。若无需使用，请先关闭 NPEduTools 窗口并暂停操作，确认空闲后会自动继续。", Waiting),
                "INSTALLING" => ("正在交接或安装更新", "请保持大屏开机。安装完成后，学校还要收到新版教室后台的运行上报。", Waiting),
                "AWAITING_RESTART" when update.Reason is "BUSY" or "INSTALLER_BUSY" =>
                    ("正在等待安装器释放", "本机仍有安装程序正在运行，请等待其结束后刷新状态，切勿强行中断。", Waiting),
                "AWAITING_RESTART" when update.Reason is null =>
                    ("等待新版后台运行上报", "安装器已报告完成，但尚未收到新版教室后台启动后的版本上报。请稍等片刻后刷新；若长时间未恢复，可从开始菜单打开 NPEduTools。", Waiting),
                "AWAITING_RESTART" => ("等待核对安装后运行版本", "尚未收到新版教室后台的运行确认。请待安装程序退出后刷新，以核对上方实际运行版本。", Waiting),
                "SUCCEEDED" when update.TargetVersion is not null && update.TargetVersion == update.RunningVersion =>
                    ("升级成功", "新版教室后台已运行，学校已收到版本上报。", Ready),
                "SUCCEEDED" => ("运行版本待核对", "学校已记录任务完成，仍需核对本机正在运行的版本。", Waiting),
                "FAILED" => update.Reason switch
                {
                    "ROLLED_BACK" or "ROLLBACK_SUCCEEDED" when update.RollbackConfirmed && update.PreviousVersion is { } baseline =>
                        ("学校已确认原版本重新运行", $"本次升级失败，学校已确认原版 {baseline} 重新运行。本机当前运行版本见上方。", Ready),
                    "ROLLED_BACK" or "ROLLBACK_SUCCEEDED" => ("安装器已报告回退", "仅收到安装器回退报告，学校尚未确认原版后台已重新运行。请稍等并刷新；若后台未启动，可从开始菜单打开 NPEduTools 后在学校端核对。", Waiting),
                    "APP_START_FAILED" => ("教室程序启动失败", "请从开始菜单打开 NPEduTools，再刷新查看本机运行版本。", Attention),
                    "ROLLBACK_FAILED" or "RECOVERY_REQUIRED" => ("本次升级需要现场核对", "请核对上方运行版本。后台离线且有未完成记录时，可在本页打开「恢复上次升级」。", Attention),
                    _ => ("升级失败", "请核对上方实际运行版本，必要时联系学校管理员。", Attention)
                },
                "CANCELLED" => ("学校已取消更新", "本次更新任务已结束。", Waiting),
                _ => ("更新状态待核对", "请刷新本机状态。", Waiting)
            };
        }
    }
}
