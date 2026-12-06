#nullable enable
using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NPDownloader.Core
{
    [Flags]
    internal enum SchoolAccessDeviceTarget
    {
        None = 0,
        NpeDuTools = 1,
        Banjian = 2
    }

    internal sealed class SchoolAccessProvisioningException : IOException
    {
        internal SchoolAccessProvisioningException(int exitCode, string message) : base(message)
        { ExitCode = exitCode; }
        internal int ExitCode { get; }
    }

    /// <summary>
    /// Writes the fixed device-level school preset that NPEduTools and Banjian read during their
    /// first-run/login flow. The target paths are always derived from the requested product; a
    /// caller can never supply an arbitrary path.
    /// </summary>
    internal static class SchoolAccessDevicePresetWriter
    {
        internal const int UsageExitCode = 2;
        internal const int HttpExitCode = 4;
        internal const string FileName = "school-access-v1.json";
        internal const string NpeDuToolsFolder = "NPEduTools";
        internal const string BanjianFolder = "Banjian";
        internal const string ProvisioningFolder = "Provisioning";

        private static readonly SecurityIdentifier Administrators =
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier SystemUser =
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier Users =
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        internal static bool TryParseTargets(string? value, out SchoolAccessDeviceTarget targets)
        {
            targets = SchoolAccessDeviceTarget.None;
            if (string.IsNullOrWhiteSpace(value)) return false;
            foreach (string part in value!.Split(','))
            {
                string name = part.Trim();
                if (name.Equals("npedutools", StringComparison.OrdinalIgnoreCase))
                    targets |= SchoolAccessDeviceTarget.NpeDuTools;
                else if (name.Equals("banjian", StringComparison.OrdinalIgnoreCase))
                    targets |= SchoolAccessDeviceTarget.Banjian;
                else
                    return false;
            }
            return targets != SchoolAccessDeviceTarget.None;
        }

        /// <param name="requireProtectedRoot">
        /// Production callers pass the real ProgramData directory and require every ancestor to be
        /// protected. Tests may pass a private temporary directory while still creating and
        /// verifying the protected two-level product directory below it.
        /// </param>
        internal static void Write(SchoolAccessDraft draft, SchoolAccessDeviceTarget targets, string programDataRoot,
            bool requireProtectedRoot = true)
        {
            if (targets == SchoolAccessDeviceTarget.None)
                throw new SchoolAccessProvisioningException(UsageExitCode, "未指定设备级预设目标。");
            if ((targets & SchoolAccessDeviceTarget.Banjian) != 0 && !SchoolAccessPreset.IsHttps(draft))
                throw new SchoolAccessProvisioningException(HttpExitCode,
                    "Banjian 设备级预设仅支持 HTTPS 地址。");

            byte[] bytes = SchoolAccessPreset.SerializeCanonical(draft);
            string root = Path.GetFullPath(programDataRoot);
            if (!Directory.Exists(root)) throw new IOException("设备级预设的 ProgramData 目录不存在。");
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("设备级预设的 ProgramData 目录不可信。");
            if (requireProtectedRoot && !WindowsInstallAccess.IsProtectedDirectory(root))
                throw new IOException("设备级预设的 ProgramData 目录未受保护。");

            if ((targets & SchoolAccessDeviceTarget.NpeDuTools) != 0)
                WriteTarget(root, NpeDuToolsFolder, bytes, requireProtectedRoot);
            if ((targets & SchoolAccessDeviceTarget.Banjian) != 0)
                WriteTarget(root, BanjianFolder, bytes, requireProtectedRoot);
        }

        private static void WriteTarget(string root, string productFolder, byte[] bytes, bool requireProtectedRoot)
        {
            string product = Path.Combine(root, productFolder);
            EnsureProtectedDirectory(product, requireProtectedRoot);
            string provisioning = Path.Combine(product, ProvisioningFolder);
            EnsureProtectedDirectory(provisioning, requireProtectedRoot);
            WriteAtomic(Path.Combine(provisioning, FileName), bytes, requireProtectedRoot);
        }

        private static void EnsureProtectedDirectory(string path, bool requireProtectedRoot)
        {
            if (Directory.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("设备级预设目录是重解析点。");
                if (!WindowsInstallAccess.IsProtectedLeaf(path, directory: true))
                    throw new IOException("设备级预设目录未受保护。");
                if (requireProtectedRoot && !WindowsInstallAccess.IsProtectedDirectory(path))
                    throw new IOException("设备级预设目录的上级目录未受保护。");
                return;
            }
            if (File.Exists(path)) throw new IOException("设备级预设目录的位置已被文件占用。");
            Directory.CreateDirectory(path, ProtectedDirectorySecurity());
            if (!WindowsInstallAccess.IsProtectedLeaf(path, directory: true))
                throw new IOException("设备级预设目录未受保护。");
            if (requireProtectedRoot && !WindowsInstallAccess.IsProtectedDirectory(path))
                throw new IOException("设备级预设目录的上级目录未受保护。");
        }

        private static void WriteAtomic(string path, byte[] bytes, bool requireProtectedRoot)
        {
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("设备级预设文件是重解析点。");
                bool safe = requireProtectedRoot
                    ? WindowsInstallAccess.IsProtectedFile(path)
                    : WindowsInstallAccess.IsProtectedLeaf(path, directory: false);
                if (!safe) throw new IOException("设备级预设文件未受保护。");
            }
            else if (Directory.Exists(path))
            {
                throw new IOException("设备级预设文件的位置已被目录占用。");
            }

            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            bool created = false;
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.WriteThrough))
                {
                    created = true;
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                File.SetAccessControl(temporary, ProtectedFileSecurity());
                // .NET Framework's File.Move has no overwrite overload. Replace an existing
                // preset in place, otherwise publish the newly created file with Move.
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                created = false;
            }
            finally
            {
                if (created)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
        }

        private static DirectorySecurity ProtectedDirectorySecurity()
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(Administrators);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl,
                inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(SystemUser, FileSystemRights.FullControl,
                inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute,
                inherit, PropagationFlags.None, AccessControlType.Allow));
            return security;
        }

        private static FileSecurity ProtectedFileSecurity()
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(Administrators);
            security.AddAccessRule(new FileSystemAccessRule(Administrators, FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(SystemUser, FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute,
                AccessControlType.Allow));
            return security;
        }
    }
}
