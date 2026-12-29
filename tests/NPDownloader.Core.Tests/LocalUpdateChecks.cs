using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NPDownloader.Core;

internal static partial class Program
{
    private static async Task VerifyLocalUpdateAsync(string home, RSA key, Release old, Release next, Release foreign)
    {
        string media = Path.Combine(home, "local-update-removable-media");
        string install = Path.Combine(home, "school custom Tools location");
        string cache = Path.Combine(home, "local-update-cache");
        Directory.CreateDirectory(media);
        var platform = new LocalPlatform(install, old, next);
        int networkCalls = 0;
        HttpMessageHandler Offline()
        {
            ++networkCalls;
            throw new InvalidOperationException("unexpected network transport");
        }
        var service = new LocalSoftwareService(null, key.ToXmlString(false), cache, platform, Offline);
        string path = Path.Combine(media, "maintenance.npupdate.zip");
        var token = CancellationToken.None;
        var progress = new CaptureProgress<int>();

        File.WriteAllBytes(path, Bundle(next));
        Check(service.SupportsLocalUpdate && (await service.PreviewLocalUpdateAsync(path, Old, progress, token)).Preview == null &&
            platform.InstallRequests == 0, "local upgrade accepted without a registered install");
        platform.SeedRegisteredInstallation();
        string binding = Path.Combine(install, "school-binding-fixture.json");
        const string originalBinding = "{\"schoolId\":\"school-A\",\"bindingId\":\"screen-B\"}";
        File.WriteAllText(binding, originalBinding);
        Check((await service.ReadLocalAsync(token)).InstalledVersion == Old, "fixture legacy install must be recognized");

        foreach (byte[] rejected in new[] { Bundle(old), Bundle(foreign), new byte[] { 1, 2, 3 } })
        {
            File.WriteAllBytes(path, rejected);
            var result = await service.PreviewLocalUpdateAsync(path, Old, progress, token);
            Check(result.Preview == null && platform.InstallRequests == 0 &&
                Directory.GetDirectories(cache, "import-*").Length == 0, "invalid or same-version local ZIP left a stage or was offered");
        }

        File.WriteAllBytes(path, Bundle(next));
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            archive.GetEntry("setup.exe").Delete();
            using var writer = new StreamWriter(archive.CreateEntry("setup.exe").Open());
            writer.Write("tampered Setup content");
        }
        Check((await service.PreviewLocalUpdateAsync(path, Old, progress, token)).Preview == null &&
            platform.InstallRequests == 0, "tampered setup reached a preview");

        File.WriteAllBytes(path, Bundle(next));
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            Check((await service.PreviewLocalUpdateAsync(path, Old, progress, canceled.Token)).Preview == null,
                "canceled import provided a preview");
        }
        var preview = (await service.PreviewLocalUpdateAsync(path, Old, progress, token)).Preview;
        Check(preview?.InstalledVersion == Old && preview.TargetVersion == New && preview.FileName == Path.GetFileName(path) &&
            platform.InstallRequests == 0, "preview changed the machine or exposed the wrong versions");
        preview.Dispose();
        Check(!(await service.InstallLocalUpdateAsync(preview, token)).Succeeded &&
            Directory.GetDirectories(cache, "import-*").Length == 0 && platform.InstallRequests == 0,
            "discarded staging could be confirmed");

        preview = (await service.PreviewLocalUpdateAsync(path, Old, progress, token)).Preview;
        string staging = Directory.GetDirectories(cache, "import-*")[0];
        var alternate = new Release(Path.Combine(home, "local-update-other-signed-release"), New, key, extra: false);
        foreach (string member in new[] { "release.manifest", "release.sig", "setup.exe" })
            File.Copy(Path.Combine(alternate.Folder, member), Path.Combine(staging, member), overwrite: true);
        Check(!(await service.InstallLocalUpdateAsync(preview, token)).Succeeded && platform.InstallRequests == 0,
            "another signed release with the same version replaced the one confirmed");

        preview = (await service.PreviewLocalUpdateAsync(path, Old, progress, token)).Preview;
        platform.Blocked = true;
        Check(!(await service.InstallLocalUpdateAsync(preview, token)).Succeeded && platform.InstallRequests == 0,
            "local upgrade bypassed the busy check at confirmation");
        platform.Blocked = false;
        preview = (await service.PreviewLocalUpdateAsync(path, Old, progress, token)).Preview;
        File.Delete(path);
        Directory.Delete(media);
        var upgraded = await service.InstallLocalUpdateAsync(preview, token);
        Check(upgraded.Succeeded && platform.InstallRequests == 1 && platform.LocksVerified &&
            (await service.ReadLocalAsync(token)).InstalledVersion == New && File.ReadAllText(binding) == originalBinding,
            "offline completion lost the custom install, binding fixture, Windows marker or target verification: " + upgraded.Message);
        Check(!(await service.InstallLocalUpdateAsync(preview, token)).Succeeded && platform.InstallRequests == 1 &&
            Directory.GetDirectories(cache, "import-*").Length == 0 && networkCalls == 0,
            "local update retried or used the network");
        Directory.CreateDirectory(media);
        File.WriteAllBytes(path, Bundle(old));
        Check((await service.PreviewLocalUpdateAsync(path, New, progress, token)).Preview == null &&
            platform.InstallRequests == 1 && File.ReadAllText(binding) == originalBinding,
            "a signed downgrade reappeared as an installable update");
        Console.WriteLine("PASS removable-media update: pinned signature, staged consent, same install, one native handoff and zero HTTP.");

        var snapshot = await service.ReadLocalAsync(token);
        foreach (var invalid in new[] { Bundle(old), Bundle(foreign), new byte[] { 1, 2 } })
        {
            File.WriteAllBytes(path, invalid);
            Check((await service.PreviewRepairAsync(snapshot, path, progress, token)).Preview == null,
                "repair accepted wrong version, foreign signature or malformed archive");
        }
        File.WriteAllBytes(path, Bundle(next));
        Check((await service.PreviewRepairAsync(snapshot, path, progress, token)).FilesMatch &&
            Directory.GetDirectories(cache, "import-*").Length == 0, "healthy files were offered repair");
        string host = snapshot.Original.GetHostExecutablePath();
        File.Delete(host);
        Check(WindowsLocalSoftware.InspectComponents(snapshot.Original).Contains("NPEduTools.Host.exe"),
            "missing host was not identified");
        async Task<LocalUpdatePreview> Repair()
        {
            var check = await service.PreviewRepairAsync(snapshot, path, progress, token);
            Check(check.Preview is { IsRepair: true }, "missing repair consent: " + check.Message);
            return check.Preview;
        }
        (await Repair()).Dispose();
        Check(platform.InstallRequests == 1 && Directory.GetDirectories(cache, "import-*").Length == 0,
            "cancel did not discard the preview");
        var held = await Repair();
        platform.Blocked = true;
        Check(!(await service.InstallLocalUpdateAsync(held, token)).Succeeded && platform.InstallRequests == 1,
            "pending maintenance allowed a repair");
        platform.Blocked = false;
        held = await Repair();
        platform.ToolsRunning = platform.SupportsRunningUpgrade = true;
        Check(!(await service.InstallLocalUpdateAsync(held, token)).Succeeded && platform.InstallRequests == 1,
            "repair tried a running upgrade");
        platform.ToolsRunning = false;
        platform.DeclineWindows = true;
        Check((await service.InstallLocalUpdateAsync(await Repair(), token)).Outcome == LocalSoftwareOutcome.CanceledBeforeNative &&
            !File.Exists(host), "repair ignored Windows cancellation");
        platform.DeclineWindows = false;
        platform.SkipWrite = true;
        Check((await service.InstallLocalUpdateAsync(await Repair(), token)).Outcome == LocalSoftwareOutcome.NeedsInspection,
            "registration alone confirmed repair");
        platform.SkipWrite = false;
        held = await Repair();
        File.Delete(path);
        Check((await service.InstallLocalUpdateAsync(held, token)).Succeeded && File.Exists(host) &&
            !platform.LastLocalUpgrade && File.ReadAllText(binding) == originalBinding && networkCalls == 0 &&
            !(await service.InstallLocalUpdateAsync(held, token)).Succeeded &&
            Directory.GetDirectories(cache, "import-*").Length == 0, "offline repair lost data, consent or staging isolation");
        Console.WriteLine("PASS signed offline repair: exact version, healthy skip, blocked handoff, consent and readback.");

        const string publisher = "Novark Power";
        string removed = Path.Combine(home, "removed Tools");
        Check(WindowsLocalSoftware.ReadLocalInstallation(false, null, null, null, true, New, removed, true).ReinstallReason != null &&
            WindowsLocalSoftware.ReadLocalInstallation(true, publisher, removed, removed, false, null, null, false).ReinstallReason != null &&
            WindowsLocalSoftware.ReadLocalInstallation(true, publisher, install, install, true, New, install, true).ReinstallReason.Contains("svchost"),
            "partial registration, removed directory or missing guardian did not expose reinstall");
        Reject(() => WindowsLocalSoftware.ReadLocalInstallation(true, "foreign", install, install, false, null, null, false), "foreign publisher");
        Reject(() => WindowsLocalSoftware.ReadLocalInstallation(true, publisher, install, removed, true, New, install, true), "mixed roots");
        Reject(() => WindowsLocalSoftware.ReadLocalInstallation(false, null, null, null, true, "bad", removed, true), "invalid marker");
        platform.Partial = true;
        snapshot = await service.ReadLocalAsync(token);
        Check(snapshot.NeedsReinstall && !service.OpenInstalled(New).Succeeded &&
            !(await service.UninstallAsync(New, token)).Succeeded, "partial install permitted ordinary actions");
        File.WriteAllBytes(path, Bundle(old));
        Check((await service.PreviewRepairAsync(snapshot, path, progress, token)).Preview == null, "downgrade offered");
        File.WriteAllBytes(path, Bundle(next));
        held = (await service.PreviewRepairAsync(snapshot, path, progress, token)).Preview;
        Check(held is { IsReinstall: true }, "registration-only damage skipped");
        platform.Partial = false;
        Check(!(await service.InstallLocalUpdateAsync(held, token)).Succeeded, "stale reinstall after external repair");
        platform.Partial = true;
        platform.SkipWrite = true;
        held = (await service.PreviewRepairAsync(snapshot, path, progress, token)).Preview;
        Check(!(await service.InstallLocalUpdateAsync(held, token)).Succeeded, "incomplete registration confirmed");
        platform.SkipWrite = false;
        platform.SeedRegisteredInstallation();
        held = (await service.PreviewRepairAsync(await service.ReadLocalAsync(token), path, progress, token)).Preview;
        Check(held is { IsReinstall: true } && (await service.InstallLocalUpdateAsync(held, token)).Succeeded &&
            !platform.LastLocalUpgrade && File.ReadAllText(binding) == originalBinding && networkCalls == 0, "newer reinstall failed");
        Console.WriteLine("PASS incomplete Tools registration: signed reinstall, idle only, recheck and readback.");
    }
}
