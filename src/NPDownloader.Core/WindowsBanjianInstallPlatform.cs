#nullable enable
using System;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NPDownloader.Core
{
    internal sealed class BanjianMachineState(string state, string? version = null, Version? fileVersion = null,
        string? appHash = null, string? dllHash = null, string? problem = null)
    {
        internal string State { get; } = state;
        internal string? Version { get; } = version;
        internal Version? FileVersion { get; } = fileVersion;
        internal string? AppHash { get; } = appHash;
        internal string? DllHash { get; } = dllHash;
        internal string? Problem { get; } = problem;

        internal bool SameInstallation(BanjianMachineState other) =>
            State == other.State && Version == other.Version && FileVersion == other.FileVersion &&
            FileSafety.Names.Equals(AppHash, other.AppHash) && FileSafety.Names.Equals(DllHash, other.DllHash);
    }

    internal interface IBanjianInstallPlatform
    {
        BanjianMachineState Inspect();
        bool IsSetupActive(string fileName);
        string? ReadBootIdentity();
        Task PrepareDownload(string path, Uri source);
        void VerifyInstaller(string path, BanjianSetupRelease release);
        int? Install(string path, BanjianMachineState before, string logPath);
        void Open(BanjianMachineState installed);
    }

    internal sealed class WindowsBanjianInstallPlatform : IBanjianInstallPlatform
    {
        internal const string RunningHint = "班笺正在运行。请先保存草稿并关闭班笺，包括自习中打开的班笺。";
        internal const string UnknownHint = "无法核实 Banjian 的本机安装。请在 Windows「已安装的应用」中核对。";
        private const string MaintenanceHint = "Banjian 安装或卸载仍在进行，请稍后刷新。";
        private const string SetupFlags = "/VERYSILENT /SP- /LANG=chinesesimplified /SUPPRESSMSGBOXES " +
            "/NORESTART /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS";
        private const string MaintenanceMutex = @"Global\NovarkPower.Banjian.Setup";
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NovarkPower.Banjian.Machine_is1";
        private const string AppExe = "Banjian.App.exe", AppDll = "Banjian.App.dll";
        private readonly Func<string, Uri, Task> _prepareDownload;

        internal WindowsBanjianInstallPlatform() : this(WindowsAttachmentManager.SaveAsync) { }
        internal WindowsBanjianInstallPlatform(Func<string, Uri, Task> prepareDownload) { _prepareDownload = prepareDownload; }

        public BanjianMachineState Inspect()
        {
            if (RuntimeInformation.OSArchitecture != Architecture.X64)
                return new("UNKNOWN", problem: "Banjian 安装包适用于 Windows x64。");
            if (MaintenanceActive()) return new("UNKNOWN", problem: MaintenanceHint);
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            string root = InstallRoot(registry);
            using var registered = registry.OpenSubKey(UninstallKey);
            if (registered is null)
                return PathExists(root)
                    ? new("UNKNOWN", problem: "发现 Banjian 安装目录，但 Windows 中没有安装登记。请联系管理员核对原安装。")
                    : new("NOT_INSTALLED", problem: RunningProblem(root));

            if (registered.GetValue("DisplayName") is not "Banjian" || registered.GetValue("Publisher") is not "Novark Power" ||
                registered.GetValue("Inno Setup: App Path") is not string appPath || !FileSafety.SamePath(appPath.TrimEnd('\\', '/'), root) ||
                registered.GetValue("InstallLocation") is string location && location.Length != 0 &&
                !FileSafety.SamePath(location.TrimEnd('\\', '/'), root) ||
                registered.GetValue("DisplayVersion") is not string display || !WindowsInstallAccess.IsProtectedDirectory(root))
                return new("UNKNOWN", problem: UnknownHint);

            string exe = FileSafety.Member(root, AppExe);
            string assembly = FileSafety.Member(root, AppDll);
            using var directory = new WindowsFileLease(root);
            if (!WindowsInstallAccess.IsProtectedFile(exe) || !WindowsInstallAccess.IsProtectedFile(assembly))
                return new("UNKNOWN", problem: UnknownHint);
            using var exeBytes = new FileStream(WindowsFileLease.ProtectFile(exe), FileAccess.Read);
            using var dllBytes = new FileStream(WindowsFileLease.ProtectFile(assembly), FileAccess.Read);
            Version version = ConsoleSetupRelease.ReadFileVersion(exe);
            if (!BanjianSetupRelease.DisplayMatches(display, version)) return new("UNKNOWN", problem: UnknownHint);
            return new("INSTALLED", display, version, FileSafety.Hash(exeBytes), FileSafety.Hash(dllBytes), RunningProblem(root));
        }

        private static string InstallRoot(RegistryKey registry)
        {
            using var current = registry.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion");
            if (current?.GetValue("ProgramFilesDir") is not string programFiles)
                throw new UpdateException("BANJIAN_INSTALLATION_CHANGED");
            return FileSafety.Member(FileSafety.DirectoryPath(programFiles), "Banjian");
        }

        private static bool PathExists(string path)
        {
            try { _ = File.GetAttributes(path); return true; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }

        private static bool MaintenanceActive()
        {
            try { using var mutex = Mutex.OpenExisting(MaintenanceMutex); return true; }
            catch (WaitHandleCannotBeOpenedException) { return false; }
            catch (UnauthorizedAccessException) { return true; }
        }

        private static string? RunningProblem(string root)
        {
            string expected = Path.Combine(root, AppExe);
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(AppExe));
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (!process.HasExited && (process.MainModule?.FileName is not string path ||
                            FileSafety.SamePath(path, expected))) return RunningHint;
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // A different Windows session may withhold the process image path.
                        return RunningHint;
                    }
                    catch (InvalidOperationException) { }
                }
                return null;
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        public bool IsSetupActive(string fileName)
        {
            if (MaintenanceActive()) return true;
            var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(fileName));
            try
            {
                foreach (var process in processes)
                    try { if (!process.HasExited) return true; }
                    catch (System.ComponentModel.Win32Exception) { return true; }
                    catch (InvalidOperationException) { }
                return false;
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }

        public string? ReadBootIdentity()
        {
            try
            {
                // The event record of a boot stays unchanged if the user adjusts the clock.
                var query = new EventLogQuery("System", PathType.LogName,
                    "*[System[Provider[@Name='Microsoft-Windows-Kernel-General'] and EventID=12]]") { ReverseDirection = true };
                using var reader = new EventLogReader(query);
                using var boot = reader.ReadEvent(TimeSpan.FromSeconds(2));
                return boot?.RecordId?.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception error) when (error is EventLogException or UnauthorizedAccessException or System.Security.SecurityException)
            { return null; }
        }

        public Task PrepareDownload(string path, Uri source) => _prepareDownload(path, source);

        public void VerifyInstaller(string path, BanjianSetupRelease release)
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (info.ProductName?.TrimEnd() != "Banjian" || info.CompanyName?.TrimEnd() != "Novark Power" ||
                info.ProductVersion?.TrimEnd() != release.Version ||
                ConsoleSetupRelease.ReadFileVersion(path) != release.FileVersion)
                throw new UpdateException("BANJIAN_PACKAGE_INVALID");
        }

        internal static string CreateInstallArguments(BanjianMachineState before, string root, string logPath,
            string? schoolPreset)
        {
            string arguments = SetupFlags;
            if (before.State == "INSTALLED")
            {
                // Updates and reinstalls keep the registered directory and must never rewrite the
                // machine-wide preset behind the user's back.
                arguments += " /DIR=\"" + root + "\"";
            }
            else if (before.State == "NOT_INSTALLED" && !string.IsNullOrEmpty(schoolPreset))
            {
                arguments += " /NPSCHOOLACCESS=" + schoolPreset;
            }
            return arguments + " /LOG=\"" + logPath + "\"";
        }

        public int? Install(string path, BanjianMachineState before, string logPath)
        {
            var current = Inspect();
            if (current.Problem is not null || !current.SameInstallation(before))
                throw new UpdateException("BANJIAN_INSTALLATION_CHANGED");
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            string root = InstallRoot(registry);
            string arguments = CreateInstallArguments(before, root, logPath,
                before.State == "NOT_INSTALLED" ? SchoolAccessPreset.PendingHttpsInstallerEnvelope() : null);
            using var setup = Process.Start(new ProcessStartInfo(path, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.SystemDirectory
            }) ?? throw new UpdateException("BANJIAN_LAUNCH_UNCONFIRMED");
            return setup.WaitForExit(180000) ? setup.ExitCode : null;
        }

        internal static bool HasInstalledBanjian()
        {
            try { return new WindowsBanjianInstallPlatform().Inspect().State == "INSTALLED"; }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error)) { return false; }
        }

        internal static bool InstalledBanjianSupportsProvisioning()
        {
            try
            {
                using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hive.OpenSubKey(@"Software\Banjian\Installer");
                return key?.GetValue("SchoolAccessProvisioningVersion") is 1 && HasInstalledBanjian();
            }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error)) { return false; }
        }

        internal static void DeliverBanjianSchoolAccess(string envelope)
        {
            if (string.IsNullOrWhiteSpace(envelope)) throw new IOException("Banjian 设备级预设为空。");
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            string root = InstallRoot(registry);
            string executable = FileSafety.Member(root, AppExe);
            if (!InstalledBanjianSupportsProvisioning() || !WindowsInstallAccess.IsProtectedFile(executable))
                throw new UpdateException("UNSAFE_LOCATION");
            using var directory = new WindowsFileLease(root);
            using var file = WindowsFileLease.ProtectFile(executable);
            using var application = Process.Start(new ProcessStartInfo(executable,
                "--provision-school-access " + envelope)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.SystemDirectory
            }) ?? throw new UpdateException("BANJIAN_LAUNCH_UNCONFIRMED");
            application.WaitForExit();
            if (application.ExitCode != 0) throw new IOException("Banjian 设备级预设未交付。");
        }

        public void Open(BanjianMachineState installed)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UpdateException("BANJIAN_OPEN_STANDARD_USER");
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            string root = InstallRoot(registry);
            using var directory = new WindowsFileLease(root);
            if (!Inspect().SameInstallation(installed)) throw new UpdateException("BANJIAN_INSTALLATION_CHANGED");
            string executable = FileSafety.Member(root, AppExe);
            using var app = WindowsFileLease.ProtectFile(executable);
            using var process = Process.Start(new ProcessStartInfo(executable)
            { UseShellExecute = false, WorkingDirectory = root }) ?? throw new UpdateException("BANJIAN_LAUNCH_UNCONFIRMED");
        }
    }
}
