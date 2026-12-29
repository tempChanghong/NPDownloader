using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;
using NPDownloader.Core;

internal static partial class Program
{
    private static async Task VerifyLocalSoftwareAsync(string home, string key, Release old, Release next, Release foreign)
    {
        string setupPath = Path.Combine(home, "test setup.exe");
        string installedRoot = Path.Combine(home, "custom install");
        var firstLaunch = WindowsLocalSoftware.CreateInstallStartInfo(setupPath, null, "fixture-preset");
        var upgradeLaunch = WindowsLocalSoftware.CreateInstallStartInfo(setupPath, new InnoInstallation(installedRoot, Old), "fixture-preset");
        foreach (var launch in new[] { firstLaunch, upgradeLaunch })
        {
            var flags = launch.Arguments.Split(' ');
            Check(launch.FileName == setupPath && launch.UseShellExecute && launch.Verb == "runas" &&
                launch.WorkingDirectory == Environment.SystemDirectory,
                "one-click Setup changed its executable, Windows elevation, or working directory");
            Check(new[] { "/VERYSILENT", "/SP-", "/LANG=chinesesimplified", "/SUPPRESSMSGBOXES",
                "/NORESTART", "/NOCLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS" }.All(flags.Contains),
                "one-click Setup would show its wizard, prompt again, restart, or close a running application");
        }
        Check(firstLaunch.Arguments.EndsWith(" /NPSCHOOLACCESS=fixture-preset", StringComparison.Ordinal) &&
            !firstLaunch.Arguments.Contains(" /DIR=") &&
            upgradeLaunch.Arguments.EndsWith(" /DIR=\"" + installedRoot + "\"", StringComparison.Ordinal) &&
            !upgradeLaunch.Arguments.Contains(" /NPSCHOOLACCESS="), "one-click Setup changed the first-install or update scope");

        const string catalogUri = "https://pilot.example.invalid/software.json";
        const string bundleUri = "https://pilot.example.invalid/package.npupdate.zip";
        byte[] package = Bundle(old);
        string version = Old;
        bool offline = false, badCatalog = false, waitForCancellation = false, cutDownload = false;
        int bundleRequests = 0;
        var downloadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var platform = new LocalPlatform(Path.Combine(home, "local-product"), old, next);
        var service = new LocalSoftwareService(catalogUri, key, Path.Combine(home, "local-cache"), platform, () => new FixtureTransport(
            async (request, token) =>
            {
                if (offline) throw new HttpRequestException("simulated disconnected");
                if (request.RequestUri.AbsoluteUri == catalogUri)
                {
                    string json = new JavaScriptSerializer().Serialize(new
                    {
                        releases = new[] { new { version, url = bundleUri, sha256 = Hash(package), sizeBytes = package.Length } }
                    });
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(badCatalog ? "{\"releases\":[{}]}" : json) };
                }
                Check(request.RequestUri.AbsoluteUri == bundleUri, "download changed the fixture origin");
                bundleRequests++;
                if (waitForCancellation)
                {
                    downloadStarted.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, token);
                }
                if (cutDownload)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedDownload(package)) };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(package) };
            }));
        var token = CancellationToken.None;
        var progress = new Progress<int>();
        var initial = await service.ReadAsync(token);
        Check(initial.InstallationState == "NOT_INSTALLED" && initial.Latest.Version == Old && !initial.PackageReady, "first-time state");

        string saved = Path.Combine(home, "download-only.exe");
        var savedPackage = await service.DownloadAsync(initial.Latest, saved, progress, token);
        Check(savedPackage.Succeeded && savedPackage.SavedPath == saved && platform.Installs == 0 &&
            File.ReadAllBytes(saved).SequenceEqual(File.ReadAllBytes(Path.Combine(old.Folder, "setup.exe"))),
            "download-only did not save the exact package: " + savedPackage.Message);
        Check(ReadZone(saved).Contains("ZoneId=3"), "download-only lost Windows internet zone");
        var collision = await service.DownloadAsync(initial.Latest, saved, progress, token);
        Check(!collision.Succeeded && File.Exists(saved), "download-only overwrote a selected file");
        Check((await service.ReadAsync(token)).PackageReady && bundleRequests == 1, "verified package is reused");
        var cachedInstaller = Path.Combine(home, "local-cache", Hash(package), "setup.exe");
        File.AppendAllText(cachedInstaller, "corrupt local cached copy");
        Check(!(await service.ReadAsync(token)).PackageReady, "damaged cache looked ready");
        Check((await service.DownloadAsync(initial.Latest, null, progress, token)).Succeeded && bundleRequests == 2,
            "retry did not replace a damaged local cached package");

        var deniedStages = new CaptureProgress<LocalSoftwareStage>();
        platform.DeclineWindows = true;
        var denied = await service.InstallAsync(initial.Latest, null, progress, token, deniedStages);
        Check(denied.Outcome == LocalSoftwareOutcome.CanceledBeforeNative && platform.InstallRequests == 1 &&
            platform.Installs == 0 && deniedStages.Values.SequenceEqual(new[] { LocalSoftwareStage.VerifyingPackage, LocalSoftwareStage.WaitingForWindows }),
            "an elevation refusal executed Setup, retried, or reported an installation in progress");
        platform.DeclineWindows = false;

        var installed = await service.InstallAsync(initial.Latest, null, progress, token);
        Check(installed.Succeeded && platform.Installs == 1, "explicit local first install was not verified: " + installed.Message);
        Check((await service.ReadAsync(token)).InstalledVersion == Old, "registration readback");
        var current = await service.ReadAsync(token);
        var installedHost = current.Original.GetHostExecutablePath();
        File.AppendAllText(installedHost, "damage");
        using (var repair = (await service.PreviewRepairAsync(current, null, progress, token)).Preview)
        {
            Check(repair is { IsRepair: true } && platform.Installs == 1, "cloud repair did not wait for consent");
            old.Install(current.Original.Root);
            Check(!(await service.InstallLocalUpdateAsync(repair, token)).Succeeded && platform.Installs == 1,
                "stale repair confirmation launched after external fix");
        }
        Check((await service.ReadAsync(token)).PackageReady, "repair discarded shared cache");
        offline = true;
        var notConnected = await service.ReadAsync(token);
        Check(notConnected.InstalledVersion == Old && notConnected.Latest == null && notConnected.CatalogProblem != null,
            "offline directory hid the actual installation");
        Check(service.OpenInstalled(Old).Succeeded && platform.Opens == 1, "open depends on catalog/network");
        var stages = new CaptureProgress<LocalSoftwareStage>();
        platform.DeclineWindows = true;
        Check((await service.UninstallAsync(Old, token, stages)).Outcome == LocalSoftwareOutcome.CanceledBeforeNative &&
            stages.Values.SequenceEqual(new[] { LocalSoftwareStage.WaitingForWindows }) && platform.Uninstalls == 0,
            "Windows confirmation refusal reported a write or an uncertain outcome");
        platform.DeclineWindows = false;
        platform.CancelUninstall = true;
        var pendingUninstall = await service.UninstallAsync(Old, token);
        int offlineRequests = bundleRequests;
        var stillInstalled = await service.RecheckAsync(pendingUninstall, token);
        Check(stillInstalled.Outcome == LocalSoftwareOutcome.NeedsInspection && stillInstalled.ObservedVersion == Old &&
            platform.Uninstalls == 1 && offlineRequests == bundleRequests, "uninstall recheck hid the actual installation or replayed the write");
        platform.CancelUninstall = false;
        offline = false;

        byte[] listedUpdate = Bundle(next);
        version = New; package = listedUpdate;
        var update = await service.ReadAsync(token);
        Check(update.HasUpdate && update.Latest.Version == New, "older installed version missing update");
        cutDownload = true;
        var bytesRead = new CaptureProgress<int>();
        var disconnected = await service.DownloadAsync(update.Latest, null, bytesRead, token);
        Check(disconnected.Outcome == LocalSoftwareOutcome.DownloadInterrupted && platform.Installs == 1 &&
            bytesRead.Values.Any(value => value > 0 && value < 100) &&
            Directory.GetDirectories(Path.Combine(home, "local-cache"), "fetch-*").Length == 0,
            "mid-body disconnection did not report genuine partial progress and remove staging without a launch");
        cutDownload = false;
        platform.Blocked = true;
        Check(!(await service.InstallAsync(update.Latest, Old, progress, token)).Succeeded && platform.Installs == 1,
            "busy device launched installer");
        platform.Blocked = false;
        var cancelled = new CancellationTokenSource();
        waitForCancellation = true;
        var pending = service.InstallAsync(update.Latest, Old, progress, cancelled.Token);
        try
        {
            await Task.WhenAny(downloadStarted.Task, Task.Delay(5000));
            Check(downloadStarted.Task.IsCompleted, "cancel fixture did not enter download");
            cancelled.Cancel();
            Check(!(await pending).Succeeded && platform.Installs == 1, "cancelled download launched installer");
        }
        finally { cancelled.Cancel(); cancelled.Dispose(); waitForCancellation = false; }
        Check(!(await service.InstallAsync(update.Latest, New, progress, token)).Succeeded && platform.Installs == 1,
            "stale installed version launched installer");
        platform.SkipWrite = true;
        stages.Values.Clear();
        var pendingUpdate = await service.InstallAsync(update.Latest, Old, progress, token, stages);
        Check(pendingUpdate.Outcome == LocalSoftwareOutcome.NeedsInspection && pendingUpdate.ObservedVersion == Old &&
            stages.Values.SequenceEqual(new[] { LocalSoftwareStage.VerifyingPackage, LocalSoftwareStage.WaitingForWindows,
                LocalSoftwareStage.Running, LocalSoftwareStage.CheckingInstallation }) && platform.Installs == 2,
            "native stage order or evidence failed when the installer returned zero");
        int requestsBeforeRecheck = bundleRequests;
        var stillOld = await service.RecheckAsync(pendingUpdate, token);
        Check(stillOld.Outcome == LocalSoftwareOutcome.NeedsInspection && stillOld.ObservedVersion == Old &&
            bundleRequests == requestsBeforeRecheck && platform.Installs == 2,
            "install recheck redownloaded, relaunched, or misreported the original version");
        platform.SkipWrite = false;
        Check((await service.InstallAsync(update.Latest, Old, progress, token)).Succeeded && platform.Installs == 3 &&
            (await service.ReadAsync(token)).InstalledVersion == New, "manual update did not verify installation");
        badCatalog = true;
        Check((await service.ReadAsync(token)).Latest == null && (await service.ReadAsync(token)).InstalledVersion == New,
            "malformed catalog disturbed local version");
        offline = true;
        var removed = await service.UninstallAsync(New, token);
        Check(removed.Outcome == LocalSoftwareOutcome.Confirmed && removed.ObservedInstallationState == "NOT_INSTALLED" &&
            (await service.ReadAsync(token)).InstallationState == "NOT_INSTALLED",
            "explicit offline uninstall failed");
        platform.Unknown = true;
        Check(!(await service.InstallAsync(update.Latest, null, progress, token)).Succeeded && platform.Installs == 3,
            "ambiguous registration was treated as clean");
        platform.Unknown = false;
        offline = false; badCatalog = false;
        package = Bundle(foreign);
        var wrongSigner = await service.ReadAsync(token);
        Check(!(await service.InstallAsync(wrongSigner.Latest, null, progress, token)).Succeeded && platform.Installs == 3,
            "catalog digest bypassed the pinned test publisher");

        // Rebuilding the ZIP can change entry timestamps and invalidate update.Latest's digest.
        package = listedUpdate;
        int launchesBeforeFailure = platform.InstallRequests;
        platform.InstallExit = 2;
        var setupCanceled = await service.InstallAsync(update.Latest, null, progress, token);
        Check(setupCanceled.Outcome == LocalSoftwareOutcome.CanceledBeforeNative &&
            platform.InstallRequests == launchesBeforeFailure + 1 && platform.Inspect().State == "NOT_INSTALLED",
            "Setup cancel was treated as success or automatically retried");
        platform.InstallExit = 4;
        var setupFailed = await service.InstallAsync(update.Latest, null, progress, token);
        int requestsAfterFailure = bundleRequests;
        var failureRecheck = await service.RecheckAsync(setupFailed, token);
        Check(setupFailed.Outcome == LocalSoftwareOutcome.NeedsInspection &&
            failureRecheck.ObservedInstallationState == "NOT_INSTALLED" &&
            platform.InstallRequests == launchesBeforeFailure + 2 && bundleRequests == requestsAfterFailure,
            "Setup failure or recheck restarted Windows Setup or fetched another package");
        Check(platform.LocksVerified, "installer could be replaced while awaiting native action");
        Console.WriteLine("PASS local catalog, signed download, cancellation, install/upgrade verification and offline uninstall with an inert Windows execution substitute.");
    }

    private static byte[] Bundle(Release release)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
        foreach (string name in new[] { "release.manifest", "release.sig", "setup.exe" })
        {
            using var output = archive.CreateEntry(name).Open();
            using var source = File.OpenRead(Path.Combine(release.Folder, name));
            source.CopyTo(output);
        }
        return memory.ToArray();
    }

    private static string ReadZone(string path)
    {
        using var handle = CreateFile(path + ":Zone.Identifier", 0x80000000, (uint)FileShare.Read,
            IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("Unable to read zone stream: " + Marshal.GetLastWin32Error());
        using var access = new FileStream(handle, FileAccess.Read);
        using var reader = new StreamReader(access);
        return reader.ReadToEnd();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    private sealed class FixtureTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class CaptureProgress<T> : IProgress<T>
    {
        internal readonly System.Collections.Generic.List<T> Values = new();
        public void Report(T value) => Values.Add(value);
    }

    private sealed class InterruptedDownload(byte[] bytes) : Stream
    {
        private bool _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read) throw new IOException("fixture network disconnect");
            _read = true;
            int length = Math.Min(count, bytes.Length / 2);
            Array.Copy(bytes, 0, buffer, offset, length);
            return length;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class LocalPlatform(string root, Release old, Release next) : ILocalSoftwarePlatform
    {
        private string _version;
        internal void SeedRegisteredInstallation()
        {
            old.Install(root);
            _version = old.Version;
        }
        internal int Installs, Opens, Uninstalls, InstallRequests, InstallExit;
        internal string HandoffFailure;
        internal bool Blocked, Unknown, CancelUninstall, SkipWrite, LocksVerified, DeclineWindows;
        internal bool ToolsRunning, SupportsRunningUpgrade, LastLocalUpgrade, HideRegistrationAfterInstall;
        internal bool Partial;
        public LocalInstallation Inspect() => Unknown ? new("UNKNOWN") :
            Partial ? new("REINSTALL", new InnoInstallation(root, _version, "missing registration"), Blocked ? "busy" : null) :
            _version == null ? new("NOT_INSTALLED") : new("INSTALLED", new InnoInstallation(root, _version),
                Blocked ? "occupied" : ToolsRunning ? WindowsLocalSoftware.RunningHint : null, "UNMANAGED", SupportsRunningUpgrade);

        public int Install(VerifiedRelease verified, InnoInstallation original, Action starting, Action started)
        {
            string installer = verified.InstallerPath;
            LastLocalUpgrade = WindowsLocalSoftware.CheckInstallHandoff(Inspect(), original, verified);
            InstallRequests++;
            starting();
            if (DeclineWindows) throw new System.ComponentModel.Win32Exception(1223);
            started();
            if (HandoffFailure != null) throw new UpdateException(HandoffFailure);
            Check(original?.Version == _version, "wrong installation passed to the native handler");
            Installs++;
            Check(ReadZone(installer).Contains("ZoneId=3"), "launch lost Windows internet zone");
            Reject(() => File.OpenWrite(installer).Dispose(), "installer writable during handoff");
            string directory = Path.GetDirectoryName(installer);
            Reject(() => Directory.Move(directory, directory + "-renamed"), "installer directory movable during handoff");
            LocksVerified = true;
            if (SkipWrite || InstallExit != 0 && InstallExit != WindowsLocalSoftware.RestartUnconfirmedExitCode)
                return InstallExit;
            var release = verified.Version == Old ? old : next;
            release.Install(root);
            Partial = false;
            _version = release.Version;
            if (HideRegistrationAfterInstall) Unknown = true;
            return InstallExit;
        }

        public int Uninstall(InnoInstallation installation, Action starting, Action started, Guid? uninstallAttempt = null)
        {
            starting();
            if (DeclineWindows) throw new System.ComponentModel.Win32Exception(1223);
            started();
            Uninstalls++;
            Check(installation.Version == _version, "uninstall selected a different version");
            if (CancelUninstall) return 2;
            _version = null;
            return 0;
        }

        public void Open(InnoInstallation installation) => Opens++;
    }
}
