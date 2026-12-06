using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NPDownloader.Core;
using NPDownloader.Worker;

namespace NPDownloader.Worker.Checks
{
    internal sealed class FixtureInterrupted : Exception { }

    // Real Inno Setup installs only synthetic files under the current user's private test directory.
    internal sealed class Classroom : IUpdatePlatform
    {
        private readonly string _path;
        internal bool BreakNextUpgrade;
        internal bool InterruptNextUpgrade;
        internal int Runs;
        internal Classroom(string path) { _path = path; }
        public bool IsInstallerActive() => false;
        public InnoInstallation Inspect() => new InnoInstallation(_path, File.ReadAllText(Path.Combine(_path, "version.txt")).Trim());
        internal int RunSetup(string file, bool refuse = false)
        {
            Runs++;
            var start = new ProcessStartInfo(file,
                "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"" + _path + "\"" + (refuse ? " /NPTESTDECLINE=1" : ""))
                { UseShellExecute = false, CreateNoWindow = true };
            using (var install = Process.Start(start))
            {
                if (!install.WaitForExit(60000)) throw new Exception("Fixture installation did not finish.");
                return install.ExitCode;
            }
        }
        public int RunInstaller(VerifiedRelease release, InnoInstallation baseline, bool rollback)
        {
            if (!string.Equals(_path, baseline.Root, StringComparison.OrdinalIgnoreCase)) throw new Exception("Unexpected destination");
            var code = RunSetup(release.InstallerPath);
            if (code != 0) return code;
            if (!rollback && InterruptNextUpgrade)
            {
                InterruptNextUpgrade = false;
                throw new FixtureInterrupted();
            }
            if (!rollback && BreakNextUpgrade)
            {
                BreakNextUpgrade = false;
                // Fault injection after the real installer returns: final file verification must catch this.
                File.WriteAllText(Path.Combine(_path, "app", "Host", "NPEduTools.Host.exe"), "unhealthy test payload");
            }
            return 0;
        }
    }

    internal static class Program
    {
        private const string Legacy = "1.1.10.0", Baseline = "1.1.10.1", Target = "1.1.10.2";
        private static void Check(bool test, string message) { if (!test) throw new Exception(message); }
        private static int Main(string[] args)
        {
            try
            {
                string root = Path.GetFullPath(args[0]);
                if (!new DirectoryInfo(root).Name.StartsWith("np-downloader-check-", StringComparison.Ordinal) ||
                    !File.Exists(Path.Combine(root, "fixture.marker"))) throw new Exception("Expected a dedicated fixture directory.");
                var verifier = new PackageVerifier(File.ReadAllText(Path.Combine(root, "publisher.xml")));
                string previous = Unpack(root, Baseline), target = Unpack(root, Target);
                using (var known = verifier.Verify(previous)) Check(known.Version == Baseline, "Baseline identity mismatch");
                using (var known = verifier.Verify(target)) Check(known.Version == Target, "Target identity mismatch");
                CheckUnsafeArchive(root);
                CheckWire();
                CheckSchoolAccessProvisioning(root);
                CheckDownload(root, verifier);
                var outside = new Classroom(Path.Combine(root, "disallowed-install"));
                Check(outside.RunSetup(Path.Combine(root, Legacy, "fixture.exe")) != 0 &&
                    !File.Exists(Path.Combine(root, "disallowed-install", "version.txt")), "Installer accepted a non-fixture destination");
                string marker = Path.Combine(root, "fixture.marker");
                File.Move(marker, marker + ".held");
                try
                {
                    var validDirectory = Path.Combine(root, "success-install");
                    Check(new Classroom(validDirectory).RunSetup(Path.Combine(root, Legacy, "fixture.exe")) == 7 &&
                        !File.Exists(Path.Combine(validDirectory, "version.txt")), "An exported installer accepted a missing fixture marker");
                }
                finally { File.Move(marker + ".held", marker); }
                var scenarios = new[] { "success", "rollback", "interrupted" }
                    .Select(mode => Rehearse(root, mode, verifier, previous, target)).ToArray();
                File.WriteAllText(Path.Combine(root, "check-results.json"), Wire.Json().Serialize(new {
                    fixtureOnly = true, productionAcceptance = false, realClassroomPayload = false, realInstaller = "Inno Setup",
                    registration = "disabled for fixture", connectedToSchool = false, legacy = Legacy,
                    baseline = Baseline, target = Target, refusedUnexpectedDestination = true, refusedMissingMarker = true, scenarios }));
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }

        private static object Rehearse(string root, string mode, PackageVerifier verifier, string previous, string target)
        {
            string installed = Directory.CreateDirectory(Path.Combine(root, mode + "-install")).FullName;
            string profile = Directory.CreateDirectory(Path.Combine(root, mode + "-profile")).FullName;
            var platform = new Classroom(installed);
            Check(platform.RunSetup(Path.Combine(root, Legacy, "fixture.exe")) == 0, "Legacy setup failed");
            File.WriteAllText(Path.Combine(profile, "school-pairing.json"),
                "{\"schoolId\":\"fixture-school\",\"deviceId\":\"fixture-display\",\"classId\":\"fixture-class-07\"}");
            File.WriteAllText(Path.Combine(profile, "classroom-settings.json"),
                "{\"classId\":\"fixture-class-07\",\"room\":\"207\",\"monitoringSource\":\"fixture-mic\",\"maintenanceConsent\":false}");
            File.WriteAllBytes(Path.Combine(profile, "previous-lesson.mp4"), new byte[] { 0, 1, 42, 9, 255, 4, 0, 127 });
            string userFile = Path.Combine(installed, "classroom-preference.txt");
            File.WriteAllText(userFile, "原课堂用户文件");
            Dictionary<string,string> Snapshot() => Directory.GetFiles(profile, "*", SearchOption.AllDirectories)
                .Concat(new[] { userFile }).ToDictionary(f => f, FileHash, StringComparer.OrdinalIgnoreCase);
            var originals = Snapshot();
            var checkpoints = new List<object>();
            void ClassroomAt(string phase, string version)
            {
                var current = Snapshot();
                Check(current.Count == originals.Count && originals.All(row => current.TryGetValue(row.Key, out var hash) && row.Value == hash),
                    "Pairing, classroom settings, recording or user files changed at " + phase);
                Check(!File.Exists(Path.Combine(installed, "maintenance-consent.json")) &&
                    !File.Exists(Path.Combine(profile, "maintenance-consent.json")), "Migration created maintenance consent");
                Check(platform.Inspect().Version == version &&
                    AssemblyName.GetAssemblyName(Path.Combine(installed,"app","Host","NPEduTools.Host.dll")).Version.ToString() == version,
                    "Installed fixture identity disagrees with version marker at " + phase);
                var expectedPayload = Path.Combine(root, version, "payload");
                foreach (var source in Directory.EnumerateFiles(expectedPayload, "*", SearchOption.AllDirectories))
                {
                    var file = Path.Combine(installed, source.Substring(expectedPayload.Length + 1));
                    Check(File.Exists(file) && FileHash(source) == FileHash(file), "Fixture program file differs at " + phase);
                }
                checkpoints.Add(new { phase, version, payloadVerified = true, dataVerified = true, maintenanceConsent = false });
            }
            ClassroomAt("legacy", Legacy);
            using (var baseline = verifier.Verify(previous))
            {
                if (mode == "success")
                {
                    Check(platform.RunSetup(baseline.InstallerPath, refuse: true) == 7, "Expected PrepareToInstall refusal");
                    ClassroomAt("baseline-installer-refused", Legacy);
                }
                Check(platform.RunInstaller(baseline, platform.Inspect(), false) == 0 &&
                    verifier.VerifyInstalled(platform.Inspect(), baseline), "Baseline bootstrap verification failed");
            }
            ClassroomAt("baseline-bootstrap", Baseline);
            string journal = Path.Combine(root, mode + "-journal");
            var engine = new UpdateEngine(journal, verifier, platform);
            Guid id = Guid.NewGuid();
            platform.BreakNextUpgrade = mode == "rollback";
            platform.InterruptNextUpgrade = mode == "interrupted";
            UpdateResult result;
            try
            {
                result = engine.Apply(id, target, previous);
                Check(mode != "interrupted", "Missing simulated lost completion");
            }
            catch (FixtureInterrupted) when (mode == "interrupted")
            {
                Check(engine.PendingOperationId() == id, "Missing durable operation after lost completion");
                ClassroomAt("target-copied-receipt-lost", Target);
                engine = new UpdateEngine(journal, verifier, platform);
                result = engine.Recover(id);
            }
            bool upgraded = mode == "success";
            string expected = upgraded ? "UPDATED" : "ROLLED_BACK";
            Check(result.Code == expected && result.OperationId == id, "Expected " + expected + ", got " + result.Code);
            using (var release = verifier.Verify(upgraded ? target : previous))
                Check(verifier.VerifyInstalled(platform.Inspect(), release), "Settled installation differs from signed file set");
            ClassroomAt(expected, upgraded ? Target : Baseline);
            int runs = platform.Runs;
            Check(engine.Apply(id, target, previous).Code == expected && engine.Recover(id).Code == expected &&
                platform.Runs == runs && engine.PendingOperationId() == null, "Duplicate apply/recovery ran Inno again");
            ClassroomAt("same-operation-replayed", upgraded ? Target : Baseline);
            Console.WriteLine("PASS " + mode + " " + expected + ", verified classroom data, unchanged consent, no duplicate installer.");
            return new { mode, result = expected, installerExecutions = runs, repeatedExecutions = platform.Runs - runs, checkpoints,
                originalFixtureFileHashes = originals.ToDictionary(pair => Path.GetFileName(pair.Key), pair => pair.Value) };
        }
        private static string FileHash(string path)
        {
            using (var sha = SHA256.Create())
            using (var file = File.OpenRead(path)) return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }
        private static string Unpack(string root, string version)
        {
            string zip = Path.Combine(root, "bundles", "NPEduTools-" + version + "-win-x64.npupdate.zip");
            string directory = Path.Combine(root, "unpacked-" + version);
            Directory.CreateDirectory(directory);
            ReleaseCache.Extract(zip, directory, new FileInfo(zip).Length);
            return directory;
        }

        private static void CheckWire()
        {
            foreach (string invalid in new[] {"1.0.0", "01.0.0.0", "1.0.0.65536"})
            {
                try { Wire.Version4(invalid); } catch (UpdateException) { continue; }
                throw new Exception("Invalid version accepted");
            }
            Check(!ReleaseSource.AllowedUrl(new Uri("http://localhost/pkg")) &&
                !ReleaseSource.AllowedUrl(new Uri("https://user:password@example.invalid/pkg")), "Invalid package source accepted");
            Console.WriteLine("PASS invalid version and source refused.");
        }

        private static void CheckSchoolAccessProvisioning(string root)
        {
            string targetRoot = Directory.CreateDirectory(Path.Combine(root, "school-provisioning")).FullName;
            var draft = SchoolAccessPreset.Create("https://provision.school.invalid:8443/", "预置学校", "PROV-1");
            string envelope = SchoolAccessPreset.Encode(draft);
            Check(SchoolAccessProvisioning.Run(new[] { "--provision-school-access", envelope }, targetRoot) == 2,
                "Missing --targets was accepted");
            Check(SchoolAccessProvisioning.Run(new[] { "--provision-school-access", envelope, "--targets", "" }, targetRoot) == 2,
                "Empty --targets was accepted");
            Check(SchoolAccessProvisioning.Run(new[] { "--provision-school-access", envelope, "--targets", "npedutools,other" },
                targetRoot) == 2, "Unknown target was accepted");
            Check(SchoolAccessProvisioning.Run(new[] { "--provision-school-access", "not base64!", "--targets", "npedutools" },
                targetRoot) == 1, "Invalid envelope was accepted");
            var http = SchoolAccessPreset.Create("http://provision.school.invalid/", "HTTP 预置学校", null);
            Check(SchoolAccessProvisioning.Run(new[] { "--provision-school-access", SchoolAccessPreset.Encode(http),
                "--targets", "banjian" }, targetRoot) == 4, "Banjian accepted an HTTP preset");
            Check(!Directory.Exists(Path.Combine(targetRoot, "Banjian")), "Rejected Banjian HTTP wrote a directory");
            Check(SchoolAccessProvisioning.Run(new[] { "--provision-school-access", envelope,
                "--targets", "npedutools,banjian" }, targetRoot) == 0, "Combined provisioning failed");
            string toolsPreset = Path.Combine(targetRoot, "NPEduTools", "Provisioning", "school-access-v1.json");
            string banjianPreset = Path.Combine(targetRoot, "Banjian", "Provisioning", "school-access-v1.json");
            Check(SchoolAccessPreset.Read(toolsPreset).SchoolCode == "PROV-1" &&
                SchoolAccessPreset.Read(banjianPreset).SchoolCode == "PROV-1",
                "Combined provisioning did not write canonical presets");
            Check(Directory.GetFiles(Path.GetDirectoryName(toolsPreset)!, "*.tmp", SearchOption.TopDirectoryOnly).Length == 0 &&
                Directory.GetFiles(Path.GetDirectoryName(banjianPreset)!, "*.tmp", SearchOption.TopDirectoryOnly).Length == 0,
                "Combined provisioning retained a temporary file");

            string toolsOnly = Directory.CreateDirectory(Path.Combine(root, "school-provisioning-tools")).FullName;
            Check(SchoolAccessProvisioning.Run(new[] { "--provision-school-access", envelope, "--targets", "npedutools" },
                toolsOnly) == 0 && !Directory.Exists(Path.Combine(toolsOnly, "Banjian")),
                "Single-target provisioning wrote an unrequested directory");
            Console.WriteLine("PASS worker device preset: strict targets, HTTPS-only Banjian, both products in one elevation.");
        }

        private sealed class Mirror : HttpMessageHandler
        {
            internal Func<HttpRequestMessage, HttpResponseMessage> Send;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token) =>
                Task.FromResult(Send(req));
        }

        private static void CheckDownload(string root, PackageVerifier verifier)
        {
            byte[] archive = File.ReadAllBytes(Path.Combine(root, "bundles", "NPEduTools-" + Target + "-win-x64.npupdate.zip"));
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(archive)).Replace("-", "").ToLowerInvariant();
            var fields = Wire.Json().Deserialize<System.Collections.Generic.Dictionary<string,object>>(Wire.Json().Serialize(
                new { release = new { version = Target, url = "https://school.example.test/update", sha256 = hash, sizeBytes = archive.Length } }));
            var source = WorkerReleaseSource.Read(fields, "release", Target);
            foreach (var mode in new[] { "ok", "tamper", "redirect", "truncated" })
            {
                string cache = Directory.CreateDirectory(Path.Combine(root, "download-" + mode)).FullName;
                int requests = 0;
                var download = new ReleaseCache(cache, verifier, () => new Mirror { Send = request => {
                    requests++;
                    if (mode == "redirect" || request.RequestUri.AbsolutePath == "/update" && mode == "ok")
                        return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = {
                            Location = new Uri(mode == "redirect" ? "https://other.example.test/bundle" : "https://school.example.test/bundle") } };
                    byte[] bytes = (byte[])archive.Clone();
                    if (mode == "tamper") bytes[0] ^= 1;
                    if (mode == "truncated")
                    {
                        var partial = new ByteArrayContent(bytes, 0, bytes.Length / 2);
                        partial.Headers.ContentLength = bytes.Length;
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = partial };
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                }});
                try
                {
                    string acquired = download.PrepareAsync(source, CancellationToken.None).GetAwaiter().GetResult();
                    using (var valid = verifier.Verify(acquired)) Check(mode == "ok" && valid.Version == source.Version, "Incorrect package");
                    Check(download.PrepareAsync(source, CancellationToken.None).GetAwaiter().GetResult() == acquired && requests == 2, "Cache miss");
                }
                catch (UpdateException e) when (mode != "ok")
                {
                    Check(e.Code == (mode == "tamper" ? "INVALID_PACKAGE" : "DOWNLOAD_FAILED") && requests == 1 &&
                        !Directory.EnumerateFileSystemEntries(cache).Any(), "Invalid distribution accepted");
                }
            }
            Console.WriteLine("PASS signed release download, same-origin redirect, cache reuse, checksum rejection, transient truncation, cross-origin rejection.");
        }

        private static void CheckUnsafeArchive(string root)
        {
            string bundle = Path.Combine(root, "bad.zip");
            using (var file = File.Create(bundle))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
                foreach (string name in new[] {"../outside", "release.manifest", "release.sig"})
                    using (var member = zip.CreateEntry(name).Open()) member.WriteByte(1);
            string directory = Directory.CreateDirectory(Path.Combine(root, "bad-content")).FullName;
            try { ReleaseCache.Extract(bundle, directory, new FileInfo(bundle).Length); }
            catch (UpdateException)
            {
                Check(!File.Exists(Path.Combine(root, "outside")), "Unexpected archive member extracted");
                Console.WriteLine("PASS unknown member rejected.");
                return;
            }
            throw new Exception("Unexpected archive member accepted");
        }
    }
}
