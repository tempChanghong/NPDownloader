using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using NPDownloader.Core;

internal static partial class Program
{
    private const string Old = "1.1.10.0", New = "1.1.11.0";
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    private static int Checks;
    private static void Check(bool value, string label)
    { if (!value) throw new Exception(label); Checks++; }
    private static void Reject(Action work, string label)
    {
        try { work(); } catch (Exception e) when (e is UpdateException || e is IOException || e is CryptographicException)
        { Checks++; return; }
        throw new Exception(label);
    }
    private static string Hash(byte[] b)
    { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(b)).Replace("-", "").ToLowerInvariant(); }
    private sealed class Release
    {
        public string Folder, Version;
        public byte[] Manifest;
        public Dictionary<string, byte[]> Files;
        public Release(string folder, string version, RSA key, bool extra, byte[] installer = null)
        {
            Folder = folder; Version = version;
            Directory.CreateDirectory(folder);
            Files = new Dictionary<string, byte[]> {
                { "app/NPEduTools.App.exe", Utf8.GetBytes("fixture only " + version) },
                { "app/Host/NPEduTools.Host.exe", Utf8.GetBytes("fixture host " + version) }
            };
            if (extra) Files.Add("app/new-component.dll", Utf8.GetBytes("fixture library"));
            Manifest = Utf8.GetBytes(new JavaScriptSerializer().Serialize(new { packageId = "NPEduTools-v" + version, version = "v" + version,
                rid = "win-x64", selfContained = true, files = Files.Select(f => new { path = f.Key, length = f.Value.Length, sha256 = Hash(f.Value) }).ToArray() }));
            var setup = installer ?? Utf8.GetBytes("inert fixture installer " + version);
            var envelope = Utf8.GetBytes(string.Join("\n", "NPDownloader-release-v1", "NPEduTools", "win-x64", version, Hash(setup), Hash(Manifest), ""));
            File.WriteAllBytes(Path.Combine(folder, "setup.exe"), setup);
            File.WriteAllBytes(Path.Combine(folder, "release.manifest"), envelope);
            File.WriteAllBytes(Path.Combine(folder, "release.sig"), key.SignData(envelope, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        public void Install(string root)
        {
            foreach (var file in Files)
            {
                string path = Path.Combine(root, file.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, file.Value);
            }
            File.WriteAllBytes(Path.Combine(root, "package-manifest.json"), Manifest);
        }
    }
    private sealed class LostParent : Exception { }
    private sealed class Platform : IUpdatePlatform
    {
        internal string Root, Version = Old;
        internal Release Previous, Target;
        internal int Forward, Back;
        internal bool Busy, FailTarget, FailRestore, DirtyExtra, UnknownExtra, Interrupt;
        internal Action Probe;
        public InnoInstallation Inspect() => new InnoInstallation(Root, Version);
        public bool IsInstallerActive() => Busy;
        public int RunInstaller(VerifiedRelease release, InnoInstallation baseline, bool rollback)
        {
            Check(baseline.Root == Root && baseline.Version == Old && release.Version == (rollback ? Old : New), "foreign baseline or installer");
            Probe?.Invoke();
            if (rollback) Back++; else Forward++;
            if (rollback && FailRestore) return 9;
            (rollback ? Previous : Target).Install(Root);
            Version = rollback ? Old : New;
            if (!rollback && DirtyExtra) File.WriteAllText(Path.Combine(Root, "app/new-component.dll"), "external change");
            if (!rollback && UnknownExtra) File.WriteAllText(Path.Combine(Root, "classroom-note.txt"), "do not delete");
            if (!rollback && Interrupt) throw new LostParent();
            return !rollback && FailTarget ? 7 : 0;
        }
    }
    private sealed class Case
    {
        internal readonly string Dir;
        internal readonly Platform Machine;
        internal readonly UpdateEngine Engine;
        internal readonly Guid Id = Guid.NewGuid();
        internal Case(string home, string name, PackageVerifier verifier, Release old, Release next)
        {
            Dir = Path.Combine(home, name); Directory.CreateDirectory(Dir);
            Machine = new Platform { Root = Path.Combine(Dir, "product"), Previous = old, Target = next };
            old.Install(Machine.Root);
            File.WriteAllText(Path.Combine(Machine.Root, "classroom-document.txt"), "original");
            File.WriteAllText(Path.Combine(Dir, "school-pairing"), "outside persistent school state");
            Engine = new UpdateEngine(Path.Combine(Dir, "state"), verifier, Machine);
        }
        internal UpdateResult Apply() => Engine.Apply(Id, Machine.Target.Folder, Machine.Previous.Folder);
        internal void Preserved()
        {
            Check(File.ReadAllText(Path.Combine(Machine.Root, "classroom-document.txt")) == "original" &&
                File.ReadAllText(Path.Combine(Dir, "school-pairing")) == "outside persistent school state", "touched classroom data");
        }
    }
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 4 && args[0] == "--serve-self-upgrade")
                return ServeSelfUpgrade(args[1], args[2], int.Parse(args[3]));
            if (args.Length == 2 && args[0] == "--self-upgrade-https")
                return CheckSelfUpgradeHttps(args[1]).GetAwaiter().GetResult();
            if (args.Length == 5 && args[0] == "--console-download-https")
                return VerifyConsoleDownloadHttps(args[1], args[2], args[3], args[4]).GetAwaiter().GetResult();
            if (args.Length == 4 && args[0] == "--offline-real-payload")
                return VerifyRealOfflinePayloadAsync(args[1], args[2], args[3]).GetAwaiter().GetResult();
            if (args.Length == 2 && args[0] == "--check-console-school-preset")
            {
                var preset = SchoolAccessPreset.Read(args[1]);
                Check(preset.SchoolName == "联验学校" && preset.SchoolCode == "SCHOOL-B" && new Uri(preset.BackendUrl).IsLoopback,
                    "Console export did not round-trip into the actual NPDownloader reader");
                Console.WriteLine("PASS real Console-generated UTF-8 file was imported by NPDownloader.");
                return 0;
            }
            return Run();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            return 1;
        }
    }
    private static int Run()
    {
        string home = Path.Combine(Path.GetTempPath(), "NPDownloader-Core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            using (var key = new RSACryptoServiceProvider(3072, new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey }))
            using (var other = new RSACryptoServiceProvider(3072, new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey }))
            {
                var verifier = new PackageVerifier(key.ToXmlString(false));
                var old = new Release(Path.Combine(home, "old"), Old, key, false);
                var next = new Release(Path.Combine(home, "next"), New, key, true);
                var foreign = new Release(Path.Combine(home, "foreign"), New, other, true);
                VerifyLocalSoftwareAsync(home, key.ToXmlString(false), old, next, foreign).GetAwaiter().GetResult();
                VerifyOfflineCombinationAsync(home, key.ToXmlString(false), old, next, foreign).GetAwaiter().GetResult();
                VerifyOfflineBundleCommitAsync(home, key, old, next).GetAwaiter().GetResult();
                VerifyConsoleDownloadRetryAsync(home).GetAwaiter().GetResult();
                VerifyToolsDownloadRetryAsync(home, key.ToXmlString(false), old, next).GetAwaiter().GetResult();
                VerifyLocalUpdateAsync(home, key, old, next, foreign).GetAwaiter().GetResult();
                VerifyRunningToolsUpgradeAsync(home, key, old, next).GetAwaiter().GetResult();
                VerifySchoolAccessPreset(home);
                VerifySchoolAccessDelivery(home);
                Reject(() => verifier.Verify(foreign.Folder).Dispose(), "accepted foreign key");
                using (var trusted = verifier.Verify(old.Folder))
                    Reject(() => File.OpenWrite(trusted.InstallerPath).Dispose(), "verified executable was mutable");
                var tampered = new Release(Path.Combine(home, "tampered"), New, key, true);
                File.AppendAllText(Path.Combine(tampered.Folder, "setup.exe"), "tamper");
                Reject(() => verifier.Verify(tampered.Folder).Dispose(), "accepted changed setup");
                var metadata = new Release(Path.Combine(home, "modified"), New, key, true);
                File.AppendAllText(Path.Combine(metadata.Folder, "release.manifest"), "\n");
                Reject(() => verifier.Verify(metadata.Folder).Dispose(), "accepted edited envelope");
                new Case(home, "baseline", verifier, old, next).Preserved();

                var good = new Case(home, "good", verifier, old, next);
                Check(good.Engine.Recover().Code == "NO_PENDING_OPERATION", "empty recovery");
                good.Machine.Probe = () => Check(good.Engine.Recover().Code == "BUSY", "reentrant operation was not excluded");
                Check(good.Apply().Code == "UPDATED" && good.Apply().Code == "UPDATED" && good.Machine.Forward == 1, "duplicate upgrade");
                Check(good.Engine.PendingOperationId() == null && good.Engine.Recover(good.Id).Version == New, "terminal recovery");
                string goodJob = Path.Combine(good.Dir, "state", good.Id.ToString("N"));
                Check(!File.Exists(Path.Combine(goodJob, "target/setup.exe")) && !File.Exists(Path.Combine(goodJob, "previous/setup.exe")) &&
                    good.Engine.ReadResult(good.Id).Code == "UPDATED", "completed job retained duplicate setup files or lost receipt");
                Check(good.Engine.Apply(good.Id, old.Folder, next.Folder).Code == "OPERATION_CONFLICT", "reused request changed releases");
                Check(good.Engine.Apply(Guid.NewGuid(), old.Folder, next.Folder).Code == "NOT_AN_UPGRADE", "accepted downgrade");
                good.Preserved();

                var damaged = new Case(home, "damaged", verifier, old, next);
                File.WriteAllText(Path.Combine(damaged.Machine.Root, "app/Host/NPEduTools.Host.exe"), "different binary");
                Check(damaged.Apply().Code == "BASELINE_MISMATCH" && damaged.Machine.Forward == 0, "changed baseline launched");
                foreach (var point in new[] { "STAGING", "PREPARED" })
                {
                    var preparing = new Case(home, point, verifier, old, next);
                    try
                    {
                        preparing.Engine.Apply(preparing.Id, next.Folder, old.Folder, phase => { if (phase == point) throw new LostParent(); });
                        throw new Exception("preparation checkpoint not reached");
                    }
                    catch (LostParent) { }
                    Check(preparing.Engine.PendingOperationId() == preparing.Id && preparing.Engine.Recover(preparing.Id).Code == "ROLLED_BACK" &&
                        preparing.Machine.Forward == 0 && preparing.Machine.Back == 0,
                        "crash before installation started executed a package during recovery");
                }
                var partial = new Case(home, "partial", verifier, old, next);
                partial.Machine.FailTarget = true;
                Check(partial.Apply().Code == "ROLLED_BACK" && partial.Machine.Forward == 1 && partial.Machine.Back == 1, "failed installer falsely confirmed");
                Check(!File.Exists(Path.Combine(partial.Machine.Root, "app/new-component.dll")) && partial.Apply().Code == "ROLLED_BACK" &&
                    partial.Machine.Back == 1, "target-only payload not reconciled or rollback replayed");
                partial.Preserved();

                foreach (var kind in new[] { "changed-extra", "unknown-extra" })
                {
                    var extra = new Case(home, kind, verifier, old, next);
                    extra.Machine.FailTarget = true;
                    extra.Machine.DirtyExtra = kind == "changed-extra";
                    extra.Machine.UnknownExtra = !extra.Machine.DirtyExtra;
                    Check(extra.Apply().Code == "RECOVERY_REQUIRED", "uncertain leftover reported restored");
                    var preserved = Path.Combine(extra.Machine.Root, extra.Machine.DirtyExtra ? "app/new-component.dll" : "classroom-note.txt");
                    Check(File.ReadAllText(preserved) == (extra.Machine.DirtyExtra ? "external change" : "do not delete"), "removed changed/unknown extra");
                }
                var crash = new Case(home, "crash", verifier, old, next);
                crash.Machine.Interrupt = true;
                try { crash.Apply(); throw new Exception("fixture did not interrupt"); } catch (LostParent) { }
                Check(crash.Engine.PendingOperationId() == crash.Id, "lost durable intent");
                var crashJob = Path.Combine(crash.Dir, "state", crash.Id.ToString("N"));
                Check(File.Exists(Path.Combine(crashJob, "target/setup.exe")) && File.Exists(Path.Combine(crashJob, "previous/setup.exe")),
                    "incomplete update lost staged packages");
                Check(crash.Engine.Recover(Guid.NewGuid()).Code == "OPERATION_CONFLICT", "foreign authorization");
                Check(crash.Engine.Apply(Guid.NewGuid(), next.Folder, old.Folder).Code == "BUSY", "superseded in-flight transaction");
                crash.Machine.Busy = true;
                Check(crash.Engine.Recover(crash.Id).Code == "BUSY" && crash.Machine.Back == 0, "overlapped surviving installer");
                crash.Machine.Busy = false;
                File.WriteAllText(Path.Combine(crashJob, "target/setup.exe"), "corrupt cached target must never execute during rollback");
                crash.Machine.FailRestore = true;
                Check(crash.Engine.Recover(crash.Id).Code == "RECOVERY_REQUIRED" && crash.Machine.Back == 1, "failed rollback labeled restored");
                File.Move(Path.Combine(old.Folder, "setup.exe"), Path.Combine(old.Folder, "offline-source"));
                File.Move(Path.Combine(next.Folder, "setup.exe"), Path.Combine(next.Folder, "offline-source"));
                Check(good.Apply().Code == "UPDATED" && good.Machine.Forward == 1,
                    "duplicate operation needed a deleted installer");
                crash.Machine.FailRestore = false;
                Check(crash.Engine.Recover(crash.Id).Code == "ROLLED_BACK" && crash.Machine.Back == 2 && crash.Machine.Forward == 1,
                    "recovery needed remote input or replayed the upgrade");
                crash.Preserved();
                CheckBanjianSetup(home, key, other).GetAwaiter().GetResult();
            }
            Console.WriteLine("PASS " + Checks + " assertions (signed fixture packages, private install substitute, no real product or tasks).");
            return 0;
        }
        finally
        {
            string parent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            string actual = Path.GetFullPath(home);
            if (Path.GetDirectoryName(actual).Equals(parent, StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(actual).StartsWith("NPDownloader-Core-", StringComparison.Ordinal) && Directory.Exists(actual))
                Directory.Delete(actual, true);
        }
    }
}
