using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using NPDownloader.Core;

internal static partial class Program
{
    private static async Task VerifyToolsDownloadRetryAsync(string home, string key, Release original, Release replacement)
    {
        const string origin = "https://tools-retry.example.invalid/";
        const string catalog = origin + "software.json";
        const string originalAsset = origin + "original.npupdate.zip";
        const string obsoleteMirror = origin + "previous-mirror.npupdate.zip";
        const string currentMirror = origin + "current-mirror.npupdate.zip";
        var originalBytes = Bundle(original);
        var replacementBytes = Bundle(replacement);
        var requests = new List<string>();
        var platform = new LocalPlatform(Path.Combine(home, "tools-retry-install"), original, replacement);
        var cache = Directory.CreateDirectory(Path.Combine(home, "tools-retry-cache")).FullName;
        var destination = Path.Combine(home, "tools-retry.exe");
        var catalogStatus = HttpStatusCode.OK;
        string version = original.Version;
        string asset = originalAsset;
        byte[] archive = originalBytes;
        bool truncated = false;
        bool catalogRequestsNoCache = true;
        var service = new LocalSoftwareService(catalog, key, cache, platform, () => new FixtureTransport((request, _) =>
        {
            string uri = request.RequestUri.AbsoluteUri;
            if (uri == catalog)
            {
                catalogRequestsNoCache &= request.Headers.CacheControl is { NoCache: true, NoStore: true };
                var response = new HttpResponseMessage(catalogStatus);
                if (catalogStatus == HttpStatusCode.OK)
                {
                    string json = new JavaScriptSerializer().Serialize(new
                    {
                        releases = new[] { new { version, url = asset, sha256 = Hash(archive), sizeBytes = archive.Length } }
                    });
                    response.Content = new StringContent(json);
                }
                return Task.FromResult(response);
            }
            requests.Add(uri);
            byte[] payload = uri == originalAsset ? originalBytes : replacementBytes;
            if (truncated) payload = payload.Take(payload.Length / 2).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var selected = (await service.ReadAsync(token)).Latest;
        int cancelAt = 0;
        using (var canceled = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var result = await service.DownloadAsync(selected, destination, new Feedback(percent =>
            {
                cancelAt = percent;
                canceled.Cancel();
            }), canceled.Token);
            Check(!result.Succeeded && cancelAt > 0 && !File.Exists(destination) && !Directory.EnumerateDirectories(cache).Any(),
                "cancellation after real fixture bytes publishes no EXE or staging");
        }

        selected = (await service.ReadAsync(token)).Latest; // The post-cancel refresh still sees the original version.
        catalogStatus = HttpStatusCode.Gone;                // CDN still serves its old bytes.
        var withdrawn = await service.DownloadAsync(selected, destination, new Feedback(), token);
        Check(!withdrawn.Succeeded && withdrawn.Message.Contains("发行信息已变化") && !File.Exists(destination) &&
            requests.SequenceEqual(new[] { originalAsset }), "retry after cancellation fetched the withdrawn package");

        catalogStatus = HttpStatusCode.OK;
        version = replacement.Version;
        asset = obsoleteMirror;
        archive = replacementBytes;
        selected = (await service.ReadAsync(token)).Latest;
        truncated = true;
        var interrupted = await service.DownloadAsync(selected, destination, new Feedback(), token);
        Check(!interrupted.Succeeded && !File.Exists(destination) && !Directory.EnumerateDirectories(cache).Any(),
            "interrupted network response publishes no EXE or staging");
        truncated = false;
        catalogStatus = HttpStatusCode.ServiceUnavailable;
        var unavailable = await service.DownloadAsync(selected, destination, new Feedback(), token);
        Check(!unavailable.Succeeded && unavailable.Message.Contains("暂时无法核对云端发行信息") && !File.Exists(destination) &&
            requests.SequenceEqual(new[] { originalAsset, obsoleteMirror }), "a failed catalog read still fetched the previous download");

        catalogStatus = HttpStatusCode.OK;
        asset = currentMirror;
        archive = originalBytes;
        var changedDigest = await service.DownloadAsync(selected, destination, new Feedback(), token);
        Check(!changedDigest.Succeeded && changedDigest.Message.Contains("发行信息已变化") && !File.Exists(destination) &&
            requests.Count == 2, "same-version archive replacement was treated as the selected package");

        archive = replacementBytes;
        var retry = await service.DownloadAsync(selected, destination, new Feedback(), token);
        Check(retry.Succeeded && FileDigest(destination) == FileDigest(Path.Combine(replacement.Folder, "setup.exe")) &&
            ReadZone(destination).Contains("ZoneId=3") && requests.SequenceEqual(new[] { originalAsset, obsoleteMirror, currentMirror }),
            "fresh retry did not verify the selected signed package at its current mirror");

        catalogStatus = HttpStatusCode.Gone;
        var cachedDestination = Path.Combine(home, "tools-retry-cached.exe");
        Check(!(await service.DownloadAsync(selected, cachedDestination, new Feedback(), token)).Succeeded &&
            !(await service.InstallAsync(selected, null, new Feedback(), token)).Succeeded &&
            !File.Exists(cachedDestination) && platform.Installs == 0 && requests.Count == 3,
            "withdrawn cached package was exported or passed to the installer");

        catalogStatus = HttpStatusCode.OK;
        version = original.Version;
        asset = originalAsset;
        archive = originalBytes;
        selected = (await service.ReadAsync(token)).Latest;
        var duringTransfer = Path.Combine(home, "tools-withdrawn-during-transfer.exe");
        var prepared = await service.DownloadAsync(selected, duringTransfer, new Feedback(percent =>
        {
            if (percent == 100) catalogStatus = HttpStatusCode.Gone;
        }), token);
        Check(!prepared.Succeeded && prepared.Message.Contains("发行信息已变化") && !File.Exists(duringTransfer) &&
            requests.Last() == originalAsset && requests.Count == 4 &&
            !(await service.InstallAsync(selected, null, new Feedback(), token)).Succeeded && platform.Installs == 0,
            "withdrawal during transfer must prevent EXE export and later installer handoff");
        catalogStatus = HttpStatusCode.OK;
        var installation = await service.InstallAsync(selected, null, new Feedback(percent =>
        {
            if (percent == 100) catalogStatus = HttpStatusCode.Gone;
        }), token);
        Check(!installation.Succeeded && installation.Message.Contains("发行信息已变化") && requests.Count == 5 && platform.Installs == 0 &&
            !Directory.EnumerateDirectories(cache, "fetch-*").Any(),
            "withdrawal during a direct install must prevent native handoff and clear staging");
        Check(catalogRequestsNoCache, "catalog reads did not request revalidation");
        Console.WriteLine("PASS Tools retry rechecks the cloud catalog before downloading, exporting or installing");
        await VerifyToolsMirrorRetryAsync(home, key, original, replacement);
    }

    private static async Task VerifyToolsMirrorRetryAsync(string home, string key, Release original, Release replacement)
    {
        const string origin = "https://tools-mirror.example.invalid/";
        const string catalog = origin + "software.json";
        const string advertisedAsset = "latest.npupdate.zip";
        const string oldMirror = "cache/previous.npupdate.zip";
        const string liveMirror = "cache/current.npupdate.zip";
        var previous = Bundle(original);
        var current = Bundle(replacement);
        var cache = Directory.CreateDirectory(Path.Combine(home, "tools-mirror-cache")).FullName;
        var destination = Path.Combine(home, "mirror-retry.exe");
        var platform = new LocalPlatform(Path.Combine(home, "tools-mirror-install"), original, replacement);
        bool published = false;
        bool honorsRevalidation = false;
        bool unexpectedNotModified = false;
        var recentRequests = new List<string>();
        var service = new LocalSoftwareService(catalog, key, cache, platform, () => new FixtureTransport((request, _) =>
        {
            string path = request.RequestUri.AbsolutePath.TrimStart('/');
            if (request.RequestUri.AbsoluteUri == catalog)
            {
                byte[] selected = published ? current : previous;
                string version = published ? replacement.Version : original.Version;
                string json = new JavaScriptSerializer().Serialize(new
                {
                    releases = new[] { new { version, url = origin + advertisedAsset, sha256 = Hash(selected), sizeBytes = selected.Length } }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            }

            recentRequests.Add(path);
            bool revalidated = published && honorsRevalidation &&
                request.Headers.CacheControl is { NoCache: true, NoStore: true };
            if (path == advertisedAsset)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(origin + (revalidated ? liveMirror : oldMirror));
                return Task.FromResult(redirect);
            }
            Check(path == oldMirror || path == liveMirror, "mirror request escaped the fixture");
            if (path == liveMirror && unexpectedNotModified)
            {
                var missingBody = new HttpResponseMessage(HttpStatusCode.NotModified);
                missingBody.Headers.Location = new Uri(origin + oldMirror);
                return Task.FromResult(missingBody);
            }
            byte[] package = path == liveMirror && revalidated ? current : previous;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) });
        }));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var initial = (await service.ReadAsync(token)).Latest;
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            var canceled = await service.DownloadAsync(initial, destination, new Feedback(_ => cancel.Cancel()), cancel.Token);
            Check(cancel.IsCancellationRequested && !canceled.Succeeded && !File.Exists(destination) &&
                !Directory.EnumerateDirectories(cache).Any(), "mirror download cancellation retained output");
        }

        published = true;
        var refreshed = (await service.ReadAsync(token)).Latest;
        Check(refreshed.Version == replacement.Version, "the cloud listing still points to the previous release");
        recentRequests.Clear();
        var stale = await service.DownloadAsync(refreshed, destination, new Feedback(), token);
        Check(!stale.Succeeded && !File.Exists(destination) && !Directory.EnumerateDirectories(cache).Any() &&
            recentRequests.SequenceEqual(new[] { advertisedAsset, oldMirror }), "a stale proxy response was published or reused");

        recentRequests.Clear();
        honorsRevalidation = true;
        unexpectedNotModified = true;
        var missing = await service.DownloadAsync(refreshed, destination, new Feedback(), token);
        Check(!missing.Succeeded && !File.Exists(destination) &&
            recentRequests.SequenceEqual(new[] { advertisedAsset, liveMirror }), "unexpected 304 followed an old cache location");

        recentRequests.Clear();
        unexpectedNotModified = false;
        var retry = await service.DownloadAsync(refreshed, destination, new Feedback(), token);
        Check(retry.Succeeded && recentRequests.SequenceEqual(new[] { advertisedAsset, liveMirror }) &&
            FileDigest(destination) == FileDigest(Path.Combine(replacement.Folder, "setup.exe")) &&
            ReadZone(destination).Contains("ZoneId=3") && platform.Installs == 0,
            "retry must revalidate both redirect and mirror rather than replaying the previous archive");
        Console.WriteLine("PASS Tools retry revalidates both HTTP requests and rejects stale installer bytes");
    }
}
