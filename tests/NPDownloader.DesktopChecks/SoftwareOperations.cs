using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NPDownloader.App;
using NPDownloader.Core;

internal static partial class Program
{
    private static void CheckSoftwareOperations(string output)
    {
        // The real view and signed-package logic run on an unshown WPF tree. The only install platform here is inert.
        var oldContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            using var signingKey = new RSACryptoServiceProvider(3072, new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey });
            using var installGate = new ManualResetEventSlim();
            using var networkGate = new ManualResetEventSlim();
            string roleFile = Path.Combine(output, "role-operations-" + Guid.NewGuid().ToString("N") + ".txt");
            Check(SoftwareUsePreference.Save(roleFile, SoftwareUse.Classroom), "isolated operation fixture chose classroom use");
            var shell = new MainWindow(roleFile);
            var root = (FrameworkElement)shell.Content;
            var tabs = Part<TabControl>(shell, "DownloaderTabs");
            var view = Part<SoftwareCenterView>(shell, "SoftwareCenter");
            var softwareScroll = Part<ScrollViewer>(view, "SoftwareProductScrollViewer");
            var resultPanel = Part<Panel>(view, "OperationResultPanel");
            var progressPanel = Part<Panel>(view, "ProgressPanel");
            var confirmPanel = Part<Panel>(view, "UninstallConfirmPanel");
            var commands = Part<WrapPanel>(view, "ActionPanel");
            var infoPanel = Part<Grid>(view, "InfoPanel");
            var cardGrid = Part<Grid>(view, "CardHeaderGrid");
            var consoleCard = Part<ConsoleDownloadCard>(view, "ConsoleCard");
            var title = Part<TextBlock>(view, "OperationResultTitle");
            var details = Part<TextBlock>(view, "OperationResultText");
            var progress = Part<TextBlock>(view, "ProgressText");
            var bar = Part<ProgressBar>(view, "OperationProgressBar");
            var next = Part<Button>(view, "OperationResultAction");
            var dismiss = Part<Button>(view, "OperationResultDismiss");
            var refresh = Part<Button>(shell, "SoftwareHeaderRefreshButton");
            var builtIn = Part<Button>(view, "InstallBuiltInButton");
            var update = Part<Button>(view, "PrimaryActionButton");
            var open = Part<Button>(view, "OpenButton");
            var confirm = Part<Button>(view, "ConfirmUninstallButton");
            // Match the installed bundle root even if the test output uses mixed separators.
            string scratch = Path.Combine(Path.GetFullPath(output), "fixture-" + Guid.NewGuid().ToString("N"));
            string bundle = Path.Combine(scratch, "bundle");
            Directory.CreateDirectory(bundle);
            const string old = "1.1.10.3", latest = "1.1.10.4";
            const string catalog = "https://fixture.invalid/catalog.json", download = "https://fixture.invalid/tools.zip";
            var platform = new DesktopInstallFixture(Path.Combine(scratch, "installed"), old, installGate);
            WriteFixturePackage(bundle, old, signingKey, platform.Files);
            bool cloudAvailable = false;
            bool updateStreamOpened = false;
            int attempts = 0;
            int transportCalls = 0;
            var actionAnchors = new Dictionary<double, double>();
            var service = new LocalSoftwareService(catalog, signingKey.ToXmlString(false), Path.Combine(scratch, "cache"), platform,
                () => new DesktopTransport(request =>
                {
                    Interlocked.Increment(ref transportCalls);
                    if (!cloudAvailable) throw new HttpRequestException("fixture offline");
                    if (request.RequestUri.AbsoluteUri == catalog)
                    {
                        string json = $"{{\"releases\":[{{\"version\":\"{latest}\",\"url\":\"{download}\",\"sha256\":\"{Digest}\",\"sizeBytes\":200000}}]}}";
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
                    }
                    if (request.RequestUri.AbsoluteUri != download) throw new InvalidOperationException("unexpected fixture endpoint");
                    Interlocked.Increment(ref attempts);
                    updateStreamOpened = true;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenPackageBody(networkGate)) };
                }), bundle);
            try
            {
                view.Initialize(service, new ConsoleDownloadService(null));
                Layout(root, new Size(700, 500));
                WaitFor(() => builtIn.IsEnabled && Visible(builtIn) && refresh.IsEnabled,
                    $"offline built-in action (package {service.BuiltInVersion ?? "missing"})");
                Click(builtIn);
                WaitFor(() => progress.Text.Contains("正在安装") && bar.IsIndeterminate, "native install progress");
                Check(!progress.Text.Contains("按 Windows 程序的提示"), "one-click installation progress stays in Downloader without wizard instructions");
                Click(builtIn); // A queued second click must not launch another Setup.
                Check(!Visible(resultPanel) && !Visible(confirmPanel) && !Visible(Part<Button>(view, "CancelDownloadButton")),
                    "native stage has no download cancellation");
                Capture("offline-installing", progressPanel, null);
                installGate.Set();
                WaitFor(() => Visible(resultPanel) && title.Text == "已确认安装", "verified offline install");
                Check(platform.Installs == 1 && attempts == 0 && details.Text.Contains(old) && Bold(view, open) && !Visible(dismiss),
                    "verified offline install runs once and restores Open in place without a dismiss action");
                Capture("offline-installed", resultPanel, open);
                RefreshAndReturn("已确认安装");

                cloudAvailable = true;
                Click(refresh);
                WaitFor(() => Visible(update) && update.IsEnabled, "cloud update available");
                Click(update);
                WaitFor(() => updateStreamOpened && !bar.IsIndeterminate && bar.Value > 0, "actual first transfer chunk");
                Check(Visible(progressPanel) && !Visible(resultPanel) && bar.Value < 100, "cloud transfer shows real partial progress");
                Capture("update-download", progressPanel, Part<Button>(view, "CancelDownloadButton"));
                cloudAvailable = false;
                networkGate.Set();
                WaitFor(() => Visible(resultPanel) && title.Text == "下载中断，尚未开始更新" && next.IsEnabled, "interrupted cloud update");
                Check(platform.Version == old && platform.Installs == 1 && attempts == 1 && (string)next.Content == "重新下载",
                    "disconnect preserves the original version and provides a deliberate retry");
                Check(Bold(view, next) && !Visible(open) && details.Text.Contains(old) && details.Text.Contains(latest),
                    "the active recovery replaces the normal commands and identifies both versions");
                Capture("update-disconnected", resultPanel, next);
                RefreshAndReturn("下载中断，尚未开始更新");
                var use = Part<Button>(shell, "SoftwareRoleButton");
                Click(use);
                SelectRole(Part<RadioButton>(view, "AdminRoleButton"));
                Click(Part<Button>(view, "ConfirmUseButton"));
                Check(title.Text == "下载中断，尚未开始更新" && Visible(resultPanel) && platform.Installs == 1 && attempts == 1,
                    "switching persona keeps the same operation and does not restart the download");
                Click(use);
                SelectRole(Part<RadioButton>(view, "ToolsRoleButton"));
                Click(Part<Button>(view, "ConfirmUseButton"));
                Click(next);
                WaitFor(() => details.Text.Contains("暂时无法核对云端") && next.IsEnabled, "retry while offline");
                Check(attempts == 1 && platform.Installs == 1, "offline retry validates the catalog without relaunching");
                platform.Blocked = true;
                Click(next);
                WaitFor(() => details.Text.Contains("本机状态或云端安装包已变化") && !Visible(next), "offline retry notices a newly occupied machine");
                Check(attempts == 1 && platform.Installs == 1, "a changed local state cannot retry the former update");
                platform.Blocked = false;
                RefreshAndReturn("下载中断，尚未开始更新");
                Click(dismiss);

                var uninstallItem = Part<MenuItem>(view, "UninstallMenuItem");
                var managedPanel = Part<ManagedUninstallPanel>(view, "SchoolUninstallPanel");
                var verifyManaged = Part<Button>(managedPanel, "VerifyButton");
                var cancelManaged = Part<Button>(managedPanel, "CancelButton");
                var managedPassword = Part<PasswordBox>(managedPanel, "PasswordInput");
                var managedMessage = Part<TextBlock>(managedPanel, "MessageLine");
                platform.UninstallProtection = "MANAGED";
                Set(view, "_readUninstall", (Func<string, string, CancellationToken, Task<HostUninstall>>)((policy, password, _) =>
                    policy is null ? Task.FromResult(new HostUninstall
                    { State = "VERIFY", Target = "测试学校 · 七班 · 后屏", Factor = "CLASS_PASSWORD", PolicyVersion = Digest }) :
                    password != "fixture-pass" ? Task.FromException<HostUninstall>(new UpdatePipeException("UNINSTALL_VERIFICATION_FAILED")) :
                    Task.FromResult(new HostUninstall { State = "AUTHORIZED", Target = "测试学校 · 七班 · 后屏", Attempt = Guid.NewGuid() })));
                Click(refresh);
                WaitFor(() => refresh.IsEnabled && Part<Button>(view, "MoreActionsButton").IsEnabled, "managed installation was read");
                uninstallItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                WaitFor(() => Visible(managedPanel) && Visible(managedPassword) && Visible(verifyManaged), "managed uninstall uses an inline policy form");
                managedPassword.Password = "draft-only";
                var consoleListing = typeof(ConsoleDownloadCard).GetField("_listing", Private);
                consoleListing.SetValue(consoleCard, null);
                Click(refresh);
                Check(Visible(managedPanel) && Visible(verifyManaged) && managedPassword.Password == "draft-only" &&
                    platform.Uninstalls == 0 && refresh.ToolTip is string managedRefresh && managedRefresh.Contains("只检查 NPEduConsole"),
                    "global refresh leaves the original managed uninstall confirmation in place without starting it");
                WaitFor(() => consoleListing.GetValue(consoleCard) is not null, "Console still refreshes during Tools confirmation");
                Check(!Visible(confirmPanel) && platform.Uninstalls == 0 && !verifyManaged.IsDefault,
                    "a managed device never takes the unmanaged confirmation path");
                foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
                {
                    Layout(root, size);
                    Check(WithinViewport(verifyManaged, root, size) && WithinViewport(cancelManaged, root, size),
                        $"managed uninstall confirmation and cancel fit at {size.Width}x{size.Height}");
                    Shot(root, size, 144, output, "managed-uninstall-verify");
                }
                managedPassword.Password = "wrong";
                Click(verifyManaged);
                WaitFor(() => managedMessage.Text.Contains("验证未通过"), "incorrect password keeps verification available");
                Check(managedPassword.Password.Length == 0 && platform.Uninstalls == 0, "verification failure clears the password and cannot start Windows uninstall");
                managedPassword.Password = "fixture-pass";
                Click(verifyManaged);
                WaitFor(() => verifyManaged.Content is "继续卸载", "authorized action waits for an explicit continue");
                Check(platform.Uninstalls == 0 && !IsShownInTree(managedPassword, root), "verified grant stays separate from the native launch");
                Click(cancelManaged);
                Check(!Visible(managedPanel) && platform.Uninstalls == 0, "cancel clears the in-view authorization");
                var firstPolicy = new TaskCompletionSource<HostUninstall>();
                var secondPolicy = new TaskCompletionSource<HostUninstall>();
                int policyReads = 0;
                Set(view, "_readUninstall", (Func<string, string, CancellationToken, Task<HostUninstall>>)((_, _, _) =>
                    ++policyReads == 1 ? firstPolicy.Task : secondPolicy.Task));
                uninstallItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(policyReads == 1 && Visible(managedPanel), "first school policy lookup is in flight");
                uninstallItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(policyReads == 1, "a queued second click cannot replace the active confirmation");
                Click(refresh);
                Check(Visible(managedPanel) && policyReads == 1, "refresh keeps the active school lookup");
                Click(cancelManaged);
                uninstallItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(policyReads == 2 && Visible(managedPanel), "explicit reopen starts a separate school lookup");
                firstPolicy.SetResult(new HostUninstall { State = "VERIFY", Target = "已取消的测试前屏", Factor = "CLASS_PASSWORD", PolicyVersion = Digest });
                Drain();
                Check(!Visible(verifyManaged) && managedMessage.Text.Contains("正在联网核对"),
                    "a late result cannot reattach to the reopened confirmation");
                secondPolicy.SetResult(new HostUninstall { State = "VERIFY", Target = "当前的测试后屏", Factor = "CLASS_PASSWORD", PolicyVersion = Digest });
                WaitFor(() => Visible(verifyManaged), "reopened confirmation displays its own result");
                Check(Part<TextBlock>(managedPanel, "TargetLine").Text == "当前的测试后屏" && platform.Uninstalls == 0,
                    "only the current school policy target is shown");
                Click(cancelManaged);
                platform.UninstallProtection = "UNMANAGED";
                Click(refresh);
                WaitFor(() => refresh.IsEnabled && Part<Button>(view, "MoreActionsButton").IsEnabled, "unmanaged fixture restored");
                platform.KeepRegistration = true;
                uninstallItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(Visible(confirmPanel) && !Visible(resultPanel), "uninstall confirmation shares the same location");
                Click(refresh);
                Check(Visible(confirmPanel) && confirm.IsEnabled && platform.Uninstalls == 0,
                    "refresh does not discard the local uninstall confirmation before the user decides");
                // Let the explicit refresh settle before changing the simulated installation.
                WaitFor(() => refresh.IsEnabled && !((bool)view.GetType().GetField("_reading", Private).GetValue(view)),
                    "uninstall confirmation refresh completed");
                var localSnapshot = typeof(SoftwareCenterView).GetField("_snapshot", Private);
                platform.Version = latest;
                Click(confirm);
                WaitFor(() => Visible(resultPanel) && title.Text == "卸载未完成", "changed local version invalidates the confirmation at submission");
                Check(platform.Uninstalls == 0, "a kept confirmation cannot uninstall a replacement version");
                platform.Version = old;
                Click(dismiss);
                Click(refresh);
                WaitFor(() => (localSnapshot.GetValue(view) as LocalSoftwareSnapshot)?.InstalledVersion == old &&
                    Part<Button>(view, "MoreActionsButton").IsEnabled, "refresh reads Tools after the confirmation closes");
                uninstallItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Capture("uninstall-confirm", confirmPanel, confirm);
                Click(confirm);
                WaitFor(() => Visible(resultPanel) && title.Text == "卸载结果待核对", "uninstall exited with registration intact");
                Check(details.Text.Contains(old) && (string)next.Content == "核对本机" && !Visible(dismiss),
                    "unconfirmed uninstall shows the actual registration and starts with read-only recovery");
                Capture("uninstall-unconfirmed", resultPanel, next);
                RefreshAndReturn("卸载结果待核对");
                Set(view, "_lastCheck", new DateTime(2026, 1, 1, 0, 0, 0));
                Call(view, "Render");
                Click(next);
                WaitFor(() => Visible(dismiss) && title.Text == "卸载结果待核对", "explicit read-only uninstall recheck");
                Check(platform.Uninstalls == 1 && attempts == 1 &&
                    refresh.ToolTip is string checkTime && !checkTime.Contains("00:00:00"),
                    "recheck refreshes the observation time without another native or network operation");
                platform.Version = null;
                Click(next);
                WaitFor(() => title.Text == "已确认卸载", "verified registration absence");
                Check(platform.Uninstalls == 1 && !Visible(next) && !Visible(dismiss) && Bold(view, builtIn),
                    "confirmed absence restores the normal install action without requiring dismissal");
                Capture("uninstall-confirmed", resultPanel, builtIn);
                RefreshAndReturn("已确认卸载");
                platform.Version = old;
                RefreshAndReturn("已确认卸载");
                Check(details.Text.Contains("当前安装 " + old) && Bold(view, open),
                    "a later inventory change keeps the original receipt and shows the live installation separately");

                string media = Path.Combine(scratch, "removable");
                Directory.CreateDirectory(media);
                platform.Files.Remove("package-manifest.json");
                WriteFixturePackage(media, latest, signingKey, platform.Files);
                platform.Target = latest;
                string updateFile = Path.Combine(media, "教室一体机-NPEduTools-签名现场维护更新包-win-x64.npupdate.zip");
                File.Move(Path.Combine(media, OfflineToolsRelease.ArchiveName), updateFile);
                var localItem = Part<MenuItem>(view, "LocalUpdateMenuItem");
                var localConfirm = Part<FrameworkElement>(view, "LocalUpdateConfirmPanel");
                var localInstall = Part<Button>(view, "ConfirmLocalUpdateButton");
                var localCancel = Part<Button>(view, "CancelLocalUpdateButton");
                int requestsBeforeLocalUpdate = transportCalls;
                Check(Visible(localItem) && localItem.IsEnabled && (string)localItem.Header == "从本地更新包安装…",
                    "the installed offline Tools card exposes local update under More");
                CallWith(view, "ImportLocalUpdateAsync", updateFile);
                WaitFor(() => Visible(localConfirm) && localInstall.IsEnabled, "local signed package needs separate consent");
                Check(platform.Installs == 1 && !Visible(resultPanel) && !Visible(open) && !localInstall.IsDefault &&
                    Part<TextBlock>(view, "LocalUpdateVersionText").Text == $"{old} → {latest}" &&
                    Part<TextBlock>(view, "LocalUpdateFileText").Text == Path.GetFileName(updateFile),
                    "the inline preview identifies the two versions without running Setup or displaying the portable path");
                foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
                {
                    Layout(root, size);
                    Check(WithinViewport(localInstall, root, size) && WithinViewport(localCancel, root, size),
                        $"offline update confirmation fits at {size.Width}x{size.Height}");
                    Shot(root, size, 144, output, "local-update-confirm");
                }
                tabs.SelectedIndex = 1;
                Layout(root, new Size(700, 500));
                tabs.SelectedIndex = 0;
                Layout(root, new Size(700, 500));
                Check(Visible(localConfirm) && localInstall.IsEnabled && platform.Installs == 1,
                    "navigation keeps the signed preview and still requires consent");
                Click(localCancel);
                Check(!Visible(localConfirm) && platform.Installs == 1, "cancel returns to the card without running the package");
                CallWith(view, "ImportLocalUpdateAsync", updateFile);
                WaitFor(() => Visible(localConfirm) && localInstall.IsEnabled, "explicitly selecting the same archive again restores the preview");
                File.Delete(updateFile);
                Click(localInstall);
                WaitFor(() => title.Text == "已确认更新" && platform.Version == latest, "installed files verified without source media");
                Check(platform.Installs == 2 && attempts == 1 && transportCalls == requestsBeforeLocalUpdate,
                    "the offline confirmation uses the only new native handoff and starts no HTTP request");
                RefreshAndReturn("已确认更新");
                platform.ToolsRunning = platform.SupportsRunningUpgrade = true;
                Click(refresh);
                WaitFor(() => (localSnapshot.GetValue(view) as LocalSoftwareSnapshot)?.WaitingForToolsExit == true,
                    "the offline card recognizes a running, upgrade-capable install");
                Check(Part<TextBlock>(view, "BlockNoticeText").Text.Contains("自动恢复原会话"),
                    "running upgrade guidance does not require a manual exit");
                Check(localItem.IsEnabled && Part<Button>(view, "MoreActionsButton").IsEnabled && !uninstallItem.IsEnabled,
                    "additional actions expose local upgrade without enabling uninstall while Tools is running");
                uninstallItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Check(localItem.IsEnabled && platform.Uninstalls == 1,
                    "a synthetic click on disabled uninstall does not prevent the running upgrade");

                var restartNotice = new LocalSoftwareResult("原会话启动尚未确认，请打开 NPEduTools 核对。",
                    LocalSoftwareOutcome.Confirmed, attempt: new(latest, null, Digest, restartUnconfirmed: true),
                    observed: platform.Inspect());
                var feedbackType = typeof(SoftwareCenterView).GetNestedType("OperationFeedback", Private);
                var current = view.GetType().GetField("_operationFeedback", Private).GetValue(view);
                var installedResult = (LocalSoftwareResult)feedbackType.GetProperty("Result", Private).GetValue(current);
                var attempt = new LocalSoftwareAttempt(latest, installedResult.Attempt.OriginalRoot, installedResult.Attempt.ManifestHash)
                    { ExpectHost = true };
                var waiting = new LocalSoftwareResult("等待后台", LocalSoftwareOutcome.Confirmed,
                    attempt: attempt, observed: platform.Inspect(), hostReady: false);
                service.ReadHostVersionAsync = _ => System.Threading.Tasks.Task.FromResult(latest);
                CallWith(view, "ShowResult", New(feedbackType, "更新", waiting, null, null, null, null, false));
                Call(view, "Render");
                Check(Visible(next) && (string)next.Content == "重新核对后台", "slow Host exposes a read-only retry");
                int requestsBeforeHostCheck = transportCalls;
                Click(next);
                WaitFor(() => title.Text == "已确认更新" && !Visible(next), "late Host confirmation clears the warning");
                Check(platform.Installs == 2 && transportCalls == requestsBeforeHostCheck,
                    "checking a recovered Host never reinstalls or downloads");
                CallWith(view, "ShowResult", New(feedbackType, "更新", restartNotice, null, null, null, null, false));
                Call(view, "Render");
                Check(title.Text == "文件已更新，启动待核对" && details.Text.Contains("请打开 NPEduTools") &&
                    Visible(open) && !Visible(next) && !Visible(update),
                    "the verified update warns about restart and offers Open without another install");
                RefreshAndReturn("文件已更新，启动待核对");
                platform.ToolsRunning = false;
                File.Delete(Path.Combine(scratch, "installed", "app", "Host", "NPEduTools.Host.exe"));
                platform.Diagnose = true;
                Click(refresh);
                var repairDetails = Part<Button>(view, "RepairDetailsButton");
                WaitFor(() => Visible(repairDetails) && repairDetails.IsEnabled, "detected missing host");
                Check(!Visible(open) && !Visible(resultPanel) &&
                    Part<TextBlock>(view, "StatusSummaryText").Text.Contains("文件缺失"),
                    "damaged install replaces Open and stale success with a diagnosis");
                softwareScroll.ScrollToTop();
                Layout(root, new Size(700, 500));
                Shot(root, new Size(700, 500), 144, output, "repair-issue");
                Click(repairDetails);
                Check(Part<TextBlock>(view, "RepairDetailsText").Text.Contains("NPEduTools.Host.exe"),
                    "repair panel identifies the missing file");
                Layout(root, new Size(700, 500));
                Shot(root, new Size(700, 500), 144, output, "repair-details");
                platform.Files.Remove("package-manifest.json");
                WriteFixturePackage(media, latest, signingKey, platform.Files);
                File.Move(Path.Combine(media, OfflineToolsRelease.ArchiveName), updateFile);
                CallWith(view, "PreparePackageAsync", updateFile, true);
                WaitFor(() => Visible(localConfirm) && localInstall.IsEnabled, "repair asks for consent");
                Check((string)localInstall.Content == "修复安装" && platform.Installs == 2 &&
                    Part<TextBlock>(view, "LocalUpdateHintText").Text.Contains("NPEduTools.Host.exe"),
                    "repair shows the affected file and waits for consent");
                foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
                {
                    softwareScroll.ScrollToTop();
                    Layout(root, size);
                    Check(WithinViewport(localInstall, root, size) && WithinViewport(localCancel, root, size),
                        $"repair consent fits at {size.Width}x{size.Height}");
                    Shot(root, size, 144, output, "repair-confirm");
                }
                Click(localInstall);
                WaitFor(() => title.Text == "已确认修复" && Visible(open), "repaired files verified");
                Check(platform.Installs == 3, "repair uses one handoff");
                platform.Partial = true;
                Click(refresh);
                WaitFor(() => Visible(repairDetails) && (string)repairDetails.Content == "重新安装", "partial install offers reinstall");
                Check(!Visible(open) && !Visible(update), "no ordinary actions on remnants");
                Click(repairDetails);
                CallWith(view, "PreparePackageAsync", updateFile, true);
                WaitFor(() => Visible(localConfirm) && localInstall.IsEnabled, "reinstall requires consent");
                Check((string)localInstall.Content == "重新安装" && platform.Installs == 3, "same-version reinstall confirmation");
                Click(localInstall);
                WaitFor(() => title.Text == "已确认重新安装" && Visible(open), "reinstall confirms registration and files");
            }
            finally
            {
                installGate.Set();
                networkGate.Set();
                Call(view, "DisposeView");
            }

            void Capture(string label, FrameworkElement panel, Button action)
            {
                foreach (var size in new[] { new Size(620, 500), new Size(700, 500), new Size(1024, 640) })
                {
                    softwareScroll.ScrollToTop();
                    Layout(root, size);
                    Check(Visible(panel) && panel is Panel { Background: null } &&
                          ReferenceEquals(panel.Parent, Part<Grid>(view, "OperationSlot")) &&
                          infoPanel.IsAncestorOf(Part<Grid>(view, "OperationSlot")) &&
                          (action is null || ReferenceEquals(action.Parent, commands) && WithinViewport(action, root, size)),
                        $"{label} has a readable card and reachable action at {size.Width}x{size.Height}");
                    if (action is not null)
                    {
                        bool compact = size.Width < 760;
                        Check(compact
                                ? Grid.GetRow(commands) == 1 &&
                                  Math.Abs(action.TranslatePoint(new Point(), panel).X) <= 1 &&
                                  action.TranslatePoint(new Point(), panel).Y > panel.ActualHeight
                                : Grid.GetRow(commands) == 0 && Grid.GetColumn(commands) == 1,
                            $"{label} uses the same responsive command area at {size.Width}x{size.Height}");
                        double actionX = action.TranslatePoint(new Point(), cardGrid).X;
                        double anchor = compact ? actionX : cardGrid.ActualWidth - RightEdge(action, cardGrid);
                        if (actionAnchors.TryGetValue(size.Width, out double firstAnchor))
                            Check(Math.Abs(anchor - firstAnchor) <= 1,
                                $"{label} keeps the primary action aligned at {size.Width}x{size.Height} ({anchor:0.0}, expected {firstAnchor:0.0})");
                        else
                            actionAnchors.Add(size.Width, anchor);
                    }
                    Shot(root, size, 96, output, label);
                    Shot(root, size, 144, output, label);
                    consoleCard.BringIntoView();
                    root.UpdateLayout();
                    Check(WithinScrollViewport(consoleCard, softwareScroll),
                        $"Console stays reachable while Tools shows {label} at {size.Width}x{size.Height}");
                }
                softwareScroll.ScrollToTop();
                root.UpdateLayout();
            }

            void RefreshAndReturn(string expected)
            {
                Click(refresh);
                tabs.SelectedIndex = 1;
                Layout(root, new Size(1024, 640));
                tabs.SelectedIndex = 0;
                Layout(root, new Size(700, 500));
                WaitFor(() => !((bool)view.GetType().GetField("_reading", Private).GetValue(view)), "refresh finished");
                Check(Visible(resultPanel) && title.Text == expected, "refresh and tab change preserve " + expected);
            }
        }
        finally { SynchronizationContext.SetSynchronizationContext(oldContext); }
    }

    private static void CallWith(object receiver, string name, params object[] args) =>
        receiver.GetType().GetMethod(name, Private).Invoke(receiver, args);

    private static void WaitFor(Func<bool> reached, string label)
    {
        var watch = Stopwatch.StartNew();
        while (!reached() && watch.Elapsed < TimeSpan.FromSeconds(8))
        {
            Drain();
            Thread.Sleep(10);
        }
        Check(reached(), label);
    }

    private static void WriteFixturePackage(string folder, string version, RSA signer, Dictionary<string, byte[]> files)
    {
        var installManifest = Encoding.UTF8.GetBytes(
            $"{{\"packageId\":\"NPEduTools-v{version}\",\"version\":\"v{version}\",\"rid\":\"win-x64\",\"selfContained\":true,\"files\":[" +
            string.Join(",", files.Select(item => $"{{\"path\":\"{item.Key}\",\"length\":{item.Value.Length},\"sha256\":\"{FixtureHash(item.Value)}\"}}")) + "]}");
        files.Add("package-manifest.json", installManifest);
        byte[] setup = Encoding.UTF8.GetBytes("inert fixture: cannot be executed");
        byte[] envelope = Encoding.UTF8.GetBytes($"NPDownloader-release-v1\nNPEduTools\nwin-x64\n{version}\n{FixtureHash(setup)}\n{FixtureHash(installManifest)}\n");
        string archivePath = Path.Combine(folder, OfflineToolsRelease.ArchiveName);
        using (var archive = new ZipArchive(File.Create(archivePath), ZipArchiveMode.Create))
        {
            WriteEntry("setup.exe", setup);
            WriteEntry("release.manifest", envelope);
            WriteEntry("release.sig", signer.SignData(envelope, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            void WriteEntry(string name, byte[] content)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(content, 0, content.Length);
            }
        }
        byte[] package = File.ReadAllBytes(archivePath);
        File.WriteAllText(Path.Combine(folder, OfflineToolsRelease.ManifestName),
            $"{{\"schemaVersion\":1,\"version\":\"{version}\",\"sha256\":\"{FixtureHash(package)}\",\"sizeBytes\":{package.Length}}}");
    }

    private static string FixtureHash(byte[] bytes)
    {
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }

    private sealed class DesktopInstallFixture(string directory, string target, ManualResetEventSlim installGate) : ILocalSoftwarePlatform
    {
        internal string Target = target;
        internal readonly Dictionary<string, byte[]> Files = new()
        {
            ["app/NPEduTools.App.exe"] = Encoding.UTF8.GetBytes("inert fixture app"),
            ["app/Host/NPEduTools.Host.exe"] = Encoding.UTF8.GetBytes("inert fixture host")
        };
        internal string Version;
        internal int Installs, Uninstalls;
        internal bool KeepRegistration, Diagnose, Partial;
        internal string UninstallProtection = "UNMANAGED";
        internal bool Blocked, ToolsRunning, SupportsRunningUpgrade;
        public LocalInstallation Inspect() => Version is null ? new("NOT_INSTALLED") :
            Partial ? new("REINSTALL", new InnoInstallation(directory, Version, "missing"), null, "UNKNOWN", false, "missing") :
            new("INSTALLED", new InnoInstallation(directory, Version),
                Blocked ? "fixture already in use" : ToolsRunning ? WindowsLocalSoftware.RunningHint : null,
                UninstallProtection, SupportsRunningUpgrade, Diagnose ?
                    WindowsLocalSoftware.InspectComponents(new InnoInstallation(directory, Version)) : null);
        public int Install(VerifiedRelease release, InnoInstallation original, Action starting, Action started)
        {
            starting();
            started();
            if (!installGate.Wait(TimeSpan.FromSeconds(15))) throw new IOException("fixture did not release install");
            foreach (var entry in Files)
            {
                string path = Path.Combine(directory, entry.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, entry.Value);
            }
            Installs++;
            Version = Target;
            Partial = false;
            return 0;
        }
        public int Uninstall(InnoInstallation installation, Action starting, Action started, Guid? uninstallAttempt = null)
        {
            starting();
            started();
            Uninstalls++;
            if (!KeepRegistration) Version = null;
            return 0;
        }
        public void Open(InnoInstallation installation) => throw new InvalidOperationException("fixture cannot open external applications");
    }

    private sealed class DesktopTransport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request));
    }

    private sealed class BrokenPackageBody(ManualResetEventSlim networkGate) : MemoryStream(new byte[200000])
    {
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            if (Position == 0) return base.ReadAsync(buffer, offset, count, token);
            return Task.Run((Func<int>)(() =>
            {
                networkGate.Wait(TimeSpan.FromSeconds(15), token);
                throw new IOException("fixture connection lost after part of the package");
            }), token);
        }
    }
}
