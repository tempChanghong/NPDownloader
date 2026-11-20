using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NPDownloader.Core
{
    internal static class FileSafety
    {
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static readonly Regex Reserved = new Regex(@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static bool ValidVersion(string text)
        {
            if (text == null || !System.Version.TryParse(text, out var value) || value.Revision < 0 ||
                new[] { value.Major, value.Minor, value.Build, value.Revision }.Any(n => n > ushort.MaxValue)) return false;
            return text == value.ToString(4);
        }

        internal static bool SamePath(string a, string b) => Names.Equals(a, b);
        internal static string DirectoryPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Regex.IsMatch(path, @"^[A-Za-z]:[\\/]") ||
                path.Substring(2).Contains(":") || path.Any(char.IsControl)) throw new UpdateException("INVALID_PATH");
            string full = Path.GetFullPath(path).TrimEnd('\\', '/');
            if (full.Length <= 3) throw new UpdateException("INVALID_PATH");
            NoLinks(full);
            return full;
        }

        // Neither a relative manifest path nor a cache path may escape its trusted local directory via a junction.
        internal static void NoLinks(string path)
        {
            while (!string.IsNullOrEmpty(path))
            {
                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new UpdateException("INVALID_PATH");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                path = Path.GetDirectoryName(path);
            }
        }

        internal static string Member(string root, string relative)
        {
            if (string.IsNullOrWhiteSpace(relative) || relative.Length > 4096 || relative.Contains("\\") ||
                relative.Split('/').Any(s => s.Length == 0 || s.EndsWith(".", StringComparison.Ordinal) ||
                    s.EndsWith(" ", StringComparison.Ordinal) || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Reserved.IsMatch(s)))
                throw new UpdateException("INVALID_PACKAGE");
            var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new UpdateException("INVALID_PATH");
            NoLinks(path);
            return path;
        }

        internal static string Hash(Stream contents)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(contents)).Replace("-", "").ToLowerInvariant();
        }
        internal static bool ValidHash(string text) => text != null && Regex.IsMatch(text, @"\A[0-9a-fA-F]{64}\z");
        internal static byte[] Read(string path, int maxBytes)
        {
            NoLinks(path);
            using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length > maxBytes) throw new UpdateException("INVALID_PACKAGE");
                using (var reader = new BinaryReader(file)) return reader.ReadBytes((int)file.Length);
            }
        }

        internal static void Write(string path, byte[] content)
        {
            NoLinks(path);
            var tmp = path + ".new";
            NoLinks(tmp);
            using (var file = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                file.Write(content, 0, content.Length);
                file.Flush(true);
            }
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }
}
