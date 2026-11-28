using System;
using System.IO;

namespace NPDownloader.App
{
    internal enum SoftwareUse { Classroom, Administrator }

    internal static class SoftwareUsePreference
    {
        internal static string? UserFile()
        {
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return profile.Length == 0 ? null : Path.Combine(profile, "NPDownloader", "software-use-v1.txt");
        }

        internal static SoftwareUse? Read(string? path)
        {
            try
            {
                if (path is null || new FileInfo(path).Length is < 1 or > 24) return null;
                return File.ReadAllText(path) switch
                {
                    "classroom" => SoftwareUse.Classroom,
                    "administrator" => SoftwareUse.Administrator,
                    _ => null
                };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { return null; }
        }

        internal static bool Save(string? path, SoftwareUse use)
        {
            if (path is null) return false;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(temporary, use == SoftwareUse.Classroom ? "classroom" : "administrator");
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                try { File.Delete(temporary); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                return false;
            }
        }
    }
}
