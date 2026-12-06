#nullable enable
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace NPDownloader.Core
{
    public sealed class BanjianSetupRelease
    {
        private static readonly Regex DisplayVersion = new(
            @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z", RegexOptions.CultureInvariant);

        private BanjianSetupRelease(string version, Version fileVersion, string fileName, int size, string hash,
            string appHash, string appDllHash)
        {
            Version = version;
            FileVersion = fileVersion;
            FileName = fileName;
            Size = size;
            Hash = hash;
            AppHash = appHash;
            AppDllHash = appDllHash;
        }

        public string Version { get; }
        public Version FileVersion { get; }
        public int SizeBytes => Size;
        internal string FileName { get; }
        internal int Size { get; }
        internal string Hash { get; }
        internal string AppHash { get; }
        internal string AppDllHash { get; }

        internal static string SetupFileName(string version) => $"Banjian-{version}-win-x64-setup.exe";

        internal static bool DisplayMatches(string? display, Version version) =>
            display is not null && display.Length <= 64 && DisplayVersion.IsMatch(display) &&
            display.Split('-')[0] == version.ToString(3);

        internal bool SameRelease(BanjianSetupRelease other) => Version == other.Version && FileVersion == other.FileVersion &&
            FileName == other.FileName && Size == other.Size && FileSafety.Names.Equals(Hash, other.Hash) &&
            FileSafety.Names.Equals(AppHash, other.AppHash) && FileSafety.Names.Equals(AppDllHash, other.AppDllHash);

        internal static BanjianSetupRelease Verify(byte[] manifest, byte[] signature, string? publisherKey)
        {
            if (string.IsNullOrWhiteSpace(publisherKey)) throw new UpdateException("BANJIAN_SIGNER_MISSING");
            using (var key = new RSACryptoServiceProvider())
            {
                key.PersistKeyInCsp = false;
                key.FromXmlString(publisherKey);
                if (key.KeySize < 2048 || signature.Length != key.KeySize / 8 || !key.VerifyData(manifest, "SHA256", signature))
                    throw new UpdateException("BANJIAN_SIGNATURE_INVALID");
            }

            Dictionary<string, object>? fields;
            try
            {
                fields = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 4 }
                    .Deserialize<Dictionary<string, object>>(FileSafety.Utf8.GetString(manifest));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { throw new UpdateException("BANJIAN_MANIFEST_INVALID"); }
            object? Field(string name) => fields is not null && fields.TryGetValue(name, out var value) ? value : null;
            if (Field("schemaVersion") is not 1 || Field("product") is not "Banjian" ||
                Field("kind") is not "inno-setup" || Field("platform") is not "win-x64" ||
                Field("fileVersion") is not string fileVersion || !FileSafety.ValidVersion(fileVersion) ||
                Field("version") is not string version || !DisplayMatches(version, new Version(fileVersion)) ||
                Field("fileName") is not string fileName || fileName != SetupFileName(version) ||
                Field("sizeBytes") is not int size || size is < 1 or > 256 * 1024 * 1024 ||
                Field("sha256") is not string hash || !FileSafety.ValidHash(hash) ||
                Field("appSha256") is not string appHash || !FileSafety.ValidHash(appHash) ||
                Field("appDllSha256") is not string appDllHash || !FileSafety.ValidHash(appDllHash))
                throw new UpdateException("BANJIAN_MANIFEST_INVALID");
            return new(version, new Version(fileVersion), fileName, size, hash, appHash, appDllHash);
        }
    }

    public sealed class BanjianSetupListing(BanjianSetupRelease? release, string? problem)
    {
        public BanjianSetupRelease? Release { get; } = release;
        public string? Problem { get; } = problem;
    }

    public sealed class BanjianInstallProgress(string stage, int? percent = null)
    {
        public string Stage { get; } = stage;
        public int? Percent { get; } = percent;
    }

    public sealed class BanjianInstallResult(string message, bool succeeded = false, bool pending = false,
        bool unverified = false, string? setupLogPath = null)
    {
        public string Message { get; } = message;
        public bool Succeeded { get; } = succeeded;
        public bool Pending { get; } = pending;
        public bool Unverified { get; } = unverified;
        public string? SetupLogPath { get; } = setupLogPath;
        public bool CanCloseUnverified => Pending && Unverified;
    }

    public sealed class BanjianInstallState(string state, string? version, Version? fileVersion, string? problem, bool pending,
        bool unverified = false, string? setupLogPath = null)
    {
        public string State { get; } = state;
        public string? Version { get; } = version;
        public Version? FileVersion { get; } = fileVersion;
        public string? Problem { get; } = problem;
        public bool Pending { get; } = pending;
        public bool Unverified { get; } = unverified;
        public string? SetupLogPath { get; } = setupLogPath;
        public bool CanCloseUnverified => Pending && Unverified;
        public string? UnverifiedMessage => Unverified
            ? "未核实：安装程序已退出，但本机未确认目标版本。安装日志会保留。"
            : null;
    }
}
