#nullable enable
using System;
using System.IO;
using System.Web.Script.Serialization;
using System.Collections.Generic;

namespace NPDownloader.Core
{
    internal sealed class OfflineToolsRelease
    {
        internal const string ArchiveName = "NPEduTools.npupdate.zip";
        internal const string ManifestName = "tools-release.json";
        internal string Path { get; }
        internal string Version { get; }
        internal string Hash { get; }
        internal long Bytes { get; }

        private OfflineToolsRelease(string path, string version, string hash, long bytes)
        { Path = path; Version = version; Hash = hash; Bytes = bytes; }

        internal static OfflineToolsRelease? Read(string? root)
        {
            if (root is null) return null;
            try
            {
                var path = FileSafety.Member(root, ArchiveName);
                byte[] metadata = ReadManifest(root, ManifestName);
                var fields = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 6 }
                    .Deserialize<Dictionary<string, object>>(FileSafety.Utf8.GetString(metadata));
                if (fields is null || !fields.TryGetValue("schemaVersion", out var schema) || schema is not 1 ||
                    !fields.TryGetValue("version", out var v) || v is not string version || !FileSafety.ValidVersion(version) ||
                    !fields.TryGetValue("sha256", out var h) || h is not string hash || !FileSafety.ValidHash(hash) ||
                    !fields.TryGetValue("sizeBytes", out var b) || b is not (int or long))
                    return null;
                long bytes = Convert.ToInt64(b);
                if (bytes < 1 || bytes > 4L * 1024 * 1024 * 1024 || new FileInfo(path).Length != bytes) return null;
                return new(path, version, hash.ToLowerInvariant(), bytes);
            }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error) || error is ArgumentException or InvalidOperationException)
            { return null; }
        }

        internal static byte[] ReadManifest(string root, string name)
        {
            using var directories = new WindowsFileLease(root);
            using var input = new FileStream(FileSafety.Member(root, name), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is < 1 or > 16384) throw new UpdateException("INVALID_MANIFEST");
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            return buffer.ToArray();
        }
    }
}
