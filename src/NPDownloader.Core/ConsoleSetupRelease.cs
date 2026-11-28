#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace NPDownloader.Core
{
    public sealed class ConsoleSetupRelease
    {
        private ConsoleSetupRelease(string version, Version fileVersion, string fileName, int size, string hash, string appHash)
        {
            Version = version;
            FileVersion = fileVersion;
            FileName = fileName;
            Size = size;
            Hash = hash;
            AppHash = appHash;
        }

        public string Version { get; }
        public Version FileVersion { get; }
        internal string FileName { get; }
        internal int Size { get; }
        internal string Hash { get; }
        internal string AppHash { get; }

        internal static ConsoleSetupRelease Verify(byte[] manifest, byte[] signature, string? publisherKey)
        {
            if (string.IsNullOrWhiteSpace(publisherKey)) throw new UpdateException("CONSOLE_SIGNER_MISSING");
            using (var key = new RSACryptoServiceProvider())
            {
                key.PersistKeyInCsp = false;
                key.FromXmlString(publisherKey);
                if (key.KeySize < 2048 || signature.Length != key.KeySize / 8 || !key.VerifyData(manifest, "SHA256", signature))
                    throw new UpdateException("CONSOLE_SIGNATURE_INVALID");
            }

            Dictionary<string, object>? fields;
            try
            {
                fields = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 4 }
                    .Deserialize<Dictionary<string, object>>(FileSafety.Utf8.GetString(manifest));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { throw new UpdateException("CONSOLE_MANIFEST_INVALID"); }
            object? Field(string name) => fields is not null && fields.TryGetValue(name, out var value) ? value : null;
            if (Field("schemaVersion") is not 1 || Field("product") is not "NPEduConsole" ||
                Field("kind") is not "inno-setup" || Field("platform") is not "win-x64" ||
                Field("fileVersion") is not string fileVersionText || !FileSafety.ValidVersion(fileVersionText) ||
                Field("version") is not string version || !DisplayMatches(version, new Version(fileVersionText)) ||
                Field("fileName") is not string fileName || fileName != $"NPEduConsole-{version}-win-x64-setup.exe" ||
                Field("sizeBytes") is not int size || size is < 1 or > 256 * 1024 * 1024 ||
                Field("sha256") is not string hash || !FileSafety.ValidHash(hash) ||
                Field("appSha256") is not string appHash || !FileSafety.ValidHash(appHash))
                throw new UpdateException("CONSOLE_MANIFEST_INVALID");
            return new ConsoleSetupRelease(version, new Version(fileVersionText), fileName, size, hash, appHash);
        }

        internal static Version ReadFileVersion(string executable)
        {
            var info = FileVersionInfo.GetVersionInfo(executable);
            if (string.IsNullOrEmpty(info.FileVersion)) throw new UpdateException("CONSOLE_MANIFEST_INVALID");
            return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart);
        }

        internal static bool DisplayMatches(string? display, Version version)
        {
            if (display is null || display.Length > 64 || !Regex.IsMatch(display,
                @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?\z", RegexOptions.CultureInvariant))
                return false;
            int suffix = display.IndexOf('-');
            return (suffix < 0 ? display : display.Substring(0, suffix)) == version.ToString(3) &&
                (suffix < 0 ? version.Revision == ushort.MaxValue : version.Revision > 0 && version.Revision < ushort.MaxValue);
        }
    }

    public sealed class ConsoleSetupListing(ConsoleSetupRelease? release, string? problem)
    {
        public ConsoleSetupRelease? Release { get; } = release;
        public string? Problem { get; } = problem;
    }

    public sealed class ConsoleInstallProgress(string stage, int? percent = null)
    {
        public string Stage { get; } = stage;
        public int? Percent { get; } = percent;
    }

    public sealed class ConsoleInstallResult(string message, bool succeeded = false)
    {
        public string Message { get; } = message;
        public bool Succeeded { get; } = succeeded;
    }

    public sealed class ConsoleInstallState(string state, string? version, Version? fileVersion, string? problem, bool pending,
        string? pendingAction = null)
    {
        public string State { get; } = state;
        public string? Version { get; } = version;
        public Version? FileVersion { get; } = fileVersion;
        public string? Problem { get; } = problem;
        public bool Pending { get; } = pending;
        public string? PendingAction { get; } = pendingAction;
    }
}
