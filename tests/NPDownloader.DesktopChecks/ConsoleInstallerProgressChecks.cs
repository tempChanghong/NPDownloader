using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using NPDownloader.App;
using NPDownloader.Core;

internal static partial class Program
{
    private static void CheckConsoleInstallerRetryProgress()
    {
        var originalContext = SynchronizationContext.Current;
        var ui = new InstallProgressQueue();
        SynchronizationContext.SetSynchronizationContext(ui);
        var card = new ConsoleDownloadCard();
        try
        {
            var target = (ConsoleSetupRelease)New(typeof(ConsoleSetupRelease), "1.2.3", new Version(1, 2, 3, 65535),
                "NPEduConsole-1.2.3-win-x64-setup.exe", 12345, Digest, Digest);
            var cancel = Part<Button>(card, "CancelDownloadButton");
            var text = Part<TextBlock>(card, "ProgressText");
            var bar = Part<ProgressBar>(card, "DownloadProgressBar");
            var feedback = Part<TextBlock>(card, "FeedbackText");

            var first = Start();
            first.Progress.Report(new("DOWNLOAD", 65));
            ui.Take()();
            Check(bar.Value == 65 && cancel.IsEnabled, "the original Console setup download shows its own partial progress");
            first.Progress.Report(new("VERIFY"));
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(first.Token.IsCancellationRequested && !cancel.IsEnabled && text.Text == "正在取消安装准备…",
                "the actual Cancel button requests cancellation");
            ui.Take()();
            Check(text.Text == "正在取消安装准备…" && bar.Value == 65 && !bar.IsIndeterminate,
                "queued setup preparation must not restore the old download state after cancellation");

            first.Progress.Report(new("DOWNLOAD", 78));
            var oldProgress = ui.Take();
            first.Completion.SetCanceled();
            Finish(first.Run, "the canceled setup finishes");
            Check(feedback.Text.Contains("已取消准备"), "the canceled setup keeps its own result");

            var second = Start();
            Check(string.IsNullOrEmpty(feedback.Text) && text.Text == "正在校验安装包…",
                "a new setup attempt clears the previous result");
            second.Progress.Report(new("DOWNLOAD", 0));
            ui.Take()();
            oldProgress();
            first.Progress.Report(new("INSTALL"));
            ui.Take()();
            Check(!second.Token.IsCancellationRequested && bar.Value == 0 && text.Text.EndsWith("0%") &&
                Visible(cancel) && cancel.IsEnabled,
                "old queued progress and native reports cannot overwrite the new setup attempt at zero");
            second.Completion.SetResult(new ConsoleInstallResult("暂时无法下载 NPEduConsole 安装包。"));
            Finish(second.Run, "the interrupted retry finishes");
            Check(feedback.Text.Contains("暂时无法下载") && !feedback.Text.Contains("已取消"),
                "the interruption result belongs to the new attempt");

            var third = Start();
            third.Progress.Report(new("INSTALL"));
            third.Progress.Report(new("CHECK"));
            cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ui.Take()();
            Check(text.Text == "正在安装 1.2.3…" && !Visible(cancel),
                "a reported native handoff replaces a racing cancellation request and hides Cancel");
            ui.Take()();
            Check(text.Text == "正在核对本机安装…", "late delivery still shows native reconciliation");
            third.Progress.Report(new("DOWNLOAD", 100));
            ui.Take()();
            Check(text.Text == "正在核对本机安装…" && !Visible(cancel), "preparation progress cannot rewind a native stage");
            third.Completion.SetResult(new ConsoleInstallResult("本机已核对。", true));
            Finish(third.Run, "the native-stage substitute finishes");
            Check(feedback.Text == "本机已核对。", "the native result survives a racing cancellation request");

            (Task Run, TaskCompletionSource<ConsoleInstallResult> Completion,
                IProgress<ConsoleInstallProgress> Progress, CancellationToken Token) Start()
            {
                var completion = new TaskCompletionSource<ConsoleInstallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                IProgress<ConsoleInstallProgress> progress = null;
                CancellationToken token = default;
                var install = new Func<IProgress<ConsoleInstallProgress>, CancellationToken, Task<ConsoleInstallResult>>((reporter, current) =>
                {
                    progress = reporter;
                    token = current;
                    return completion.Task;
                });
                var run = (Task)typeof(ConsoleDownloadCard).GetMethod("RunInstallAsync", Private)
                    .Invoke(card, new object[] { target, install });
                return (run, completion, progress, token);
            }

            void Finish(Task run, string label)
            {
                ui.Take()();
                Check(run.IsCompleted, label);
                run.GetAwaiter().GetResult();
            }
        }
        finally
        {
            card.DisposeView();
            SynchronizationContext.SetSynchronizationContext(originalContext);
        }
    }

    private sealed class InstallProgressQueue : SynchronizationContext
    {
        private readonly BlockingCollection<Action> _posts = new();

        public override void Post(SendOrPostCallback callback, object state) => _posts.Add(() => callback(state));

        internal Action Take() => _posts.TryTake(out var action, 2000)
            ? action : throw new InvalidOperationException("Expected an installer callback on the UI queue.");
    }
}
