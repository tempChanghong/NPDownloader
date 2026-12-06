#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using NPDownloader.App;
using NPDownloader.Core;

internal static partial class Program
{
    private static void CheckBanjianInstallCard(string output)
    {
        Uri? openedPreview = null;
        bool browserUnavailable = false;
        var card = new BanjianReservationCard(url =>
        {
            if (browserUnavailable) throw new InvalidOperationException("Fixture browser unavailable");
            openedPreview = url;
        });
        var primary = Part<Button>(card, "PrimaryButton");
        var actions = Part<WrapPanel>(card, "ActionPanel");
        var open = Part<Button>(card, "OpenButton");
        var closeUnverified = Part<Button>(card, "CloseUnverifiedButton");
        var heading = Part<TextBlock>(card, "BanjianFeaturedStatus");
        var feedback = Part<TextBlock>(card, "FeedbackText");
        var latest = (BanjianSetupRelease)New(typeof(BanjianSetupRelease), "1.0.0-rc.2", new Version(1, 0, 0, 2),
            "Banjian-1.0.0-rc.2-win-x64-setup.exe", 52_428_800, Digest, Digest, Digest);
        var notInstalled = new BanjianInstallState("NOT_INSTALLED", null, null, null, false);
        var installed = new BanjianInstallState("INSTALLED", "1.0.0-rc.1", new Version(1, 0, 0, 1), null, false);

        card.ApplyProductEmphasis(true);
        Show(notInstalled, null);
        Check(heading.Text == "暂无安装渠道" && !Visible(actions),
            "a disabled or custom Banjian channel has no public preview fallback");
        var preview = ReleaseAddresses.BanjianPreviewPage(null);
        Set(card, "_previewPage", preview);
        Set(card, "_service", new BanjianInstallService(null, null));
        Show(notInstalled, null);
        Check(heading.Text == "预览版已发布" && Visible(actions) && Equals(primary.Content, "获取预览版") && !Visible(open),
            "Banjian offers the official preview while the signed catalog has no release");
        Capture("banjian-preview");
        primary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(openedPreview == preview && openedPreview?.AbsoluteUri == "https://github.com/tempChanghong/Banjian/releases" &&
              !card.IsChangingInstallation && feedback.Text == "安装完成后，回到下载器刷新。",
            "the manual action opens only the official release page without entering installation");
        browserUnavailable = true;
        primary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(feedback.Text.Contains("无法打开浏览器") && !card.IsChangingInstallation,
            "failure to open the browser stays on the preview card");
        Set(card, "_feedback", null);
        Show(notInstalled, null, "暂时无法检查发行目录。");
        Check(heading.Text == "渠道暂不可用" && feedback.Text.Contains("发行目录") &&
              Visible(actions) && Equals(primary.Content, "获取预览版"),
            "a public catalog failure is distinct and still offers the official manual download");
        Show(notInstalled, latest);
        Check(heading.Text == "可安装" && Visible(actions) && Equals(primary.Content, "下载安装 1.0.0-rc.2") && !Visible(open),
            "a verified first release enables Banjian install");
        Capture("banjian-install");
        Show(installed, latest);
        Check(heading.Text == "可更新" && Equals(primary.Content, "更新到 1.0.0-rc.2") && Visible(open),
            "a newer signed version offers update and keeps Open");
        Capture("banjian-update");
        Show(installed, null, "暂时无法检查发行目录。");
        Check(Equals(primary.Content, "打开软件") && !Visible(open) && feedback.Text.Contains("发行目录"),
            "a temporarily unavailable Banjian catalog leaves the installed program accessible");
        Show(new("INSTALLED", latest.Version, latest.FileVersion, null, false), latest);
        Check(Equals(primary.Content, "打开软件"), "Banjian does not offer to reinstall its current version from the catalog");
        Show(new("INSTALLED", "1.0.0-rc.3", new Version(1, 0, 0, 3), null, false), latest);
        Check(Equals(primary.Content, "打开软件"), "Banjian does not offer a downgrade from the catalog");
        Show(new("UNKNOWN", null, null, "上次安装暂无法核实。", true), latest);
        Check(heading.Text == "待核对" && Equals(primary.Content, "核对本机") && !Visible(open),
            "a pending Banjian operation shows reconciliation without enabling another install");
        Capture("banjian-pending");
        card.ApplyProductEmphasis(false);
        Capture("banjian-pending-compact");
        Check(Part<TextBlock>(card, "BanjianProductStatus").Text == "待核对" && Equals(primary.Content, "核对本机"),
            "the compact administrator row exposes the same pending Banjian operation");

        // An exited installer that did not land its files is shown as 未核实, keeps re-verify,
        // offers an explicit closure action, and never offers a concurrent install.
        var unverified = new BanjianInstallState("NOT_INSTALLED", null, null, null, true, true,
            Path.Combine(output, "fixture-setup.log"));
        Show(unverified, latest);
        Check(heading.Text == "未核实" && Equals(primary.Content, "核对本机") && Visible(closeUnverified) &&
            !Visible(open) && feedback.Text.Contains("未核实") &&
            AutomationProperties.GetAutomationId(closeUnverified) == "BanjianCloseUnverified",
            "an unverified exited Banjian attempt shows 未核实, re-verify and closure without offering install");
        Check(!Equals(primary.Content, "下载安装 1.0.0-rc.2"), "an unverified attempt offered a concurrent installer");

        string closeRoot = Path.Combine(output, "banjian-close-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(closeRoot);
        string stageName = Guid.NewGuid().ToString("N");
        string stage = Path.Combine(closeRoot, stageName);
        Directory.CreateDirectory(stage);
        string originalLog = Path.Combine(stage, "setup.log");
        File.WriteAllText(originalLog, "card closure log\r\n");
        File.WriteAllText(Path.Combine(stage, "Banjian-1.0.0-rc.1-win-x64-setup.exe"), "inert fixture installer");
        File.WriteAllText(Path.Combine(closeRoot, "attempt.json"),
            "{\"Folder\":\"" + stageName + "\",\"Version\":\"1.0.0-rc.1\",\"FileVersion\":\"1.0.0.1\"," +
            "\"AppHash\":\"" + Digest + "\",\"DllHash\":\"" + Digest + "\"," +
            "\"PriorVersion\":null,\"PriorFileVersion\":null,\"PriorAppHash\":null,\"PriorDllHash\":null," +
            "\"BootIdentity\":null,\"NativeExit\":0}");
        var closePlatform = new CardBanjianPlatform();
        var closeService = new BanjianInstallService(
            new Uri("https://banjian-fixture.example/banjian-installer.json"), null,
            () => new System.Net.Http.HttpClientHandler(), closeRoot, closePlatform);
        Set(card, "_service", closeService);
        Show(new BanjianInstallState("NOT_INSTALLED", null, null, null, true, true, originalLog), latest);
        Check(Visible(closeUnverified) && Equals(primary.Content, "核对本机") &&
            !Visible(open) && feedback.Text.Contains("未核实"),
            "the isolated unverified record keeps the closure action and re-verify");
        var previousContext = SynchronizationContext.Current;
        var queue = new BanjianProgressQueue();
        SynchronizationContext.SetSynchronizationContext(queue);
        try
        {
            Click(closeUnverified);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((bool)Get(card, "_localActionRunning")!)
            {
                if (DateTime.UtcNow > deadline) throw new InvalidOperationException("Banjian card closure did not finish.");
                queue.Take()();
            }
        }
        finally { SynchronizationContext.SetSynchronizationContext(previousContext); }
        Check(feedback.Text.Contains("已结束未核实记录") && feedback.Text.Contains("保留安装日志") &&
            !Visible(closeUnverified) && !Visible(open) && Equals(primary.Content, "下载安装 1.0.0-rc.2"),
            "closing the unverified record preserves the log and restores Install on the card");
        string[] retainedLogs = Directory.GetFiles(closeRoot, "setup-*.log", SearchOption.AllDirectories);
        Check(retainedLogs.Length == 1 && File.ReadAllText(retainedLogs[0]).Contains("card closure log") &&
            !File.Exists(originalLog) && !Directory.Exists(stage),
            "the card closure did not retain setup.log or remove the staged installer");

        CaptureMatchedFeaturedCards(output, installed, latest);

        void Show(BanjianInstallState state, BanjianSetupRelease? release, string? problem = null)
        {
            Set(card, "_installed", state);
            Set(card, "_listing", new BanjianSetupListing(release, problem));
            Call(card, "Render");
        }

        void Capture(string label)
        {
            foreach (int width in new[] { 700, 1024 })
            {
                var size = new Size(width, 280);
                card.ApplyHomeLayout(width);
                Layout(card, size);
                Check(WithinViewport(primary, card, size) && primary.ActualWidth >= 44 && primary.Focusable &&
                    AutomationProperties.GetAutomationId(primary) == "BanjianPrimaryAction",
                    $"{label} is reachable and keeps its touch target at width {width}");
                Shot(card, size, 144, output, label);
            }
        }
    }

    private static void CaptureMatchedFeaturedCards(string output, BanjianInstallState installed, BanjianSetupRelease latest)
    {
        string preference = Path.Combine(output, "matched-cards-role-" + Guid.NewGuid().ToString("N") + ".txt");
        Check(SoftwareUsePreference.Save(preference, SoftwareUse.Classroom), "matching cards use an isolated classroom layout");
        var shell = new MainWindow(preference);
        var root = (FrameworkElement)shell.Content;
        var view = Part<SoftwareCenterView>(shell, "SoftwareCenter");
        var tools = Part<Border>(view, "SoftwareCard");
        var card = Part<BanjianReservationCard>(view, "BanjianCard");
        var scroll = Part<ScrollViewer>(view, "SoftwareProductScrollViewer");
        var local = New(Core.GetType("NPDownloader.Core.LocalInstallation"), "INSTALLED",
            new InnoInstallation(output, "1.1.10.3"), null);
        var next = New(typeof(LocalRelease), New(Core.GetType("NPDownloader.Core.ReleaseSource"),
            "1.1.10.4", Digest, "https://fixture.invalid/tools.zip", 395_000_000L));
        Set(view, "_snapshot", New(typeof(LocalSoftwareSnapshot), local, next, false, null));
        Call(view, "Render");
        Set(card, "_installed", installed);
        Set(card, "_listing", new BanjianSetupListing(latest, null));
        Call(card, "Render");

        foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
        {
            Layout(root, size);
            var toolsPanel = Part<WrapPanel>(view, "ActionPanel");
            var banjianPanel = Part<WrapPanel>(card, "ActionPanel");
            var toolsStatus = Part<TextBlock>(view, "StatusBadgeText");
            var banjianStatus = Part<TextBlock>(card, "BanjianFeaturedStatus");
            var toolsVersion = Part<TextBlock>(view, "VersionLineText");
            var banjianVersion = Part<TextBlock>(card, "VersionLineText");
            var toolsSummary = Part<TextBlock>(view, "StatusSummaryText");
            var banjianSummary = Part<TextBlock>(card, "StatusSummaryText");
            var toolsPrimary = Part<Button>(view, "PrimaryActionButton");
            var primary = Part<Button>(card, "PrimaryButton");
            var toolsOpen = Part<Button>(view, "OpenButton");
            var open = Part<Button>(card, "OpenButton");
            int expectedRow = size.Width < 760 ? 1 : 0;
            Check(MatchingCardSize(card, tools) && Grid.GetRow(toolsPanel) == expectedRow &&
                Grid.GetRow(banjianPanel) == expectedRow && banjianPanel.FlowDirection == toolsPanel.FlowDirection,
                $"the featured Tools and Banjian updates use the same card size and responsive action row at {size.Width}");
            Check(Math.Abs(Top(toolsStatus, tools) - Top(banjianStatus, card)) <= 1 &&
                Math.Abs(Top(toolsVersion, tools) - Top(banjianVersion, card)) <= 1 &&
                Math.Abs(Top(toolsSummary, tools) - Top(banjianSummary, card)) <= 1 &&
                Math.Abs(Top(toolsPrimary, tools) - Top(primary, card)) <= 1,
                $"status, version, summary and update action share the Tools baselines at {size.Width} " +
                $"(status {Top(toolsStatus, tools):0.0}/{Top(banjianStatus, card):0.0}, " +
                $"version {Top(toolsVersion, tools):0.0}/{Top(banjianVersion, card):0.0}, " +
                $"summary {Top(toolsSummary, tools):0.0}/{Top(banjianSummary, card):0.0}, " +
                $"action {Top(toolsPrimary, tools):0.0}/{Top(primary, card):0.0})");
            bool narrow = expectedRow == 1;
            Check((Left(primary, card) < Left(open, card)) == narrow &&
                (Left(toolsPrimary, tools) < Left(toolsOpen, tools)) == narrow &&
                toolsVersion.Text.Contains("云端") && banjianVersion.Text.Contains("云端") &&
                banjianSummary.Text.Contains("50 MB"),
                $"the button order and local, cloud and package details match the Tools layout at {size.Width}");
            tools.BringIntoView();
            root.UpdateLayout();
            Shot(root, size, 144, output, "featured-tools-update");
            card.BringIntoView();
            root.UpdateLayout();
            Check(WithinScrollViewport(primary, scroll), "the aligned Banjian update action fits the classroom viewport");
            Shot(root, size, 144, output, "featured-banjian-update");
        }

        static double Top(FrameworkElement child, FrameworkElement card) => child.TranslatePoint(new Point(), card).Y;
        static double Left(FrameworkElement child, FrameworkElement card) => child.TranslatePoint(new Point(), card).X;
    }

    private static void CheckBanjianInstallProgress()
    {
        var previous = SynchronizationContext.Current;
        var queue = new BanjianProgressQueue();
        SynchronizationContext.SetSynchronizationContext(queue);
        var view = new SoftwareCenterView();
        var card = Part<BanjianReservationCard>(view, "BanjianCard");
        var target = (BanjianSetupRelease)New(typeof(BanjianSetupRelease), "1.0.0-rc.2", new Version(1, 0, 0, 2),
            "Banjian-1.0.0-rc.2-win-x64-setup.exe", 12345, Digest, Digest, Digest);
        var progressText = Part<TextBlock>(card, "ProgressText");
        var bar = Part<ProgressBar>(card, "DownloadProgress");
        var cancel = Part<Button>(card, "CancelButton");
        var feedback = Part<TextBlock>(card, "FeedbackText");
        try
        {
            var first = Start();
            first.Progress.Report(new("DOWNLOAD", 35));
            queue.Take()();
            Check(Visible(cancel) && bar.Value == 35 && !card.IsChangingInstallation,
                "Banjian download shows its latest progress and allows cancellation");
            first.Progress.Report(new("VERIFY"));
            var stale = queue.Take();
            Click(cancel);
            Check(first.Token.IsCancellationRequested && !cancel.IsEnabled, "the Banjian Cancel action cancels preparation");
            stale();
            Check(progressText.Text == "正在取消安装准备…" && bar.Value == 35,
                "queued preparation progress leaves the Banjian cancellation visible");
            first.Progress.Report(new("INSTALL"));
            Check(!card.IsChangingInstallation && progressText.Text == "正在取消安装准备…",
                "a canceled preparation cannot claim native handoff before the service aborts");
            first.Completion.SetCanceled();
            Finish(first.Run);
            Check(feedback.Text == "已取消准备，未启动安装。", "Banjian reports confirmed prelaunch cancellation");

            var second = Start();
            first.Progress.Report(new("DOWNLOAD", 97));
            queue.Take()();
            Check(progressText.Text == "正在校验安装包…" && !second.Token.IsCancellationRequested,
                "late progress from a retired attempt leaves a new Banjian attempt untouched");
            second.Progress.Report(new("INSTALL"));
            Check(view.IsChangingInstallation && !Visible(cancel),
                "Banjian native handoff synchronously disables cancellation and guards window closing");
            Click(cancel);
            Check(!second.Token.IsCancellationRequested, "Banjian native setup cannot be canceled by a stale click");
            second.Progress.Report(new("CHECK"));
            second.Progress.Report(new("DOWNLOAD", 99));
            queue.Take()();
            queue.Take()();
            Check(progressText.Text == "正在核对本机安装…" && !Visible(cancel),
                "late download progress cannot replace native verification");
            second.Completion.SetResult(new("上次安装结果待核对。"));
            Finish(second.Run);
            Check(!view.IsChangingInstallation && feedback.Text == "上次安装结果待核对。",
                "the Banjian card preserves the installation result after the native handoff completes");
        }
        finally
        {
            card.DisposeView();
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        (Task Run, TaskCompletionSource<BanjianInstallResult> Completion, IProgress<BanjianInstallProgress> Progress,
            CancellationToken Token) Start()
        {
            var completion = new TaskCompletionSource<BanjianInstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            IProgress<BanjianInstallProgress> progress = null!;
            CancellationToken token = default;
            Func<IProgress<BanjianInstallProgress>, CancellationToken, Task<BanjianInstallResult>> install = (reporter, current) =>
            {
                progress = reporter;
                token = current;
                return completion.Task;
            };
            var run = (Task)typeof(BanjianReservationCard).GetMethod("RunInstallAsync", Private)!
                .Invoke(card, new object[] { target, install })!;
            return (run, completion, progress, token);
        }

        void Finish(Task task)
        {
            queue.Take()();
            Check(task.IsCompleted, "the Banjian installation action leaves its progress state");
            task.GetAwaiter().GetResult();
        }
    }

    private sealed class BanjianProgressQueue : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _posts = new();

        public override void Post(SendOrPostCallback callback, object? state) => _posts.Add(() => callback(state));

        internal Action Take() => _posts.TryTake(out var action, 3000)
            ? action : throw new InvalidOperationException("Expected a Banjian install callback on the UI queue.");
    }

    private sealed class CardBanjianPlatform : IBanjianInstallPlatform
    {
        internal BanjianMachineState Machine = new("NOT_INSTALLED");
        public BanjianMachineState Inspect() => Machine;
        public bool IsSetupActive(string fileName) => false;
        public string? ReadBootIdentity() => null;
        public Task PrepareDownload(string path, Uri source) => Task.CompletedTask;
        public void VerifyInstaller(string path, BanjianSetupRelease release) { }
        public int? Install(string path, BanjianMachineState before, string logPath) => 0;
        public void Open(BanjianMachineState installed) { }
    }
}
