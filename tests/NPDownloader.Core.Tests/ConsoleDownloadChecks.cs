using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using NPDownloader.Core;

internal static partial class Program
{
    private static async Task VerifyConsoleDownloadRetryAsync(string home)
    {
        const string version = "1.2.3";
        const string fileName = "NPEduConsole-1.2.3-win-x64.zip";
        var output = Directory.CreateDirectory(Path.Combine(home, "console-retry")).FullName;
        var path = Path.Combine(output, fileName);
        var payload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var manifest = new JavaScriptSerializer().Serialize(new
        {
            schemaVersion = 1, platform = "win-x64", version, fileName,
            sizeBytes = payload.Length, sha256 = Hash(payload)
        });
        string mode = "cancel";
        int packageRequests = 0;
        var blockedReadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var console = new ConsoleDownloadService("https://console.example.invalid/console-release.json",
            () => new FixtureTransport((request, _) =>
            {
                if (!request.RequestUri.AbsolutePath.EndsWith(fileName, StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(manifest) });
                packageRequests++;
                Check(request.Headers.Range == null, "retry must request a full archive");
                var content = new StreamContent(new RetryDownloadStream(payload, mode, blockedReadStarted));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                content.Headers.ContentLength = payload.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        var release = (await console.ReadAsync(token)).Release;
        var canceledBytes = new List<int>();
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var canceledBody = new Feedback(canceledBytes.Add);
            var task = console.DownloadAsync(release, path, canceledBody, cancel.Token);
            await Task.WhenAny(task, blockedReadStarted.Task, Task.Delay(Timeout.Infinite, token));
            Check(blockedReadStarted.Task.IsCompleted && !task.IsCompleted && canceledBytes.SequenceEqual(new[] { 50 }),
                "cancel fixture reached a pending read after half the old download");
            cancel.Cancel();
            bool canceled = false;
            try { await task; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { canceled = true; }
            Check(canceled, "canceling a pending ZIP read must report cancellation instead of a disposed stream");
        }
        Check(!Directory.EnumerateFileSystemEntries(output).Any(), "canceled download left a file or staging residue");

        mode = "disconnect";
        var interrupted = await console.DownloadAsync(release, path, new Feedback(), token);
        Check(!interrupted.Succeeded && interrupted.Message.Contains("下载中断") &&
            !Directory.EnumerateFileSystemEntries(output).Any(), "a real read failure is reported as interruption and leaves no ZIP");

        mode = "success";
        var retriedProgress = new List<int>();
        var retried = await console.DownloadAsync(release, path, new Feedback(retriedProgress.Add), token);
        Check(retried.Succeeded && retried.SavedPath == path && File.ReadAllBytes(path).SequenceEqual(payload) &&
            ReadZone(path).Contains("ZoneId=3") && packageRequests == 3 &&
            retriedProgress.SequenceEqual(new[] { 25, 50, 75, 100 }) &&
            Directory.EnumerateFileSystemEntries(output).SequenceEqual(new[] { path }),
            "retry to the same path makes a fresh full request, restarts progress and publishes only the verified ZIP");
        Console.WriteLine("PASS Console ZIP cancellation, interruption and fresh retry");
    }

    private sealed class RetryDownloadStream(byte[] payload, string mode, TaskCompletionSource<bool> blockedReadStarted) : MemoryStream(payload)
    {
        private readonly TaskCompletionSource<int> _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            if (Position > 0)
            {
                if (mode == "cancel")
                {
                    blockedReadStarted.TrySetResult(true);
                    return _blocked.Task;
                }
                if (mode == "disconnect") return Task.FromException<int>(new IOException("fixture connection dropped"));
            }
            return base.ReadAsync(buffer, offset, Math.Min(count, mode == "success" ? 2 : 4), token);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && mode == "cancel")
                _blocked.TrySetException(new ObjectDisposedException(nameof(RetryDownloadStream)));
            base.Dispose(disposing);
        }
    }

    private static async Task<int> VerifyConsoleDownloadHttps(string address, string certificateHash, string package, string output)
    {
        var server = new Uri(address);
        if (!server.IsLoopback || server.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("Loopback HTTPS required.");
        HttpMessageHandler Transport() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, __) =>
                request.RequestUri.IsLoopback && certificate != null && Hash(certificate.RawData) == certificateHash
        };
        using var client = new HttpClient(Transport()) { Timeout = TimeSpan.FromSeconds(10) };
        var console = new ConsoleDownloadService(new Uri(server, "site/downloads/npeduconsole/console-release.json").AbsoluteUri, Transport);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        Task Mode(string mode) => client.GetStringAsync(new Uri(server, "mode/" + mode));
        void Pass(bool condition, string message) { Check(condition, message); Console.WriteLine("PASS " + message); }
        Directory.CreateDirectory(output);

        var inventory = await console.ReadAsync(token);
        var release = inventory.Release;
        Pass(release != null && inventory.Problem == null && release.FileName == Path.GetFileName(package), "original Console manifest");
        var path = Path.Combine(output, release.FileName);
        var result = await console.DownloadAsync(release, path, new Feedback(), token);
        Pass(result.Succeeded && result.SavedPath == path && new FileInfo(path).Length == release.SizeBytes &&
            FileDigest(path) == FileDigest(package) && ReadZone(path).Contains("ZoneId=3"),
            "original ZIP saved byte-for-byte with Windows Internet marker: " + (result.Succeeded ? "verified" : result.Message));
        string original = FileDigest(path);
        Pass(!(await console.DownloadAsync(release, path, new Feedback(), token)).Succeeded && FileDigest(path) == original,
            "existing destination remains byte-for-byte unchanged");
        string arriving = Path.Combine(output, "arrived-during-download.zip");
        Pass(!(await console.DownloadAsync(release, arriving, new Feedback(_ =>
                 {
                     if (!File.Exists(arriving)) File.WriteAllText(arriving, "external file");
                 }), token)).Succeeded && File.ReadAllText(arriving) == "external file",
            "a destination created while downloading also survives");

        await Mode("bad-package");
        string corrupt = Path.Combine(output, "bad.zip");
        Pass(!(await console.DownloadAsync(release, corrupt, new Feedback(), token)).Succeeded && !File.Exists(corrupt),
            "same-size bad ZIP never published");
        await Mode("slow");
        string cancelledPath = Path.Combine(output, "cancelled.zip");
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            bool cancelled = false;
            try { await console.DownloadAsync(release, cancelledPath, new Feedback(_ => cancel.Cancel()), cancel.Token); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { cancelled = true; }
            Pass(cancelled && !File.Exists(cancelledPath), "cancelled after real response bytes with no final ZIP");
        }
        await Mode("disconnect");
        string disconnected = Path.Combine(output, "disconnected.zip");
        Pass(!(await console.DownloadAsync(release, disconnected, new Feedback(), token)).Succeeded && !File.Exists(disconnected),
            "connection loss after response bytes leaves no final ZIP");

        await Mode("good");
        foreach (string retryPath in new[] { cancelledPath, disconnected })
        {
            var retry = await console.DownloadAsync(release, retryPath, new Feedback(), token);
            Pass(retry.Succeeded && retry.SavedPath == retryPath && FileDigest(retryPath) == original,
                "full HTTPS retry saved the original bytes at " + Path.GetFileName(retryPath));
        }

        await Mode("withdrawn");
        string removed = Path.Combine(output, "withdrawn.zip");
        Pass(!(await console.DownloadAsync(release, removed, new Feedback(), token)).Succeeded &&
            !File.Exists(removed) && (await console.ReadAsync(token)).Release == null, "withdrawn manifest invalidates old lookup");
        await Mode("withdraw-during-download");
        string midflight = Path.Combine(output, "withdraw-midflight.zip");
        Pass(!(await console.DownloadAsync(release, midflight, new Feedback(), token)).Succeeded && !File.Exists(midflight),
            "manifest withdrawal during download stops publication");

        await Mode("redirect");
        Pass((await console.ReadAsync(token)).Release == null, "redirected manifest is rejected");
        await Mode("invalid-manifest");
        Pass((await console.ReadAsync(token)).Release == null, "manifest file name outside release directory is rejected");
        Pass(!Directory.EnumerateFiles(output, "*.part").Any(), "all interrupted temporary files were removed");
        return 0;
    }

    private static string FileDigest(string path)
    {
        using var file = File.OpenRead(path);
        using var hash = SHA256.Create();
        return BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
    }

    private sealed class Feedback(Action<int> action = null) : IProgress<int>
    {
        public void Report(int value) => action?.Invoke(value);
    }
}
