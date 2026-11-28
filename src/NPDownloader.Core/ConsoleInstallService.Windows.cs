#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace NPDownloader.Core
{
    public sealed partial class ConsoleInstallService
    {
        private const string Registration = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\NovarkPower.NPEduConsole.CurrentUser_is1";
        private const string AppExe = "NPEduConsole.App.exe";
        private const string ElevationMessage = "请从当前 Windows 用户的桌面正常打开 NPDownloader，再安装或打开 NPEduConsole。";
        private const string BusyMessage = "NPEduConsole 正在运行或维护。请关闭已安装的 Console，并等待本机维护结束。";
        private const string UnknownMessage = "本机安装登记和文件无法对应，请在 Windows「已安装的应用」中核对。";
        private string AttemptPath => Path.Combine(_stateRoot, "attempt.json");

        private sealed class Attempt
        {
            public string? Action { get; set; }
            public string Folder { get; set; } = "";
            public string Version { get; set; } = "";
            public string FileVersion { get; set; } = "";
            public string AppHash { get; set; } = "";
            public string? UserSid { get; set; }
            public string? Uninstaller { get; set; }
            public string? UninstallerHash { get; set; }
            public string? DataHash { get; set; }
            public int? NativeExit { get; set; }
        }

        private static bool IsStandardLaunch()
        {
            using var identity = WindowsIdentity.GetCurrent();
            return RuntimeInformation.OSArchitecture == Architecture.X64 && identity.User is not null &&
                !identity.IsSystem && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        private static ProcessStartInfo StartInfo(string executable, string arguments = "") =>
            new(executable, arguments) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(executable)! };

        private string PrepareRoot()
        {
            var root = FileSafety.DirectoryPath(_stateRoot);
            Directory.CreateDirectory(root);
            return root;
        }

        private static FileStream OperationLock(string root) =>
            new(FileSafety.Member(root, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        private bool HasPending()
        {
            try { return File.GetAttributes(AttemptPath) != 0; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        public ConsoleInstallState ReadLocal()
        {
            try
            {
                FileSafety.NoLinks(_stateRoot);
                if (!HasPending()) return Inspect();
                var state = Inspect(pending: true);
                return new(state.State, state.Version, state.FileVersion, state.Problem, true, ReadAttempt()?.Action);
            }
            catch (Exception error) when (AttemptReadError(error)) { return new("UNKNOWN", null, null, UnknownMessage, true); }
        }

        private ConsoleInstallState Inspect(bool pending = false)
        {
            try
            {
                FileSafety.NoLinks(_installation);
                using var local = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                using var entry = local.OpenSubKey(Registration);
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var machineEntry = machine.OpenSubKey(Registration);
                using var machine32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                using var machineEntry32 = machine32.OpenSubKey(Registration);
                if (machineEntry is not null || machineEntry32 is not null) return Unknown(pending);
                if (entry is null)
                    return Directory.Exists(_installation) || File.Exists(_installation) ? Unknown(pending) :
                        new("NOT_INSTALLED", null, null, _mayInstall ? null : ElevationMessage, pending);

                if (entry.GetValue("Publisher") is not "Novark Power" ||
                    entry.GetValue("Inno Setup: App Path") is not string directory ||
                    !FileSafety.SamePath(directory.TrimEnd('\\', '/'), _installation) ||
                    entry.GetValue("DisplayVersion") is not string display)
                    return Unknown(pending);
                using var location = new WindowsFileLease(_installation);
                string executable = InstalledExecutable();
                using var app = WindowsFileLease.ProtectFile(executable);
                Version version = ConsoleSetupRelease.ReadFileVersion(executable);
                if (!ConsoleSetupRelease.DisplayMatches(display, version)) return Unknown(pending);
                return new("INSTALLED", display, version,
                    !_mayInstall ? ElevationMessage : MaintenanceLocked() ? BusyMessage : null, pending);
            }
            catch (Exception error) when (Handled(error)) { return Unknown(pending); }
        }

        private static ConsoleInstallState Unknown(bool pending) => new("UNKNOWN", null, null, UnknownMessage, pending);
        private string InstalledExecutable() => FileSafety.Member(_installation, AppExe);

        private static bool IsSharingFailure(IOException error) => (error.HResult & 0xFFFF) is 32 or 33;

        private bool MaintenanceLocked()
        {
            string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NPEduConsole", "installation.lock");
            FileSafety.NoLinks(file);
            try { using var read = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException error) when (IsSharingFailure(error)) { return true; }
        }

        public ConsoleInstallResult OpenInstalled()
        {
            try
            {
                var installed = ReadLocal();
                if (!_mayInstall || installed.State != "INSTALLED" || installed.Pending) return new(installed.Problem ?? UnknownMessage);
                using var directory = new WindowsFileLease(_installation);
                string exe = InstalledExecutable();
                using var file = WindowsFileLease.ProtectFile(exe);
                using var process = Process.Start(StartInfo(exe));
                return process is null ? new("未能打开 NPEduConsole。") : new("已打开 NPEduConsole。", true);
            }
            catch (Exception error) when (Handled(error)) { return new("未能打开 NPEduConsole，请核对本机安装。"); }
        }

        public ConsoleInstallResult InspectPending()
        {
            try
            {
                if (!_mayInstall) return new(ElevationMessage);
                string root = PrepareRoot();
                using var directories = new WindowsFileLease(root);
                using var operation = OperationLock(root);
                if (!HasPending()) return new("本机没有待核对的 Console 操作。");
                var attempt = ReadAttempt();
                if (attempt is null || !Guid.TryParseExact(attempt.Folder, "N", out _) ||
                    !FileSafety.ValidVersion(attempt.FileVersion) ||
                    !ConsoleSetupRelease.DisplayMatches(attempt.Version, new Version(attempt.FileVersion)) ||
                    !FileSafety.ValidHash(attempt.AppHash))
                    return PendingResult();
                return attempt.Action switch
                {
                    null or "install" => Reconcile(attempt, null),
                    "uninstall" => ReconcileUninstall(attempt),
                    _ => PendingResult()
                };
            }
            catch (Exception error) when (AttemptReadError(error))
            { return PendingResult(); }
        }

        private Attempt? ReadAttempt() => new JavaScriptSerializer { MaxJsonLength = 2048, RecursionLimit = 4 }
            .Deserialize<Attempt>(FileSafety.Utf8.GetString(FileSafety.Read(AttemptPath, 2048)));

        private void SaveAttempt(Attempt attempt) =>
            FileSafety.Write(AttemptPath, FileSafety.Utf8.GetBytes(new JavaScriptSerializer().Serialize(attempt)));

        private static bool AttemptReadError(Exception error) => Handled(error) || error is ArgumentException or InvalidOperationException;

        private ConsoleInstallResult Reconcile(Attempt attempt, int? exit)
        {
            var actual = Inspect();
            if (actual.State == "UNKNOWN" || MaintenanceLocked()) return PendingResult();
            string filename = $"NPEduConsole-{attempt.Version}-win-x64-setup.exe";
            if (SetupStillRunning(filename)) return PendingResult();
            bool targetInstalled = actual.State == "INSTALLED" && actual.Version == attempt.Version &&
                actual.FileVersion?.ToString(4) == attempt.FileVersion;
            if (targetInstalled)
            {
                using var directory = new WindowsFileLease(_installation);
                using var file = WindowsFileLease.ProtectFile(InstalledExecutable());
                using var executable = new FileStream(file, FileAccess.Read);
                if (!FileSafety.Names.Equals(FileSafety.Hash(executable), attempt.AppHash)) return PendingResult();
            }
            else if (exit == 0) return PendingResult();

            File.Delete(AttemptPath);
            RemoveStage(FileSafety.Member(_stateRoot, attempt.Folder), filename);
            if (targetInstalled) return new($"已核实安装 NPEduConsole {attempt.Version}。", true);
            string current = actual.Version is null ? "当前用户尚未安装。" : $"当前版本仍为 {actual.Version}。";
            return new("未核实目标版本安装成功。" + current);
        }

        private static bool SetupStillRunning(string filename)
        {
            int session;
            using (var current = Process.GetCurrentProcess()) session = current.SessionId;
            string name = Path.GetFileNameWithoutExtension(filename);
            foreach (var candidate in Process.GetProcessesByName(name))
            {
                using (candidate)
                {
                    try { if (candidate.SessionId == session && !candidate.HasExited) return true; }
                    catch (InvalidOperationException) { }
                }
            }
            return false;
        }

        private static ConsoleInstallResult PendingResult() =>
            new("处理结果待核对，请用「核对本机」查看原操作。");

        private static void RemoveStage(string directory, string filename)
        {
            try
            {
                FileSafety.NoLinks(directory);
                if (!Directory.Exists(directory)) return;
                File.Delete(FileSafety.Member(directory, filename));
                Directory.Delete(directory);
            }
            catch (Exception error) when (Handled(error)) { }
        }
    }
}
