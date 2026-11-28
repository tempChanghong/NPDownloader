using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading;
using NPDownloader.Core;

namespace NPDownloader.Worker
{
    internal static class SelfUpgradeHandoff
    {
        internal static int Run(string[] args)
        {
            if (args.Length != 9 || !Guid.TryParseExact(args[1], "N", out var id) ||
                !int.TryParse(args[2], out var appPid) || appPid <= 0 ||
                !long.TryParse(args[3], out var appStamp) || appStamp <= 0 ||
                !FileSafety.ValidVersion(args[4]) || !FileSafety.ValidVersion(args[5]) ||
                !FileSafety.ValidHash(args[6]) || !Guid.TryParseExact(args[8], "N", out var launch)) return 1;

            string original = args[4], target = args[5], digest = args[6];
            try
            {
                using (var self = Process.GetCurrentProcess())
                using (var app = Process.GetProcessById(appPid))
                {
                    if (!Environment.Is64BitProcess ||
                        !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator) ||
                        !Machine.Same(self.MainModule.FileName, Path.Combine(SelfUpgrade.Home, SelfUpgrade.Worker)) ||
                        !Machine.Same(app.MainModule.FileName, Path.Combine(SelfUpgrade.Home, SelfUpgrade.Exe)) ||
                        app.SessionId != self.SessionId || SelfUpgrade.ProcessStamp(app) != args[3])
                        return 1;
                    Machine.RequireProtected(SelfUpgrade.Home);
                    using (var gate = new Mutex(false, @"Global\NPDownloader-SelfUpgrade-Handoff"))
                    {
                        bool held;
                        try { held = gate.WaitOne(0); }
                        catch (AbandonedMutexException) { held = true; }
                        if (!held) return 1;
                        try { return StageAndLaunch(args[7], id, launch, original, target, digest, app, self); }
                        finally { gate.ReleaseMutex(); }
                    }
                }
            }
            catch (Exception error) when (!(error is OutOfMemoryException)) { return 1; }
        }

        private static int StageAndLaunch(string source, Guid id, Guid launch, string original, string target, string digest, Process app, Process self)
        {
            using (var attempt = SelfUpgrade.OpenAttempt(id, true))
            {
                string existing = attempt.GetValue("Digest") as string;
                if (existing != null && (!FileSafety.Names.Equals(existing, digest) ||
                    (attempt.GetValue("Original") as string) != original || (attempt.GetValue("Target") as string) != target ||
                    (attempt.GetValue("Phase") as string) == "APPLIED")) return 1;
                if (existing != null && (SelfUpgrade.AttemptProcessIsRunning(attempt, "Setup") ||
                    SelfUpgrade.AttemptProcessIsRunning(attempt, "Worker"))) return 1;
                bool resuming = existing != null && attempt.GetValue("Record") is string;
                if (!resuming && (SelfUpgrade.VersionOnDisk() != original || Version.Parse(target) <= Version.Parse(original))) return 1;

                string root = Path.Combine(Machine.StateRoot(), "SelfUpgrade");
                FileSafety.NoLinks(root);
                Directory.CreateDirectory(root);
                Machine.RequireProtected(root);
                string folder = FileSafety.Member(root, id.ToString("N"));
                Directory.CreateDirectory(folder);
                Machine.RequireProtected(folder);
                string file = FileSafety.Member(folder, "upgrade.exe");
                attempt.SetValue("Digest", digest);
                attempt.SetValue("Original", original);
                attempt.SetValue("Target", target);
                attempt.SetValue("Launch", launch.ToString("N"));
                attempt.SetValue("Phase", "STARTING");
                attempt.SetValue("AppPid", app.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                attempt.SetValue("AppStamp", SelfUpgrade.ProcessStamp(app));
                attempt.SetValue("WorkerPid", self.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                attempt.SetValue("WorkerStamp", SelfUpgrade.ProcessStamp(self));
                attempt.Flush();
                try
                {
                    PrepareInstaller(source, folder, file, digest, target);
                    using (var child = Process.Start(new ProcessStartInfo(file,
                        "/HANDOFF=" + id.ToString("N") + " /LAUNCH=" + launch.ToString("N") + " /SILENT /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS" +
                        " /LOG=\"" + Path.Combine(folder, "upgrade.log") + "\"")
                    { WorkingDirectory = folder, UseShellExecute = true }))
                    {
                        if (child == null) throw new UpdateException("SELF_LAUNCH_FAILED");
                    }
                    return 0;
                }
                catch (Exception error) when (!(error is OutOfMemoryException))
                {
                    attempt.SetValue("Phase", "ABORTED");
                    attempt.Flush();
                    return 1;
                }
            }
        }

        private static void PrepareInstaller(string source, string folder, string staged, string digest, string target)
        {
            using var directories = new WindowsFileLease(folder);
            bool exists = File.Exists(staged);
            if (exists)
            {
                try
                {
                    VerifyInstaller(staged, digest, target);
                    return;
                }
                catch (UpdateException error) when (error.Code is "SELF_PACKAGE_INVALID" or "SELF_PACKAGE_CHANGED") { }
            }

            // Only replace the prior copy after the selected source has passed every check in the protected directory.
            string fresh = FileSafety.Member(folder, "stage-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                SelfUpgrade.CopyPackage(source, fresh);
                VerifyInstaller(fresh, digest, target);
                if (exists) File.Replace(fresh, staged, null);
                else File.Move(fresh, staged);
            }
            finally { File.Delete(fresh); }
        }

        private static void VerifyInstaller(string path, string digest, string target)
        {
            SelfUpgrade.CheckPackage(path, digest, out var version);
            if (version != target) throw new UpdateException("SELF_PACKAGE_CHANGED");
        }
    }
}
