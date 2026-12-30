#nullable enable
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NPDownloader.Core
{
    internal sealed class LocalInstallation(string state, InnoInstallation? installation, string? blockReason, string uninstallProtection,
        bool supportsRunningUpgrade = false, string? installationIssue = null)
    {
        internal LocalInstallation(string state, InnoInstallation? installation = null, string? blockReason = null)
            : this(state, installation, blockReason, "UNMANAGED") { }
        internal string State { get; } = state;
        internal InnoInstallation? Installation { get; } = installation;
        internal string? BlockReason { get; } = blockReason;
        internal string UninstallProtection { get; } = uninstallProtection;
        internal bool SupportsRunningUpgrade { get; } = supportsRunningUpgrade;
        internal string? InstallationIssue { get; } = installationIssue;
        internal bool WaitingForToolsExit => BlockReason == WindowsLocalSoftware.RunningHint;
        internal bool CanStartInstall => State is "NOT_INSTALLED" or "INSTALLED" or "REINSTALL" &&
            (BlockReason is null || (WaitingForToolsExit && SupportsRunningUpgrade));
    }

    internal interface ILocalSoftwarePlatform
    {
        LocalInstallation Inspect();
        int Install(VerifiedRelease release, InnoInstallation? original, Action starting, Action started);
        int Uninstall(InnoInstallation installation, Action starting, Action started, Guid? uninstallAttempt = null);
        void Open(InnoInstallation installation);
    }

    internal sealed class WindowsLocalSoftware : ILocalSoftwarePlatform
    {
        internal const string RunningHint = "NPEduTools 仍在运行。";
        internal const string LegacyHint = "本机旧版未登记自动交接协议。请保存课堂工作，从托盘完整退出一次，再刷新并更新。";
        internal const string LegacyPackageHint = "此安装包不支持自动交接。请选择新版签名包，或保存课堂工作并从托盘完整退出后再安装。";
        internal const string LocalUpgradeDescription = "NPEduTools Setup - Local Upgrade 1";
        internal const int RestartUnconfirmedExitCode = 201;
        internal const string UnknownHint = "无法核实本机安装。请在 Windows「已安装的应用」中检查原有安装。";

        public LocalInstallation Inspect()
        {
            try
            {
                if (!Environment.Is64BitOperatingSystem) return new("UNKNOWN", blockReason: UnknownHint);
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var installer = machine.OpenSubKey(InnoInstallation.InstallerKey);
                using var app = machine.OpenSubKey(InnoInstallation.UninstallKey);
                var installed = ReadLocalInstallation(app != null, app?.GetValue("Publisher"), app?.GetValue("InstallLocation"),
                    app?.GetValue("Inno Setup: App Path"), installer != null, installer?.GetValue("InstallerVersion"),
                    installer?.GetValue("ManagedUninstallRoot"), installer?.GetValue("LocalUpgradeProtocol") is 1);
                string? runtime = RuntimeBlock(installed?.Root);
                if (installed is null)
                    return runtime != null ? new("UNKNOWN", blockReason: "检测到正在运行的 NPEduTools，但找不到安装登记。请先核对是否使用了便携版。")
                        : new("NOT_INSTALLED");
                bool reinstall = installed.ReinstallReason != null;
                string protection = reinstall ? "UNKNOWN" : ReadUninstallProtection(installed, installer);
                return new(reinstall ? "REINSTALL" : "INSTALLED", installed, ManagedOperationPresent() ?
                    "本机已有待处理的学校维护。请到「学校维护」核对后重试。" : runtime,
                    protection, !reinstall && installer?.GetValue("LocalUpgradeProtocol") is 1,
                    installed.ReinstallReason ?? InspectComponents(installed));
            }
            catch (Exception error) when (IsMachineError(error))
            { return new("UNKNOWN", blockReason: UnknownHint); }
        }

        internal static InnoInstallation? ReadLocalInstallation(bool registered, object? publisher, object? location,
            object? appPath, bool marked, object? version, object? managedRoot, bool supportsHandoff)
        {
            if (!registered && !marked) return null;
            if (registered && publisher is not "Novark Power") throw new UpdateException("INSTALLATION_UNSUPPORTED");
            string? root = null;
            foreach (var value in new[] { location, appPath, managedRoot })
            {
                if (value == null) continue;
                if (value is not string path) throw new UpdateException("INVALID_PATH");
                string candidate = FileSafety.DirectoryPath(path);
                if (root != null && !FileSafety.SamePath(root, candidate)) throw new UpdateException("INVALID_PATH");
                root = candidate;
            }
            if (root == null && !registered && version is string)
            {
                // Older version-only markers have no path. Do not infer a custom location.
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var windows = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion");
                if (windows?.GetValue("ProgramFilesDir") is not string programFiles) throw new UpdateException("INVALID_PATH");
                root = FileSafety.DirectoryPath(Path.Combine(programFiles, "NPEduTools"));
                if (Directory.Exists(root)) throw new UpdateException("INSTALLATION_UNSUPPORTED");
            }
            if (root == null || File.Exists(root)) throw new UpdateException("INVALID_PATH");
            bool incomplete = !registered || location == null || appPath == null || version == null || !Directory.Exists(root);
            if (version == null)
            {
                // DisplayVersion may be a marketing tag. Prefer actual product binaries.
                foreach (var relative in new[] { "app/NPEduTools.App.exe", "app/Host/NPEduTools.Host.exe" })
                {
                    var file = FileSafety.Member(root, relative);
                    if (!File.Exists(file)) continue;
                    var found = FileVersionInfo.GetVersionInfo(file).FileVersion;
                    if (!FileSafety.ValidVersion(found)) throw new UpdateException("INSTALLATION_UNSUPPORTED");
                    if (version == null || Version.Parse(found) > Version.Parse((string)version)) version = found;
                }
                version ??= "0.0.0.0"; // Neither executable nor a version marker remains.
            }
            if (version is not string number || !FileSafety.ValidVersion(number))
                throw new UpdateException("INSTALLATION_UNSUPPORTED");
            if (incomplete) return new(root, number, "原安装登记或程序目录不完整。");
            if (supportsHandoff)
                foreach (string component in new[] { "app/Guard/svchost.exe", "maintenance/guard-maintenance.ps1",
                    "app/NPEduTools.App.exe", "app/Host/NPEduTools.Host.exe" })
                {
                    var file = new FileInfo(FileSafety.Member(root, component));
                    if (!file.Exists || file.Length == 0) return new(root, number, $"缺少安装组件 {file.Name}。");
                }
            return new(root, number);
        }

        // Quick check only. The signed release provides the baseline for a full check.
        internal static string? InspectComponents(InnoInstallation installed)
        {
            var missing = new System.Collections.Generic.List<string>();
            foreach (string path in new[] { "app/NPEduTools.App.exe", "app/Host/NPEduTools.Host.exe", "package-manifest.json" })
            {
                var info = new FileInfo(FileSafety.Member(installed.Root, path));
                if (!info.Exists || info.Length == 0) missing.Add(info.Name);
            }
            return missing.Count == 0 ? null : "文件缺失、为空或无法读取：" + string.Join("、", missing);
        }

        public int Install(VerifiedRelease release, InnoInstallation? original, Action starting, Action started)
        {
            // Native Setup retains its UAC and busy checks, and the registered path on update.
            var live = Inspect();
            bool localUpgrade = CheckInstallHandoff(live, original, release);
            if (original is not null && !ProtectedDestination(original))
                throw new UpdateException("UNSAFE_LOCATION");
            Guid id = Guid.NewGuid();
            var setup = CreateInstallStartInfo(release.InstallerPath, original,
                original is null ? SchoolAccessPreset.PendingInstallerEnvelope() : null, localUpgrade, id);
            starting();
            int exit = Run(setup, started);
            // Inno returns 7 for all preparation failures. A correlated diagnostic can
            // refine the explanation, never authorize a stop or establish installation.
            if (localUpgrade && exit == 7 && ReadPreparationFailure(id) is { } failure)
                throw new UpdateException(failure);
            return exit;
        }

        internal static bool ProtectedDestination(InnoInstallation original)
        {
            var directory = new DirectoryInfo(original.Root);
            if (original.ReinstallReason != null)
                while (!directory.Exists && directory.Parent != null)
                {
                    try { _ = File.GetAttributes(directory.FullName); return false; }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
                    directory = directory.Parent;
                }
            return directory.Parent != null && WindowsInstallAccess.IsProtectedDirectory(directory.FullName);
        }

        private static string? ReadPreparationFailure(Guid id)
        {
            try
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var marker = machine.OpenSubKey(InnoInstallation.InstallerKey);
                return PreparationFailure(id, marker?.GetValue("LastLocalUpgrade", null,
                    RegistryValueOptions.DoNotExpandEnvironmentNames) as string);
            }
            catch (Exception e) when (IsMachineError(e)) { return null; }
        }

        internal static string? PreparationFailure(Guid id, string? value)
        {
            string prefix = id.ToString("N") + ":";
            if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal)) return null;
            string stage = value.Substring(prefix.Length);
            return stage is "BUSY" or "POLICY" or "TIMEOUT" or "UNAVAILABLE" or "HANDOFF" or "PREFLIGHT" or "CHECK_RELEASE"
                or "DRAFT" or "WINDOW" or "RECORDING" or "STUDY" or "ACTIVITY" or "RUNTIME"
                or "RECOVERY" or "SNAPSHOT" or "NO_REPLY" or "EXPIRED" or "EXIT_TIMEOUT"
                ? "LOCAL_UPGRADE_" + stage : null;
        }

        internal static bool CheckInstallHandoff(LocalInstallation live, InnoInstallation? original, VerifiedRelease release)
        {
            if (!SameInstallation(live, original)) throw new UpdateException("INSTALLATION_CHANGED");
            if (live.BlockReason is not null && !live.WaitingForToolsExit) throw new UpdateException("IN_USE");
            bool newer = original is not null && Version.Parse(release.Version) > Version.Parse(original.Version);
            bool localUpgrade = newer && original?.ReinstallReason == null && live.SupportsRunningUpgrade && release.SupportsRunningUpgrade;
            if (live.WaitingForToolsExit && !localUpgrade)
                throw new UpdateException(!newer ? "REPAIR_EXIT_REQUIRED" :
                    live.SupportsRunningUpgrade ? "PACKAGE_EXIT_REQUIRED" : "TOOLS_EXIT_REQUIRED");
            return localUpgrade;
        }

        internal static ProcessStartInfo CreateInstallStartInfo(string installer, InnoInstallation? original, string? schoolPreset,
            bool localUpgrade = false, Guid? upgradeId = null)
        {
            const string silentSetup = "/VERYSILENT /SP- /LANG=chinesesimplified /SUPPRESSMSGBOXES " +
                "/NORESTART /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS";
            string arguments = silentSetup;
            if (original is not null)
            {
                arguments += " /DIR=\"" + original.Root + "\"";
                if (localUpgrade)
                {
                    if (upgradeId.HasValue) arguments += " /NPUPGRADEID=" + upgradeId.Value.ToString("N");
                    arguments += " /NPLOCALUPGRADE=1";
                }
            }
            else if (schoolPreset is not null) arguments += " /NPSCHOOLACCESS=" + schoolPreset;
            return CreateStartInfo(installer, arguments, elevated: true);
        }

        public int Uninstall(InnoInstallation installation, Action starting, Action started, Guid? uninstallAttempt = null)
        {
            var live = Inspect();
            if (!SameInstallation(live, installation) || live.BlockReason is not null) throw new UpdateException("INSTALLATION_CHANGED");
            if (live.UninstallProtection != "UNMANAGED" &&
                (live.UninstallProtection != "MANAGED" || uninstallAttempt is null || uninstallAttempt == Guid.Empty))
                throw new UpdateException("UNINSTALL_SCHOOL_VERIFICATION_REQUIRED");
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
            starting();
            string args = uninstallAttempt is { } attempt ? "/NPUNINSTALLATTEMPT=" + attempt.ToString("D") : "";
            return Run(path, args, true, started);
        }

        private static string ReadUninstallProtection(InnoInstallation installation, RegistryKey? key)
        {
            if (key?.GetValue("ManagedUninstallProtocol") is not 1) return "LEGACY";
            if (key.GetValue("ManagedUninstallRoot") is not string root || !FileSafety.SamePath(root, installation.Root) ||
                key.GetValue("ManagedUninstallBinding") is not string { Length: > 0 and <= 8192 } body) return "UNKNOWN";
            try
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body), writable: false);
                var record = new DataContractJsonSerializer(typeof(UninstallBindingRecord)).ReadObject(stream) as UninstallBindingRecord;
                return record is { InstallId: var id, Status: "UNMANAGED" or "MANAGED" } && id != Guid.Empty ? record.Status : "UNKNOWN";
            }
            catch (Exception error) when (error is SerializationException or System.Xml.XmlException) { return "UNKNOWN"; }
        }

        [DataContract]
        private sealed class UninstallBindingRecord
        {
            [DataMember] public Guid InstallId { get; set; }
            [DataMember] public string? Status { get; set; }
        }

        public void Open(InnoInstallation installation)
        {
            if (!SameInstallation(Inspect(), installation)) throw new UpdateException("INSTALLATION_CHANGED");
            string path = FileSafety.Member(installation.Root, "app/NPEduTools.App.exe");
            if (!WindowsInstallAccess.IsProtectedFile(path)) throw new UpdateException("UNSAFE_LOCATION");
            Run(path, "", false);
        }

        internal static bool SameInstallation(LocalInstallation live, InnoInstallation? expected) => expected is null
            ? live.State == "NOT_INSTALLED"
            : live.Installation is { } installed && live.State == (expected.ReinstallReason == null ? "INSTALLED" : "REINSTALL") &&
              installed.ReinstallReason == expected.ReinstallReason && installed.Version == expected.Version &&
              FileSafety.SamePath(installed.Root, expected.Root);

        internal const string RuntimeHint = "无法核实同一安装、同一会话的桌面与后台。请核对其他会话或副本，并在原会话中检查后台连接。";
        private const string AppName = "NPEduTools.App", HostName = "NPEduTools.Host";

        // Request only PROCESS_QUERY_LIMITED_INFORMATION, including for an elevated Host.
        [DllImport("kernel32.dll")]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);

        private static string? RuntimeBlock(string? root)
        {
            using var current = Process.GetCurrentProcess();
            var instances = new List<(string Name, string? Image, int Session, int Id, int Parent)>();
            // A single process snapshot keeps parent links consistent as ClassIsland probes rotate.
            try
            {
                using var query = new ManagementObjectSearcher(
                    "SELECT Name,ProcessId,ParentProcessId,SessionId FROM Win32_Process WHERE Name LIKE 'NPEduTools.%'");
                using var snapshot = query.Get();
                foreach (ManagementObject item in snapshot)
                {
                    using (item)
                    {
                        string name = Path.GetFileNameWithoutExtension((string)item["Name"]);
                        int pid = Convert.ToInt32(item["ProcessId"]);
                        using var handle = OpenProcess(0x1000, false, pid);
                        var path = new StringBuilder(32768);
                        int size = path.Capacity;
                        if (handle.IsInvalid || !QueryFullProcessImageName(handle, 0, path, ref size)) return RuntimeHint;
                        instances.Add((name, path.ToString(), Convert.ToInt32(item["SessionId"]), pid,
                            Convert.ToInt32(item["ParentProcessId"])));
                    }
                }
            }
            catch (Exception e) when (e is ManagementException or COMException) { return RuntimeHint; }
            return ClassifyRuntime(root, current.SessionId, instances);
        }

        // Matching paths alone cannot establish account ownership. Setup checks both SIDs and tasks.
        internal static string? ClassifyRuntime(string? root, int session,
            IEnumerable<(string Name, string? Image, int Session, int Id, int Parent)> instances)
        {
            int apps = 0;
            var hosts = new Dictionary<int, int>();
            foreach (var instance in instances)
            {
                if (session <= 0 || root is null || instance.Session != session || string.IsNullOrEmpty(instance.Image))
                    return RuntimeHint;
                if (instance.Name != AppName && instance.Name != HostName)
                    return "录制或管理工具仍在运行。请等待保存完成并关闭相关工具后重试。";
                string relative = instance.Name == AppName ? @"app\NPEduTools.App.exe" : @"app\Host\NPEduTools.Host.exe";
                if (!string.Equals(instance.Image, Path.Combine(root, relative), StringComparison.OrdinalIgnoreCase))
                    return RuntimeHint;
                if (instance.Name == AppName) apps++;
                else if (hosts.ContainsKey(instance.Id)) return RuntimeHint;
                else hosts.Add(instance.Id, instance.Parent);
            }
            if (apps == 0 && hosts.Count == 0) return null;
            if (apps != 1 || hosts.Count == 0) return RuntimeHint;
            // Only accept a single root with direct children as a candidate. Elevated Setup
            // rechecks worker arguments, creation times and owners before requesting a stop.
            int? primary = null;
            foreach (var entry in hosts)
            {
                if (hosts.ContainsKey(entry.Value)) continue;
                if (primary.HasValue) return RuntimeHint;
                primary = entry.Key;
            }
            if (!primary.HasValue) return RuntimeHint;
            foreach (var entry in hosts)
                if (entry.Key != primary && entry.Value != primary) return RuntimeHint;
            return RunningHint;
        }

        private static bool ManagedOperationPresent()
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "NPDownloader", "Managed", "active.json");
            FileSafety.NoLinks(path);
            try { _ = File.GetAttributes(path); return true; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }

        internal static bool HasInstalledTools()
        {
            try { return InnoInstallation.Detect() is not null; }
            catch (Exception error) when (IsMachineError(error)) { return false; }
        }

        internal static bool InstalledToolsSupportProvisioning()
        {
            try
            {
                using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hive.OpenSubKey("Software\\NPEduTools\\Installer");
                return key?.GetValue("SchoolAccessProvisioningVersion") is 1 && HasInstalledTools();
            }
            catch (Exception error) when (IsMachineError(error)) { return false; }
        }

        internal static void DeliverSchoolAccess(string envelope)
        {
            var installed = InnoInstallation.Detect() ?? throw new UpdateException("INSTALLATION_UNSUPPORTED");
            string path = FileSafety.Member(installed.Root, "app/NPEduTools.App.exe");
            if (!WindowsInstallAccess.IsProtectedFile(path) || !InstalledToolsSupportProvisioning())
                throw new UpdateException("UNSAFE_LOCATION");
            using var directories = new WindowsFileLease(Path.GetDirectoryName(path)!);
            using var file = WindowsFileLease.ProtectFile(path);
            if (Run(path, "--provision-school-access " + envelope, true, () => { }) != 0)
                throw new IOException("设备级预设未交付。");
        }

        private static ProcessStartInfo CreateStartInfo(string executable, string arguments, bool elevated) =>
            new(executable, arguments)
            {
                WorkingDirectory = elevated ? Environment.SystemDirectory : Path.GetDirectoryName(executable)!,
                UseShellExecute = elevated,
                Verb = elevated ? "runas" : ""
            };

        private static int Run(string executable, string arguments, bool elevated, Action? started = null) =>
            Run(CreateStartInfo(executable, arguments, elevated), started);

        private static int Run(ProcessStartInfo startInfo, Action? started)
        {
            using var process = Process.Start(startInfo) ?? throw new UpdateException("OPERATION_UNCONFIRMED");
            if (started is null) return 0;
            started();
            process.WaitForExit();
            return process.ExitCode;
        }

        internal static bool IsMachineError(Exception error) => error is UpdateException or IOException or UnauthorizedAccessException or
            System.Security.SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or Win32Exception;
    }
}
