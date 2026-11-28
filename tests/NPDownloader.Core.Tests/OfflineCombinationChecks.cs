using System;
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
    private static async Task VerifyOfflineCombinationAsync(string home, string key, Release old, Release next, Release foreign)
    {
        string bundled = Path.Combine(home, "offline-bundled");
        Directory.CreateDirectory(bundled);
        var platform = new LocalPlatform(Path.Combine(home, "offline-installation"), old, next);
        var progress = new Progress<int>();
        var token = CancellationToken.None;
        int networkCalls = 0;
        HttpMessageHandler Offline() => new FixtureTransport((_, _) =>
        { networkCalls++; throw new HttpRequestException("offline"); });
        var json = new JavaScriptSerializer();
        string tools = Path.Combine(bundled, OfflineToolsRelease.ArchiveName);
        void StageTools(byte[] bytes, bool updateDigest)
        {
            File.WriteAllBytes(tools, bytes);
            if (updateDigest) File.WriteAllText(Path.Combine(bundled, OfflineToolsRelease.ManifestName),
                json.Serialize(new { schemaVersion = 1, version = Old, sha256 = Hash(bytes), sizeBytes = bytes.Length }));
        }
        var actual = Bundle(old);
        StageTools(actual, true);
        var service = new LocalSoftwareService(null, key, Path.Combine(home, "offline-cache"), platform, Offline, bundled);
        Check(service.BuiltInVersion == Old && (await service.ReadAsync(token)).Latest == null, "offline inventory required cloud");
        var cloudStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var stalled = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            var waitingService = new LocalSoftwareService("https://fixture.invalid/catalog.json", key,
                Path.Combine(home, "stalled-catalog-cache"), platform, () => new FixtureTransport(async (_, cancellation) =>
                {
                    cloudStarted.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, cancellation);
                    throw new HttpRequestException("fixture stalled");
                }), bundled);
            var local = new LocalResult();
            var pending = waitingService.ReadAsync(stalled.Token, local);
            Check(await Task.WhenAny(cloudStarted.Task, pending) == cloudStarted.Task, "stalled catalogue was never reached");
            Check(local.Snapshot?.InstallationState == "NOT_INSTALLED" && !pending.IsCompleted,
                "a stalled cloud directory delayed the actual local installation check");
            stalled.Cancel();
            try { await pending; throw new InvalidOperationException("cancelled catalogue returned an inventory"); }
            catch (OperationCanceledException) { }
        }
        var modified = (byte[])actual.Clone();
        modified[70] ^= 3;
        StageTools(modified, false);
        Check(!(await service.InstallBuiltInAsync(progress, token)).Succeeded && platform.Installs == 0,
            "offline same-length digest change launched an installer");
        StageTools(Bundle(foreign), true);
        var foreignService = new LocalSoftwareService(null, key, Path.Combine(home, "offline-foreign-cache"), platform, Offline, bundled);
        Check(!(await foreignService.InstallBuiltInAsync(progress, token)).Succeeded && platform.Installs == 0,
            "offline release with recalculated digest bypassed the pinned publisher");
        StageTools(actual, true);
        platform.Unknown = true;
        Check(!(await service.InstallBuiltInAsync(progress, token)).Succeeded && platform.Installs == 0,
            "unknown installation was overwritten by a built-in version");
        platform.Unknown = false;
        var installed = await service.InstallBuiltInAsync(progress, token);
        Check(installed.Succeeded && platform.Installs == 1 && (await service.ReadAsync(token)).InstalledVersion == Old,
            "offline first install did not use the verified setup: " + installed.Message);
        Check(!(await service.InstallBuiltInAsync(progress, token)).Succeeded && platform.Installs == 1,
            "installed device was offered a destructive reinstall");
        Check((await service.UninstallAsync(Old, token)).Succeeded, "fixture uninstall failed");
        StageTools(modified, false);
        Check(!(await service.InstallBuiltInAsync(progress, token)).Succeeded && platform.Installs == 1,
            "a prepared cache concealed an altered bundled archive");
        StageTools(actual, true);

        byte[] zip = Utf8.GetBytes("stand-in for offline Console ZIP bytes");
        var archive = Path.Combine(bundled, ConsoleDownloadService.BuiltInArchiveName);
        File.WriteAllBytes(archive, zip);
        File.WriteAllText(Path.Combine(bundled, ConsoleDownloadService.ManifestName), json.Serialize(new
        {
            schemaVersion = 1, platform = "win-x64", version = "0.1.14",
            fileName = "NPEduConsole-0.1.14-win-x64.zip", sizeBytes = zip.Length, sha256 = Hash(zip)
        }));
        var console = new ConsoleDownloadService(null, Offline, bundled);
        string output = Path.Combine(home, "console-offline.zip");
        var exported = await console.SaveBuiltInAsync(output, progress, token);
        Check(console.BuiltInRelease?.Version == "0.1.14" && exported.Succeeded &&
            Hash(File.ReadAllBytes(output)) == Hash(zip) && ReadZone(output).Contains("ZoneId=3"),
            "offline Console export changed the archive or marker: " + exported.Message);
        Check(!(await console.SaveBuiltInAsync(output, progress, token)).Succeeded &&
            Hash(File.ReadAllBytes(output)) == Hash(zip), "offline Console export replaced an existing file");

        const string toolsCatalog = "https://storage.newfires.top/npedutools/software.json";
        const string consoleManifest = "https://storage.newfires.top/npeduconsole/console-release.json";
        var nextBundle = Bundle(next);
        string toolsListingJson = json.Serialize(new
        {
            releases = new[] { new { version = New, url = $"https://storage.newfires.top/npedutools/NPEduTools-{New}-win-x64.npupdate.zip",
                sha256 = Hash(nextBundle), sizeBytes = nextBundle.Length } }
        });
        string consoleListingJson = File.ReadAllText(Path.Combine(bundled, ConsoleDownloadService.ManifestName));
        var status = HttpStatusCode.NotFound;
        int directoryRequests = 0;
        HttpMessageHandler R2DirectoryFixture(string address) => new FixtureTransport((request, _) =>
        {
            Check(request.Method == HttpMethod.Get && request.RequestUri.AbsoluteUri == address &&
                request.Headers.Authorization is null && request.Headers.CacheControl?.NoCache == true,
                "a cloud listing must GET its configured public directory without credentials or cached release metadata");
            directoryRequests++;
            var response = new HttpResponseMessage(status);
            if (status == HttpStatusCode.OK)
                response.Content = new StringContent(address == toolsCatalog ? toolsListingJson : consoleListingJson);
            return Task.FromResult(response);
        });
        var r2Tools = new LocalSoftwareService(toolsCatalog, key, Path.Combine(home, "r2-empty-cache"),
            platform, () => R2DirectoryFixture(toolsCatalog), bundled);
        var r2Console = new ConsoleDownloadService(consoleManifest, () => R2DirectoryFixture(consoleManifest), bundled);
        foreach (var absent in new[] { HttpStatusCode.NotFound, HttpStatusCode.Gone })
        {
            status = absent;
            var toolsListing = await r2Tools.ReadAsync(token);
            var consoleListing = await r2Console.ReadAsync(token);
            Check(toolsListing.InstallationState == "NOT_INSTALLED" && toolsListing.Latest is null &&
                toolsListing.CatalogProblem is null && r2Tools.BuiltInVersion == Old &&
                consoleListing.Release is null && consoleListing.Problem is null && r2Console.BuiltInRelease?.Version == "0.1.14",
                "missing or withdrawn R2 objects must leave the built-in software available");
        }
        status = HttpStatusCode.ServiceUnavailable;
        Check((await r2Tools.ReadAsync(token)).CatalogProblem is not null && (await r2Console.ReadAsync(token)).Problem is not null,
            "an unavailable host must not be mistaken for a known empty release directory");
        var savedWithoutCloud = await r2Console.SaveBuiltInAsync(Path.Combine(home, "console-r2-empty.zip"), progress, token);
        Check(savedWithoutCloud.Succeeded && (await r2Tools.InstallBuiltInAsync(progress, token)).Succeeded &&
            platform.Installs == 2 && directoryRequests == 6,
            "built-in operations must not require a cloud listing or fetch a remote package");
        status = HttpStatusCode.OK;
        var published = await r2Tools.ReadAsync(token);
        Check(published.HasUpdate && published.Latest?.Version == New &&
            (await r2Console.ReadAsync(token)).Release?.Version == "0.1.14" && directoryRequests == 8,
            "the first published listings become available on refresh without fetching their packages");

        zip[0] ^= 3;
        File.WriteAllBytes(archive, zip);
        string altered = Path.Combine(home, "console-altered.zip");
        Check(!(await console.SaveBuiltInAsync(altered, progress, token)).Succeeded && !File.Exists(altered) &&
            Directory.GetFiles(home, ".npconsole-*.part").Length == 0 && networkCalls == 0, "offline Console tamper or network handling");
        Console.WriteLine("PASS offline installation handoff, pinned signer, SHA-256, no reinstall and Console export with zero HTTP requests.");
    }

    private sealed class LocalResult : IProgress<LocalSoftwareSnapshot>
    {
        public LocalSoftwareSnapshot Snapshot;
        public void Report(LocalSoftwareSnapshot snapshot) => Snapshot = snapshot;
    }

    private static async Task<int> VerifyRealOfflinePayloadAsync(string bundled, string publicKeyFile, string scratch)
    {
        bundled = FileSafety.DirectoryPath(bundled);
        scratch = FileSafety.DirectoryPath(scratch);
        Directory.CreateDirectory(scratch);
        var verifier = new PackageVerifier(File.ReadAllText(publicKeyFile));
        HttpMessageHandler Offline() => throw new InvalidOperationException("The embedded packages must never open a network transport.");
        var tools = OfflineToolsRelease.Read(bundled) ?? throw new InvalidDataException("Could not read bundled Tools metadata.");
        var cache = new ReleaseCache(Path.Combine(scratch, "tools-cache"), verifier, Offline);
        string unpacked = await cache.PrepareBuiltInAsync(tools, new Progress<int>(), CancellationToken.None);
        using (var release = verifier.Verify(unpacked))
            Check(release.Version == tools.Version && new FileInfo(release.InstallerPath).Length > 0, "real Tools version or native installer");
        var console = new ConsoleDownloadService(null, Offline, bundled);
        var item = console.BuiltInRelease ?? throw new InvalidDataException("Could not read bundled Console metadata.");
        string output = Path.Combine(scratch, item.FileName);
        var saved = await console.SaveBuiltInAsync(output, new Progress<int>(), CancellationToken.None);
        Check(saved.Succeeded && new FileInfo(output).Length == item.SizeBytes && StringComparer.OrdinalIgnoreCase.Equals(FileDigest(output), item.Sha256) &&
            ReadZone(output).Contains("ZoneId=3"), "real offline archive save: " + saved.Message);
        Console.WriteLine($"PASS built-in NPEduTools {tools.Version}, raw Console {item.Version} ZIP, no network or installer execution.");
        return 0;
    }

    private static void VerifySchoolAccessPreset(string home)
    {
        string input = Path.Combine(home, "classroom.np-school.json");
        string draftRoot = Path.Combine(home, "preset-draft");
        string file = Path.Combine(draftRoot, "school-access-v1.json");
        const string valid = "{\"schemaVersion\":1,\"backendUrl\":\"https://backend.school.invalid:8443/\",\"schoolName\":\"演练学校\",\"schoolCode\":\"NP01\"}";
        File.WriteAllText(input, valid, Utf8);
        var draft = SchoolAccessPreset.Read(input);
        string envelope = SchoolAccessPreset.Encode(draft);
        var encodedJson = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(
            envelope.Replace('-', '+').Replace('_', '/').PadRight((envelope.Length + 3) / 4 * 4, '=')));
        Check(envelope.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') &&
              encodedJson.Contains("\"schoolCode\":\"NP01\"") && encodedJson.Contains("演练学校"),
            "installer handoff was not a bounded URL-safe preset envelope");
        Check(draft.BackendUrl == "https://backend.school.invalid:8443" && draft.SchoolName == "演练学校" &&
            draft.SchoolCode == "NP01" && !File.Exists(file), "preview wrote or changed the incoming fields");
        SchoolAccessPreset.Save(draft, draftRoot);
        Check(SchoolAccessPreset.Read(file).SchoolCode == "NP01", "saved draft did not round-trip");
        string original = File.ReadAllText(file);
        foreach (string invalid in new[]
        {
            valid.Replace("\"NP01\"", "42"),
            valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":\"1\""),
            valid.Replace("https://", "https://user:pass@"),
            valid.Replace(":8443/", ":8443/setup"),
            valid.Replace(":8443/", ":8443/?token=credential"),
            valid.Replace(":8443/", ":8443/#"),
            valid.Replace("\"schoolCode\"", "\"schoolName\""),
            valid.Replace("\"schoolCode\"", "\"pairingCode\""),
            valid.Replace("演练学校", "恶意\\u202e校"),
            new string(' ', 8200) + valid
        })
        {
            File.WriteAllText(input, invalid, Utf8);
            Reject(() => SchoolAccessPreset.Save(SchoolAccessPreset.Read(input), draftRoot), "unexpected school fields were accepted");
            Check(File.ReadAllText(file) == original, "failed import overwrote the queued draft");
        }
        File.WriteAllText(input, valid.Replace(",\"schoolCode\":\"NP01\"", ""), Utf8);
        SchoolAccessPreset.Save(SchoolAccessPreset.Read(input), draftRoot);
        Check(SchoolAccessPreset.Read(file).SchoolCode == null && Directory.GetFiles(draftRoot).Length == 1,
            "optional school code or atomic replacement");
        var generated = SchoolAccessPreset.Create(" https://kv.school.invalid:8443/ ", " 生成测试学校 ", " ");
        string portable = Path.Combine(home, "generated.np-school.json");
        string queued = File.ReadAllText(file);
        SchoolAccessPreset.Export(generated, portable);
        var exported = SchoolAccessPreset.Read(portable);
        Check(exported.BackendUrl == "https://kv.school.invalid:8443" && exported.SchoolName == "生成测试学校" &&
            exported.SchoolCode is null && File.ReadAllText(file) == queued, "offline generator changes only the portable file");
        Reject(() => SchoolAccessPreset.Export(draft, portable), "offline generator overwrote a portable file");
        Reject(() => SchoolAccessPreset.Export(draft, Path.Combine(home, "missing-extension.json")), "wrong filename extension accepted");
        Reject(() => SchoolAccessPreset.Create("https://kv.school.invalid/embedded", "学校", null), "backend subpath silently shortened");
        Check(SchoolAccessPreset.Read(portable).SchoolName == exported.SchoolName, "failed export changed the portable file");
        Console.WriteLine("PASS preview without write, exact school fields, invalid fields preserve prior draft, and optional school code.");
    }
}
