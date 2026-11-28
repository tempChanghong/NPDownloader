using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

internal static partial class Program
{
    private static void CheckSharedControlStyles()
    {
        var styles = new ResourceDictionary
        {
            Source = new Uri("/NPDownloader;component/ControlStyles.xaml", UriKind.Relative)
        };
        foreach (string key in new[] { "TouchAction", "TouchPrimary", "TouchDanger", "QuietAction" })
        {
            var button = new Button { Style = (Style)styles[key], Content = "操作" };
            button.Measure(new Size(300, 150));
            button.Arrange(new Rect(button.DesiredSize));
            var face = (Border)button.Template.FindName("Face", button);
            Check(button.ActualWidth >= 44 && button.ActualHeight >= 44 && face.CornerRadius.Equals(new CornerRadius(4)) &&
                button.FocusVisualStyle is not null && button.Focusable,
                $"{key} uses the 4 DIP shape, a full 44 DIP target, and a keyboard focus cue");
            if (key == "QuietAction")
                Check(face.Background is SolidColorBrush { Color.A: 0 } && face.IsHitTestVisible,
                    "text actions retain a transparent hit surface");
        }
        var tab = new TabItem { Style = (Style)styles["NavTabItem"], Header = "NP 软件", IsSelected = true };
        tab.Measure(new Size(300, 150));
        tab.Arrange(new Rect(tab.DesiredSize));
        var indicator = (Border)tab.Template.FindName("SelectionIndicator", tab);
        Check(tab.ActualWidth >= 44 && tab.ActualHeight >= 44 && tab.FocusVisualStyle is not null &&
            indicator.ActualHeight == 2 && indicator.Background is SolidColorBrush { Color.A: 255 },
            "selected tabs retain the full touch target and show a 2 DIP underline");
        tab.IsSelected = false;
        Check(indicator.Background is SolidColorBrush { Color.A: 0 }, "unselected tabs hide the underline");
        var role = new Border { Style = (Style)styles["SoftwareRoleLabel"] };
        Check(!role.Focusable && role.BorderThickness.Equals(new Thickness(0)) &&
            role.CornerRadius.Equals(new CornerRadius(3)), "role labels read as flat, non-interactive information");
    }
}
