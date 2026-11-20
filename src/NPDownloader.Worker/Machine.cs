using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;
using NPDownloader.Core;

namespace NPDownloader.Worker
{
    internal static class Machine
    {
        internal static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NPDownloader");
        internal static string UserSid => WindowsIdentity.GetCurrent().User.Value;
        private static readonly SecurityIdentifier Administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier SystemUser = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

        internal static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        internal static void VerifyCaller(InnoInstallation installation, bool recovery)
        {
            if (!Environment.Is64BitProcess || !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UpdateException("ELEVATION_REQUIRED");
            using (var self = Process.GetCurrentProcess())
                if (!Same(self.MainModule.FileName, Path.Combine(Home, "NPDownloader.Worker.exe"))) throw new UpdateException("UPDATER_UNCONFIGURED");
            RequireProtected(Home);
            RequireProtected(installation.Root);
            RequireProtected(Path.Combine(installation.Root, "app"));
            string installedHost = installation.GetHostExecutablePath();
            if (!recovery)
            {
                using (var self = Process.GetCurrentProcess())
                using (var info = new ManagementObject("Win32_Process.Handle='" + self.Id + "'"))
                using (var parent = Process.GetProcessById(Convert.ToInt32(info["ParentProcessId"])))
                {
                    if (parent.SessionId != self.SessionId || parent.StartTime > self.StartTime ||
                        !Same(parent.MainModule.FileName, installedHost) || !Console.IsInputRedirected || !Console.IsOutputRedirected)
                        throw new UpdateException("HOST_REQUIRED");
                }
                if (!WindowsInstallAccess.IsProtectedFile(installedHost)) throw new UpdateException("UNSAFE_LOCATION");
            }
        }

        internal static void RequireProtected(string path)
        {
            if (!WindowsInstallAccess.IsProtectedDirectory(path)) throw new UpdateException("UNSAFE_LOCATION");
        }

        internal static string StateRoot()
        {
            string parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NPDownloader");
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(Administrators);
            foreach (var sid in new[] { Administrators, SystemUser })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(parent, security);
            RequireProtected(parent);
            var root = Path.Combine(parent, "Managed");
            Directory.CreateDirectory(root, security);
            RequireProtected(root);
            foreach (string child in new[] { "cache", "results", "transactions" })
            {
                string path = Path.Combine(root, child);
                Directory.CreateDirectory(path, security);
                RequireProtected(path);
            }
            return root;
        }

        internal static bool ProductRunning(string installRoot)
        {
            string prefix = Path.GetFullPath(installRoot).TrimEnd('\\') + "\\";
            foreach (var name in new[] { "NPEduTools.App", "NPEduTools.Host", "NPEduTools.Recorder", "NPEduTools.Admin", "ffmpeg" })
                foreach (var candidate in Process.GetProcessesByName(name))
                using (candidate)
                {
                    try { if (candidate.MainModule.FileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true; }
                    catch (InvalidOperationException) { if (!candidate.HasExited) return true; }
                    catch (System.ComponentModel.Win32Exception) { if (!candidate.HasExited) return true; }
                }
            return false;
        }

        internal static void StartClassroom(InnoInstallation installation)
        {
            string executable = Path.Combine(installation.Root, "app", "NPEduTools.App.exe");
            if (!WindowsInstallAccess.IsProtectedFile(executable)) throw new UpdateException("UNSAFE_LOCATION");
            using (Process.Start(new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable), UseShellExecute = false })) { }
        }
    }

    internal sealed class WindowsUpdatePlatform : IUpdatePlatform
    {
        private readonly string _approvedTarget;
        private readonly string _previous;
        internal WindowsUpdatePlatform(string target, string previous) { _approvedTarget = target; _previous = previous; }
        public InnoInstallation Inspect() => InnoInstallation.Detect();

        public bool IsInstallerActive()
        {
            // The Inno loader and the extracted setup.tmp may outlive a worker crash.
            using (var query = new ManagementObjectSearcher("SELECT ProcessId FROM Win32_Process WHERE Name='setup.exe' OR Name='setup.tmp'"))
            using (var processes = query.Get()) return processes.Count != 0;
        }

        public int RunInstaller(VerifiedRelease release, InnoInstallation original, bool rollback)
        {
            var live = Inspect();
            if (live == null || !Machine.Same(live.Root, original.Root) || Machine.ProductRunning(original.Root) ||
                IsInstallerActive() || release.Version != (rollback ? _previous : _approvedTarget)) throw new UpdateException("INSTALLATION_CHANGED");
            Machine.RequireProtected(live.Root);
            if (live.Version != _previous && (!rollback || live.Version != _approvedTarget)) throw new UpdateException("INSTALLATION_CHANGED");
            if (rollback && live.Version == _approvedTarget)
            {
                // An interrupted target installer can have advanced its downgrade guard.
                // Restore the signed baseline's marker only for this already journalled repair.
                using (var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var marker = hive.OpenSubKey(InnoInstallation.InstallerKey, true))
                {
                    if ((marker?.GetValue("InstallerVersion") as string) != _approvedTarget) throw new UpdateException("INSTALLATION_CHANGED");
                    marker.SetValue("InstallerVersion", _previous, RegistryValueKind.String);
                    marker.Flush();
                }
            }
            var start = new ProcessStartInfo(release.InstallerPath,
                "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS /DIR=\"" + original.Root + "\"")
            { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(release.InstallerPath) };
            using (var installer = Process.Start(start)) { installer.WaitForExit(); return installer.ExitCode; }
        }
    }
}
