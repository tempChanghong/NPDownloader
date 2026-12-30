using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using NPDownloader.App;
using NPDownloader.Core;

internal static partial class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private static readonly Assembly Core = typeof(LocalSoftwareService).Assembly;
    private static readonly string Digest = new string('a', 64);
    private const string Origin = "https://kv.long-school-name.example:8443";

    private static void CheckRestoredVersionFrame()
    {
        static string Read(byte[] frame)
        {
            using var stream = new System.IO.MemoryStream(frame);
            return HostPipe.ReadVersionFrameAsync(stream, default).GetAwaiter().GetResult();
        }
        static byte[] Frame(string text) => new[] { (byte)text.Length }.Concat(System.Text.Encoding.ASCII.GetBytes(text)).ToArray();
        if (Read(Frame("1.2.0.5")) != "1.2.0.5" || Read(Frame("01.2.0.5")) != null ||
            Read(Frame("1.2.3")) != null || Read(new byte[] { 129 }) != null || Read(new byte[] { 0 }) != null)
            throw new InvalidOperationException("Invalid running version frame accepted.");
        try { Read(new byte[] { 7, 49 }); throw new InvalidOperationException("Truncated version accepted."); }
        catch (System.IO.EndOfStreamException) { }
        Console.WriteLine("PASS read-only Host version frame");
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--window-commands") return CheckWindowCommands();
            if (args.Length == 2 && args[0] == "--probe-window-commands") return ProbeWindowCommands(args[1]);
            bool consoleCardOnly = args.Length == 2 && args[0] == "--console-card-layout";
            bool brandHomeOnly = args.Length == 2 && args[0] == "--brand-home";
            bool selfUpgradeOnly = args.Length == 2 && args[0] == "--self-upgrade-layout";
            bool toolsOnly = args.Length == 2 && args[0] == "--tools-operations";
            if (!consoleCardOnly && !brandHomeOnly && !selfUpgradeOnly && !toolsOnly && args.Length != 1) throw new ArgumentException("Provide a directory for offscreen evidence.");
            string evidence = args.Length == 2 ? args[1] : args[0];
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Directory.CreateDirectory(evidence);
            if (toolsOnly)
            {
                CheckRestoredVersionFrame();
                CheckSoftwareOperations(evidence);
                return 0;
            }
            if (selfUpgradeOnly)
            {
                CheckSelfUpgradeLayout(evidence);
                CheckSelfUpgradeMaintenanceGuard(evidence);
                return 0;
            }
            if (brandHomeOnly)
            {
                CheckBrandHome(evidence);
                return 0;
            }
            CheckSharedControlStyles();
            CheckConsoleCard(evidence);
            if (consoleCardOnly) return 0;
            Check(ReleaseAddresses.ToolsCatalog("") == "https://storage.newfires.top/npedutools/software.json" &&
                ReleaseAddresses.ConsoleManifest(null) == "https://storage.newfires.top/npeduconsole/console-release.json",
                "legacy blank release settings adopt the public R2 addresses");
            Check(ReleaseAddresses.ToolsCatalog("https://mirror.example.invalid/software.json") == "https://mirror.example.invalid/software.json" &&
                ReleaseAddresses.ConsoleManifest("https://mirror.example.invalid/console-release.json") == "https://mirror.example.invalid/console-release.json" &&
                ReleaseAddresses.ToolsCatalog("disabled") is null && ReleaseAddresses.ConsoleManifest("disabled") is null,
                "explicit mirrors and disabled release sources survive configuration resolution");
            const string banjianPreviewCatalog = "https://storage.newfires.top/banjian/preview/banjian-installer.json";
            const string banjianMirror = "https://mirror.example.invalid/banjian-installer.json";
            Check(ReleaseAddresses.BanjianManifest("") == banjianPreviewCatalog &&
                ReleaseAddresses.BanjianPreviewPage(banjianPreviewCatalog) is not null &&
                ReleaseAddresses.BanjianManifest(banjianMirror) == banjianMirror &&
                ReleaseAddresses.BanjianPreviewPage(banjianMirror) is null &&
                ReleaseAddresses.BanjianManifest("disabled") is null && ReleaseAddresses.BanjianPreviewPage("disabled") is null,
                "the Banjian preview uses its fixed official source while explicit mirror and disabled modes stay scoped");
            CheckBanjianInstallCard(evidence);
            CheckBanjianInstallProgress();
            CheckLayout(args[0]);
            CheckSelfUpgradeLayout(args[0]);
            CheckSelfUpgradeMaintenanceGuard(args[0]);
            CheckSoftwareOperations(args[0]);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            return 1;
        }
    }

    private static void CheckSelfUpgradeMaintenanceGuard(string output)
    {
        var window = new MainWindow(Path.Combine(output, "unused-self-upgrade-maintenance-role.txt"));
        var console = Part<ConsoleDownloadCard>(Part<SoftwareCenterView>(window, "SoftwareCenter"), "ConsoleCard");
        var confirm = Part<Button>(Part<SelfUpgradeCard>(window, "SelfUpdate"), "PrimaryActionButton");
        var details = Part<TextBlock>(Part<SelfUpgradeCard>(window, "SelfUpdate"), "DetailText");
        var selection = New(typeof(MainWindow).GetNestedType("UpgradeSelection", BindingFlags.NonPublic));
        Set(selection, "Name", "fixture.exe");
        Set(window, "_selfSelection", selection);
        Set(window, "_selfVersion", "invalid-fixture-version"); // Stops the idle scenario before any Windows launch.
        Call(window, "DrawSelfUpgrade");
        Click(confirm);
        Check(details.Text.Contains("原安装状态已变化"), "idle confirmation reached baseline detection without starting a process");

        Set(console, "_downloading", true);
        Click(confirm);
        Check(details.Text.Contains("原安装状态已变化"), "saving a portable ZIP does not block Downloader's own upgrade");
        Set(console, "_installing", true);
        Click(confirm);
        Check(details.Text.Contains("维护操作正在进行"), "Console installation blocks Downloader's own upgrade");
        Set(console, "_installing", false);
        Set(console, "_downloading", false);
        Set(console, "_uninstalling", true);
        Click(confirm);
        Check(details.Text.Contains("维护操作正在进行"), "Console uninstallation blocks Downloader's own upgrade");
    }

    private static void CheckSelfUpgradeLayout(string output)
    {
        var window = new MainWindow(Path.Combine(output, "unused-self-upgrade-role.txt"));
        var root = (FrameworkElement)window.Content;
        Part<TabControl>(window, "DownloaderTabs").SelectedIndex = 1;
        var card = Part<SelfUpgradeCard>(window, "SelfUpdate");
        var primary = Part<Button>(card, "PrimaryActionButton");
        var review = Part<Button>(card, "ReviewButton");
        var cancel = Part<Button>(card, "CancelButton");
        var border = Part<Border>(card, "CardBorder");
        var refresh = Part<Button>(window, "RefreshButton");
        var detail = Part<TextBlock>(card, "DetailText");
        var cloud = Part<Button>(card, "CloudActionButton");
        var progress = Part<ProgressBar>(card, "CloudProgressBar");

        foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
        {
            card.RenderCloud(null, false, null, false);
            card.Render("1.0.0.1", null, null,
                canImport: true, canConfirm: false, canReview: false, canCancel: false);
            Layout(root, size);
            Check(WithinViewport(primary, root, size) && AtRight(primary),
                $"single self-upgrade action aligns to the right at {size}");

            card.Render("1.0.0.1 → 1.0.0.2", "签名已验证。授权后由升级器接手。",
                "超长的离线文件名称-NPDownloader-1.0.0.2-win-x64-upgrade.exe",
                canImport: false, canConfirm: true, canReview: false, canCancel: true);
            Layout(root, size);
            Check(WithinViewport(primary, root, size) && WithinViewport(cancel, root, size) &&
                AtRight(cancel) && (string)primary.Content == "更新并退出",
                $"self-upgrade confirmation accessible at {size}");
            Shot(root, size, 144, output, "self-upgrade-confirm");

            const string operation = "b41382eb3eb04d349d01318a5f683407";
            card.Render("1.0.0.1", "结果待核对。请先等待原升级器完成。\n操作编号 " + operation, null,
                canImport: true, canConfirm: false, canReview: true, canCancel: false);
            Layout(root, size);
            Check(WithinViewport(review, root, size) && AtRight(review) && detail.Text.Contains(operation)
                && detail.ActualHeight > 18, $"original review stays visible at {size}");
            Shot(root, size, 144, output, "self-upgrade-review");
            Check(WithinViewport(refresh, root, size) && refresh.ActualWidth == 44 && refresh.ActualHeight == 44 &&
                refresh.Focusable && refresh.Content is Canvas { Width: 20, Height: 20, IsHitTestVisible: false } icon &&
                icon.Children.Count == 1 && icon.Children[0] is System.Windows.Shapes.Path { Data: not null } &&
                AutomationProperties.GetName(refresh) == "刷新状态" && (string)refresh.ToolTip == "刷新状态",
                $"maintenance refresh keeps a named 44 DIP icon at {size}");

            card.RenderCloud("检查云端更新", true, null, false);
            card.Render("1.0.0.1", "暂无法连接云端。可选择本地升级 EXE。\n操作编号 " + operation, null,
                canImport: true, canConfirm: false, canReview: true, canCancel: false);
            Layout(root, size);
            Check(WithinViewport(primary, root, size) && WithinViewport(review, root, size) &&
                WithinViewport(cloud, root, size) && AtRight(cloud) && cloud.ActualHeight >= 44 &&
                primary.IsEnabled && review.IsEnabled && AutomationProperties.GetName(cloud) == "检查云端更新",
                $"cloud, local fallback and original receipt remain accessible at {size}");
            Shot(root, size, 144, output, "self-upgrade-cloud-offline");

            var rateLimited = (string)typeof(MainWindow).GetMethod("CloudSelfError", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] { new UpdateException(CloudRequestPolicy.RateLimited) });
            card.Render("1.0.0.1", rateLimited + "\n操作编号 " + operation, null,
                canImport: true, canConfirm: false, canReview: true, canCancel: false);
            Layout(root, size);
            Check(detail.Text.Contains(CloudRequestPolicy.RateLimitedMessage) && detail.Text.Contains(operation) &&
                (string)primary.Content == "选择本地升级 EXE" && primary.IsEnabled && review.IsEnabled &&
                WithinViewport(primary, root, size) && WithinViewport(review, root, size),
                $"rate limiting preserves local fallback and original receipt at {size}");

            card.RenderCloud("正在下载…", false, 42, true);
            card.Render("1.0.0.1", null, null,
                canImport: false, canConfirm: false, canReview: false, canCancel: false);
            Layout(root, size);
            Check(WithinViewport(cancel, root, size) && AtRight(cancel) && cancel.IsEnabled &&
                progress.Value == 42 && WithinViewport(progress, root, size, 6) && progress.ActualWidth >= 100,
                $"cloud download can be cancelled and shows progress at {size}");
            Shot(root, size, 144, output, "self-upgrade-cloud-transfer");
        }

        bool AtRight(Button action) =>
            Math.Abs(action.TranslatePoint(new Point(action.ActualWidth, 0), border).X -
                (border.ActualWidth - border.Padding.Right - border.BorderThickness.Right)) <= 1.5;
    }
    private static void CheckLayout(string output)
    {
        string roleFile = Path.Combine(output, "role-" + Guid.NewGuid().ToString("N") + ".txt");
        var shell = new MainWindow(roleFile);
        var root = (FrameworkElement)shell.Content;
        var tabs = Part<TabControl>(shell, "DownloaderTabs");
        var software = Part<SoftwareCenterView>(shell, "SoftwareCenter");
        var console = Part<ConsoleDownloadCard>(software, "ConsoleCard");
        var toolsHeader = Part<ProductFeatureHeader>(software, "ToolsFeatureHeader");
        var consoleHeader = Part<ProductFeatureHeader>(console, "ConsoleFeatureHeader");
        var portable = Part<System.Windows.Controls.Primitives.ToggleButton>(console, "PortableToggle");
        var softwareScroll = Part<ScrollViewer>(software, "SoftwareProductScrollViewer");
        var banjianCard = Part<BanjianReservationCard>(software, "BanjianCard");
        var preset = Part<SchoolAccessPresetCard>(shell, "SchoolPresetCard");
        var roleChooser = Part<FrameworkElement>(software, "RoleChooser");
        var classroom = Part<RadioButton>(software, "ToolsRoleButton");
        var administrator = Part<RadioButton>(software, "AdminRoleButton");
        var confirmRole = Part<Button>(software, "ConfirmUseButton");
        var cancelRole = Part<Button>(software, "CancelUseButton");
        var currentClassroom = Part<TextBlock>(software, "ToolsCurrentUseText");
        var switchRole = Part<Button>(shell, "SoftwareRoleButton");
        var products = Part<Panel>(software, "ProductPanel");
        var toolsCard = Part<Border>(software, "SoftwareCard");
        var localService = new LocalSoftwareService(null, null, Path.Combine(output, "unused-cache"));
        var consoleService = new ConsoleDownloadService(null);
        var builtIn = New(Core.GetType("NPDownloader.Core.OfflineToolsRelease"), "unused", "1.1.10.3", Digest, 380000000L);
        var consoleBuiltIn = New(typeof(ConsoleReleaseInfo), "0.1.15-preview.1",
            "NPEduConsole-0.1.15-preview.1-win-x64.zip", 77097842L, Digest);

        Set(localService, "_builtIn", builtIn);
        Set(consoleService, "<BuiltInRelease>k__BackingField", consoleBuiltIn);
        Set(software, "_service", localService);
        Set(console, "_service", consoleService);
        Set(software, "_lastCheck", new DateTime(2026, 1, 1, 11, 40, 0));

        Button install = Part<Button>(software, "InstallBuiltInButton");
        Button primary = Part<Button>(software, "PrimaryActionButton");
        Button open = Part<Button>(software, "OpenButton");
        Button saveZip = Part<Button>(console, "SaveBuiltInZipButton");
        Button cloudZip = Part<Button>(console, "DownloadZipButton");
        Button create = Part<Button>(preset, "CreatePresetButton");
        Button import = Part<Button>(preset, "ImportPresetButton");
        Button openPreset = Part<Button>(preset, "OpenPresetOptionsButton");
        Button refresh = Part<Button>(shell, "SoftwareHeaderRefreshButton");
        var toolsIcon = Part<Image>(software, "ToolsProductIcon");
        var consoleIcon = Part<Image>(console, "ConsoleProductIcon");
        var tab = (TabItem)tabs.Items[0];
        var shared = Part<TextBlock>(shell, "SoftwareHeaderCloudStatus");
        var presetOptions = Part<FrameworkElement>(preset, "PresetOptionsPanel");
        var toolsNotice = Part<Border>(software, "CatalogNoticeBorder");
        var consoleNotice = Part<Border>(console, "ProblemBorder");
        var workspace = Part<Border>(preset, "WorkspacePanel");
        var targetCaption = Part<Button>(shell, "MaximizeRestoreButton");
        foreach (string name in new[] { "MinimizeWindowButton", "MaximizeRestoreButton", "CloseWindowButton" })
        {
            var caption = Part<Button>(shell, name);
            Check(caption.Width >= 44 && caption.Height >= 44 && WindowChrome.GetIsHitTestVisibleInChrome(caption) &&
                AutomationProperties.GetAutomationId(caption) == name, $"caption control {name}");
        }
        Check(AutomationProperties.GetName(targetCaption) == "最大化", "default accessible caption");
        Check(tabs.SelectedIndex == 0, "software is the default workspace");
        foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
        {
            Layout(root, size);
            Check(Visible(roleChooser) && !Visible(products) && WithinViewport(classroom, root, size) &&
                WithinViewport(administrator, root, size) && WithinViewport(confirmRole, root, size),
                $"first launch shows both role choices and confirm at {size.Width}x{size.Height}");
            Shot(root, size, 144, output, "first-use");
        }
        Check(classroom.IsChecked == false && administrator.IsChecked == false && !confirmRole.IsEnabled && !Visible(cancelRole),
            "first launch has no default choice and no enabled confirm");
        SelectRole(classroom);
        Check(classroom.IsChecked == true && administrator.IsChecked == false && Visible(roleChooser) &&
            confirmRole.IsEnabled && !File.Exists(roleFile), "classroom selection has not written a preference");
        Layout(root, new Size(700, 500));
        Check(ChoiceMark(classroom).Visibility == Visibility.Visible && ChoiceMark(classroom).CornerRadius == new CornerRadius(4) &&
            ((SolidColorBrush)ChoiceMark(classroom).Background).Color == Color.FromRgb(23, 102, 76) &&
            ChoiceMark(administrator).Visibility == Visibility.Collapsed,
            "the pending classroom choice shows only its green checkmark");
        Shot(root, new Size(700, 500), 144, output, "classroom-selected");
        Click(confirmRole);
        Check(!Visible(roleChooser) && products.Children[0] == toolsCard && SoftwareUsePreference.Read(roleFile) == SoftwareUse.Classroom,
            "classroom choice is durable and prioritizes the same Tools card");
        Check(toolsIcon.Source is BitmapSource { PixelWidth: 256, PixelHeight: 256 } &&
              consoleIcon.Source is BitmapSource { PixelWidth: 256, PixelHeight: 256 } &&
              !Equals(toolsIcon.Source.ToString(), consoleIcon.Source.ToString()),
            "the two distinct standard product icons decode from embedded 256px resources");

        void SetSoftware(string version, string cloud, string problem = null)
        {
            object installed = version is null ? null : new InnoInstallation(output, version);
            var inventory = New(Core.GetType("NPDownloader.Core.LocalInstallation"),
                version is null ? "NOT_INSTALLED" : "INSTALLED", installed, null);
            object latest = cloud is null ? null : New(typeof(LocalRelease), New(Core.GetType("NPDownloader.Core.ReleaseSource"),
                cloud, Digest, "https://fixture.invalid/tools.zip", 390000000L));
            Set(software, "_snapshot", New(typeof(LocalSoftwareSnapshot), inventory, latest, false, problem));
            Call(software, "Render");
        }

        void SetConsole(bool cloud, string problem = null)
        {
            object release = cloud ? New(typeof(ConsoleReleaseInfo), "0.1.16",
                "NPEduConsole-0.1.16-win-x64.zip", 78000000L, Digest) : null;
            Set(console, "_listing", New(typeof(ConsoleDownloadListing), release, problem));
            Call(console, "Render");
        }

        Set(software, "_reading", true);
        Set(console, "_readingZip", true);
        Set(console, "_readingSetup", true);
        SetSoftware(null, null);
        SetConsole(false);
        Check(install.IsEnabled && saveZip.IsEnabled && !Visible(primary) && !Visible(cloudZip),
            "local actions stay usable while both cloud checks are stalled");
        Layout(root, new Size(700, 500));
        Check(MatchingCardSize(banjianCard, toolsCard), "both classroom cards match while cloud checks are stalled");
        Set(software, "_reading", false);
        Set(console, "_readingZip", false);
        Set(console, "_readingSetup", false);
        SetSoftware(null, null, "云端目录暂不可用。");
        SetConsole(false, "发布站暂不可用。");
        Check(Visible(shared) && !Visible(toolsNotice) && !Visible(consoleNotice), "one shared cloud notice");

        foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
        {
            softwareScroll.ScrollToTop();
            Layout(root, size);
            Shot(root, size, 96, output, "offline");
            Shot(root, size, 144, output, "offline");
            Check(WithinViewport(install, root, size), $"Tools offline action above the fold at {size.Width}x{size.Height}");
            Check(IsShownInTree(toolsHeader, root) && !IsShownInTree(consoleHeader, root),
                $"Tools uses the featured treatment while Console stays compact at {size.Width}x{size.Height}");
            Check(!IsShownInTree(openPreset, root), $"school entry belongs to maintenance at {size.Width}x{size.Height}");
            Check(WithinViewport(refresh, root, size) &&
                  Math.Abs(refresh.TranslatePoint(new Point(), root).Y - tab.TranslatePoint(new Point(), root).Y) < 6 &&
                  refresh.ToolTip is string lastCheck && lastCheck.Contains("11:40:00"),
                $"software refresh is in the tab row and the check time is available on demand at {size.Width}x{size.Height}");
            Check(new[] { switchRole, refresh }.All(button => WithinViewport(button, root, size) &&
                    button.ActualWidth >= 44 && button.ActualHeight >= 44 && button.Focusable &&
                    button.Content is Canvas { Width: 20, Height: 20, IsHitTestVisible: false } icon &&
                    icon.Children.Count == 1 && icon.Children[0] is System.Windows.Shapes.Path { Stroke: not null, Data: not null } &&
                    VisualTreeHelper.HitTest(button, new Point(6, 6)) is not null),
                $"both header icons retain their full keyboard and pointer targets at {size.Width}x{size.Height}");
            portable.BringIntoView();
            root.UpdateLayout();
            Check(WithinScrollViewport(portable, softwareScroll) && portable.ActualHeight >= 44,
                $"Console offline action is reachable by scrolling at {size.Width}x{size.Height}");
            Check(MatchingCardSize(banjianCard, toolsCard),
                $"both classroom cards match offline before Tools is installed at {size.Width}x{size.Height}");
        }
        Check(AutomationProperties.GetName(switchRole) == "更改用途" &&
            AutomationProperties.GetHelpText(switchRole).Contains("教室一体机") &&
            switchRole.ToolTip is string classroomHint && classroomHint.Contains("教室一体机") &&
            AutomationProperties.GetName(refresh) == "刷新状态" &&
            AutomationProperties.GetHelpText(refresh).Contains("11:40:00"),
            "the icon controls expose descriptive names and context");

        SetSoftware(null, "1.1.10.4");
        SetConsole(true);
        Check(Bold(software, install) && !Bold(software, primary) && !Bold(console, saveZip) && !Bold(console, cloudZip),
            "the classroom role gives only its preferred action a solid fill");
        Check(!Visible(shared), "a healthy headline has no cloud notice or dedicated status row");
        foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
        {
            softwareScroll.ScrollToTop();
            Layout(root, size);
            Check(WithinViewport(install, root, size) && WithinViewport(primary, root, size),
                $"the first product actions remain above the fold at {size.Width}x{size.Height}");
            portable.BringIntoView();
            root.UpdateLayout();
            Check(WithinScrollViewport(portable, softwareScroll) && portable.ActualHeight >= 44,
                $"the Console portable entry remains reachable at {size.Width}x{size.Height}");
            portable.IsChecked = true;
            Layout(root, size);
            Check(IsShownInTree(saveZip, root) && IsShownInTree(cloudZip, root), "the portable entry still exposes both sources");
            portable.IsChecked = false;
            Layout(root, size);
            Shot(root, size, 144, output, "online");
        }
        SetSoftware("1.1.10.3", "1.1.10.4");
        Check(!Visible(install) && Bold(software, primary) && primary.Content.ToString().Contains("1.1.10.4"),
            "only a newer cloud version is proposed as an update");
        SetSoftware("1.1.10.5", "1.1.10.4");
        Check(!Visible(install) && !Visible(primary) && Bold(software, open), "no downgrade and Open is primary");
        Set(localService, "_builtIn", null);
        Set(consoleService, "<BuiltInRelease>k__BackingField", null);
        SetSoftware(null, null, "目录暂不可用。");
        SetConsole(false, "发布站暂不可用。");
        Check(!Visible(install) && !Visible(saveZip) && !Visible(primary) && !Visible(cloudZip) && Visible(shared),
            "missing both sources cannot offer an install or save");
        Set(localService, "_builtIn", builtIn);
        Set(consoleService, "<BuiltInRelease>k__BackingField", consoleBuiltIn);
        SetSoftware(null, null, "目录暂不可用。");
        SetConsole(false, "发布站暂不可用。");

        Click(switchRole);
        Check(classroom.IsChecked == true && Visible(currentClassroom) && Visible(cancelRole) && !confirmRole.IsEnabled,
            "changing use starts with the saved radio and current-use label");
        SelectRole(administrator);
        Check(administrator.IsChecked == true && classroom.IsChecked == false && Visible(roleChooser) &&
            SoftwareUsePreference.Read(roleFile) == SoftwareUse.Classroom && products.Children[0] == toolsCard,
            "a new selection remains temporary and does not reorder the software");
        Layout(root, new Size(700, 500));
        Check(ChoiceMark(administrator).Visibility == Visibility.Visible &&
            ((SolidColorBrush)ChoiceMark(administrator).Background).Color == Color.FromRgb(29, 78, 122) &&
            ChoiceMark(classroom).Visibility == Visibility.Collapsed &&
            WithinViewport(cancelRole, root, new Size(700, 500)) && WithinViewport(confirmRole, root, new Size(700, 500)),
            "blue checkmark and both footer actions fit on the change screen");
        Shot(root, new Size(700, 500), 144, output, "administrator-pending");
        Click(cancelRole);
        Check(!Visible(roleChooser) && products.Children[0] == toolsCard &&
            SoftwareUsePreference.Read(roleFile) == SoftwareUse.Classroom, "cancel keeps the previous use and home");
        Click(switchRole);
        Check(classroom.IsChecked == true && administrator.IsChecked == false && !confirmRole.IsEnabled,
            "a reopened chooser discards the canceled pending choice");
        SelectRole(administrator);
        Click(confirmRole);
        Layout(root, new Size(700, 500));
        Check(products.Children[0] == console && IsShownInTree(consoleHeader, root) && !IsShownInTree(toolsHeader, root) && Visible(install) &&
            SoftwareUsePreference.Read(roleFile) == SoftwareUse.Administrator, "administrator choice prioritizes Console and keeps Tools available");
        Check(Equals(portable.Style, console.FindResource("FeaturedPortableToggle")) && !Bold(software, install),
            "changing roles transfers the action emphasis to the available Console package");
        Check(switchRole.ToolTip is string adminHint && adminHint.Contains("学校管理员") &&
            AutomationProperties.GetHelpText(switchRole).Contains("学校管理员"),
            "switching to administrator updates the icon tooltip and accessibility context");
        Check(WithinViewport(install, root, new Size(700, 500)) && WithinViewport(portable, root, new Size(700, 500)),
            "administrator layout keeps both offline actions on screen");
        Shot(root, new Size(700, 500), 144, output, "administrator");
        Layout(root, new Size(1024, 640));
        Shot(root, new Size(1024, 640), 96, output, "administrator");
        var reopened = new MainWindow(roleFile);
        var reopenedSoftware = Part<SoftwareCenterView>(reopened, "SoftwareCenter");
        Check(!Visible(Part<FrameworkElement>(reopenedSoftware, "RoleChooser")) &&
            Part<Panel>(reopenedSoftware, "ProductPanel").Children[0] == Part<ConsoleDownloadCard>(reopenedSoftware, "ConsoleCard"),
            "a reopened app restores the selection without showing first use again");

        tabs.SelectedIndex = 1;
        Layout(root, new Size(700, 500));
        Check(IsShownInTree(openPreset, root) && WithinViewport(openPreset, root, new Size(700, 500)) && !Visible(presetOptions),
            "school maintenance begins with the single local setup entry");
        Check(!IsShownInTree(refresh, root) && IsShownInTree(Part<Button>(shell, "RefreshButton"), root),
            "school maintenance keeps its own refresh and hides the software refresh");
        Click(openPreset);
        Layout(root, new Size(700, 500));
        Check(Visible(presetOptions) && Visible(create) && Visible(import) && !Visible(workspace),
            "the school entry reveals both choices in the same window");
        Shot(root, new Size(700, 500), 144, output, "school-options");
        Layout(root, new Size(1024, 640));
        Check(WithinViewport(create, root, new Size(1024, 640)) && WithinViewport(import, root, new Size(1024, 640)),
            "school access choices remain visible at the wide layout");
        Shot(root, new Size(1024, 640), 144, output, "school-options");
        Click(create);
        Part<TextBox>(preset, "BackendUrlBox").Text = Origin;
        Part<TextBox>(preset, "SchoolNameBox").Text = "实验学校";
        Part<TextBox>(preset, "SchoolCodeBox").Text = "SCH-1";
        Click(Part<Button>(preset, "FoldPresetButton"));
        Check(!Visible(workspace) && Visible(Part<Button>(preset, "ContinuePresetButton")), "fold keeps a visible continuation");
        tabs.SelectedIndex = 0;
        Layout(root, new Size(1024, 640));
        tabs.SelectedIndex = 1;
        Layout(root, new Size(700, 500));
        Click(Part<Button>(preset, "ContinuePresetButton"));
        Check(Visible(workspace) && Part<TextBox>(preset, "BackendUrlBox").Text == Origin &&
            Part<TextBox>(preset, "SchoolNameBox").Text == "实验学校" && Part<TextBox>(preset, "SchoolCodeBox").Text == "SCH-1",
            "tab switch, fold and resize preserve all three draft fields");
        var schoolName = Part<TextBox>(preset, "SchoolNameBox");
        var applyPreset = Part<Button>(preset, "ApplyPresetButton");
        var exportPreset = Part<Button>(preset, "ExportPresetButton");
        Set(preset, "_applyingPreset", true);
        Call(preset, "Render");
        Check(!schoolName.IsEnabled && !exportPreset.IsEnabled && !applyPreset.IsEnabled &&
            Equals(applyPreset.Content, "正在交付…"), "in-flight school delivery keeps the selected draft read-only and identifies the active step");
        Set(preset, "_applyingPreset", false);
        Call(preset, "Render");
        Check(schoolName.IsEnabled && exportPreset.IsEnabled && schoolName.Text == "实验学校",
            "finishing school delivery restores the original draft and download action");
        Layout(root, new Size(700, 500));
        workspace.BringIntoView();
        root.UpdateLayout();
        Shot(root, new Size(700, 500), 144, output, "school-draft");
        Click(Part<Button>(preset, "CancelPresetButton"));
        Check(!Visible(workspace) && !Visible(presetOptions) && Visible(openPreset) &&
            Part<TextBox>(preset, "BackendUrlBox").Text.Length == 0, "explicit cancel discards the draft and restores the single school entry");

        var blocked = new MainWindow(Path.Combine(roleFile, "unwritable.txt"));
        var blockedView = Part<SoftwareCenterView>(blocked, "SoftwareCenter");
        SelectRole(Part<RadioButton>(blockedView, "AdminRoleButton"));
        Click(Part<Button>(blockedView, "ConfirmUseButton"));
        Check(Visible(Part<FrameworkElement>(blockedView, "RoleChooser")) && Visible(Part<TextBlock>(blockedView, "UseSaveNotice")) &&
            SoftwareUsePreference.Read(roleFile) == SoftwareUse.Administrator,
            "a failed write keeps the selection available for retry and preserves the existing preference");
    }

    private static bool Bold(FrameworkElement owner, Button button) =>
        Visible(button) && Equals(button.Style, owner.FindResource("TouchPrimary"));
    private static bool Visible(UIElement part) => part.Visibility == Visibility.Visible;
    private static double RightEdge(FrameworkElement element, FrameworkElement relative) =>
        element.TranslatePoint(new Point(element.ActualWidth, 0), relative).X;
    private static bool IsShownInTree(Visual part, Visual root)
    {
        if (!root.IsAncestorOf(part)) return false;
        for (DependencyObject current = part; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: not Visibility.Visible }) return false;
        return VisualTreeHelper.GetParent(part) is not null;
    }
    private static T Part<T>(FrameworkElement owner, string name) where T : FrameworkElement => (T)owner.FindName(name);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void SelectRole(RadioButton card) => card.SetCurrentValue(RadioButton.IsCheckedProperty, true);
    private static Border ChoiceMark(RadioButton card) => (Border)card.Template.FindName("CheckBadge", card);
    private static void Call(object target, string method) => target.GetType().GetMethod(method, Private).Invoke(target, null);
    private static void Set(object target, string field, object value) => target.GetType().GetField(field, Private).SetValue(target, value);
    private static object Get(object target, string field) => target.GetType().GetField(field, Private).GetValue(target);
    private static object New(Type type, params object[] args) =>
        Activator.CreateInstance(type, Private | BindingFlags.Public, null, args, null);

    private static void Layout(FrameworkElement root, Size size)
    {
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
    }

    private static bool WithinViewport(FrameworkElement element, FrameworkElement root, Size size, double minHeight = 44)
    {
        if (!Visible(element) || element.ActualHeight < minHeight) return false;
        var point = element.TranslatePoint(new Point(), root);
        return point.X >= 0 && point.Y >= 0 && point.X + element.ActualWidth <= size.Width + 1 &&
            point.Y + element.ActualHeight <= size.Height + 1;
    }

    private static bool MatchingCardSize(FrameworkElement first, FrameworkElement second) =>
        first.ActualHeight > 0 && first.ActualWidth > 0 &&
        Math.Abs(first.ActualHeight - second.ActualHeight) <= 1 && Math.Abs(first.ActualWidth - second.ActualWidth) <= 1;

    private static bool WithinScrollViewport(FrameworkElement element, ScrollViewer scroll)
    {
        var viewport = (ScrollContentPresenter)scroll.Template.FindName("PART_ScrollContentPresenter", scroll);
        if (!IsShownInTree(element, viewport) || element.ActualHeight <= 0 || element.ActualWidth <= 0) return false;
        var point = element.TranslatePoint(new Point(), viewport);
        return point.X >= -1 && point.Y >= -1 && point.X + element.ActualWidth <= viewport.ActualWidth + 1 &&
            point.Y + element.ActualHeight <= viewport.ActualHeight + 1;
    }

    private static void Shot(FrameworkElement root, Size size, int dpi, string output, string label)
    {
        var bitmap = new RenderTargetBitmap((int)(size.Width * dpi / 96), (int)(size.Height * dpi / 96),
            dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, $"{label}-{size.Width}x{size.Height}-{dpi}dpi.png"));
        encoder.Save(stream);
    }

    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidDataException(label);
        Console.WriteLine("PASS " + label);
    }
}
