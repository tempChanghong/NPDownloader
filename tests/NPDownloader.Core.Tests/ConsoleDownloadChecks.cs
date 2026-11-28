using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NPDownloader.Core;

internal static partial class Program
{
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
