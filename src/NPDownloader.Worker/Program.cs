using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NPDownloader.Core;

namespace NPDownloader.Worker
{
    internal sealed class ActiveUpdate
    {
        public string operationId { get; set; }
        public string root { get; set; }
        public string userSid { get; set; }
        public string currentVersion { get; set; }
        public string targetVersion { get; set; }
        public string previousHash { get; set; }
        public string targetHash { get; set; }
    }

    internal static class Program
    {
        private static Guid _operation;
        private static readonly TextWriter Output = new StreamWriter(Console.OpenStandardOutput(), Wire.Utf8) { AutoFlush = true };
        private static void Reply(string type, string reason = null) =>
            Output.WriteLine(Wire.Json().Serialize(new { type, operationId = _operation.ToString("D"), reason }));

        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--provision-school-access")
                return SchoolAccessProvisioning.Run(args);
            if (args.Length > 0 && args[0] == "--launch-self-upgrade") return SelfUpgradeHandoff.Run(args);
            if (args.Length == 1 && args[0] == "--prepare-downloader-upgrade") return PrepareDownloaderUpgrade();
            if (args.Length == 3 && args[0] == "--commit-offline-bundle")
                return CommitOfflineBundle(args[1], args[2]);
            bool recovery = args.Length == 1 && args[0] == "--recover";
            try
            {
                if (!(recovery || args.Length == 0 || args.Length == 1 && args[0] == "--managed-update")) return 2;
                return RunAsync(recovery).GetAwaiter().GetResult();
            }
            catch (Exception e) when (!(e is OutOfMemoryException))
            {
                if (!recovery)
                {
                    string reason = e is UpdateException known ? known.Code :
                        e is HttpRequestException || e is OperationCanceledException ? "DOWNLOAD_FAILED" :
                        e is IOException || e is UnauthorizedAccessException ? "STORAGE_UNAVAILABLE" : "UPDATER_UNAVAILABLE";
                    try { Reply("failed", reason); } catch (IOException) { }
                }
                return 1;
            }
        }

        private static int PrepareDownloaderUpgrade()
        {
            try
            {
                if (!Environment.Is64BitProcess ||
                    !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
                Machine.RequireProtected(Machine.Home);
                foreach (var name in new[] { "NPDownloader.exe", "NPDownloader.Worker.exe", "NPDownloader.Core.dll",
                    "NPDownloader.exe.config", "NPDownloader.Worker.exe.config" })
                    if (!WindowsInstallAccess.IsProtectedFile(Path.Combine(Machine.Home, name))) return 1;

                using (var currentKey = Assembly.ReflectionOnlyLoadFrom(Path.Combine(Machine.Home, "NPDownloader.Worker.exe"))
                    .GetManifestResourceStream("NPDownloader.Publisher.xml"))
                using (var incomingKey = Assembly.GetExecutingAssembly().GetManifestResourceStream("NPDownloader.Publisher.xml"))
                {
                    if (currentKey == null || incomingKey == null) return 1;
                    using (var current = new StreamReader(currentKey))
                    using (var incoming = new StreamReader(incomingKey))
                        if (!string.Equals(current.ReadToEnd(), incoming.ReadToEnd(), StringComparison.Ordinal)) return 1;
                }

                // The installer will take the deployed worker's lock, including on first use.
                Machine.StateRoot();
                return 0;
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                return 1;
            }
        }

        private static string PublisherKey()
        {
            using (var key = Assembly.GetExecutingAssembly().GetManifestResourceStream("NPDownloader.Publisher.xml"))
            {
                if (key == null) throw new UpdateException("UPDATER_UNCONFIGURED");
                using (var reader = new StreamReader(key, Wire.Utf8)) return reader.ReadToEnd();
            }
        }

        private static PackageVerifier Verifier() => new PackageVerifier(PublisherKey());

        private static int CommitOfflineBundle(string staged, string target)
        {
            try
            {
                var result = new OfflineBundleCommitter(PublisherKey()).Commit(staged, target);
                if (!result.Succeeded)
                {
                    Console.Error.WriteLine(result.Message);
                    return 1;
                }
                Console.Out.WriteLine(result.Message);
                return 0;
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                Console.Error.WriteLine(error is UpdateException known ? known.Code : error.Message);
                return 1;
            }
        }

        private static async Task<int> RunAsync(bool recovery)
        {
            using (var input = new StreamReader(Console.OpenStandardInput(), Wire.Utf8, false))
            {
                Dictionary<string,object> plan = null;
                if (!recovery)
                {
                    plan = await TimedRead(input, 15).ConfigureAwait(false);
                    _operation = Wire.Operation(plan);
                    Wire.Keys(plan, "type", "operationId", "targetVersion", "currentVersion", "release", "previousRelease");
                    if (Wire.Text(plan, "type") != "prepare") throw Wire.Invalid();
                }
                var installed = InnoInstallation.Detect() ?? throw new UpdateException("INSTALLATION_UNSUPPORTED");
                Machine.VerifyCaller(installed, recovery);
                var verifier = Verifier();
                string root = Machine.StateRoot();
                using (var gate = Acquire(root))
                {
                    string activePath = Path.Combine(root, "active.json");
                    if (File.Exists(activePath))
                    {
                        var active = ReadActive(activePath, installed);
                        if (!recovery || Machine.ProductRunning(installed.Root)) throw new UpdateException("RECOVERY_REQUIRED");
                        _operation = Guid.ParseExact(active.operationId, "D");
                        return Execute(root, active, verifier, true);
                    }
                    if (recovery) return 0;
                    string version = Wire.Version4(Wire.Text(plan, "targetVersion"));
                    string oldVersion = Wire.Version4(Wire.Text(plan, "currentVersion"));
                    if (oldVersion != installed.Version || Version.Parse(version) <= Version.Parse(oldVersion))
                        throw new UpdateException("BASELINE_MISMATCH");
                    var previous = WorkerReleaseSource.Read(plan, "previousRelease", oldVersion);
                    var target = WorkerReleaseSource.Read(plan, "release", version);
                    string cacheRoot = Path.Combine(root, "cache");
                    RetainDownloads(cacheRoot, previous.Hash, target.Hash);
                    var cache = new ReleaseCache(cacheRoot, verifier);
                    // Detect an abandoned Host while fetching. No command received before
                    // ready can authorize the installer, even a well-formed apply message.
                    var permitRead = Task.Run(() => Wire.ReadAsync(input));
                    using (var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30)))
                    {
                        async Task Prepare()
                        {
                            string baseline = await cache.PrepareAsync(previous, deadline.Token).ConfigureAwait(false);
                            using (var release = verifier.Verify(baseline))
                                if (!verifier.VerifyInstalled(installed, release)) throw new UpdateException("BASELINE_MISMATCH");
                            await cache.PrepareAsync(target, deadline.Token).ConfigureAwait(false);
                        }
                        var prepare = Prepare();
                        if (await Task.WhenAny(prepare, permitRead).ConfigureAwait(false) == permitRead)
                        {
                            deadline.Cancel();
                            try { await prepare.ConfigureAwait(false); } catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
                            await permitRead.ConfigureAwait(false);
                            throw Wire.Invalid();
                        }
                        await prepare.ConfigureAwait(false);
                    }
                    var update = new ActiveUpdate { operationId = _operation.ToString("D"), root = installed.Root, userSid = Machine.UserSid,
                        targetVersion = version, currentVersion = oldVersion, targetHash = target.Hash, previousHash = previous.Hash };
                    if (new WindowsUpdatePlatform(version, oldVersion).IsInstallerActive()) throw new UpdateException("BUSY");
                    if (permitRead.IsCompleted) throw Wire.Invalid();
                    Reply("ready");
                    var permit = await Timed(permitRead, 60).ConfigureAwait(false);
                    Wire.Keys(permit, "type", "operationId");
                    if (Wire.Operation(permit) != _operation || Wire.Text(permit, "type") != "apply") throw Wire.Invalid();
                    AtomicWrite(activePath, update);
                    Reply("accepted");
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    while (Machine.ProductRunning(installed.Root) && elapsed.Elapsed < TimeSpan.FromSeconds(90))
                        await Task.Delay(500).ConfigureAwait(false);
                    if (Machine.ProductRunning(installed.Root))
                    {
                        WriteResult(root, "FAILED", "CLASSROOM_STILL_RUNNING");
                        File.Delete(activePath);
                        return 1;
                    }
                    return Execute(root, update, verifier, false);
                }
            }
        }

        private static FileStream Acquire(string root)
        {
            try { return new FileStream(Path.Combine(root, "worker.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new UpdateException("BUSY"); }
        }

        private static Task<Dictionary<string,object>> TimedRead(TextReader input, int seconds) =>
            Timed(Task.Run(() => Wire.ReadAsync(input)), seconds);

        private static async Task<Dictionary<string,object>> Timed(Task<Dictionary<string,object>> read, int seconds)
        {
            if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(seconds))).ConfigureAwait(false) != read)
                throw new UpdateException("HOST_UNAVAILABLE");
            return await read.ConfigureAwait(false);
        }

        private static ActiveUpdate ReadActive(string path, InnoInstallation installed)
        {
            if (new FileInfo(path).Length > 8192 || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UpdateException("RECOVERY_REQUIRED");
            var row = Wire.Json().Deserialize<ActiveUpdate>(File.ReadAllText(path, Wire.Utf8));
            if (row == null || !Guid.TryParseExact(row.operationId, "D", out var id) || id == Guid.Empty ||
                row.userSid != Machine.UserSid || !Machine.Same(row.root, installed.Root) ||
                !HashValid(row.previousHash) || !HashValid(row.targetHash))
                throw new UpdateException("RECOVERY_REQUIRED");
            Wire.Version4(row.currentVersion); Wire.Version4(row.targetVersion);
            return row;
        }

        private static bool HashValid(string hash) => hash != null && System.Text.RegularExpressions.Regex.IsMatch(hash, @"\A[0-9a-f]{64}\z");

        private static void RetainDownloads(string cache, string previous, string target)
        {
            // active.json was checked under the machine-wide lock. Retain reusable
            // packages for this plan only; a cancelled series of plans cannot fill the disk.
            foreach (var folder in Directory.EnumerateDirectories(cache))
            {
                string name = Path.GetFileName(folder);
                if (name != previous && name != target && HashValid(name)) RemovePackage(folder);
                if (name.StartsWith("fetch-", StringComparison.Ordinal) && Guid.TryParseExact(name.Substring(6), "N", out _))
                    RemovePackage(folder);
            }
        }

        private static void RemovePackage(string folder)
        {
            if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
            foreach (string file in new[] { "download.zip", "release.manifest", "release.sig", "setup.exe" }) File.Delete(Path.Combine(folder, file));
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }

        private static int Execute(string root, ActiveUpdate job, PackageVerifier verifier, bool recovery)
        {
            var platform = new WindowsUpdatePlatform(job.targetVersion, job.currentVersion);
            var engine = new UpdateEngine(Path.Combine(root, "transactions"), verifier, platform);
            string previous = Path.Combine(root, "cache", job.previousHash), target = Path.Combine(root, "cache", job.targetHash);
            if (platform.IsInstallerActive())
            {
                // An installer can start between the Host's final idle check and handoff.
                // Give it time to release the machine before requiring local recovery.
                WriteResult(root, "AWAITING_RESTART", "INSTALLER_BUSY");
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                do { Thread.Sleep(2000); }
                while (elapsed.Elapsed < TimeSpan.FromMinutes(2) && platform.IsInstallerActive());
                if (platform.IsInstallerActive()) return 1;
            }
            string code;
            if (recovery && engine.PendingOperationId() == null)
            {
                // A file match alone cannot attribute an externally installed target to this job.
                var live = platform.Inspect();
                var completed = engine.ReadResult(_operation);
                using (var to = verifier.Verify(target))
                using (var from = verifier.Verify(previous))
                    code = completed?.Code == "UPDATED" && verifier.VerifyInstalled(live, to) ? "UPDATED" :
                        (completed == null || completed.Code == "ROLLED_BACK") && verifier.VerifyInstalled(live, from)
                            ? "ROLLED_BACK" : "RECOVERY_REQUIRED";
            }
            else
            {
                code = (recovery ? engine.Recover(_operation) : engine.Apply(_operation, target, previous)).Code;
                // A full disk during staging can leave a journal but no changed classroom files.
                // The engine releases partial staging files first, so try its recorded recovery once.
                if (!recovery && code == "STORAGE_UNAVAILABLE" && engine.PendingOperationId() == _operation &&
                    !platform.IsInstallerActive()) code = engine.Recover(_operation).Code;
            }
            if (code != "UPDATED" && code != "ROLLED_BACK")
            {
                // Preflight failures can leave the old verified classroom entirely intact.
                var live = platform.Inspect();
                using (var from = verifier.Verify(previous))
                    if (!platform.IsInstallerActive() && engine.PendingOperationId() == null && verifier.VerifyInstalled(live, from))
                        return Finish(root, job, live, "FAILED", code);
                WriteResult(root, "FAILED", code);
                return 1;
            }
            return Finish(root, job, platform.Inspect(), code == "UPDATED" ? "AWAITING_RESTART" : "FAILED",
                code == "UPDATED" ? null : "ROLLED_BACK");
        }

        private static int Finish(string root, ActiveUpdate job, InnoInstallation installed, string state, string reason)
        {
            WriteResult(root, state, reason);
            try { Machine.StartClassroom(installed); }
            catch
            {
                WriteResult(root, "FAILED", "APP_START_FAILED");
                throw;
            }
            File.Delete(Path.Combine(root, "active.json"));
            foreach (string hash in new[] { job.previousHash, job.targetHash })
            {
                string folder = Path.Combine(root, "cache", hash);
                // Only the three fixed members of this verified download belong to this operation.
                try
                {
                    RemovePackage(folder);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return state == "FAILED" ? 1 : 0;
        }

        private static void WriteResult(string root, string state, string reason) =>
            AtomicWrite(Path.Combine(root, "results", _operation.ToString("D") + ".json"),
                new { operationId = _operation.ToString("D"), state, reason });

        internal static void AtomicWrite(string path, object value)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    var bytes = Wire.Utf8.GetBytes(Wire.Json().Serialize(value));
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }
}
