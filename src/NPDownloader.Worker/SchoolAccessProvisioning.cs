#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using NPDownloader.Core;

namespace NPDownloader.Worker
{
    /// <summary>
    /// Elevated handoff used for one or both device-level school presets. The main process starts
    /// this worker once with --targets npedutools,banjian so a dual delivery still shows a single
    /// UAC prompt.
    /// </summary>
    internal static class SchoolAccessProvisioning
    {
        internal const int Success = 0;
        internal const int Failure = 1;
        internal const int Usage = 2;
        internal const int HttpNotApplicable = 4;

        internal static int Run(string[] args) => Run(args, null);

        /// <param name="programDataRoot">
        /// Non-null only from tests; production always resolves the real ProgramData directory and
        /// requires the elevated worker to be running from the protected install directory.
        /// </param>
        internal static int Run(string[] args, string? programDataRoot)
        {
            try
            {
                if (args.Length != 4 || args[0] != "--provision-school-access" || args[2] != "--targets" ||
                    string.IsNullOrEmpty(args[1]) ||
                    !SchoolAccessDevicePresetWriter.TryParseTargets(args[3], out var targets))
                    return Usage;
                if (programDataRoot is null && !ElevatedFromProtectedHome()) return Failure;

                var draft = SchoolAccessPreset.DecodeEnvelope(args[1]);
                if ((targets & SchoolAccessDeviceTarget.Banjian) != 0 && !SchoolAccessPreset.IsHttps(draft))
                    return HttpNotApplicable;

                string root = programDataRoot ??
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                if (string.IsNullOrWhiteSpace(root)) return Failure;
                SchoolAccessDevicePresetWriter.Write(draft, targets, root, requireProtectedRoot: programDataRoot is null);
                return Success;
            }
            catch (SchoolAccessProvisioningException error) { return error.ExitCode; }
            catch (Exception error) when (!(error is OutOfMemoryException)) { return Failure; }
        }

        private static bool ElevatedFromProtectedHome()
        {
            if (!Environment.Is64BitProcess) return false;
            using (var identity = WindowsIdentity.GetCurrent())
            using (var self = Process.GetCurrentProcess())
            {
                var principal = new WindowsPrincipal(identity);
                if (!principal.IsInRole(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)))
                    return false;
                string expected = Path.Combine(Machine.Home, "NPDownloader.Worker.exe");
                if (!Machine.Same(self.MainModule.FileName, expected)) return false;
                Machine.RequireProtected(Machine.Home);
                return true;
            }
        }
    }
}
