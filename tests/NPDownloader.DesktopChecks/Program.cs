using System;
using System.IO;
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

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "--window-commands") return CheckWindowCommands();
            if (args.Length == 2 && args[0] == "--probe-window-commands") return ProbeWindowCommands(args[1]);
            bool consoleCardOnly = args.Length == 2 && args[0] == "--console-card-layout";
            bool brandHomeOnly = args.Length == 2 && args[0] == "--brand-home";
            if (!consoleCardOnly && !brandHomeOnly && args.Length != 1) throw new ArgumentException("Provide a directory for offscreen evidence.");
            string evidence = consoleCardOnly || brandHomeOnly ? args[1] : args[0];
            _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Directory.CreateDirectory(evidence);
            if (brandHomeOnly)
            {
                CheckBrandHome(evidence);
                return 0;
            }
            CheckSharedControlStyles();
            CheckConsoleCard(evidence);
            if (consoleCardOnly) return 0;
            CheckLayout(args[0]);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            return 1;
        }
    }

    private static void CheckLayout(string output)
    {
        var preference = Path.Combine(output, "home-layout-" + Guid.NewGuid().ToString("N") + ".txt");
        Check(SoftwareUsePreference.Save(preference, SoftwareUse.Classroom), "classroom layout preference");
        var shell = new MainWindow(preference);
        var root = (FrameworkElement)shell.Content;
        var tabs = Part<TabControl>(shell, "DownloaderTabs");
        var software = Part<SoftwareCenterView>(shell, "SoftwareCenter");
        var console = Part<ConsoleDownloadCard>(software, "ConsoleCard");
        var preset = Part<SchoolAccessPresetCard>(shell, "SchoolPresetCard");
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
        var shared = Part<TextBlock>(shell, "SoftwareHeaderCloudStatus");
        var portable = Part<System.Windows.Controls.Primitives.ToggleButton>(console, "PortableToggle");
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
        Set(software, "_reading", false);
        Set(console, "_readingZip", false);
        Set(console, "_readingSetup", false);
        SetSoftware(null, null, "云端目录暂不可用。");
        SetConsole(false, "发布站暂不可用。");
        Check(Visible(shared) && !Visible(toolsNotice) && !Visible(consoleNotice), "one shared cloud notice");

        foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
        {
            Layout(root, size);
            Shot(root, size, 96, output, "offline");
            Shot(root, size, 144, output, "offline");
            Check(WithinViewport(install, root, size) && WithinViewport(portable, root, size),
                $"offline actions above the fold at {size.Width}x{size.Height}");
            Check(!IsShownInTree(create, root), "school access has an independent maintenance tab");
        }

        SetSoftware(null, "1.1.10.4");
        SetConsole(true);
        Check(Bold(software, install) && !Bold(software, primary) && !Bold(console, saveZip) && !Bold(console, cloudZip),
            "built-in choice keeps visual priority with both sources");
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

        tabs.SelectedIndex = 1;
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
        Layout(root, new Size(700, 500));
        Shot(root, new Size(700, 500), 144, output, "school-draft");
        Click(Part<Button>(preset, "CancelPresetButton"));
        Check(!Visible(workspace) && Part<TextBox>(preset, "BackendUrlBox").Text.Length == 0, "explicit cancel discards the draft");
    }

    private static bool Bold(FrameworkElement owner, Button button) =>
        Visible(button) && Equals(button.Style, owner.FindResource("TouchPrimary"));
    private static bool Visible(UIElement part) => part.Visibility == Visibility.Visible;
    private static bool IsShownInTree(Visual part, Visual root)
    {
        if (!root.IsAncestorOf(part)) return false;
        for (DependencyObject current = part; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: not Visibility.Visible }) return false;
        return VisualTreeHelper.GetParent(part) is not null;
    }
    private static T Part<T>(FrameworkElement owner, string name) where T : FrameworkElement => (T)owner.FindName(name);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Call(object target, string method) => target.GetType().GetMethod(method, Private).Invoke(target, null);
    private static void Set(object target, string field, object value) => target.GetType().GetField(field, Private).SetValue(target, value);
    private static object New(Type type, params object[] args) =>
        Activator.CreateInstance(type, Private | BindingFlags.Public, null, args, null);

    private static void Layout(FrameworkElement root, Size size)
    {
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
    }

    private static bool WithinViewport(FrameworkElement element, FrameworkElement root, Size size)
    {
        if (!Visible(element) || element.ActualHeight < 44) return false;
        var point = element.TranslatePoint(new Point(), root);
        return point.X >= 0 && point.Y >= 0 && point.X + element.ActualWidth <= size.Width + 1 &&
            point.Y + element.ActualHeight <= size.Height + 1;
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
