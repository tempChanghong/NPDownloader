using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NPDownloader.Core;
using NPDownloader.Worker;

namespace NPDownloader.Worker.Checks
{
    // Only runs the two purpose-built, per-user Inno fixtures under the caller's test root.
    // Production registry, Desktop, Start menu, Host, recorder and guardian are never used.
    internal sealed class Classroom : IUpdatePlatform
    {
        private readonly string _path;
        internal bool BreakNextUpgrade;
        internal int Runs;
        internal Classroom(string path) { _path = path; }
        public bool IsInstallerActive() => false;
        public InnoInstallation Inspect() => new InnoInstallation(_path, File.ReadAllText(Path.Combine(_path, "version.txt")).Trim());
        public int RunInstaller(VerifiedRelease release, InnoInstallation baseline, bool rollback)
        {
            if (!string.Equals(_path, baseline.Root, StringComparison.OrdinalIgnoreCase)) throw new Exception("Unexpected destination");
            Runs++;
            var start = new ProcessStartInfo(release.InstallerPath,
                "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"" + _path + "\"") { UseShellExecute = false };
            using (var install = Process.Start(start))
            {
                if (!install.WaitForExit(60000) || install.ExitCode != 0) throw new Exception("Fixture installation failed.");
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
        private static void Check(bool test, string message) { if (!test) throw new Exception(message); }
        private static int Main(string[] args)
        {
            try
            {
                string root = Path.GetFullPath(args[0]);
                if (!new DirectoryInfo(root).Name.StartsWith("np-downloader-check-", StringComparison.Ordinal) ||
                    !File.Exists(Path.Combine(root, "fixture.marker"))) throw new Exception("Expected a dedicated fixture directory.");
                var verifier = new PackageVerifier(File.ReadAllText(Path.Combine(root, "publisher.xml")));
                string previous = Unpack(root, "1.0.0.0"), target = Unpack(root, "1.0.1.0");
                using (var known = verifier.Verify(previous)) Check(known.Version == "1.0.0.0", "Baseline identity mismatch");
                using (var known = verifier.Verify(target)) Check(known.Version == "1.0.1.0", "Target identity mismatch");
                CheckUnsafeArchive(root);
                CheckWire();
                CheckDownload(root, verifier);
                foreach (bool injectFault in new[] { false, true })
                {
                    string installed = Path.Combine(root, injectFault ? "rollback-install" : "success-install");
                    Directory.CreateDirectory(installed);
                    var platform = new Classroom(installed);
                    using (var baseline = verifier.Verify(previous))
                        platform.RunInstaller(baseline, new InnoInstallation(installed, "1.0.0.0"), false);
                    File.WriteAllText(Path.Combine(installed, "classroom-preference.txt"), "keep the paired classroom");
                    var engine = new UpdateEngine(Path.Combine(root, injectFault ? "rollback-journal" : "success-journal"), verifier, platform);
                    Guid id = Guid.NewGuid();
                    platform.BreakNextUpgrade = injectFault;
                    var result = engine.Apply(id, target, previous);
                    string expected = injectFault ? "ROLLED_BACK" : "UPDATED";
                    Check(result.Code == expected, "Expected " + expected + ", got " + result.Code);
                    Check(platform.Inspect().Version == (injectFault ? "1.0.0.0" : "1.0.1.0"), "Installed version did not match outcome");
                    using (var release = verifier.Verify(injectFault ? previous : target))
                        Check(verifier.VerifyInstalled(platform.Inspect(), release), "Installed file set mismatch");
                    int invocations = platform.Runs;
                    Check(engine.Apply(id, target, previous).Code == expected && platform.Runs == invocations, "Duplicate installer run");
                    Check(File.ReadAllText(Path.Combine(installed, "classroom-preference.txt")) == "keep the paired classroom", "User data changed");
                    Console.WriteLine("PASS " + expected + " using real fixture Inno installer, verified files, prior data and idempotent result.");
                }
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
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

        private sealed class Mirror : HttpMessageHandler
        {
            internal Func<HttpRequestMessage, HttpResponseMessage> Send;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token) =>
                Task.FromResult(Send(req));
        }

        private static void CheckDownload(string root, PackageVerifier verifier)
        {
            byte[] archive = File.ReadAllBytes(Path.Combine(root, "bundles", "NPEduTools-1.0.1.0-win-x64.npupdate.zip"));
            string hash;
            using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(archive)).Replace("-", "").ToLowerInvariant();
            var fields = Wire.Json().Deserialize<System.Collections.Generic.Dictionary<string,object>>(Wire.Json().Serialize(
                new { release = new { version = "1.0.1.0", url = "https://school.example.test/update", sha256 = hash, sizeBytes = archive.Length } }));
            var source = ReleaseSource.Read(fields, "release", "1.0.1.0");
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
