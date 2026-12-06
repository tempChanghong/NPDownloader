using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NPDownloader.Core
{
    public static class WindowsInstallAccess
    {
        private static readonly SecurityIdentifier Administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier SystemUser = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        private const FileSystemRights GenericAll = (FileSystemRights)0x10000000;
        private const FileSystemRights GenericWrite = (FileSystemRights)0x40000000;

        public static bool IsProtectedFile(string path)
        {
            var file = new FileInfo(path);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                Protected(file.GetAccessControl(), true) && IsProtectedDirectory(file.DirectoryName);
        }

        // Callers that already verified the ancestor chain (for example a private test root)
        // can still verify that an individual file or directory itself is administrator-only.
        internal static bool IsProtectedLeaf(string path, bool directory)
        {
            FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            FileSystemSecurity security = directory
                ? (FileSystemSecurity)((DirectoryInfo)info).GetAccessControl()
                : (FileSystemSecurity)((FileInfo)info).GetAccessControl();
            return Protected(security, true);
        }

        public static bool IsProtectedDirectory(string path)
        {
            bool first = true;
            for (var folder = new DirectoryInfo(path); folder != null; folder = folder.Parent)
            {
                if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !Protected(folder.GetAccessControl(), first)) return false;
                first = false;
            }
            return true;
        }

        private static bool Protected(FileSystemSecurity security, bool checkWrite)
        {
            if (!Privileged((SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier)))) return false;
            // Creating a sibling on an ancestor (e.g. ProgramData) does not replace this child.
            var rights = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | GenericAll;
            if (checkWrite) rights |= FileSystemRights.Write | GenericWrite;
            foreach (FileSystemAccessRule ace in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (ace.AccessControlType == AccessControlType.Allow && (ace.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                    (ace.FileSystemRights & rights) != 0 && !Privileged((SecurityIdentifier)ace.IdentityReference)) return false;
            return true;
        }

        private static bool Privileged(SecurityIdentifier sid) =>
            sid != null && (sid.Equals(Administrators) || sid.Equals(SystemUser) || sid.Value == TrustedInstaller);
    }
}
