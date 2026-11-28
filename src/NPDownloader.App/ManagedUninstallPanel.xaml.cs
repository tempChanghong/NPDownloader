using System;
using System.Windows;
using System.Windows.Controls;

namespace NPDownloader.App
{
    public partial class ManagedUninstallPanel : UserControl
    {
        public ManagedUninstallPanel()
        {
            InitializeComponent();
            Unloaded += (_, _) => PasswordInput.Clear();
        }

        internal event Action<string?>? ContinueRequested;
        internal event Action? CancelRequested;

        internal void ShowState(string message, string? target, string? factor, string? action)
        {
            PasswordInput.Clear();
            MessageLine.Text = message;
            TargetLine.Text = target ?? "";
            TargetLine.Visibility = string.IsNullOrEmpty(target) ? Visibility.Collapsed : Visibility.Visible;
            FactorLine.Text = factor switch
            {
                "USB" => "插入学校登记的 U 盘",
                "ANY" => "输入本班口令或插入登记 U 盘",
                "ALL" => "输入本班口令并插入登记 U 盘",
                _ => ""
            };
            PolicySummary.Visibility = target is null && factor is null ? Visibility.Collapsed : Visibility.Visible;
            FactorLine.Visibility = FactorLine.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            PasswordFields.Visibility = factor is "CLASS_PASSWORD" or "ANY" or "ALL" ? Visibility.Visible : Visibility.Collapsed;
            VerifyButton.Content = action;
            VerifyButton.SetResourceReference(StyleProperty, action == "继续卸载" ? "TouchDanger" : "TouchPrimary");
            VerifyButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void FocusAction()
        {
            if (PasswordFields.Visibility == Visibility.Visible) PasswordInput.Focus();
            else if (VerifyButton.Visibility == Visibility.Visible) VerifyButton.Focus();
            else CancelButton.Focus();
        }

        private void VerifyClicked(object sender, RoutedEventArgs args)
        {
            string? value = PasswordFields.Visibility == Visibility.Visible ? PasswordInput.Password : null;
            PasswordInput.Clear();
            ContinueRequested?.Invoke(value);
        }

        private void CancelClicked(object sender, RoutedEventArgs args)
        {
            PasswordInput.Clear();
            CancelRequested?.Invoke();
        }
    }
}
