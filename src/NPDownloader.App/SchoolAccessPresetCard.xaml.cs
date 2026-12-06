using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using NPDownloader.Core;

namespace NPDownloader.App
{
    public partial class SchoolAccessPresetCard : UserControl
    {
        private enum CardMode
        {
            Idle,
            Editing,
            Preview
        }

        private static readonly Brush FeedbackNormalFg = new SolidColorBrush(Color.FromRgb(82, 101, 90));
        private static readonly Brush FeedbackErrorFg = new SolidColorBrush(Color.FromRgb(180, 35, 24));
        private static readonly Regex SafeCodePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$", RegexOptions.CultureInvariant);

        private CardMode _mode;
        private bool _folded;
        private bool _optionsOpen;
        private bool _applyingPreset;
        private SchoolAccessDraft? _importedDraft;
        private string? _sourcePath;

        public SchoolAccessPresetCard()
        {
            InitializeComponent();
            SizeChanged += (_, args) => ApplyResponsiveLayout(args.NewSize.Width < 600);
            Render();
        }

        internal void RefreshSavedPreset()
        {
            if (_applyingPreset) return;
            string status = SchoolAccessPreset.ReadDeliveryStatus();
            SavedPresetStatus.Text = status;
            SavedPresetStatus.ToolTip = status.Length > 0 ? status : null;
            SavedPresetStatus.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        internal void ApplyResponsiveLayout(bool narrow)
        {
            ActionColumn.Width = narrow ? new GridLength(0) : GridLength.Auto;
            Grid.SetRow(ActionPanel, narrow ? 1 : 0);
            Grid.SetColumn(ActionPanel, narrow ? 0 : 1);
            ActionPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            ActionPanel.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(0);
            InfoPanel.Margin = narrow ? new Thickness(0) : new Thickness(0, 0, 18, 0);
        }

        private void OpenPresetOptionsClicked(object sender, RoutedEventArgs e)
        {
            if (_mode != CardMode.Idle) return;
            _optionsOpen = !_optionsOpen;
            Render();
            if (_optionsOpen) PresetOptionsPanel.BringIntoView();
        }

        private void FoldPresetClicked(object sender, RoutedEventArgs e)
        {
            _folded = true;
            Render();
            ContinuePresetButton.Focus();
        }

        private void ContinuePresetClicked(object sender, RoutedEventArgs e)
        {
            _folded = false;
            Render();
            if (_mode == CardMode.Editing) BackendUrlBox.Focus();
            else ApplyPresetButton.Focus();
        }

        private void MorePresetClicked(object sender, RoutedEventArgs e)
        {
            if (_folded || _mode != CardMode.Preview || MorePresetButton.ContextMenu is not { } menu) return;
            menu.PlacementTarget = MorePresetButton;
            menu.IsOpen = true;
        }

        private void CreatePresetClicked(object sender, RoutedEventArgs e)
        {
            _importedDraft = null;
            _sourcePath = null;
            _mode = CardMode.Editing;
            _folded = false;
            _optionsOpen = false;
            SetFeedback(null);
            Render();
            BackendUrlBox.Focus();
        }

        private void ImportPresetClicked(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择学校接入预设文件",
                Filter = "学校接入预设 (*.np-school.json)|*.np-school.json|JSON 文件 (*.json)|*.json",
                CheckFileExists = true,
                Multiselect = false
            };
            var owner = Window.GetWindow(this);
            bool? chosen = owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
            if (chosen != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

            try
            {
                var draft = SchoolAccessPreset.Read(dialog.FileName);
                _importedDraft = draft;
                _sourcePath = dialog.FileName;
                _mode = CardMode.Preview;
                _folded = false;
                _optionsOpen = false;
                SetFeedback(null);
                Render();
                ApplyPresetButton.Focus();
            }
            catch (Exception ex)
            {
                SetFeedback($"无法读取学校接入预设：{SanitizeError(ex)}", isError: true);
            }
        }

        private void ExportPresetClicked(object sender, RoutedEventArgs e)
        {
            if (_applyingPreset || !TryGetActiveDraft(out var draft)) return;

            var dialog = new SaveFileDialog
            {
                Title = "导出学校接入配置文件",
                FileName = BuildDefaultFileName(draft),
                Filter = "学校接入预设 (*.np-school.json)|*.np-school.json",
                DefaultExt = ".np-school.json",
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

            try
            {
                SchoolAccessPreset.Export(draft, dialog.FileName);
                SetFeedback($"已导出便携配置文件，未改动本机 NPEduTools 设置。\n保存位置：{dialog.FileName}", isError: false);
            }
            catch (Exception ex)
            {
                SetFeedback($"导出配置文件失败：{SanitizeError(ex)}", isError: true);
            }
        }

        private async void ApplyPresetClicked(object sender, RoutedEventArgs e)
        {
            if (_applyingPreset || !TryGetActiveDraft(out var draft)) return;

            _applyingPreset = true;
            SetFeedback(null);
            Render();
            try
            {
                await Task.Run(() => SchoolAccessPreset.UseOnThisDevice(draft));
                // The delivery status above is the authoritative result: it distinguishes an
                // HTTP address that only NPEduTools can use from a genuinely delivered preset.
                SetFeedback(null);
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223)
            { SetFeedback("已为当前 Windows 账号暂存。已取消 Windows 管理员授权，设备级预设未写入，可稍后重试。", isError: false); }
            catch (Exception ex)
            {
                SetFeedback($"未能完成学校接入交付：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                _applyingPreset = false;
                RefreshSavedPreset();
                Render();
            }
        }

        private void CancelPresetClicked(object sender, RoutedEventArgs e)
        {
            _importedDraft = null;
            _sourcePath = null;
            _mode = CardMode.Idle;
            _folded = false;
            _optionsOpen = false;
            ClearEditorInputs();
            Render();
            SetFeedback(null);
            OpenPresetOptionsButton.Focus();
        }

        private bool TryGetActiveDraft(out SchoolAccessDraft draft)
        {
            if (_mode == CardMode.Preview && _importedDraft is { } imported)
            {
                draft = imported;
                return true;
            }

            if (_mode == CardMode.Editing)
            {
                try
                {
                    draft = SchoolAccessPreset.Create(
                        BackendUrlBox.Text ?? "",
                        SchoolNameBox.Text ?? "",
                        SchoolCodeBox.Text);
                    return true;
                }
                catch (Exception ex)
                {
                    SetFeedback($"请核对填写内容：{SanitizeError(ex)}", isError: true);
                }
            }

            draft = null!;
            return false;
        }

        private void ClearEditorInputs()
        {
            BackendUrlBox.Text = "";
            SchoolNameBox.Text = "";
            SchoolCodeBox.Text = "";
        }

        private void Render()
        {
            bool idle = _mode == CardMode.Idle;
            bool editing = !_folded && _mode == CardMode.Editing;
            bool preview = !_folded && _mode == CardMode.Preview && _importedDraft is not null;

            ActionPanel.Visibility = idle || _folded ? Visibility.Visible : Visibility.Collapsed;
            OpenPresetOptionsButton.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
            OpenPresetOptionsButton.Content = _optionsOpen ? "收起设置" : "打开设置";
            PresetOptionsPanel.Visibility = idle && _optionsOpen ? Visibility.Visible : Visibility.Collapsed;
            ContinuePresetButton.Visibility = _folded ? Visibility.Visible : Visibility.Collapsed;
            FoldPresetButton.Visibility = editing || preview ? Visibility.Visible : Visibility.Collapsed;
            MorePresetButton.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
            ExportPresetButton.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            WorkspacePanel.Visibility = editing || preview ? Visibility.Visible : Visibility.Collapsed;
            EditorFieldsPanel.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            PreviewPanel.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
            ReplacePresetButton.Visibility = preview ? Visibility.Visible : Visibility.Collapsed;
            ApplyPresetButton.IsEnabled = CancelPresetButton.IsEnabled = ReplacePresetButton.IsEnabled =
                FoldPresetButton.IsEnabled = EditorFieldsPanel.IsEnabled = ExportPresetButton.IsEnabled =
                MorePresetButton.IsEnabled = !_applyingPreset;
            ApplyPresetButton.Content = _applyingPreset ? "正在交付…" : "用于本机";

            ApplyPresetButton.Style = (Style)FindResource(preview ? "TouchPrimary" : "TouchAction");

            FeedbackText.Visibility = !_folded && (!idle || _optionsOpen) && FeedbackText.Text.Length != 0
                ? Visibility.Visible : Visibility.Collapsed;
            if (preview && _importedDraft is { } draft)
            {
                PreviewSchoolNameText.Text = $"学校名称：{draft.SchoolName}";
                PreviewBackendUrlText.Text = $"服务地址：{draft.BackendUrl}";
                PreviewSchoolCodeText.Text = string.IsNullOrWhiteSpace(draft.SchoolCode)
                    ? "学校代码：未提供（可选）"
                    : $"学校代码：{draft.SchoolCode}";
                PreviewSourceText.Text = $"来源文件：{_sourcePath}";
            }
        }

        private static string BuildDefaultFileName(SchoolAccessDraft draft)
        {
            var code = draft.SchoolCode?.Trim();
            if (!string.IsNullOrEmpty(code) && SafeCodePattern.IsMatch(code!))
                return $"{code}.np-school.json";
            return "学校接入.np-school.json";
        }

        private void SetFeedback(string? message, bool isError = false)
        {
            FeedbackText.Text = message ?? "";
            FeedbackText.Foreground = isError ? FeedbackErrorFg : FeedbackNormalFg;
            FeedbackText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private static string SanitizeError(Exception ex)
        {
            var message = ex.Message?.Trim();
            return string.IsNullOrEmpty(message) ? "操作无法完成，请核对输入或文件后重试。" : message!;
        }
    }
}
