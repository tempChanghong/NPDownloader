#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using NPDownloader.Core;

internal static partial class Program
{
    private static async Task CheckBanjianSetup(string home, RSA key, RSA foreignKey)
    {
        var catalog = new Uri("https://banjian-fixture.example/releases/banjian-installer.json");
        var payload = Utf8.GetBytes("inert Banjian installer");
        string appHash = Hash(Utf8.GetBytes("Banjian executable"));
        string dllHash = Hash(Utf8.GetBytes("Banjian assembly"));
        var manifest = MakeManifest("1.0.0-rc.1", "1.0.0.1");
        var oldManifest = MakeManifest("1.0.0-rc.0", "1.0.0.0");
        var alternate = MakeManifest("1.0.0-rc.2", "1.0.0.2");
        string publisher = key.ToXmlString(false);
        var old = new BanjianMachineState("INSTALLED", "1.0.0-rc.0", new Version(1, 0, 0, 0), appHash, dllHash);
        var installed = new BanjianMachineState("INSTALLED", "1.0.0-rc.1", new Version(1, 0, 0, 1), appHash, dllHash);

        Check(BanjianSetupRelease.Verify(oldManifest, Sign(key, oldManifest), publisher).FileVersion == old.FileVersion,
            "Banjian rc.0 is a valid install version");
        var ap = MakeManifest("1.1.0-ap.2", "1.1.0.2");
        var preview = MakeManifest("1.1.0-p.1", "1.1.0.3");
        var previous = BanjianSetupRelease.Verify(ap, Sign(key, ap), publisher);
        var next = BanjianSetupRelease.Verify(preview, Sign(key, preview), publisher);
        Check(next.FileVersion > previous.FileVersion && next.FileName == "Banjian-1.1.0-p.1-win-x64-setup.exe",
            "Banjian 27H1P signed installer advances from 27H1APv2");
        var previewV2 = MakeManifest("1.1.0-p.2", "1.1.0.4");
        var latest = BanjianSetupRelease.Verify(previewV2, Sign(key, previewV2), publisher);
        Check(latest.FileVersion > next.FileVersion && latest.FileName == "Banjian-1.1.0-p.2-win-x64-setup.exe",
            "Banjian 27H1Pv2 signed installer advances from 27H1P");
        Reject(() => BanjianSetupRelease.Verify(manifest, Sign(foreignKey, manifest), publisher), "foreign Banjian signing key was accepted");
        var otherProduct = MakeManifest("1.0.0-rc.1", "1.0.0.1", "NPEduConsole");
        Reject(() => BanjianSetupRelease.Verify(otherProduct, Sign(key, otherProduct), publisher), "other product accepted on Banjian channel");
        var wrongVersion = MakeManifest("1.0.0-rc.1", "1.0.1.1");
        Reject(() => BanjianSetupRelease.Verify(wrongVersion, Sign(key, wrongVersion), publisher), "inconsistent Banjian file version was accepted");
        var wrongFile = MakeManifest("1.0.0-rc.1", "1.0.0.1", fileName: "anything.exe");
        Reject(() => BanjianSetupRelease.Verify(wrongFile, Sign(key, wrongFile), publisher), "unexpected Banjian installer filename was accepted");

        var good = NewCase("first");
        good.Platform.Launch = (_, _) =>
        {
            Check(good.Service.ReadLocal().Pending, "original Banjian attempt was not durable before native start");
            good.Platform.Machine = installed;
            return 0;
        };
        var ready = await Read(good.Service);
        var result = await Install(good.Service, ready);
        Check(result.Succeeded && good.Service.ReadLocal() is { Pending: false, Version: "1.0.0-rc.1" } &&
            good.Platform.Launches == 1, "Banjian first install success was not reconciled");
        Check(!(await Install(good.Service, ready)).Succeeded && good.Platform.Launches == 1,
            "duplicate Banjian install was launched after success");
        Check(good.Service.OpenInstalled().Succeeded && good.Platform.Opens == 1, "verified Banjian installation could not be opened");
        Check(Directory.GetDirectories(good.Path).Length == 0, "terminal Banjian install retained its staged package");

        var changed = NewCase("catalog-rotation");
        changed.Feed.AfterPayload = () => changed.Feed.Manifest = alternate;
        Check(!(await Install(changed.Service, await Read(changed.Service))).Succeeded &&
            changed.Platform.Launches == 0 && !changed.Service.ReadLocal().Pending, "rotated catalog launched stale Banjian setup");

        var wrongBits = NewCase("wrong-download");
        wrongBits.Feed.Payload = (byte[])payload.Clone();
        wrongBits.Feed.Payload[0] ^= 1;
        Check(!(await Install(wrongBits.Service, await Read(wrongBits.Service))).Succeeded && wrongBits.Platform.Launches == 0,
            "incorrect Banjian setup bytes were launched");

        var busy = NewCase("busy-baseline");
        busy.Platform.Machine = new("INSTALLED", old.Version, old.FileVersion, appHash, dllHash, "busy fixture");
        Check(!(await Install(busy.Service, await Read(busy.Service))).Succeeded &&
            busy.Platform.Launches == 0 && !busy.Service.ReadLocal().Pending, "busy Banjian board handed off to an installer");

        var canceled = NewCase("canceled-uac");
        canceled.Platform.Machine = old;
        canceled.Platform.Launch = (_, _) => throw new Win32Exception(1223);
        Check(!(await Install(canceled.Service, await Read(canceled.Service))).Succeeded &&
            canceled.Service.ReadLocal() is { Pending: false, Version: "1.0.0-rc.0" } &&
            canceled.Platform.Launches == 1, "UAC cancellation left a pending Banjian upgrade or reported success");

        var paused = NewCase("canceled-before-launch");
        using (var cancellation = new CancellationTokenSource())
        {
            try
            {
                await paused.Service.InstallAsync(await Read(paused.Service), new BanjianProgress(stage =>
                {
                    if (stage.Stage == "INSTALL") cancellation.Cancel();
                }), cancellation.Token);
                throw new Exception("Banjian cancellation before native handoff was ignored");
            }
            catch (OperationCanceledException) { }
        }
        Check(paused.Platform.Launches == 0 && !paused.Service.ReadLocal().Pending,
            "canceled Banjian preparation launched an installer or wrote a journal");

        var lost = NewCase("lost-native-response");
        lost.Platform.Machine = old;
        string? originalLog = null;
        lost.Platform.Launch = (_, log) => { originalLog = log; return null; };
        var release = await Read(lost.Service);
        Check(!(await Install(lost.Service, release)).Succeeded && lost.Service.ReadLocal().Pending,
            "an interrupted Banjian installer was not recorded");
        var reopened = new BanjianInstallService(catalog, publisher, () => new BanjianTransport(lost.Feed, key), lost.Path, lost.Platform);
        Check(!reopened.InspectPending().Succeeded && reopened.ReadLocal().Pending &&
            !(await Install(reopened, release)).Succeeded && lost.Platform.Launches == 1,
            "ambiguous exit permitted a duplicate Banjian install");
        lost.Platform.Active = true;
        lost.Platform.Machine = installed;
        Check(!reopened.InspectPending().Succeeded && reopened.ReadLocal().Pending,
            "recovery reported success before the original Banjian installer exited");
        lost.Platform.Active = false;
        lost.Platform.Machine = new("INSTALLED", installed.Version, installed.FileVersion, appHash, Hash(Utf8.GetBytes("wrong DLL")));
        Check(!reopened.InspectPending().Succeeded && reopened.ReadLocal().Pending, "wrong installed Banjian DLL settled a journal");
        lost.Platform.Machine = installed;
        Check(reopened.InspectPending().Succeeded && !reopened.ReadLocal().Pending && lost.Platform.Launches == 1,
            "Banjian recovery did not settle the already installed package through read-only evidence");

        var refused = NewCase("unverified-exited-log");
        refused.Platform.Machine = old;
        refused.Platform.Launch = (_, log) => { originalLog = log; return null; };
        Check(!(await Install(refused.Service, await Read(refused.Service))).Succeeded && refused.Service.ReadLocal().Pending,
            "an unknown Banjian failure was prematurely cleared");
        File.WriteAllText(originalLog!, "2026-12-05 21:42:54.276   Log closed.\r\n", Utf8);
        var refusedPending = refused.Service.InspectPending();
        Check(!refusedPending.Succeeded && refusedPending.Pending && refusedPending.Unverified &&
            refusedPending.Message.Contains("未核实") &&
            refused.Service.ReadLocal() is { Pending: true, Unverified: true } &&
            File.Exists(Path.Combine(refused.Path, "attempt.json")) && refused.Platform.Launches == 1,
            "closed original Inno log and unchanged files did not expose an unverified exited attempt");
        var refusedClose = refused.Service.CloseUnverifiedPending();
        Check(!refusedClose.Succeeded && !refusedClose.Pending && !refusedClose.Unverified &&
            refusedClose.Message.Contains("已结束未核实记录") && !string.IsNullOrEmpty(refusedClose.SetupLogPath) &&
            File.Exists(refusedClose.SetupLogPath!) && File.ReadAllText(refusedClose.SetupLogPath!).Contains("Log closed") &&
            !File.Exists(originalLog!) && !refused.Service.ReadLocal().Pending && refused.Platform.Launches == 1,
            "closing an unverified attempt did not preserve setup.log and unlock the card");

        var rebooted = NewCase("new-windows-boot");
        rebooted.Platform.BootIdentity = "original-boot";
        rebooted.Platform.Launch = (_, _) => null;
        Check(!(await Install(rebooted.Service, await Read(rebooted.Service))).Succeeded, "interrupted boot fixture reported success");
        Check(!rebooted.Service.InspectPending().Succeeded && rebooted.Service.ReadLocal().Pending &&
            !rebooted.Service.ReadLocal().Unverified,
            "same-boot unknown UAC operation was cleared without evidence");
        rebooted.Platform.BootIdentity = "next-boot";
        var rebootPending = rebooted.Service.InspectPending();
        Check(!rebootPending.Succeeded && rebootPending.Pending && rebootPending.Unverified &&
            rebooted.Service.ReadLocal() is { Pending: true, Unverified: true } && rebooted.Platform.Launches == 1,
            "new Windows boot and unchanged machine did not expose an unverified exited attempt");
        var rebootClose = rebooted.Service.CloseUnverifiedPending();
        Check(!rebootClose.Succeeded && !rebootClose.Pending && rebootClose.SetupLogPath is null &&
            !rebooted.Service.ReadLocal().Pending && rebooted.Platform.Launches == 1,
            "closing a rebooted unverified attempt without a log did not unlock the card");

        var declined = NewCase("native-refusal");
        declined.Platform.Machine = old;
        declined.Platform.Launch = (_, _) => 7;
        var declinedResult = await Install(declined.Service, await Read(declined.Service));
        Check(!declinedResult.Succeeded && declinedResult.Pending && declinedResult.Unverified &&
            declined.Service.ReadLocal() is { Pending: true, Unverified: true, Version: "1.0.0-rc.0" } &&
            declined.Platform.Launches == 1, "native refusal was not exposed as an unverified attempt");
        var declinedClose = declined.Service.CloseUnverifiedPending();
        Check(!declinedClose.Succeeded && !declinedClose.Pending && !declined.Service.ReadLocal().Pending &&
            declined.Platform.Launches == 1, "a closed refused attempt stayed pending or allowed a new installer");

        var zero = NewCase("zero-without-landing");
        zero.Platform.Machine = old;
        zero.Platform.Launch = (_, log) =>
        {
            File.WriteAllText(log, "2026-12-06 10:00:00.000   Log closed.\r\n", Utf8);
            return 0;
        };
        var zeroResult = await Install(zero.Service, await Read(zero.Service));
        Check(!zeroResult.Succeeded && zeroResult.Pending && zeroResult.Unverified &&
            zeroResult.Message.StartsWith("未核实：", StringComparison.Ordinal) &&
            zero.Service.ReadLocal() is { Pending: true, Unverified: true } &&
            File.Exists(Path.Combine(zero.Path, "attempt.json")) && zero.Platform.Launches == 1,
            "installer exiting zero without landing files was reported as success or silently deleted");
        var zeroAgain = zero.Service.InspectPending();
        Check(!zeroAgain.Succeeded && zeroAgain.Pending && zeroAgain.Unverified &&
            File.Exists(Path.Combine(zero.Path, "attempt.json")) && zero.Platform.Launches == 1,
            "re-verify did not keep an unverified attempt while the target was absent");
        zero.Platform.Machine = installed;
        var zeroSettled = zero.Service.InspectPending();
        Check(zeroSettled.Succeeded && zeroSettled.Message.Contains("已核实安装") &&
            !zero.Service.ReadLocal().Pending && !File.Exists(Path.Combine(zero.Path, "attempt.json")) &&
            zero.Platform.Launches == 1,
            "re-verify did not settle the attempt once the target files appeared");

        var blocked = NewCase("unverified-closure");
        blocked.Platform.Machine = old;
        blocked.Platform.Launch = (_, log) => { File.WriteAllText(log, "blocked closure log\r\n", Utf8); return 0; };
        var blockedResult = await Install(blocked.Service, await Read(blocked.Service));
        Check(blockedResult.Pending && blockedResult.Unverified, "closure fixture was not unverified");
        blocked.Platform.Active = true;
        var activeClose = blocked.Service.CloseUnverifiedPending();
        Check(!activeClose.Succeeded && activeClose.Pending && !activeClose.Unverified &&
            File.Exists(Path.Combine(blocked.Path, "attempt.json")),
            "closure while the setup was active removed the pending record");
        blocked.Platform.Active = false;
        blocked.Platform.Machine = new("UNKNOWN");
        var unknownClose = blocked.Service.CloseUnverifiedPending();
        Check(!unknownClose.Succeeded && unknownClose.Pending && !unknownClose.Unverified &&
            File.Exists(Path.Combine(blocked.Path, "attempt.json")),
            "closure with an unknown installation state removed the pending record");
        blocked.Platform.Machine = old;
        var blockedClose = blocked.Service.CloseUnverifiedPending();
        Check(!blockedClose.Succeeded && !blockedClose.Pending && !blockedClose.Unverified &&
            blockedClose.Message.Contains("已结束未核实记录") && !string.IsNullOrEmpty(blockedClose.SetupLogPath) &&
            File.Exists(blockedClose.SetupLogPath!) && File.ReadAllText(blockedClose.SetupLogPath!).Contains("blocked closure log") &&
            !blocked.Service.ReadLocal().Pending && blocked.Platform.Launches == 1,
            "closing with a readable exited attempt did not preserve setup.log and restore the card");

        var appeared = NewCase("closure-target-appeared");
        appeared.Platform.Machine = old;
        appeared.Platform.Launch = (_, log) => { File.WriteAllText(log, "appeared log\r\n", Utf8); return 0; };
        Check((await Install(appeared.Service, await Read(appeared.Service))).Unverified,
            "target-appeared fixture was not unverified");
        appeared.Platform.Machine = installed;
        var appearedClose = appeared.Service.CloseUnverifiedPending();
        Check(appearedClose.Succeeded && appearedClose.Message.Contains("已核实安装") &&
            !appeared.Service.ReadLocal().Pending && appeared.Platform.Launches == 1,
            "closing an unverified attempt did not settle when the target files appeared");

        var blank = new BanjianInstallService(null, publisher, () => throw new Exception("blank channel fetched a catalog"),
            Path.Combine(home, "banjian-blank"), new BanjianFixturePlatform());
        var absent = await blank.ReadCloudAsync(CancellationToken.None);
        Check(absent.Release is null && absent.Problem is null && blank.ReadLocal().State == "NOT_INSTALLED",
            "unset Banjian channel did not remain dormant");

        byte[] MakeManifest(string version, string fileVersion, string product = "Banjian", string? fileName = null) =>
            Utf8.GetBytes(new JavaScriptSerializer().Serialize(new
            {
                schemaVersion = 1, product, kind = "inno-setup", platform = "win-x64", version, fileVersion,
                fileName = fileName ?? BanjianSetupRelease.SetupFileName(version), sizeBytes = payload.Length,
                sha256 = Hash(payload), appSha256 = appHash, appDllSha256 = dllHash
            }));

        (BanjianInstallService Service, BanjianFixturePlatform Platform, BanjianFeed Feed, string Path) NewCase(string scenario)
        {
            string path = Path.Combine(home, "banjian-" + scenario);
            var platform = new BanjianFixturePlatform();
            var feed = new BanjianFeed(manifest, payload);
            return (new(catalog, publisher, () => new BanjianTransport(feed, key), path, platform), platform, feed, path);
        }

        static async Task<BanjianSetupRelease> Read(BanjianInstallService service) =>
            (await service.ReadCloudAsync(CancellationToken.None)).Release ?? throw new Exception("Banjian fixture feed unavailable");
        static Task<BanjianInstallResult> Install(BanjianInstallService service, BanjianSetupRelease release) =>
            service.InstallAsync(release, new BanjianProgress(_ => { }), CancellationToken.None);
        static byte[] Sign(RSA signer, byte[] body) => signer.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private sealed class BanjianProgress(Action<BanjianInstallProgress> report) : IProgress<BanjianInstallProgress>
    {
        public void Report(BanjianInstallProgress value) => report(value);
    }

    private sealed class BanjianFeed(byte[] manifest, byte[] payload)
    {
        internal byte[] Manifest = manifest;
        internal byte[] Payload = payload;
        internal Action? AfterPayload;
    }

    private sealed class BanjianTransport(BanjianFeed feed, RSA key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] body;
            string name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            if (name == BanjianInstallService.ManifestName) body = feed.Manifest;
            else if (name == BanjianInstallService.SignatureName)
                body = key.SignData(feed.Manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            else if (name == BanjianSetupRelease.SetupFileName("1.0.0-rc.1"))
            {
                body = feed.Payload;
                feed.AfterPayload?.Invoke();
            }
            else return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { RequestMessage = request, Content = new ByteArrayContent(body) });
        }
    }

    private sealed class BanjianFixturePlatform : IBanjianInstallPlatform
    {
        internal BanjianMachineState Machine = new("NOT_INSTALLED");
        internal Func<string, string, int?> Launch = (_, _) => 0;
        internal int Launches;
        internal int Opens;
        internal bool Active;
        internal string? BootIdentity;
        public BanjianMachineState Inspect() => Machine;
        public bool IsSetupActive(string fileName) => Active;
        public string? ReadBootIdentity() => BootIdentity;
        public Task PrepareDownload(string path, Uri source) => Task.CompletedTask;
        public void VerifyInstaller(string path, BanjianSetupRelease release) { }
        public int? Install(string path, BanjianMachineState before, string logPath)
        {
            Check(Machine.SameInstallation(before), "Banjian did not preserve the preflight state on handoff");
            Launches++;
            return Launch(path, logPath);
        }
        public void Open(BanjianMachineState installed) => Opens++;
    }
}
