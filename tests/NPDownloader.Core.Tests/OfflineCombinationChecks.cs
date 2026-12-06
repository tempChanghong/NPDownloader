using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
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

    private static async Task VerifyOfflineBundleCommitAsync(string home, RSA signingKey, Release old, Release next)
    {
        string root = Path.Combine(home, "offline-commit");
        Directory.CreateDirectory(root);
        var json = new JavaScriptSerializer();
        string publisher = signingKey.ToXmlString(false);

        string Stage(string name, Release tools, string consoleVersion, string consoleFileVersion,
            byte[] consoleZip, byte[] consoleSetup)
        {
            string directory = Path.Combine(root, name);
            Directory.CreateDirectory(directory);
            byte[] archive = Bundle(tools);
            File.WriteAllBytes(Path.Combine(directory, OfflineToolsRelease.ArchiveName), archive);
            File.WriteAllText(Path.Combine(directory, OfflineToolsRelease.ManifestName), json.Serialize(new
            {
                schemaVersion = 1, version = tools.Version, sha256 = Hash(archive), sizeBytes = archive.Length
            }));
            File.WriteAllBytes(Path.Combine(directory, ConsoleDownloadService.BuiltInArchiveName), consoleZip);
            File.WriteAllText(Path.Combine(directory, ConsoleDownloadService.ManifestName), json.Serialize(new
            {
                schemaVersion = 1, platform = "win-x64", version = consoleVersion,
                fileName = $"NPEduConsole-{consoleVersion}-win-x64.zip",
                sizeBytes = consoleZip.Length, sha256 = Hash(consoleZip)
            }));
            var installer = Utf8.GetBytes(json.Serialize(new
            {
                schemaVersion = 1, product = "NPEduConsole", kind = "inno-setup", platform = "win-x64",
                version = consoleVersion, fileVersion = consoleFileVersion,
                fileName = $"NPEduConsole-{consoleVersion}-win-x64-setup.exe",
                sizeBytes = consoleSetup.Length, sha256 = Hash(consoleSetup), appSha256 = Hash(consoleZip)
            }));
            File.WriteAllBytes(Path.Combine(directory, ConsoleInstallService.BuiltInExe), consoleSetup);
            File.WriteAllBytes(Path.Combine(directory, ConsoleInstallService.ManifestName), installer);
            File.WriteAllBytes(Path.Combine(directory, ConsoleInstallService.SignatureName),
                signingKey.SignData(installer, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            return directory;
        }

        void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string file in Directory.GetFiles(from))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }

        Dictionary<string, string> Digest(string directory) => Directory.GetFiles(directory)
            .ToDictionary(file => Path.GetFileName(file), FileDigest, StringComparer.OrdinalIgnoreCase);

        bool Same(Dictionary<string, string> left, Dictionary<string, string> right) =>
            left.Count == right.Count &&
            left.All(pair => right.TryGetValue(pair.Key, out var hash) && hash == pair.Value);

        void CheckLive(Dictionary<string, string> expected, string label)
        {
            Check(Same(expected, Digest(Path.Combine(root, "bundled"))), label);
        }

        byte[] consoleZipV2 = Utf8.GetBytes("offline Console ZIP v2 with different bytes");
        string v1 = Stage("v1", old, "0.1.14", "0.1.14.65535", Utf8.GetBytes("offline Console ZIP v1"),
            Utf8.GetBytes("signed Console setup v1"));
        string v2 = Stage("v2", next, "0.1.15", "0.1.15.65535", consoleZipV2,
            Utf8.GetBytes("signed Console setup v2"));
        var v1Digest = Digest(v1);
        var v2Digest = Digest(v2);
        string live = Path.Combine(root, "bundled");
        Copy(v1, live);
        var committer = new OfflineBundleCommitter(publisher);

        // A tampered package must be rejected before the live bundle is touched.
        string bad = Path.Combine(root, "bad");
        Copy(v2, bad);
        string badZip = Path.Combine(bad, ConsoleDownloadService.BuiltInArchiveName);
        byte[] altered = File.ReadAllBytes(badZip);
        altered[0] ^= 1;
        File.WriteAllBytes(badZip, altered);
        Reject(() => committer.Commit(bad, live), "tampered Console ZIP was committed");
        CheckLive(v1Digest, "a rejected offline bundle changed the live bundled directory");

        // A signed installer from another Console release is a mixed set, not a valid upgrade.
        Directory.Delete(bad, true);
        Copy(v2, bad);
        foreach (string name in new[] { ConsoleInstallService.BuiltInExe, ConsoleInstallService.ManifestName,
            ConsoleInstallService.SignatureName })
            File.Copy(Path.Combine(v1, name), Path.Combine(bad, name), overwrite: true);
        Reject(() => committer.Commit(bad, live), "mixed Console installer version was committed");
        CheckLive(v1Digest, "a mixed Console installer changed the live bundled directory");

        // A manifest that does not describe the bundled archive is likewise rejected.
        Directory.Delete(bad, true);
        Copy(v2, bad);
        File.Copy(Path.Combine(v1, OfflineToolsRelease.ManifestName),
            Path.Combine(bad, OfflineToolsRelease.ManifestName), overwrite: true);
        Reject(() => committer.Commit(bad, live), "mismatched Tools manifest was committed");
        CheckLive(v1Digest, "a mismatched Tools manifest changed the live bundled directory");

        // A retry after an interrupted swap tolerates stale next/prev directories and converges to v2.
        string interrupted = Path.Combine(root, "interrupted");
        string interruptedLive = Path.Combine(interrupted, "bundled");
        string interruptedNext = Path.Combine(interrupted, "bundled.next");
        string interruptedPrev = Path.Combine(interrupted, "bundled.prev");
        Copy(v1, interruptedLive);
        Copy(v1, interruptedPrev);
        File.WriteAllText(Path.Combine(interruptedPrev, "stale-leftover.bin"), "interrupted upgrade");
        Copy(v2, interruptedNext);
        var resumed = committer.Commit(interruptedNext, interruptedLive);
        Check(resumed.Succeeded && resumed.ToolsVersion == New && resumed.ConsoleVersion == "0.1.15" &&
            !Directory.Exists(interruptedNext) && !Directory.Exists(interruptedPrev) &&
            Same(v2Digest, Digest(interruptedLive)),
            "retry after an interrupted bundle upgrade did not converge to coherent v2");

        // A v2 build without the optional Console installer must also remove v1's old trio.
        string lite = Path.Combine(root, "lite");
        Copy(v2, lite);
        foreach (string name in new[] { ConsoleInstallService.BuiltInExe, ConsoleInstallService.ManifestName,
            ConsoleInstallService.SignatureName })
            File.Delete(Path.Combine(lite, name));
        var liteDigest = Digest(lite);
        string liteLive = Path.Combine(root, "lite-bundled");
        Copy(v1, liteLive);
        var liteCommit = committer.Commit(lite, liteLive);
        Check(liteCommit.Succeeded && Same(liteDigest, Digest(liteLive)) &&
            !File.Exists(Path.Combine(liteLive, ConsoleInstallService.ManifestName)) &&
            !File.Exists(Path.Combine(liteLive, ConsoleInstallService.SignatureName)) &&
            !File.Exists(Path.Combine(liteLive, ConsoleInstallService.BuiltInExe)),
            "offline bundle upgrade retained old Console installer artifacts");

        // Upgrade the existing v1 live directory in place; every member must become v2.
        string staged = Path.Combine(root, "staged");
        Copy(v2, staged);
        var upgraded = committer.Commit(staged, live);
        Check(upgraded.Succeeded && upgraded.ToolsVersion == New && upgraded.ConsoleVersion == "0.1.15" &&
            !Directory.Exists(staged) && !Directory.Exists(live + ".prev") &&
            Same(v2Digest, Digest(live)),
            "offline bundle v1 -> v2 in-place upgrade did not atomically replace every member: " + upgraded.Message);

        var tools = OfflineToolsRelease.Read(live) ?? throw new InvalidDataException("committed Tools metadata was unreadable");
        Check(tools.Version == New &&
            tools.Hash == FileDigest(Path.Combine(v2, OfflineToolsRelease.ArchiveName)),
            "committed Tools archive is not the verified v2 archive");
        var platform = new LocalPlatform(Path.Combine(home, "offline-commit-installation"), old, next);
        HttpMessageHandler Offline() => throw new InvalidOperationException("committed offline readers opened a network transport");
        var local = new LocalSoftwareService(null, publisher, Path.Combine(home, "offline-commit-cache"),
            platform, Offline, live);
        Check(local.BuiltInVersion == New, "LocalSoftwareService did not read committed Tools v2 offline");
        var installed = await local.InstallBuiltInAsync(new Progress<int>(), CancellationToken.None);
        Check(installed.Succeeded && platform.Installs == 1 &&
            (await local.ReadAsync(CancellationToken.None)).InstalledVersion == New,
            "committed Tools v2 did not install offline: " + installed.Message);

        var console = new ConsoleDownloadService(null, Offline, live);
        Check(console.BuiltInRelease?.Version == "0.1.15", "ConsoleDownloadService did not read committed Console v2 offline");
        string exported = Path.Combine(home, "offline-commit-console.zip");
        var saved = await console.SaveBuiltInAsync(exported, new Progress<int>(), CancellationToken.None);
        Check(saved.Succeeded && FileDigest(exported) == Hash(consoleZipV2),
            "committed Console v2 could not be exported offline: " + saved.Message);
        Console.WriteLine("PASS verified coherent offline bundle commit, atomic v1 -> v2 swap, interrupted retry, and offline v2 reads.");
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
