using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NPDownloader.App;
using NPDownloader.Core;

internal static partial class Program
{
    private static void CheckBrandHome(string output)
    {
        string preference = Path.Combine(output, "brand-review-" + Guid.NewGuid().ToString("N") + ".txt");
        Check(SoftwareUsePreference.Save(preference, SoftwareUse.Classroom), "isolated home opens in classroom use");
        var shell = new MainWindow(preference);
        var root = (FrameworkElement)shell.Content;
        var view = Part<SoftwareCenterView>(shell, "SoftwareCenter");
        var console = Part<ConsoleDownloadCard>(view, "ConsoleCard");
        var tools = Part<Border>(view, "SoftwareCard");
        var consoleSurface = Part<Border>(console, "ConsoleSurface");
        var products = Part<Panel>(view, "ProductPanel");
        var scroll = Part<ScrollViewer>(view, "SoftwareProductScrollViewer");
        var banjian = Part<BanjianReservationCard>(view, "BanjianCard");
        var banjianHero = Part<ProductFeatureHeader>(banjian, "BanjianFeatureHeader");
        var banjianFeaturedStatus = Part<TextBlock>(banjian, "BanjianFeaturedStatus");
        var banjianIcon = Part<Image>(banjian, "BanjianProductIcon");
        var banjianName = Part<TextBlock>(banjian, "BanjianProductName");
        var banjianStatus = Part<TextBlock>(banjian, "BanjianProductStatus");
        var toolsHero = Part<ProductFeatureHeader>(view, "ToolsFeatureHeader");
        var consoleHero = Part<ProductFeatureHeader>(console, "ConsoleFeatureHeader");
        var toolsAction = Part<Button>(view, "OpenButton");
        var consoleAction = Part<Button>(console, "PrimaryActionButton");
        var tabs = Part<TabControl>(shell, "DownloaderTabs");

        var installed = new InnoInstallation(output, "1.1.10.3");
        var local = New(Core.GetType("NPDownloader.Core.LocalInstallation"), "INSTALLED", installed, null);
        Set(view, "_snapshot", New(typeof(LocalSoftwareSnapshot), local, null, false, null));
        Call(view, "Render");
        Set(console, "_installed", new ConsoleInstallState("INSTALLED", "0.1.15", new Version(0, 1, 15, 0), null, false));
        var release = New(typeof(ConsoleReleaseInfo), "0.1.15", "NPEduConsole.zip", 52_000_000L, Digest);
        Set(console, "_listing", New(typeof(ConsoleDownloadListing), release, null));
        Call(console, "Render");

        Check(banjianIcon.Source is BitmapSource { PixelWidth: 64, PixelHeight: 64 } &&
            banjianName.Text == "Banjian" && banjianStatus.Text == "暂无安装渠道" &&
            banjianFeaturedStatus.Text == "暂无安装渠道" && !banjian.Focusable,
            "Banjian uses the bundled artwork and passive pre-release copy in both roles");

        var narrow = new Size(700, 500);
        var wide = new Size(1024, 640);
        CaptureRole(false);
        ToggleRole("AdminRoleButton");
        CaptureRole(true);
        Check(SoftwareUsePreference.Read(preference) == SoftwareUse.Administrator, "the administrator choice was persisted");

        Set(console, "_installed", new ConsoleInstallState("UNKNOWN", null, null, null, true, "uninstall"));
        Call(console, "Render");
        ToggleRole("ToolsRoleButton");
        Check(products.Children.IndexOf(banjian) == 1 && products.Children[2] == console,
            "switching back to classroom restores the Banjian priority");
        tabs.SelectedIndex = 1;
        Layout(root, wide);
        tabs.SelectedIndex = 0;
        Layout(root, narrow);
        console.BringIntoView();
        root.UpdateLayout();
        Check(ReferenceEquals(console, Part<ConsoleDownloadCard>(view, "ConsoleCard")) &&
            Equals(consoleAction.Content, "核对本机") && WithinScrollViewport(consoleAction, scroll),
            "the other product keeps its original reconciliation after switching use, tabs and window size");
        var pending = Part<TextBlock>(console, "SummaryText");
        Check(pending.Text.Contains("上次卸载结果待核对") && WithinScrollViewport(pending, scroll),
            "the secondary row keeps the pending operation visible");
        Shot(root, narrow, 144, output, "classroom-console-pending");

        Set(console, "_uninstalling", true);
        Part<TextBlock>(console, "ProgressText").Text = "正在核对本机卸载结果…";
        Call(console, "Render");
        Layout(root, narrow);
        console.BringIntoView();
        root.UpdateLayout();
        Shot(root, narrow, 144, output, "classroom-console-progress");
        Check(WithinScrollViewport(Part<TextBlock>(console, "ProgressText"), scroll) && !IsShownInTree(consoleAction, root),
            "secondary progress remains attached to its product");

        scroll.ScrollToTop();
        root.UpdateLayout();
        Set(view, "_service", new LocalSoftwareService(null, null, Path.Combine(output, "unused-confirmation-cache")));
        var menu = Part<Button>(view, "MoreActionsButton").ContextMenu;
        var uninstall = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "卸载 NPEduTools"));
        uninstall.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        var confirmation = Part<FrameworkElement>(view, "UninstallConfirmPanel");
        Check(IsShownInTree(confirmation, root), "local uninstall confirmation is displayed before refresh");
        var refresh = Part<Button>(shell, "SoftwareHeaderRefreshButton");
        Click(refresh);
        Layout(root, narrow);
        Check(IsShownInTree(confirmation, root) && refresh.ToolTip is string hint && hint.Contains("只检查 NPEduConsole"),
            "global refresh preserves the original uninstall confirmation and describes its scope");
        Click(Part<Button>(view, "CancelUninstallButton"));
        Check(!IsShownInTree(confirmation, root), "explicit cancel still closes the Tools confirmation");

        var swatches = new StackPanel { Background = new SolidColorBrush(Color.FromRgb(242, 246, 244)) };
        swatches.Children.Add(Swatch(toolsHero));
        swatches.Children.Add(Swatch(consoleHero));
        string orangeIcon = Path.Combine(output, "npclassworks-logo.png");
        swatches.Children.Add(new ProductFeatureHeader
        {
            Margin = new Thickness(18, 0, 18, 12),
            ProductName = "NPClassworks",
            RoleText = "品牌配色预览",
            Description = "学校的网页工作区",
            SurfaceBrush = (Brush)view.FindResource("ClassworksFeatureSurface"),
            FacetBrush = (Brush)view.FindResource("ClassworksFeatureFacet"),
            LightBrush = (Brush)view.FindResource("ClassworksFeatureLight"),
            Icon = File.Exists(orangeIcon) ? new BitmapImage(new Uri(Path.GetFullPath(orangeIcon))) : null
        });
        var paletteSize = new Size(720, 476);
        Layout(swatches, paletteSize);
        Shot(swatches, paletteSize, 144, output, "product-palettes");

        void CaptureRole(bool administrator)
        {
            string role = administrator ? "administrator" : "classroom";
            Check(products.Children[0] == (administrator ? (UIElement)console : tools) &&
                products.Children.IndexOf(banjian) == (administrator ? 2 : 1),
                role + " keeps the recommended product first and places Banjian by device use");
            foreach (var size in new[] { narrow, wide })
            {
                scroll.ScrollToTop();
                Layout(root, size);
                Shot(root, size, 144, output, role);
                var feature = administrator ? consoleHero : toolsHero;
                var secondary = administrator ? tools : consoleSurface;
                Check(IsShownInTree(feature, root) && feature.ActualHeight >= 136 &&
                    feature.Icon is BitmapSource { PixelWidth: 256, PixelHeight: 256 } &&
                    feature.ProductName == (administrator ? "NPEduConsole" : "NPEduTools") &&
                    !IsShownInTree(administrator ? toolsHero : consoleHero, root),
                    role + " keeps its primary product's branded header and standard-size artwork");
                Check(IsShownInTree(secondary, root) && secondary.Background == Brushes.Transparent &&
                    secondary.BorderThickness.Equals(new Thickness(0, 1, 0, 0)),
                    role + " places the other product in a flat separated row");
                Check(WithinScrollViewport(toolsAction, scroll) && toolsAction.ActualWidth >= 44 && toolsAction.ActualHeight >= 44 &&
                    WithinScrollViewport(Part<TextBlock>(view, "VersionLineText"), scroll),
                    role + $" shows the installed Tools version and action in the first viewport at {size.Width}×{size.Height}");
                if (administrator)
                {
                    Check(!IsShownInTree(banjianHero, root) && IsShownInTree(banjianName, root) &&
                        IsShownInTree(banjianStatus, root) && banjian.ActualHeight < console.ActualHeight,
                        "administrator keeps Banjian as a concise row");
                }
                else
                {
                    Check(IsShownInTree(banjianHero, root) && !IsShownInTree(banjianName, root) &&
                        banjianHero.ProductName == "Banjian" && banjianHero.Icon is BitmapSource { PixelWidth: 256, PixelHeight: 256 } &&
                        Math.Abs(banjianHero.ActualHeight - toolsHero.ActualHeight) <= 1 &&
                        MatchingCardSize(banjian, tools) &&
                        banjian.TranslatePoint(new Point(), tools).Y > tools.ActualHeight,
                        $"classroom Banjian and Tools have matching cards with space between ({banjian.RenderSize} and {tools.RenderSize})");
                    banjian.BringIntoView();
                    root.UpdateLayout();
                    Check(WithinScrollViewport(banjian, scroll) && WithinScrollViewport(banjianFeaturedStatus, scroll),
                        $"classroom can scroll to the full Banjian card and its status at {size.Width}×{size.Height}");
                    Shot(root, size, 144, output, "classroom-banjian");
                    console.BringIntoView();
                    root.UpdateLayout();
                    Shot(root, size, 144, output, "classroom-console");
                }
                Check(WithinScrollViewport(consoleAction, scroll) && consoleAction.ActualWidth >= 44 && consoleAction.ActualHeight >= 44 &&
                    WithinScrollViewport(Part<TextBlock>(console, "VersionLineText"), scroll),
                    role + $" can reach the Console version and action at {size.Width}×{size.Height}");
                var action = administrator ? consoleAction : toolsAction;
                Check(action.Background is SolidColorBrush accent &&
                    accent.Color == (Color)ColorConverter.ConvertFromString(administrator ? "#1D4E7A" : "#17664C"),
                    role + " uses the recommended product's brand for the primary action");
            }
        }

        void ToggleRole(string name)
        {
            Click(Part<Button>(shell, "SoftwareRoleButton"));
            Part<RadioButton>(view, name).IsChecked = true;
            Click(Part<Button>(view, "ConfirmUseButton"));
        }
    }

    private static ProductFeatureHeader Swatch(ProductFeatureHeader original) => new()
    {
        Margin = new Thickness(18, 0, 18, 12),
        ProductName = original.ProductName,
        RoleText = original.RoleText,
        Description = original.Description,
        Icon = original.Icon,
        SurfaceBrush = original.SurfaceBrush,
        FacetBrush = original.FacetBrush,
        LightBrush = original.LightBrush
    };
}
