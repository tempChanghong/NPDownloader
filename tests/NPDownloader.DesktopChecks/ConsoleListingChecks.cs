using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using NPDownloader.App;
using NPDownloader.Core;

internal static partial class Program
{
    private static void CheckIndependentConsoleListings()
    {
        using var signer = new RSACryptoServiceProvider(2048, new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey });
        var setupManifest = Encoding.UTF8.GetBytes(
            "{\"schemaVersion\":1,\"product\":\"NPEduConsole\",\"kind\":\"inno-setup\",\"platform\":\"win-x64\"," +
            "\"version\":\"1.2.3\",\"fileVersion\":\"1.2.3.65535\",\"fileName\":\"NPEduConsole-1.2.3-win-x64-setup.exe\"," +
            $"\"sizeBytes\":12345,\"sha256\":\"{Digest}\",\"appSha256\":\"{Digest}\"}}");
        var signature = signer.SignData(setupManifest, "SHA256");
        var zipManifest = Encoding.UTF8.GetBytes(
            "{\"schemaVersion\":1,\"platform\":\"win-x64\",\"version\":\"1.2.3\"," +
            $"\"fileName\":\"NPEduConsole-1.2.3-win-x64.zip\",\"sizeBytes\":12345,\"sha256\":\"{Digest}\"}}");
        var oldContext = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            foreach (var (slowZip, cancelOldZip) in new[] { (false, false), (true, false), (true, true) })
            {
                var slow = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                var card = new ConsoleDownloadCard();
                bool newerRead = false;
                byte[] nextZip = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(zipManifest).Replace("1.2.3", "1.2.4"));
                var service = New(typeof(ConsoleDownloadService), "https://fixture.invalid/console-release.json",
                    (Func<HttpMessageHandler>)(() => new ListingTransport(request =>
                    {
                        if (newerRead)
                            return Task.FromResult(request.RequestUri.AbsolutePath == "/console-release.json"
                                ? Ok(nextZip) : new HttpResponseMessage(HttpStatusCode.NotFound));
                        switch (request.RequestUri.AbsolutePath)
                        {
                            case "/console-release.json": return slowZip ? slow.Task : Task.FromResult(Ok(zipManifest));
                            case "/console-installer.json": return slowZip ? Task.FromResult(Ok(setupManifest)) : slow.Task;
                            case "/console-installer.json.sig": return Task.FromResult(Ok(signature));
                            default: throw new InvalidOperationException("Unexpected release request: " + request.RequestUri);
                        }
                    })), null, signer.ToXmlString(false));
                Set(card, "_service", service);
                Set(card, "_installed", new ConsoleInstallState("INSTALLED", "1.2.2", new Version(1, 2, 2, 65535), null, false));
                var oldZip = New(typeof(ConsoleReleaseInfo), "1.2.2", "NPEduConsole-1.2.2-win-x64.zip", 12345L, Digest);
                Set(card, "_listing", New(typeof(ConsoleDownloadListing), oldZip, null));
                var oldSetup = (ConsoleSetupRelease)New(typeof(ConsoleSetupRelease), "1.2.4", new Version(1, 2, 4, 65535),
                    "NPEduConsole-1.2.4-win-x64-setup.exe", 12345, Digest, Digest);
                Set(card, "_installerListing", new ConsoleSetupListing(oldSetup, null));

                var read = (Task)typeof(ConsoleDownloadCard).GetMethod("ReadListingAsync", Private).Invoke(card, null);
                var primary = Part<Button>(card, "PrimaryActionButton");
                var portable = Part<ToggleButton>(card, "PortableToggle");
                try
                {
                    if (slowZip)
                    {
                        WaitForListing(() => primary.IsEnabled && Equals(primary.Content, "更新到 1.2.3"),
                            "a verified setup update is usable before the ZIP catalog finishes");
                        Check(!portable.IsEnabled && !read.IsCompleted, "the previous ZIP remains unavailable during its own refresh");
                        if (cancelOldZip)
                        {
                            Call(card, "CancelListingRead");
                            newerRead = true;
                            var next = (Task)typeof(ConsoleDownloadCard).GetMethod("ReadListingAsync", Private).Invoke(card, null);
                            WaitForListing(() => next.IsCompleted && portable.IsEnabled, "a new refresh publishes a different ZIP after cancellation");
                            next.GetAwaiter().GetResult();
                            slow.SetResult(Ok(zipManifest));
                            WaitForListing(() => read.IsCompleted, "the retired ZIP request can finish late");
                            read.GetAwaiter().GetResult();
                            var listing = (ConsoleDownloadListing)typeof(ConsoleDownloadCard).GetField("_listing", Private).GetValue(card);
                            Check(listing.Release?.Version == "1.2.4" && Equals(primary.Content, "打开"),
                                "retired read cannot overwrite the new ZIP or restore the withdrawn setup");
                            continue;
                        }
                        slow.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                    }
                    else
                    {
                        WaitForListing(() => portable.IsEnabled, "a fresh ZIP is usable before the setup catalog finishes");
                        Check(primary.IsEnabled && Equals(primary.Content, "打开") && !read.IsCompleted,
                            "the installed app stays usable without offering the old setup release");
                        slow.SetResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                    }
                    WaitForListing(() => read.IsCompleted, "both release channels settle");
                    read.GetAwaiter().GetResult();
                    if (slowZip)
                        Check(!Visible(portable) && primary.IsEnabled && Equals(primary.Content, "更新到 1.2.3"),
                            "a withdrawn ZIP clears only its own action");
                    else
                        Check(portable.IsEnabled && Equals(primary.Content, "打开") && Visible(Part<Border>(card, "ProblemBorder")),
                            "setup failure leaves the verified ZIP and the installed app available");
                }
                finally
                {
                    if (!slow.Task.IsCompleted) slow.TrySetCanceled();
                    card.DisposeView();
                }
            }
        }
        finally { SynchronizationContext.SetSynchronizationContext(oldContext); }
    }

    private static HttpResponseMessage Ok(byte[] body) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static void CheckConsoleZipRetry(string output)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var card = new ConsoleDownloadCard();
        var pendingSetup = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingZip = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interruptedZip = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            using var key = new RSACryptoServiceProvider(2048, new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey });
            byte[] bytes = { 2, 4, 6, 8 };
            using var sha = SHA256.Create();
            string hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            string version = "1.2.3";
            int setupReads = 0;
            string requestedZip = null;
            var service = New(typeof(ConsoleDownloadService), "https://fixture.invalid/console-release.json",
                (Func<HttpMessageHandler>)(() => new ListingTransport(request =>
                {
                    string path = request.RequestUri.AbsolutePath;
                    if (path == "/console-release.json")
                        return Task.FromResult(Ok(Encoding.UTF8.GetBytes(
                            $"{{\"schemaVersion\":1,\"platform\":\"win-x64\",\"version\":\"{version}\"," +
                            $"\"fileName\":\"NPEduConsole-{version}-win-x64.zip\",\"sizeBytes\":{bytes.Length},\"sha256\":\"{hash}\"}}")));
                    if (path == "/console-installer.json")
                    {
                        setupReads++;
                        return pendingSetup.Task;
                    }
                    requestedZip = path;
                    if (path == "/NPEduConsole-1.2.3-win-x64.zip") return pendingZip.Task;
                    if (path == "/NPEduConsole-1.2.4-win-x64.zip") return interruptedZip.Task;
                    var response = Ok(bytes);
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                    return Task.FromResult(response);
                })), null, key.ToXmlString(false));
            Set(card, "_service", service);
            var read = (Task)typeof(ConsoleDownloadCard).GetMethod("ReadListingAsync", Private).Invoke(card, null);
            var downloadButton = Part<Button>(card, "DownloadZipButton");
            var feedback = Part<TextBlock>(card, "FeedbackText");
            WaitForListing(() => downloadButton.IsEnabled && Visible(downloadButton) && setupReads == 1, "first ZIP becomes available while setup is pending");
            var path = Path.Combine(output, "console-retry-" + Guid.NewGuid().ToString("N") + ".zip");
            Task Start() => (Task)typeof(ConsoleDownloadCard).GetMethod("DownloadZipAsync", Private)
                .Invoke(card, new object[] { Release(), path });
            var canceled = Start();
            WaitForListing(() => requestedZip == "/NPEduConsole-1.2.3-win-x64.zip", "download starts on the original version");
            version = "1.2.4";
            Part<Button>(card, "CancelDownloadButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pendingZip.SetCanceled();
            WaitForListing(() => canceled.IsCompleted, "the canceled download and its ZIP refresh settle");
            canceled.GetAwaiter().GetResult();
            Check(!File.Exists(path) && feedback.Text.Contains("已取消") && !read.IsCompleted && setupReads == 1,
                "cancel remains visible without publishing bytes or restarting the pending setup lookup");
            Check(Release().Version == "1.2.4" && downloadButton.IsEnabled,
                "after cancel, retry uses the new ZIP listing even while setup is pending");

            var interrupted = Start();
            WaitForListing(() => requestedZip == "/NPEduConsole-1.2.4-win-x64.zip", "retry starts from the updated listing");
            Check(string.IsNullOrEmpty(feedback.Text) && Part<ProgressBar>(card, "DownloadProgressBar").Value == 0,
                "retry starts at zero with no cancellation feedback");
            version = "1.2.5";
            var truncated = Ok(new byte[] { bytes[0], bytes[1] });
            truncated.Content.Headers.ContentLength = bytes.Length;
            truncated.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            interruptedZip.SetResult(truncated);
            WaitForListing(() => interrupted.IsCompleted, "the interrupted download and its ZIP refresh settle");
            interrupted.GetAwaiter().GetResult();
            Check(!File.Exists(path) && feedback.Text.Contains("下载中断") &&
                Release().Version == "1.2.5" && !read.IsCompleted && setupReads == 1,
                "interruption also refreshes the ZIP alone and reports the current attempt");

            var retry = Start();
            WaitForListing(() => retry.IsCompleted, "the final ZIP download and its refresh settle");
            retry.GetAwaiter().GetResult();
            Check(requestedZip == "/NPEduConsole-1.2.5-win-x64.zip" && File.Exists(path) &&
                feedback.Text.Contains("ZIP 已下载") && !feedback.Text.Contains("已取消"),
                "retry requests the new ZIP and replaces the previous failure result");
            pendingSetup.SetResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            WaitForListing(() => read.IsCompleted, "the original setup lookup finishes");
            read.GetAwaiter().GetResult();
            Check(Release().Version == "1.2.5" && feedback.Text.Contains("ZIP 已下载"),
                "late setup completion cannot restore the previous ZIP or operation result");
        }
        finally
        {
            pendingSetup.TrySetCanceled();
            pendingZip.TrySetCanceled();
            interruptedZip.TrySetCanceled();
            card.DisposeView();
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        ConsoleReleaseInfo Release() =>
            ((ConsoleDownloadListing)typeof(ConsoleDownloadCard).GetField("_listing", Private).GetValue(card)).Release;
    }

    private static void WaitForListing(Func<bool> condition, string label)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(2))
        {
            Drain();
            Thread.Sleep(10);
        }
        Check(condition(), label);
    }

    private sealed class ListingTransport(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => reply(request);
    }
}
