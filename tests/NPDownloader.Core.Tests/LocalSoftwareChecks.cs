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
        const string catalogUri = "https://pilot.example.invalid/software.json";
        const string bundleUri = "https://pilot.example.invalid/package.npupdate.zip";
        byte[] package = Bundle(old);
        string version = Old;
        bool offline = false, badCatalog = false, waitForCancellation = false;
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

        var installed = await service.InstallAsync(initial.Latest, null, progress, token);
        Check(installed.Succeeded && platform.Installs == 1, "explicit local first install was not verified: " + installed.Message);
        Check((await service.ReadAsync(token)).InstalledVersion == Old, "registration readback");
        offline = true;
        var notConnected = await service.ReadAsync(token);
        Check(notConnected.InstalledVersion == Old && notConnected.Latest == null && notConnected.CatalogProblem != null,
            "offline directory hid the actual installation");
        Check(service.OpenInstalled(Old).Succeeded && platform.Opens == 1, "open depends on catalog/network");
        platform.CancelUninstall = true;
        Check(!(await service.UninstallAsync(Old, token)).Succeeded && (await service.ReadAsync(token)).InstalledVersion == Old,
            "cancelled native uninstall cleared inventory");
        platform.CancelUninstall = false;
        offline = false;

        version = New; package = Bundle(next);
        var update = await service.ReadAsync(token);
        Check(update.HasUpdate && update.Latest.Version == New, "older installed version missing update");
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
        Check(!(await service.InstallAsync(update.Latest, Old, progress, token)).Succeeded && platform.Installs == 2,
            "exit zero without actual files declared success");
        platform.SkipWrite = false;
        Check((await service.InstallAsync(update.Latest, Old, progress, token)).Succeeded && platform.Installs == 3 &&
            (await service.ReadAsync(token)).InstalledVersion == New, "manual update did not verify installation");
        badCatalog = true;
        Check((await service.ReadAsync(token)).Latest == null && (await service.ReadAsync(token)).InstalledVersion == New,
            "malformed catalog disturbed local version");
        offline = true;
        Check((await service.UninstallAsync(New, token)).Succeeded && (await service.ReadAsync(token)).InstallationState == "NOT_INSTALLED",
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

    private sealed class LocalPlatform(string root, Release old, Release next) : ILocalSoftwarePlatform
    {
        private string _version;
        internal int Installs, Opens;
        internal bool Blocked, Unknown, CancelUninstall, SkipWrite, LocksVerified;
        public LocalInstallation Inspect() => Unknown ? new("UNKNOWN") :
            _version == null ? new("NOT_INSTALLED") : new("INSTALLED", new InnoInstallation(root, _version), Blocked ? "occupied" : null);

        public int Install(string installer, InnoInstallation original)
        {
            Check(original?.Version == _version, "wrong installation passed to the native handler");
            Installs++;
            Check(ReadZone(installer).Contains("ZoneId=3"), "launch lost Windows internet zone");
            Reject(() => File.OpenWrite(installer).Dispose(), "installer writable during handoff");
            string directory = Path.GetDirectoryName(installer);
            Reject(() => Directory.Move(directory, directory + "-renamed"), "installer directory movable during handoff");
            LocksVerified = true;
            if (SkipWrite) return 0;
            var release = File.ReadAllText(installer).EndsWith(Old, StringComparison.Ordinal) ? old : next;
            release.Install(root);
            _version = release.Version;
            return 0;
        }

        public int Uninstall(InnoInstallation installation)
        {
            Check(installation.Version == _version, "uninstall selected a different version");
            if (CancelUninstall) return 2;
            _version = null;
            return 0;
        }

        public void Open(InnoInstallation installation) => Opens++;
    }
}
