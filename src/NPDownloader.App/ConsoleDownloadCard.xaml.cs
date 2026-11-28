using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using NPDownloader.Core;

namespace NPDownloader.App
{
    public partial class ConsoleDownloadCard : UserControl
    {
        private static readonly Brush FeedbackNormalFg = new SolidColorBrush(Color.FromRgb(82, 101, 90));
        private static readonly Brush FeedbackErrorFg = new SolidColorBrush(Color.FromRgb(180, 35, 24));

        private ConsoleDownloadService? _service;
        private ConsoleDownloadListing? _listing;
        private CancellationTokenSource? _readCts;
        private CancellationTokenSource? _downloadCts;
        private bool _reading;
        private bool _downloading;
        private bool _disposed;
        private string? _downloadingVersion;

        public ConsoleDownloadCard()
        {
            InitializeComponent();
        }

        internal event Action? StateChanged;

        internal bool IsBusy => _reading || _downloading;
        internal string? CloudProblem => _reading ? null : _listing?.Problem;

        internal void SuppressCloudProblem(bool suppress)
        {
            ProblemText.Text = suppress ? "" : CloudProblem ?? "";
            ProblemBorder.Visibility = ProblemText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void Initialize(ConsoleDownloadService service)
        {
            if (service is null) throw new ArgumentNullException(nameof(service));
            if (_disposed) return;
            _service = service;
            _ = RefreshAsync(clearFeedback: false);
        }

        internal Task RefreshAsync(bool clearFeedback = true)
        {
            if (clearFeedback && !_downloading) SetFeedback(null);
            return ReadListingAsync();
        }

        internal void DisposeView()
        {
            _disposed = true;
            CancelAndDispose(ref _readCts);
            CancelAndDispose(ref _downloadCts);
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

        private static void CancelAndDispose(ref CancellationTokenSource? source)
        {
            var current = source;
            source = null;
            if (current is null) return;
            try { current.Cancel(); }
            catch (ObjectDisposedException) { }
            finally { current.Dispose(); }
        }

        private async Task ReadListingAsync()
        {
            if (_disposed || _service is null || _reading || _downloading) return;
            var cts = new CancellationTokenSource();
            _readCts = cts;
            _reading = true;
            Render();
            try
            {
                var listing = await _service.ReadAsync(cts.Token);
                if (_disposed || _readCts != cts) return;
                _listing = listing;
            }
            catch (OperationCanceledException) when (_disposed || cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (_disposed || _readCts != cts) return;
                _listing = null;
                SetFeedback($"读取 NPEduConsole 下载清单失败：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                if (_readCts == cts)
                {
                    _readCts = null;
                    cts.Dispose();
                    _reading = false;
                    if (!_disposed) Render();
                }
            }
        }

        private async void DownloadZipClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _reading || _downloading) return;
            var release = _listing?.Release;
            if (release is null) return;

            string defaultFileName = string.IsNullOrWhiteSpace(release.FileName)
                ? $"NPEduConsole-{release.Version}-win-x64.zip"
                : release.FileName;
            var dialog = new SaveFileDialog
            {
                Title = "保存 NPEduConsole 压缩包",
                FileName = defaultFileName,
                Filter = "ZIP 压缩包 (*.zip)|*.zip",
                DefaultExt = ".zip",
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

            var cts = new CancellationTokenSource();
            _downloadCts = cts;
            _downloading = true;
            _downloadingVersion = release.Version;
            SetFeedback(null);
            SetProgress($"正在下载 NPEduConsole {release.Version} 压缩包…", 0, indeterminate: false);
            Render();

            var progress = new Progress<int>(percent =>
            {
                if (_disposed || _downloadCts != cts || cts.IsCancellationRequested) return;
                int value = ClampPercent(percent);
                SetProgress(
                    value == 100
                        ? $"正在校验 NPEduConsole {release.Version} 压缩包…"
                        : $"正在下载 NPEduConsole {release.Version} 压缩包… {value}%",
                    value,
                    indeterminate: value == 100);
            });

            try
            {
                var result = await _service.DownloadAsync(release, dialog.FileName, progress, cts.Token);
                if (!_disposed)
                {
                    string saved = string.IsNullOrWhiteSpace(result.SavedPath) ? "" : $"\n保存位置：{result.SavedPath}";
                    SetFeedback(result.Message + saved, isError: !result.Succeeded);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (!_disposed) SetFeedback("已取消下载 NPEduConsole 压缩包。", isError: false);
            }
            catch (Exception ex)
            {
                if (!_disposed) SetFeedback($"压缩包下载未完成：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                if (_downloadCts == cts) _downloadCts = null;
                cts.Dispose();
                _downloading = false;
                _downloadingVersion = null;
                if (!_disposed)
                {
                    Render();
                    await ReadListingAsync();
                }
            }
        }

        private async void SaveBuiltInZipClicked(object sender, RoutedEventArgs e)
        {
            if (_disposed || _service is null || _downloading) return;
            var release = _service.BuiltInRelease;
            if (release is null) return;

            string defaultFileName = string.IsNullOrWhiteSpace(release.FileName)
                ? $"NPEduConsole-{release.Version}-win-x64.zip"
                : release.FileName;
            var dialog = new SaveFileDialog
            {
                Title = "保存内置 NPEduConsole 压缩包",
                FileName = defaultFileName,
                Filter = "ZIP 压缩包 (*.zip)|*.zip",
                DefaultExt = ".zip",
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

            var cts = new CancellationTokenSource();
            _downloadCts = cts;
            _downloading = true;
            _downloadingVersion = release.Version;
            SetFeedback(null);
            SetProgress($"正在保存内置 NPEduConsole {release.Version} 压缩包…", 0, indeterminate: false);
            Render();

            var progress = new Progress<int>(percent =>
            {
                if (_disposed || _downloadCts != cts || cts.IsCancellationRequested) return;
                int value = ClampPercent(percent);
                SetProgress(
                    value == 100
                        ? $"正在校验内置 NPEduConsole {release.Version} 压缩包…"
                        : $"正在保存内置 NPEduConsole {release.Version} 压缩包… {value}%",
                    value,
                    indeterminate: value == 100);
            });

            try
            {
                var result = await _service.SaveBuiltInAsync(dialog.FileName, progress, cts.Token);
                if (!_disposed)
                {
                    string saved = string.IsNullOrWhiteSpace(result.SavedPath) ? "" : $"\n保存位置：{result.SavedPath}";
                    SetFeedback(result.Message + saved, isError: !result.Succeeded);
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                if (!_disposed) SetFeedback("已取消保存内置 NPEduConsole 压缩包。", isError: false);
            }
            catch (Exception ex)
            {
                if (!_disposed) SetFeedback($"保存内置压缩包未完成：{SanitizeError(ex)}", isError: true);
            }
            finally
            {
                if (_downloadCts == cts) _downloadCts = null;
                cts.Dispose();
                _downloading = false;
                _downloadingVersion = null;
                if (!_disposed) Render();
            }
        }

        private void CancelDownloadClicked(object sender, RoutedEventArgs e)
        {
            if (!_downloading || _downloadCts is null) return;
            CancelDownloadButton.IsEnabled = false;
            ProgressText.Text = $"正在取消 NPEduConsole {_downloadingVersion} 压缩包操作…";
            try { _downloadCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void Render()
        {
            var listing = _listing;
            var release = listing?.Release;
            var builtIn = _service?.BuiltInRelease;
            bool busy = _reading || _downloading;

            ProgressPanel.Visibility = _downloading ? Visibility.Visible : Visibility.Collapsed;
            CancelDownloadButton.IsEnabled = _downloading && _downloadCts is { IsCancellationRequested: false };

            if (release is not null && builtIn is not null)
            {
                VersionLineText.Text = $"云端 {release.Version}（{FormatSize(release.SizeBytes)}） · 内置 {builtIn.Version}（{FormatSize(builtIn.SizeBytes)}） · Windows x64";
                SummaryText.Text = "便携版，解压后即可使用。";
            }
            else if (release is not null)
            {
                VersionLineText.Text = $"版本 {release.Version}　·　{FormatSize(release.SizeBytes)}　·　Windows x64";
                SummaryText.Text = "便携版，解压后即可使用。";
            }
            else if (builtIn is not null)
            {
                VersionLineText.Text = $"内置 {builtIn.Version}　·　{FormatSize(builtIn.SizeBytes)}　·　Windows x64";
                SummaryText.Text = "便携版，解压后即可使用。";
            }
            else if (_reading)
            {
                VersionLineText.Text = "Windows x64 · 正在读取可用压缩包…";
                SummaryText.Text = "";
            }
            else
            {
                VersionLineText.Text = "Windows x64 · 暂无可下载压缩包";
                SummaryText.Text = "";
            }
            SummaryText.Visibility = SummaryText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            bool hasProblem = !string.IsNullOrWhiteSpace(listing?.Problem);
            ProblemBorder.Visibility = hasProblem ? Visibility.Visible : Visibility.Collapsed;
            ProblemText.Text = hasProblem ? listing!.Problem : "";

            bool cloudUsable = !_reading && release is not null;
            DownloadZipButton.Content = builtIn is null ? "下载 ZIP" : "下载云端 ZIP";
            DownloadZipButton.Visibility = cloudUsable ? Visibility.Visible : Visibility.Collapsed;
            DownloadZipButton.IsEnabled = !busy && cloudUsable;
            DownloadZipButton.Style = (Style)FindResource(builtIn is null ? "TouchPrimary" : "TouchAction");
            SaveBuiltInZipButton.Visibility = builtIn is not null ? Visibility.Visible : Visibility.Collapsed;
            SaveBuiltInZipButton.IsEnabled = !_downloading && builtIn is not null;
            SaveBuiltInZipButton.Style = (Style)FindResource("TouchPrimary");

            StateChanged?.Invoke();
        }

        private void SetProgress(string text, int percent, bool indeterminate)
        {
            ProgressText.Text = text;
            DownloadProgressBar.IsIndeterminate = indeterminate;
            if (!indeterminate) DownloadProgressBar.Value = ClampPercent(percent);
        }

        private void SetFeedback(string? message, bool isError = false)
        {
            FeedbackText.Text = message ?? "";
            FeedbackText.Foreground = isError ? FeedbackErrorFg : FeedbackNormalFg;
            FeedbackText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "大小未知";
            if (bytes >= 1024L * 1024L * 1024L)
                return string.Format(CultureInfo.InvariantCulture, "{0:0.##} GB", bytes / (1024d * 1024d * 1024d));
            if (bytes >= 1024L * 1024L)
                return string.Format(CultureInfo.InvariantCulture, "{0:0.#} MB", bytes / (1024d * 1024d));
            if (bytes >= 1024L)
                return string.Format(CultureInfo.InvariantCulture, "{0:0.#} KB", bytes / 1024d);
            return $"{bytes} B";
        }

        private static int ClampPercent(int value) => value < 0 ? 0 : value > 100 ? 100 : value;

        private static string SanitizeError(Exception ex)
        {
            var message = ex.Message?.Trim();
            return string.IsNullOrEmpty(message) ? "操作发生异常，请刷新状态后重试。" : message!;
        }
    }
}
