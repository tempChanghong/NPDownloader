using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace NPDownloader.Core
{
    public sealed class UpdateEngine
    {
        private readonly string _state;
        private readonly PackageVerifier _verifier;
        private readonly IUpdatePlatform _platform;

        public UpdateEngine(string stateDirectory, PackageVerifier verifier, IUpdatePlatform platform)
        {
            _state = FileSafety.DirectoryPath(stateDirectory);
            _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
            _platform = platform ?? throw new ArgumentNullException(nameof(platform));
        }

        public UpdateResult Apply(Guid operationId, string targetPackageDirectory, string previousPackageDirectory, Action<string> progress = null)
        {
            if (operationId == Guid.Empty) return new UpdateResult(operationId, "OPERATION_CONFLICT");
            return UnderLock(operationId, () =>
            {
                var active = Active();
                var job = Folder(operationId);
                var record = ReadRecord(job);
                if (Terminal(record))
                {
                    if (!MatchesTerminalInput(targetPackageDirectory, record.TargetId) || !MatchesTerminalInput(previousPackageDirectory, record.PreviousId))
                        return new UpdateResult(operationId, "OPERATION_CONFLICT");
                    return Result(operationId, record);
                }
                if (active.HasValue && active != operationId && record == null && !Terminal(ReadRecord(Folder(active.Value))))
                    return new UpdateResult(operationId, "BUSY");
                using (var target = _verifier.Verify(targetPackageDirectory))
                using (var previous = _verifier.Verify(previousPackageDirectory))
                {
                    if (record != null)
                    {
                        if (record.TargetId != target.Identity || record.PreviousId != previous.Identity)
                            return new UpdateResult(operationId, "OPERATION_CONFLICT");
                        if (active.HasValue && active != operationId && !Terminal(ReadRecord(Folder(active.Value))))
                            return new UpdateResult(operationId, "BUSY");
                    }
                    else
                    {
                        if (_platform.IsInstallerActive()) return new UpdateResult(operationId, "BUSY");
                        var current = _platform.Inspect();
                        if (current == null) return new UpdateResult(operationId, "INSTALLATION_UNSUPPORTED");
                        if (!_verifier.VerifyInstalled(current, previous)) return new UpdateResult(operationId, "BASELINE_MISMATCH");
                        if (Version.Parse(target.Version) <= Version.Parse(previous.Version)) return new UpdateResult(operationId, "NOT_AN_UPGRADE");
                        if (_state.StartsWith(current.Root + "\\", StringComparison.OrdinalIgnoreCase) ||
                            FileSafety.SamePath(_state, current.Root)) return new UpdateResult(operationId, "INVALID_PATH");
                        record = new Record { Phase = "STAGING", Root = current.Root, Previous = previous.Version, Target = target.Version,
                            PreviousId = previous.Identity, TargetId = target.Identity };
                        Directory.CreateDirectory(job);
                        try
                        {
                            StageMetadata(previousPackageDirectory, previous, Path.Combine(job, "previous"));
                            StageMetadata(targetPackageDirectory, target, Path.Combine(job, "target"));
                            SaveRecord(job, record);
                            PublishActive(operationId);
                            progress?.Invoke("STAGING");
                            StageInstaller(previous, Path.Combine(job, "previous"));
                            StageInstaller(target, Path.Combine(job, "target"));
                            // Unknown classroom files are never candidates for rollback cleanup.
                            var existing = ProductFiles(current.Root);
                            var originalFiles = FileSafety.Utf8.GetBytes(string.Join("\n", existing));
                            if (originalFiles.Length > PackageVerifier.ManifestLimit) throw new UpdateException("INSTALLATION_UNSUPPORTED");
                            FileSafety.Write(Path.Combine(job, "original-files"), originalFiles);
                            ChangePhase(job, record, "PREPARED", progress);
                        }
                        catch
                        {
                            if (record.Phase == "STAGING") TrimPayloads(job);
                            throw;
                        }
                    }
                }
                PublishActive(operationId);
                return Advance(operationId, record, progress, false);
            });
        }
        private bool MatchesTerminalInput(string directory, string expected)
        {
            var root = FileSafety.DirectoryPath(directory);
            if (!File.Exists(FileSafety.Member(root, "release.manifest")) && !File.Exists(FileSafety.Member(root, "release.sig")))
                return true; // The caller may already have evicted its download cache.
            return _verifier.VerifyMetadata(root, out _) == expected;
        }
        public UpdateResult ReadResult(Guid operationId)
        {
            var record = ReadRecord(Folder(operationId));
            return Terminal(record) ? Result(operationId, record) : null;
        }

        public Guid? PendingOperationId()
        {
            var active = Active();
            if (!active.HasValue) return null;
            var record = ReadRecord(Folder(active.Value));
            if (record == null) throw new UpdateException("RECOVERY_REQUIRED");
            return Terminal(record) ? null : active;
        }
        public UpdateResult Recover(Action<string> progress = null) => RecoverCore(null, progress);
        public UpdateResult Recover(Guid authorizedOperationId, Action<string> progress = null) => RecoverCore(authorizedOperationId, progress);
        private UpdateResult RecoverCore(Guid? authorized, Action<string> progress) => UnderLock(authorized ?? Guid.Empty, () =>
        {
            var active = Active();
            if (!active.HasValue) return new UpdateResult(Guid.Empty, "NO_PENDING_OPERATION");
            if (authorized.HasValue && authorized != active) return new UpdateResult(authorized.Value, "OPERATION_CONFLICT");
            var record = ReadRecord(Folder(active.Value));
            if (record == null) return new UpdateResult(active.Value, "RECOVERY_REQUIRED");
            return Advance(active.Value, record, progress, true);
        });

        private UpdateResult Advance(Guid id, Record record, Action<string> progress, bool recovery)
        {
            if (Terminal(record)) return Result(id, record);
            if (_platform.IsInstallerActive()) return new UpdateResult(id, "BUSY");
            string job = Folder(id);
            if (record.Phase == "STAGING")
            {
                // A crash while copying large payloads precedes any native installation attempt.
                bool intact = _verifier.VerifyPreparedBaseline(Path.Combine(job, "previous"), record.PreviousId, Current(record));
                return intact ? Finish(id, job, record, "ROLLED_BACK", progress) : new UpdateResult(id, "RECOVERY_REQUIRED");
            }
            string targetFolder = Path.Combine(job, "target");
            var targetIdentity = _verifier.VerifyMetadata(targetFolder, out var targetMetadata);
            using (var previous = _verifier.Verify(Path.Combine(job, "previous")))
            {
                if (record.TargetId != targetIdentity || record.PreviousId != previous.Identity ||
                    record.Target != targetMetadata[3] || record.Previous != previous.Version)
                    return new UpdateResult(id, "RECOVERY_REQUIRED");
                var baseline = new InnoInstallation(record.Root, record.Previous);
                var current = Current(record);
                if (current == null) return new UpdateResult(id, "RECOVERY_REQUIRED");
                if (record.Phase == "PREPARED")
                {
                    if (!_verifier.VerifyInstalled(current, previous)) return new UpdateResult(id, "BASELINE_MISMATCH");
                    if (recovery) return Finish(id, job, record, "ROLLED_BACK", progress);
                    using (var target = _verifier.Verify(targetFolder))
                    {
                        if (target.Identity != targetIdentity) return new UpdateResult(id, "RECOVERY_REQUIRED");
                        ChangePhase(job, record, "APPLYING", progress);
                        if (Run(target, baseline, false) == 0) ChangePhase(job, record, "VERIFYING", progress);
                        else if (_platform.IsInstallerActive()) return new UpdateResult(id, "BUSY");
                    }
                }
                if (record.Phase == "VERIFYING" && _verifier.VerifyPreparedBaseline(targetFolder, targetIdentity, Current(record)))
                    return Finish(id, job, record, "UPDATED", progress);

                // A killed parent cannot infer a clean Inno exit from its registry marker.
                // Recover by the already-authorized prior package, never replay the uncertain upgrade.
                if (_platform.IsInstallerActive()) return new UpdateResult(id, "BUSY");
                if (Current(record) == null) return new UpdateResult(id, "RECOVERY_REQUIRED");
                if (record.Phase != "RESTORING" && record.Phase != "VERIFYING_ROLLBACK")
                {
                    RememberTargetManifest(job, record.Root, targetMetadata[5]);
                    ChangePhase(job, record, "RESTORING", progress);
                }
                if (record.Phase == "RESTORING")
                {
                    if (Run(previous, baseline, true) != 0)
                        return new UpdateResult(id, _platform.IsInstallerActive() ? "BUSY" : "RECOVERY_REQUIRED");
                    ChangePhase(job, record, "VERIFYING_ROLLBACK", progress);
                }
                if (!_verifier.VerifyInstalled(Current(record), previous))
                {
                    ChangePhase(job, record, "RESTORING", progress);
                    return new UpdateResult(id, "RECOVERY_REQUIRED");
                }
                if (!ReconcileFiles(job, record.Root, targetMetadata[5])) return new UpdateResult(id, "RECOVERY_REQUIRED");
                return Finish(id, job, record, "ROLLED_BACK", progress);
            }
        }

        private InnoInstallation Current(Record record)
        {
            var current = _platform.Inspect();
            return current != null && FileSafety.SamePath(record.Root, current.Root) &&
                (current.Version == record.Previous || current.Version == record.Target) ? current : null;
        }
        private int Run(VerifiedRelease package, InnoInstallation baseline, bool rollback)
        {
            try { return _platform.RunInstaller(package, baseline, rollback); }
            catch (Exception ex) when (ex is Win32Exception || ex is IOException || ex is UnauthorizedAccessException) { return -1; }
        }
        private static void RememberTargetManifest(string job, string root, string targetManifestHash)
        {
            var path = FileSafety.Member(root, "package-manifest.json");
            if (!File.Exists(path)) return;
            // A partially written manifest is not evidence for deleting target-only files.
            // It need not prevent the signed previous installer from repairing its own files.
            if (new FileInfo(path).Length > PackageVerifier.ManifestLimit) return;
            var bytes = FileSafety.Read(path, PackageVerifier.ManifestLimit);
            using (var file = new MemoryStream(bytes, false))
                if (FileSafety.Hash(file) == targetManifestHash)
                    FileSafety.Write(Path.Combine(job, "target-file-list"), bytes);
        }
        private static bool ReconcileFiles(string job, string root, string targetManifestHash)
        {
            var names = FileSafety.Utf8.GetString(FileSafety.Read(Path.Combine(job, "original-files"), PackageVerifier.ManifestLimit));
            var original = new HashSet<string>(names.Split('\n'), FileSafety.Names);
            var extra = ProductFiles(root).Where(name => !original.Contains(name)).ToArray();
            if (extra.Length == 0) return true;
            var manifestPath = FileSafety.Member(job, "target-file-list");
            if (!File.Exists(manifestPath)) return false;
            var entries = PackageVerifier.ParseManifest(FileSafety.Read(manifestPath, PackageVerifier.ManifestLimit), targetManifestHash)
                .ToDictionary(entry => entry.path, FileSafety.Names);
            foreach (var name in extra)
                if (!entries.TryGetValue(name, out var entry) || !PackageVerifier.Matches(FileSafety.Member(root, name), entry))
                    return false;
            foreach (var name in extra)
            {
                var path = FileSafety.Member(root, name);
                if (!PackageVerifier.Matches(path, entries[name])) return false;
                File.Delete(path);
            }
            return true;
        }
        private static HashSet<string> ProductFiles(string root)
        {
            var result = new HashSet<string>(FileSafety.Names);
            var directories = new Stack<string>();
            directories.Push(root);
            while (directories.Count > 0)
                foreach (var item in Directory.EnumerateFileSystemEntries(directories.Pop()))
                {
                    var attributes = File.GetAttributes(item);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new UpdateException("INVALID_PATH");
                    if ((attributes & FileAttributes.Directory) != 0) { directories.Push(item); continue; }
                    string name = item.Substring(root.Length + 1).Replace('\\', '/');
                    if (name.Any(char.IsControl) || !result.Add(name) || result.Count > 100000)
                        throw new UpdateException("INSTALLATION_UNSUPPORTED");
                }
            return result;
        }

        private static UpdateResult Finish(Guid id, string job, Record record, string phase, Action<string> progress)
        { ChangePhase(job, record, phase, progress); return Result(id, record); }
        private static void ChangePhase(string job, Record record, string phase, Action<string> progress)
        { record.Phase = phase; SaveRecord(job, record); progress?.Invoke(phase); }
        private static bool Terminal(Record record) => record != null && (record.Phase == "UPDATED" || record.Phase == "ROLLED_BACK");
        private static UpdateResult Result(Guid id, Record r) => new UpdateResult(id, r.Phase, r.Phase == "UPDATED" ? r.Target : r.Previous);

        private void StageMetadata(string source, VerifiedRelease release, string destination)
        {
            source = FileSafety.DirectoryPath(source);
            destination = FileSafety.DirectoryPath(destination);
            if (FileSafety.SamePath(source, destination)) throw new UpdateException("INVALID_PATH");
            Directory.CreateDirectory(destination);
            foreach (var name in new[] { "release.manifest", "release.sig" })
            {
                var bytes = FileSafety.Read(FileSafety.Member(source, name), name == "release.sig" ? 1024 : 2048);
                FileSafety.Write(FileSafety.Member(destination, name), bytes);
            }
            if (_verifier.VerifyMetadata(destination, out _) != release.Identity) throw new UpdateException("OPERATION_CONFLICT");
        }
        private static void StageInstaller(VerifiedRelease release, string destination)
        {
            using (var output = File.Open(FileSafety.Member(destination, "setup.exe"), FileMode.Create, FileAccess.Write, FileShare.None))
            { release.CopyInstaller(output); output.Flush(true); }
        }

        private sealed class Record { public string Phase, Root, Previous, Target, PreviousId, TargetId; }
        private static void SaveRecord(string job, Record r) =>
            FileSafety.Write(Path.Combine(job, "transaction"), FileSafety.Utf8.GetBytes(string.Join("\n", "1", r.Phase, r.Root, r.Previous, r.Target, r.PreviousId, r.TargetId)));
        private static Record ReadRecord(string job)
        {
            var path = FileSafety.Member(job, "transaction");
            if (!File.Exists(path)) return null;
            var s = FileSafety.Utf8.GetString(FileSafety.Read(path, 16384)).Split('\n');
            if (s.Length != 7 || s[0] != "1" || !new[] { "STAGING", "PREPARED", "APPLYING", "VERIFYING", "RESTORING", "VERIFYING_ROLLBACK", "UPDATED", "ROLLED_BACK" }.Contains(s[1]) ||
                !FileSafety.ValidVersion(s[3]) || !FileSafety.ValidVersion(s[4]) || !FileSafety.ValidHash(s[5]) || !FileSafety.ValidHash(s[6]))
                throw new UpdateException("RECOVERY_REQUIRED");
            return new Record { Phase = s[1], Root = FileSafety.DirectoryPath(s[2]), Previous = s[3], Target = s[4], PreviousId = s[5], TargetId = s[6] };
        }
        private string Folder(Guid id) => FileSafety.Member(_state, id.ToString("N"));
        private Guid? Active()
        {
            var path = FileSafety.Member(_state, "active");
            if (!File.Exists(path)) return null;
            string text = FileSafety.Utf8.GetString(FileSafety.Read(path, 64));
            if (!Guid.TryParseExact(text, "N", out var id) || id == Guid.Empty) throw new UpdateException("RECOVERY_REQUIRED");
            return id;
        }
        private void PublishActive(Guid id) => FileSafety.Write(Path.Combine(_state, "active"), FileSafety.Utf8.GetBytes(id.ToString("N")));
        private static void TrimPayloads(string folder)
        {
            foreach (var part in new[] { "previous/setup.exe", "target/setup.exe", "original-files", "target-file-list" })
                try { File.Delete(FileSafety.Member(folder, part)); }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        private UpdateResult UnderLock(Guid id, Func<UpdateResult> work)
        {
            try
            {
                FileSafety.NoLinks(_state); Directory.CreateDirectory(_state);
                using (File.Open(FileSafety.Member(_state, "engine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    var result = work();
                    if (result.OperationId != Guid.Empty && (result.Code == "UPDATED" || result.Code == "ROLLED_BACK"))
                        TrimPayloads(Folder(result.OperationId));
                    return result;
                }
            }
            catch (UpdateException e) { return new UpdateResult(id, e.Code); }
            catch (Exception e) when (e is CryptographicException || e is SerializationException || e is DecoderFallbackException)
            { return new UpdateResult(id, "INVALID_PACKAGE"); }
            catch (IOException e) when ((e.HResult & 0xffff) == 32 || (e.HResult & 0xffff) == 33) { return new UpdateResult(id, "BUSY"); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return new UpdateResult(id, "STORAGE_UNAVAILABLE"); }
        }
    }
}
