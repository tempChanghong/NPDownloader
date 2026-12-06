#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace NPDownloader.Core
{
    /// <summary>The outcome of verifying and atomically swapping one complete offline bundle directory.</summary>
    public sealed class OfflineBundleCommitResult
    {
        internal OfflineBundleCommitResult(bool succeeded, string message, string? toolsVersion, string? consoleVersion)
        {
            Succeeded = succeeded;
            Message = message;
            ToolsVersion = toolsVersion;
            ConsoleVersion = consoleVersion;
        }

        public bool Succeeded { get; }
        public string Message { get; }
        public string? ToolsVersion { get; }
        public string? ConsoleVersion { get; }
    }

    /// <summary>
    /// One complete Tools + Console offline release layout. Every member is verified before the live
    /// directory is touched, including the Tools archive signature and the optional signed Console installer.
    /// </summary>
    internal sealed class OfflineBundleSet
    {
        private OfflineBundleSet(string toolsVersion, string consoleVersion, bool hasConsoleInstaller)
        {
            ToolsVersion = toolsVersion;
            ConsoleVersion = consoleVersion;
            HasConsoleInstaller = hasConsoleInstaller;
        }

        internal string ToolsVersion { get; }
        internal string ConsoleVersion { get; }
        internal bool HasConsoleInstaller { get; }

        internal static OfflineBundleSet Verify(string directory, string publisherKeyXml, PackageVerifier verifier)
        {
            string root = FileSafety.DirectoryPath(directory);
            if (!Directory.Exists(root)) throw new UpdateException("OFFLINE_BUNDLE_MISSING");

            var expected = new HashSet<string>(FileSafety.Names)
            {
                OfflineToolsRelease.ArchiveName,
                OfflineToolsRelease.ManifestName,
                ConsoleDownloadService.BuiltInArchiveName,
                ConsoleDownloadService.ManifestName
            };
            bool hasInstallerManifest = File.Exists(FileSafety.Member(root, ConsoleInstallService.ManifestName));
            bool hasInstallerSignature = File.Exists(FileSafety.Member(root, ConsoleInstallService.SignatureName));
            bool hasInstaller = File.Exists(FileSafety.Member(root, ConsoleInstallService.BuiltInExe));
            if (hasInstallerManifest || hasInstallerSignature || hasInstaller)
            {
                // The signed installer trio is optional, but it is never partially installed.
                if (!(hasInstallerManifest && hasInstallerSignature && hasInstaller))
                    throw new UpdateException("OFFLINE_BUNDLE_INVALID");
                expected.Add(ConsoleInstallService.ManifestName);
                expected.Add(ConsoleInstallService.SignatureName);
                expected.Add(ConsoleInstallService.BuiltInExe);
            }

            // The staged directory must be exactly one release layout: no stale or unknown members.
            foreach (string entry in Directory.EnumerateFileSystemEntries(root))
            {
                string name = Path.GetFileName(entry);
                if (!expected.Contains(name)) throw new UpdateException("OFFLINE_BUNDLE_INVALID");
                var attributes = File.GetAttributes(entry);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new UpdateException("OFFLINE_BUNDLE_INVALID");
            }
            foreach (string name in expected)
            {
                string path = FileSafety.Member(root, name);
                if (!File.Exists(path)) throw new UpdateException("OFFLINE_BUNDLE_MISSING");
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new UpdateException("OFFLINE_BUNDLE_INVALID");
            }

            var tools = OfflineToolsRelease.Read(root) ?? throw new UpdateException("OFFLINE_BUNDLE_INVALID");
            VerifyTools(tools, verifier, root);
            var console = ReadConsole(root);
            VerifyConsoleArchive(root, console);
            if (hasInstaller) VerifyConsoleInstaller(root, console, publisherKeyXml, verifier);
            return new(tools.Version, console.Version, hasInstaller);
        }

        private static void VerifyTools(OfflineToolsRelease tools, PackageVerifier verifier, string bundleRoot)
        {
            using (var archive = new FileStream(tools.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (archive.Length != tools.Bytes || !FileSafety.Names.Equals(FileSafety.Hash(archive), tools.Hash))
                    throw new UpdateException("OFFLINE_BUNDLE_INVALID");
            }

            // Extract into an isolated sibling directory so PackageVerifier checks the signed
            // release.manifest, release.sig and setup.exe exactly as a downloaded Tools package.
            string parent = Path.GetDirectoryName(bundleRoot) ?? Path.GetTempPath();
            string temporary = Path.Combine(parent, ".np-offline-verify-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            try
            {
                try { ReleaseCache.Extract(tools.Path, temporary, tools.Bytes); }
                catch (InvalidDataException) { throw new UpdateException("OFFLINE_BUNDLE_INVALID"); }
                using (var verified = verifier.Verify(temporary))
                    if (verified.Version != tools.Version) throw new UpdateException("OFFLINE_BUNDLE_INVALID");
            }
            finally { OfflineBundleFileSystem.DeleteDirectory(temporary, required: false); }
        }

        private static ConsoleReleaseInfo ReadConsole(string root) =>
            ConsoleDownloadService.ParseManifest(OfflineToolsRelease.ReadManifest(root, ConsoleDownloadService.ManifestName));

        private static void VerifyConsoleArchive(string root, ConsoleReleaseInfo console)
        {
            string path = FileSafety.Member(root, ConsoleDownloadService.BuiltInArchiveName);
            using var archive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (archive.Length != console.SizeBytes || !FileSafety.Names.Equals(FileSafety.Hash(archive), console.Sha256))
                throw new UpdateException("OFFLINE_BUNDLE_INVALID");
        }

        private static void VerifyConsoleInstaller(string root, ConsoleReleaseInfo console, string publisherKeyXml,
            PackageVerifier verifier)
        {
            var manifest = FileSafety.Read(FileSafety.Member(root, ConsoleInstallService.ManifestName), 16 * 1024);
            var signature = FileSafety.Read(FileSafety.Member(root, ConsoleInstallService.SignatureName), 1024);
            if (!verifier.VerifySignature(manifest, signature)) throw new UpdateException("UNTRUSTED_PACKAGE");
            var installer = ConsoleSetupRelease.Verify(manifest, signature, publisherKeyXml);
            // The signed installer must belong to the same Console release as the portable ZIP.
            if (installer.Version != console.Version ||
                installer.FileName != $"NPEduConsole-{console.Version}-win-x64-setup.exe")
                throw new UpdateException("OFFLINE_BUNDLE_INVALID");
            string path = FileSafety.Member(root, ConsoleInstallService.BuiltInExe);
            using var executable = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (executable.Length != installer.Size || !FileSafety.Names.Equals(FileSafety.Hash(executable), installer.Hash))
                throw new UpdateException("OFFLINE_BUNDLE_INVALID");
        }
    }

    /// <summary>
    /// Verifies a staged offline bundle as one coherent set and only then swaps it over the live
    /// <c>bundled</c> directory. A failed verification never changes the live directory.
    /// </summary>
    public sealed class OfflineBundleCommitter
    {
        private readonly PackageVerifier _verifier;
        private readonly string _publisherKeyXml;

        public OfflineBundleCommitter(string trustedPublicKeyXml)
        {
            if (string.IsNullOrWhiteSpace(trustedPublicKeyXml)) throw new UpdateException("UNTRUSTED_PACKAGE");
            _publisherKeyXml = trustedPublicKeyXml;
            _verifier = new PackageVerifier(trustedPublicKeyXml);
        }

        public OfflineBundleCommitResult Commit(string stagedDirectory, string targetDirectory)
        {
            string staged = FileSafety.DirectoryPath(stagedDirectory);
            string target = FileSafety.DirectoryPath(targetDirectory);
            if (FileSafety.SamePath(staged, target) ||
                staged.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith(staged + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("INVALID_PATH");
            if (!Directory.Exists(staged)) throw new UpdateException("OFFLINE_BUNDLE_MISSING");
            if (File.Exists(target)) throw new UpdateException("OFFLINE_BUNDLE_INVALID");
            string? parent = Path.GetDirectoryName(target);
            if (parent is null || !Directory.Exists(parent)) throw new UpdateException("INVALID_PATH");

            // Verify the entire staged set first. The live bundle stays untouched if anything
            // is missing, altered, unsigned, or belongs to a different release.
            var set = OfflineBundleSet.Verify(staged, _publisherKeyXml, _verifier);

            string previous = target + ".prev";
            OfflineBundleFileSystem.DeleteDirectory(previous, required: true);
            bool movedLive = false;
            if (Directory.Exists(target))
            {
                OfflineBundleFileSystem.MoveDirectory(target, previous);
                movedLive = true;
            }
            try
            {
                OfflineBundleFileSystem.MoveDirectory(staged, target);
            }
            catch
            {
                // Roll the live directory back if moving the verified staging directory failed.
                if (movedLive)
                {
                    try { OfflineBundleFileSystem.MoveDirectory(previous, target); }
                    catch (Exception rollback) when (rollback is UpdateException or IOException or UnauthorizedAccessException) { }
                }
                throw;
            }
            // The new bundle is live. A stale previous directory is harmless and is retried next time.
            OfflineBundleFileSystem.DeleteDirectory(previous, required: false);
            return new(true, $"离线组件包已核对并切换：Tools {set.ToolsVersion}，Console {set.ConsoleVersion}。",
                set.ToolsVersion, set.ConsoleVersion);
        }
    }

    /// <summary>Windows-safe directory operations with bounded retries and reparse-point guards.</summary>
    internal static class OfflineBundleFileSystem
    {
        internal static void MoveDirectory(string source, string destination)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Move(source, destination); return; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= 4) throw new UpdateException("OFFLINE_BUNDLE_BUSY");
                    Thread.Sleep(100 * (attempt + 1));
                }
            }
        }

        internal static void DeleteDirectory(string path, bool required)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        var attributes = File.GetAttributes(path);
                        // Delete a link itself, never the directory a junction or symlink points at.
                        if ((attributes & FileAttributes.ReparsePoint) != 0) Directory.Delete(path, false);
                        else Directory.Delete(path, true);
                    }
                    else if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                    return;
                }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= 4)
                    {
                        if (required) throw new UpdateException("OFFLINE_BUNDLE_BUSY");
                        return;
                    }
                    Thread.Sleep(100 * (attempt + 1));
                }
            }
        }
    }
}
