#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NPDownloader.Core
{
    internal sealed class LocalInstallation(string state, InnoInstallation? installation = null, string? blockReason = null)
    {
        internal string State { get; } = state;
        internal InnoInstallation? Installation { get; } = installation;
        internal string? BlockReason { get; } = blockReason;
    }

    internal interface ILocalSoftwarePlatform
    {
        LocalInstallation Inspect();
        int Install(string installer, InnoInstallation? original);
        int Uninstall(InnoInstallation installation);
        void Open(InnoInstallation installation);
    }

    internal sealed class WindowsLocalSoftware : ILocalSoftwarePlatform
    {
        internal const string RunningHint = "NPEduTools 仍在运行。请先保存录课或自习，再从托盘完整退出后重试。";
        internal const string UnknownHint = "无法核实本机安装。请在 Windows「已安装的应用」中检查原有安装。";

        public LocalInstallation Inspect()
        {
            try
            {
                var installed = InnoInstallation.Detect();
                bool running = ProductRunning();
                if (installed is null)
                    return running ? new("UNKNOWN", blockReason: "检测到正在运行的 NPEduTools，但找不到安装登记。请先核对是否使用了便携版。")
                        : new("NOT_INSTALLED");
                if (running) return new("INSTALLED", installed, RunningHint);
                return new("INSTALLED", installed, ManagedOperationPresent() ? "本机已有待处理的学校维护。请到「学校维护」核对后重试。" : null);
            }
            catch (Exception error) when (IsMachineError(error))
            { return new("UNKNOWN", blockReason: UnknownHint); }
        }

        public int Install(string installer, InnoInstallation? original)
        {
            // Native Setup retains its UAC and busy checks, and the registered path on update.
            var live = Inspect();
            if (!SameInstallation(live, original) || live.BlockReason is not null) throw new UpdateException("INSTALLATION_CHANGED");
            string arguments = "/NORESTART /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS";
            if (original is not null)
            {
                if (!WindowsInstallAccess.IsProtectedDirectory(original.Root)) throw new UpdateException("UNSAFE_LOCATION");
                arguments += " /DIR=\"" + original.Root + "\"";
            }
            return Run(installer, arguments, true, true);
        }

        public int Uninstall(InnoInstallation installation)
        {
            var live = Inspect();
            if (!SameInstallation(live, installation) || live.BlockReason is not null) throw new UpdateException("INSTALLATION_CHANGED");
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var registered = hive.OpenSubKey(InnoInstallation.UninstallKey);
            var value = registered?.GetValue("UninstallString") as string;
            if (string.IsNullOrEmpty(value)) throw new UpdateException("INSTALLATION_UNSUPPORTED");
            string path = value![0] == '"' && value.EndsWith("\"", StringComparison.Ordinal) ? value.Substring(1, value.Length - 2) : value;
            string file = Path.GetFileName(path);
            if (!Regex.IsMatch(file, @"\Aunins[0-9]{3}\.exe\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                !FileSafety.SamePath(path, FileSafety.Member(installation.Root, file)) ||
                !WindowsInstallAccess.IsProtectedFile(path))
                throw new UpdateException("UNSAFE_LOCATION");
            return Run(path, "", true, true);
        }

        public void Open(InnoInstallation installation)
        {
            if (!SameInstallation(Inspect(), installation)) throw new UpdateException("INSTALLATION_CHANGED");
            string path = FileSafety.Member(installation.Root, "app/NPEduTools.App.exe");
            if (!WindowsInstallAccess.IsProtectedFile(path)) throw new UpdateException("UNSAFE_LOCATION");
            Run(path, "", false, false);
        }

        internal static bool SameInstallation(LocalInstallation live, InnoInstallation? expected) => expected is null
            ? live.State == "NOT_INSTALLED"
            : live.Installation is { } installed && live.State == "INSTALLED" && installed.Version == expected.Version &&
              FileSafety.SamePath(installed.Root, expected.Root);

        private static bool ProductRunning()
        {
            foreach (string name in new[] { "NPEduTools.App", "NPEduTools.Host", "NPEduTools.Recorder", "NPEduTools.Admin" })
            {
                var processes = Process.GetProcessesByName(name);
                foreach (var process in processes) process.Dispose();
                if (processes.Length != 0) return true;
            }
            return false;
        }

        private static bool ManagedOperationPresent()
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "NPDownloader", "Managed", "active.json");
            FileSafety.NoLinks(path);
            try { _ = File.GetAttributes(path); return true; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }

        private static int Run(string executable, string arguments, bool elevated, bool wait)
        {
            using var process = Process.Start(new ProcessStartInfo(executable, arguments)
            {
                WorkingDirectory = elevated ? Environment.SystemDirectory : Path.GetDirectoryName(executable)!,
                UseShellExecute = elevated,
                Verb = elevated ? "runas" : ""
            }) ?? throw new UpdateException("OPERATION_UNCONFIRMED");
            if (!wait) return 0;
            process.WaitForExit();
            return process.ExitCode;
        }

        internal static bool IsMachineError(Exception error) => error is UpdateException or IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or Win32Exception;
    }
}
