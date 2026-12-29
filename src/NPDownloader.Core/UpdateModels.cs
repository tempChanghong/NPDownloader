using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace NPDownloader.Core
{
    public sealed class UpdateException : Exception
    {
        public string Code { get; }
        public UpdateException(string code) : base(code) { Code = code; }
    }

    public sealed class UpdateResult
    {
        public Guid OperationId { get; }
        public string Code { get; }
        public string Version { get; }
        internal UpdateResult(Guid operationId, string code, string version = null)
        { OperationId = operationId; Code = code; Version = version; }
    }

    public interface IUpdatePlatform
    {
        InnoInstallation Inspect();
        bool IsInstallerActive();
        int RunInstaller(VerifiedRelease release, InnoInstallation original, bool rollback);
    }

    public sealed class InnoInstallation
    {
        public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{B76C0D58-1319-4D53-AC50-D607C7B578A8}_is1";
        public const string InstallerKey = @"SOFTWARE\NPEduTools\Installer";
        public string Root { get; }
        public string Version { get; }
        // Set only by interactive inventory. Never relax Detect() for managed operations.
        internal string ReinstallReason { get; }
        internal InnoInstallation(string root, string version, string reason) : this(root, version) =>
            ReinstallReason = reason;
        public string GetHostExecutablePath() => FileSafety.Member(Root, "app/Host/NPEduTools.Host.exe");

        public InnoInstallation(string root, string version)
        {
            Root = FileSafety.DirectoryPath(root);
            if (!FileSafety.ValidVersion(version)) throw new UpdateException("INSTALLATION_UNSUPPORTED");
            Version = version;
        }

        // The per-machine markers are written by installer/NPEduTools.iss in the 64-bit registry view.
        public static InnoInstallation Detect()
        {
            if (!Environment.Is64BitOperatingSystem) throw new UpdateException("INSTALLATION_UNSUPPORTED");
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var app = machine.OpenSubKey(UninstallKey))
            using (var marker = machine.OpenSubKey(InstallerKey))
            {
                if (app == null && marker == null) return null;
                if (app == null || marker == null || (app.GetValue("Publisher") as string) != "Novark Power")
                    throw new UpdateException("INSTALLATION_UNSUPPORTED");
                string location = app.GetValue("InstallLocation") as string;
                string appPath = app.GetValue("Inno Setup: App Path") as string;
                string root = FileSafety.DirectoryPath(location);
                if (!FileSafety.SamePath(FileSafety.DirectoryPath(appPath), root) || !Directory.Exists(root))
                    throw new UpdateException("INSTALLATION_UNSUPPORTED");
                return new InnoInstallation(root, marker.GetValue("InstallerVersion") as string);
            }
        }
    }

    public sealed class VerifiedRelease : IDisposable
    {
        private readonly FileStream _installer;
        internal VerifiedRelease(string file, FileStream installer, string version, string manifestHash, string identity)
        { InstallerPath = file; _installer = installer; Version = version; PackageManifestSha256 = manifestHash; Identity = identity; }
        internal string Identity { get; }
        public string InstallerPath { get; }
        public string Version { get; }
        public string PackageManifestSha256 { get; }
        // Inno reserves 60 characters in the version resource and pads the description with ASCII spaces.
        internal bool SupportsRunningUpgrade =>
            string.Equals(FileVersionInfo.GetVersionInfo(InstallerPath).FileDescription?.TrimEnd(' '),
                WindowsLocalSoftware.LocalUpgradeDescription, StringComparison.Ordinal);
        internal void CopyInstaller(Stream target) { _installer.Position = 0; _installer.CopyTo(target); }
        public void Dispose() { _installer.Dispose(); }
    }
}
