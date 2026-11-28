#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NPDownloader.Core
{
    public sealed class ConsoleUninstallTarget
    {
        internal ConsoleUninstallTarget(string user, string sid, string version, Version fileVersion, string uninstaller,
            string uninstallerHash, string dataHash, string appHash)
        {
            WindowsUser = user;
            Sid = sid;
            Version = version;
            FileVersion = fileVersion;
            Uninstaller = uninstaller;
            UninstallerHash = uninstallerHash;
            DataHash = dataHash;
            AppHash = appHash;
        }

        public string WindowsUser { get; }
        public string Version { get; }
        internal string Sid { get; }
        internal Version FileVersion { get; }
        internal string Uninstaller { get; }
        internal string UninstallerHash { get; }
        internal string DataHash { get; }
        internal string AppHash { get; }

        internal bool Matches(ConsoleUninstallTarget other) =>
            Sid == other.Sid && Version == other.Version && FileVersion == other.FileVersion &&
            FileSafety.Names.Equals(Uninstaller, other.Uninstaller) && UninstallerHash == other.UninstallerHash &&
            DataHash == other.DataHash && AppHash == other.AppHash;
    }

    public sealed class ConsoleUninstallPreview(ConsoleUninstallTarget? target, string? problem)
    {
        public ConsoleUninstallTarget? Target { get; } = target;
        public string? Problem { get; } = problem;
    }

    public sealed partial class ConsoleInstallService
    {
        private const string UninstallElevation = "请从当前 Windows 用户的桌面正常打开 NPDownloader，再卸载 NPEduConsole。";
        private const string UninstallTargetChanged = "当前用户的安装登记或卸载文件已变化，请刷新后重新核对。";
        private const string UninstallPending = "卸载结果待核对，请用「核对本机」查看原操作。";
        private const string UninstallLogName = "uninstall.log";
        private static readonly Regex UninstallerName = new(@"\Aunins[0-9]{3}\.exe\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex RegisteredCommand = new("\\A\"([^\"\\r\\n]+)\"\\z", RegexOptions.CultureInvariant);

        public ConsoleUninstallPreview PreviewUninstall()
        {
            if (!_mayInstall) return new(null, UninstallElevation);
            try
            {
                var current = ReadLocal();
                if (current.Pending) return new(null, PendingResult().Message);
                if (current.State != "INSTALLED") return new(null, current.Problem ?? "当前 Windows 用户没有安装版。");
                if (current.Problem is not null) return new(null, current.Problem);
                using var targetDirectory = new WindowsFileLease(_installation);
                return new(CaptureUninstallTarget(current), null);
            }
            catch (Exception error) when (AttemptReadError(error))
            { return new(null, UninstallTargetChanged); }
        }

        public async Task<ConsoleInstallResult> UninstallAsync(ConsoleUninstallTarget target, IProgress<ConsoleInstallProgress> progress)
        {
            if (!_mayInstall) return new(UninstallElevation);
            try { return await Task.Run(() => RunUninstall(target, progress)).ConfigureAwait(false); }
            catch (Exception error) when (AttemptReadError(error))
            {
                return new(ReadLocal().Pending ? UninstallPending : UninstallTargetChanged);
            }
        }

        private ConsoleInstallResult RunUninstall(ConsoleUninstallTarget target, IProgress<ConsoleInstallProgress> progress)
        {
            string root = PrepareRoot();
            using var directories = new WindowsFileLease(root);
            using var operation = OperationLock(root);
            if (HasPending()) return PendingResult();
            var current = Inspect();
            if (current.State != "INSTALLED") return new(current.Problem ?? UninstallTargetChanged);
            if (current.Problem is not null) return new(current.Problem);

            Process? launcher;
            Attempt attempt;
            using (var installedDirectory = new WindowsFileLease(_installation))
            {
                // Release the installation directory and file leases after process creation: Inno deletes both itself and that directory.
                var live = CaptureUninstallTarget(current);
                if (!live.Matches(target)) return new(UninstallTargetChanged);
                string uninstall = FileSafety.Member(_installation, live.Uninstaller);
                using var uninstaller = new FileStream(WindowsFileLease.ProtectFile(uninstall), FileAccess.Read);
                using var data = new FileStream(WindowsFileLease.ProtectFile(Path.ChangeExtension(uninstall, ".dat")), FileAccess.Read);
                if (FileSafety.Hash(uninstaller) != live.UninstallerHash || FileSafety.Hash(data) != live.DataHash)
                    return new(UninstallTargetChanged);
                string log = FileSafety.Member(root, UninstallLogName);
                File.Delete(log);
                attempt = new Attempt
                {
                    Action = "uninstall",
                    Folder = Guid.NewGuid().ToString("N"),
                    UserSid = live.Sid,
                    Version = live.Version,
                    FileVersion = live.FileVersion.ToString(4),
                    AppHash = live.AppHash,
                    Uninstaller = live.Uninstaller,
                    UninstallerHash = live.UninstallerHash,
                    DataHash = live.DataHash
                };
                SaveAttempt(attempt);
                progress.Report(new("UNINSTALL"));
                try
                {
                    launcher = Process.Start(StartInfo(uninstall, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG=\"" + log + "\""));
                }
                catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3 or 5 or 577 or 1223 or 1260)
                {
                    File.Delete(AttemptPath);
                    return new(error.NativeErrorCode == 1223 ? "已取消卸载。原安装版仍在。" :
                        "Windows 未能启动卸载程序，请核对安全提示和本机登记。");
                }
            }

            using (launcher)
            {
                if (launcher is null || !launcher.WaitForExit(90000)) return new(UninstallPending);
                attempt.NativeExit = launcher.ExitCode;
                SaveAttempt(attempt);
            }
            progress.Report(new("CHECK"));
            var clock = Stopwatch.StartNew();
            do
            {
                var reconciled = ReconcileUninstall(attempt);
                if (!HasPending()) return reconciled;
                Thread.Sleep(100);
            } while (clock.Elapsed < TimeSpan.FromSeconds(10));
            return new(UninstallPending);
        }

        private ConsoleUninstallTarget CaptureUninstallTarget(ConsoleInstallState current)
        {
            if (current.State != "INSTALLED" || current.FileVersion is null || current.Version is null)
                throw new UpdateException("CONSOLE_UNINSTALL_TARGET_CHANGED");
            using var profile = WindowsIdentity.GetCurrent();
            using var registry = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            using var entry = registry.OpenSubKey(Registration);
            var command = RegisteredCommand.Match(entry?.GetValue("UninstallString") as string ?? "");
            if (!command.Success || entry?.GetValue("Publisher") is not "Novark Power" ||
                entry.GetValue("DisplayVersion") is not string registeredVersion || registeredVersion != current.Version ||
                entry.GetValue("Inno Setup: App Path") is not string registeredPath ||
                !FileSafety.SamePath(registeredPath.TrimEnd('\\', '/'), _installation))
                throw new UpdateException("CONSOLE_UNINSTALL_TARGET_CHANGED");
            string fromRegistration = command.Groups[1].Value;
            string name = Path.GetFileName(fromRegistration);
            if (!UninstallerName.IsMatch(name)) throw new UpdateException("CONSOLE_UNINSTALL_TARGET_CHANGED");
            string executable = FileSafety.Member(_installation, name);
            if (!FileSafety.SamePath(executable, fromRegistration)) throw new UpdateException("CONSOLE_UNINSTALL_TARGET_CHANGED");
            string app = InstalledExecutable();
            using var appFile = new FileStream(WindowsFileLease.ProtectFile(app), FileAccess.Read);
            if (ConsoleSetupRelease.ReadFileVersion(app) != current.FileVersion)
                throw new UpdateException("CONSOLE_UNINSTALL_TARGET_CHANGED");
            using var tool = new FileStream(WindowsFileLease.ProtectFile(executable), FileAccess.Read);
            using var data = new FileStream(WindowsFileLease.ProtectFile(Path.ChangeExtension(executable, ".dat")), FileAccess.Read);
            return new(profile.Name, profile.User!.Value, current.Version, current.FileVersion, name,
                FileSafety.Hash(tool), FileSafety.Hash(data), FileSafety.Hash(appFile));
        }

        private ConsoleInstallResult ReconcileUninstall(Attempt attempt)
        {
            using var profile = WindowsIdentity.GetCurrent();
            if (attempt.UserSid != profile.User?.Value || !UninstallerName.IsMatch(attempt.Uninstaller ?? "") ||
                !FileSafety.ValidHash(attempt.UninstallerHash) || !FileSafety.ValidHash(attempt.DataHash) || MaintenanceLocked())
                return new(UninstallPending);

            string log = FileSafety.Member(_stateRoot, UninstallLogName);
            string[] lines = ReadUninstallLog(log);
            bool closed = lines.LastOrDefault()?.EndsWith("Log closed.", StringComparison.Ordinal) == true;
            bool finished = closed && lines.Any(line => line.EndsWith("Uninstallation process succeeded.", StringComparison.Ordinal))
                && lines.Any(line => line.EndsWith("Removed all? Yes", StringComparison.Ordinal))
                && lines.Any(line => line.EndsWith("Need to restart Windows? No", StringComparison.Ordinal));
            if (lines.Length != 0 && !closed) return new(UninstallPending);
            var current = Inspect();
            if (current.State == "NOT_INSTALLED" && (finished || lines.Length == 0))
            {
                File.Delete(AttemptPath);
                return finished ? new($"已核实卸载 NPEduConsole {attempt.Version}。学校配置和便携版已保留。", true) :
                    new("已核对本机：当前 Windows 用户已无 NPEduConsole 安装版。", true);
            }

            if (current.State == "INSTALLED" && !finished && (closed || attempt.NativeExit is int exit && exit != 0))
            {
                using var installedDirectory = new WindowsFileLease(_installation);
                var existing = CaptureUninstallTarget(current);
                if (existing.Version == attempt.Version && existing.FileVersion.ToString(4) == attempt.FileVersion &&
                    FileSafety.Names.Equals(existing.Uninstaller, attempt.Uninstaller) && existing.UninstallerHash == attempt.UninstallerHash &&
                    existing.DataHash == attempt.DataHash && existing.AppHash == attempt.AppHash)
                {
                    File.Delete(AttemptPath);
                    return new($"卸载未完成，原安装版 {existing.Version} 仍在。请关闭 Console 后重新确认。");
                }
            }
            return new(UninstallPending);
        }

        private static string[] ReadUninstallLog(string log)
        {
            try
            {
                using var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (file.Length > 1024 * 1024) throw new UpdateException("CONSOLE_UNINSTALL_LOG_INVALID");
                using var reader = new StreamReader(file);
                return reader.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            }
            catch (FileNotFoundException) { return Array.Empty<string>(); }
        }
    }
}
