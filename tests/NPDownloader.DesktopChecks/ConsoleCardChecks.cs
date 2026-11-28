using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NPDownloader.App;
using NPDownloader.Core;

internal static partial class Program
{
    private static void CheckConsoleCard(string output)
    {
        CheckIndependentConsoleListings();
        CheckConsoleZipRetry(output);
        CheckConsoleInstallerRetryProgress();
        var card = new ConsoleDownloadCard();
        typeof(ConsoleDownloadCard).GetMethod("ApplyProductEmphasis", Private).Invoke(card, new object[] { true });
        var package = New(typeof(ConsoleReleaseInfo), "0.99.0", "NPEduConsole.zip", 52_000_000L, Digest);
        Set(card, "_listing", New(typeof(ConsoleDownloadListing), package, "暂时无法检查 Console 更新。"));
        Set(card, "_installed", new ConsoleInstallState("INSTALLED", "0.99.0", new Version(0, 99, 0, 0), null, false));
        Call(card, "Render");

        var actions = Part<FrameworkElement>(card, "ActionPanel");
        var primary = Part<Button>(card, "PrimaryActionButton");
        var portable = Part<ToggleButton>(card, "PortableToggle");
        var more = Part<ToggleButton>(card, "MoreToggle");
        var moreActions = Part<Panel>(card, "MoreActions");
        var uninstall = Part<Button>(card, "UninstallActionButton");
        var downloadZip = Part<Button>(card, "DownloadZipButton");
        var confirmation = Part<FrameworkElement>(card, "UninstallConfirmationPanel");
        var cancel = Part<Button>(card, "CancelUninstallButton");
        var confirm = Part<Button>(card, "ConfirmUninstallButton");
        var targetLine = Part<TextBlock>(card, "UninstallTargetText");
        var version = Part<TextBlock>(card, "VersionLineText");
        var summary = Part<TextBlock>(card, "SummaryText");

        foreach (var size in new[] { new Size(700, 500), new Size(1024, 640) })
        {
            Resize(size);
            Check(WithinViewport(primary, card, size) && WithinViewport(portable, card, size) &&
                WithinViewport(more, card, size) && portable.FocusVisualStyle is not null && more.FocusVisualStyle is not null,
                "Console keeps three independent first-viewport actions with keyboard focus cues");
            var toggleFace = (Border)portable.Template.FindName("Chrome", portable);
            Check(toggleFace.CornerRadius.Equals(new CornerRadius(4)), "Console disclosure uses the shared 4 DIP shape");
            Check(!Visible(moreActions), "Console keeps the uninstall action tucked away initially");
            Shot(card, size, 144, output, "console-card-installed");
            portable.IsChecked = true;
            Resize(size);
            Check(WithinViewport(downloadZip, card, size), "Console portable ZIP expands independently");
            more.IsChecked = true;
            Resize(size);
            Check(portable.IsChecked == false && Visible(moreActions) && WithinViewport(uninstall, card, size),
                "Console More closes portable actions and exposes the uninstall target");
            Shot(card, size, 144, output, "console-card-more");

            var target = New(typeof(ConsoleUninstallTarget), "CLASSROOM-FIXTURE\\SchoolAdministrator", "S-1-5-21-101",
                "0.99.0", new Version(0, 99, 0, 0), "unused.exe", Digest, Digest, Digest);
            Set(card, "_uninstallTarget", target);
            targetLine.Text = "卸载 CLASSROOM-FIXTURE\\SchoolAdministrator 的 NPEduConsole 0.99.0？";
            Call(card, "Render");
            Layout(card, size);
            Check(Visible(confirmation) && !Visible(actions) && WithinViewport(cancel, card, size) &&
                WithinViewport(confirm, card, size) && !confirm.IsDefault, "Console confirmation replaces the normal actions in the first viewport");
            Shot(card, size, 144, output, "console-card-confirmation");
            Click(cancel);
            Check(!Visible(confirmation) && Visible(actions) && more.IsChecked == false,
                "Cancel returns to the normal card with More collapsed");
        }

        Set(card, "_installed", new ConsoleInstallState("UNKNOWN", "0.99.0", null, null, true, "uninstall"));
        Call(card, "Render");
        var narrow = new Size(700, 500);
        Resize(narrow);
        Check(Equals(primary.Content, "核对本机") && WithinViewport(primary, card, narrow) &&
            Visible(summary) && summary.Text.Contains("上次卸载结果待核对") && !version.Text.Contains("待核对") &&
            !Visible(more) && !Visible(Part<FrameworkElement>(card, "ProblemBorder")),
            "Console offers only local reconciliation for the original unresolved uninstall");
        var feedback = Part<TextBlock>(card, "FeedbackText");
        feedback.Text = "卸载结果待核对，请用「核对本机」查看原操作。";
        Call(card, "Render");
        Resize(narrow);
        Check(!Visible(feedback) && Visible(summary), "an unresolved check does not repeat the pending status");
        Shot(card, narrow, 144, output, "console-card-pending");
        feedback.Text = "当前环境还无法读取卸载结果。";
        Call(card, "Render");
        Check(Visible(feedback), "specific reconciliation errors remain visible");

        portable.IsChecked = true;
        Set(card, "_readingZip", true);
        Call(card, "Render");
        Check(!portable.IsEnabled && portable.IsChecked == false && !Visible(downloadZip),
            "refresh cannot leave an empty cloud-only portable disclosure");
        Check(primary.IsEnabled && Equals(primary.Content, "核对本机"),
            "local reconciliation remains available while the cloud listing refreshes");

        var offline = new ConsoleDownloadService(null);
        Set(offline, "<BuiltInRelease>k__BackingField", package);
        Set(card, "_service", offline);
        Call(card, "Render");
        var saveZip = Part<Button>(card, "SaveBuiltInZipButton");
        Check(portable.IsEnabled && saveZip.IsEnabled,
            "an embedded portable package remains usable while the cloud is slow");
        portable.IsChecked = true;
        Set(card, "_checking", true);
        Call(card, "Render");
        Check(!saveZip.IsEnabled && portable.IsChecked == false && !primary.IsEnabled && Equals(primary.Content, "正在核对…"),
            "local reconciliation shows work in progress and collapses the disabled portable action");

        void Resize(Size size)
        {
            typeof(ConsoleDownloadCard).GetMethod("ApplyResponsiveLayout", Private).Invoke(card, new object[] { size.Width == 700 });
            Layout(card, size);
        }
    }
}
