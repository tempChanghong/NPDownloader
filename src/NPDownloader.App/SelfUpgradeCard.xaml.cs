#nullable enable

using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace NPDownloader.App;

public partial class SelfUpgradeCard : UserControl
{
    private const string ImportActionLabel = "选择本地升级 EXE";
    private const string ConfirmActionLabel = "更新并退出";

    private static readonly SolidColorBrush IdleBackgroundBrush = CreateFrozenBrush(0xF7, 0xFB, 0xF8);
    private static readonly SolidColorBrush IdleBorderBrush = CreateFrozenBrush(0xD4, 0xE6, 0xDA);
    private static readonly SolidColorBrush PreviewBackgroundBrush = CreateFrozenBrush(0xEF, 0xF9, 0xF2);
    private static readonly SolidColorBrush PreviewBorderBrush = CreateFrozenBrush(0x86, 0xC5, 0x9E);

    private bool _isConfirmAction;
    private bool _canCancelPreview;
    private string? _cloudLabel;
    private bool _cloudEnabled;
    private int? _cloudProgress;
    private bool _canCancelCloud;

    internal event EventHandler? CloudRequested;
    internal event EventHandler? ImportRequested;
    internal event EventHandler? ConfirmRequested;
    internal event EventHandler? ReviewRequested;
    internal event EventHandler? CancelRequested;

    public SelfUpgradeCard()
    {
        InitializeComponent();
    }

    internal void RenderCloud(string? label, bool enabled, int? progress, bool canCancelDownload)
    {
        _cloudLabel = label;
        _cloudEnabled = enabled;
        _cloudProgress = progress;
        _canCancelCloud = canCancelDownload;
    }

    internal void Render(
        string version,
        string? detail,
        string? fileName,
        bool canImport,
        bool canConfirm,
        bool canReview,
        bool canCancel)
    {
        string normalizedVersion = version.Trim();
        VersionText.Text = normalizedVersion;
        VersionBadge.Visibility = normalizedVersion.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        string normalizedDetail = detail?.Trim() ?? string.Empty;
        DetailText.Text = normalizedDetail;
        DetailText.Visibility = normalizedDetail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        string normalizedFileName = fileName?.Trim() ?? string.Empty;
        FileNameText.Text = normalizedFileName;
        FileNameText.ToolTip = normalizedFileName.Length > 0 ? normalizedFileName : null;
        FileNameContainer.Visibility = normalizedFileName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool isPreview = normalizedFileName.Length > 0;
        _isConfirmAction = isPreview;
        _canCancelPreview = canCancel;

        CardBorder.Background = isPreview ? PreviewBackgroundBrush : IdleBackgroundBrush;
        CardBorder.BorderBrush = isPreview ? PreviewBorderBrush : IdleBorderBrush;

        if (isPreview)
        {
            PrimaryActionButton.Content = ConfirmActionLabel;
            AutomationProperties.SetName(PrimaryActionButton, ConfirmActionLabel);
            PrimaryActionButton.IsEnabled = canConfirm;
            PrimaryActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            PrimaryActionButton.Content = ImportActionLabel;
            AutomationProperties.SetName(PrimaryActionButton, ImportActionLabel);
            PrimaryActionButton.IsEnabled = canImport;
            PrimaryActionButton.Visibility = Visibility.Visible;
        }

        ReviewButton.IsEnabled = canReview;
        ReviewButton.Visibility = canReview ? Visibility.Visible : Visibility.Collapsed;

        ApplyCloudAndCancelState();
    }

    private void ApplyCloudAndCancelState()
    {
        bool showCloud = !_isConfirmAction && _cloudLabel != null;
        CloudActionButton.Visibility = showCloud ? Visibility.Visible : Visibility.Collapsed;
        CloudActionButton.IsEnabled = showCloud && _cloudEnabled;
        if (showCloud)
        {
            CloudActionButton.Content = _cloudLabel;
            AutomationProperties.SetName(CloudActionButton, _cloudLabel);
        }
        PrimaryActionButton.SetResourceReference(StyleProperty, showCloud && (_cloudEnabled || !PrimaryActionButton.IsEnabled)
            ? "TouchAction" : "TouchPrimary");
        CloudProgressPanel.Visibility = showCloud && _cloudProgress.HasValue ? Visibility.Visible : Visibility.Collapsed;
        if (showCloud && _cloudProgress is int percent)
        {
            CloudProgressBar.Value = percent;
            CloudProgressText.Text = $"{percent}%";
            AutomationProperties.SetItemStatus(CloudProgressBar, CloudProgressText.Text);
        }
        bool cancellingTransfer = showCloud && _canCancelCloud;
        CancelButton.IsEnabled = _canCancelPreview || cancellingTransfer;
        CancelButton.Visibility = CancelButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(CancelButton, cancellingTransfer ? "取消云端操作" : "取消更新");
    }

    private void OnCloudActionClick(object sender, RoutedEventArgs e) => CloudRequested?.Invoke(this, EventArgs.Empty);

    private void OnPrimaryActionClick(object sender, RoutedEventArgs e)
    {
        if (_isConfirmAction)
        {
            ConfirmRequested?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            ImportRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnReviewClick(object sender, RoutedEventArgs e)
    {
        ReviewRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
