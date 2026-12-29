using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NPDownloader.Core
{
    public sealed class PackageVerifier
    {
        internal const int ManifestLimit = 32 * 1024 * 1024;
        private readonly RSAParameters _publicKey;

        public PackageVerifier(string trustedPublicKeyXml)
        {
            // Release keys are supplied by the runner build, never by a downloaded package.
            if (string.IsNullOrWhiteSpace(trustedPublicKeyXml) || trustedPublicKeyXml.Length > 16384)
                throw new UpdateException("UNTRUSTED_PACKAGE");
            try
            {
                using (var reader = XmlReader.Create(new StringReader(trustedPublicKeyXml),
                    new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                {
                    var key = XElement.Load(reader);
                    if (key.Name != "RSAKeyValue" || key.Elements().Count() != 2) throw new UpdateException("UNTRUSTED_PACKAGE");
                    _publicKey = new RSAParameters { Modulus = Convert.FromBase64String((string)key.Element("Modulus") ?? ""),
                        Exponent = Convert.FromBase64String((string)key.Element("Exponent") ?? "") };
                    if (_publicKey.Modulus.Length < 384 || _publicKey.Modulus.Length > 1024 ||
                        !_publicKey.Exponent.SequenceEqual(new byte[] { 1, 0, 1 })) throw new UpdateException("UNTRUSTED_PACKAGE");
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is XmlException) { throw new UpdateException("UNTRUSTED_PACKAGE"); }
        }

        public VerifiedRelease Verify(string directory)
        {
            var root = FileSafety.DirectoryPath(directory);
            string identity = VerifyMetadata(root, out var lines);
            string installer = FileSafety.Member(root, "setup.exe");
            var file = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (file.Length == 0 || file.Length > 4L * 1024 * 1024 * 1024 || FileSafety.Hash(file) != lines[4])
                    throw new UpdateException("INVALID_PACKAGE");
                return new VerifiedRelease(installer, file, lines[3], lines[5], identity);
            }
            catch { file.Dispose(); throw; }
        }
        internal bool VerifySignature(byte[] manifest, byte[] signature)
        {
            if (manifest is null || signature is null || signature.Length != _publicKey.Modulus.Length) return false;
            using (var rsa = new RSACryptoServiceProvider(new CspParameters(24) { Flags = CspProviderFlags.CreateEphemeralKey }))
            {
                rsa.ImportParameters(_publicKey);
                return rsa.VerifyData(manifest, "SHA256", signature);
            }
        }

        internal string VerifyMetadata(string root, out string[] lines)
        {
            var manifest = FileSafety.Read(FileSafety.Member(root, "release.manifest"), 2048);
            var signature = FileSafety.Read(FileSafety.Member(root, "release.sig"), 1024);
            if (!VerifySignature(manifest, signature)) throw new UpdateException("UNTRUSTED_PACKAGE");
            try { lines = FileSafety.Utf8.GetString(manifest).Split('\n'); }
            catch (DecoderFallbackException) { throw new UpdateException("INVALID_PACKAGE"); }
            if (lines.Length != 7 || lines[0] != "NPDownloader-release-v1" || lines[1] != "NPEduTools" ||
                lines[2] != "win-x64" || !FileSafety.ValidVersion(lines[3]) || !FileSafety.ValidHash(lines[4]) ||
                !FileSafety.ValidHash(lines[5]) || lines[4] != lines[4].ToLowerInvariant() ||
                lines[5] != lines[5].ToLowerInvariant() || lines[6] != "") throw new UpdateException("INVALID_PACKAGE");
            using (var bytes = new MemoryStream(manifest, false)) return FileSafety.Hash(bytes);
        }

        public bool VerifyInstalled(InnoInstallation installed, VerifiedRelease release)
        {
            return release != null && VerifyInstalledFiles(installed, release.Version, release.PackageManifestSha256);
        }
        internal bool VerifyPreparedBaseline(string directory, string identity, InnoInstallation installed)
        {
            return VerifyMetadata(directory, out var lines) == identity && VerifyInstalledFiles(installed, lines[3], lines[5]);
        }
        internal static bool VerifyInstalledFiles(InnoInstallation installed, string version, string manifestHash) =>
            VerifyInstalledFiles(installed, version, manifestHash, out _);

        internal static bool VerifyInstalledFiles(InnoInstallation installed, string version, string manifestHash,
            out string failedFile)
        {
            failedFile = "package-manifest.json";
            if (installed == null || installed.Version != version) return false;
            try
            {
                var bytes = FileSafety.Read(FileSafety.Member(installed.Root, failedFile), ManifestLimit);
                var entries = ParseManifest(bytes, manifestHash);
                foreach (var entry in entries)
                {
                    string path = FileSafety.Member(installed.Root, entry.path);
                    failedFile = Path.GetFileName(path);
                    if (!Matches(path, entry)) return false;
                }
                failedFile = null;
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is UpdateException ||
                e is SerializationException || e is XmlException) { return false; }
        }

        [DataContract] private sealed class InstalledManifest
        {
            [DataMember(IsRequired = true)] public string packageId { get; set; }
            [DataMember(IsRequired = true)] public string version { get; set; }
            [DataMember(IsRequired = true)] public string rid { get; set; }
            [DataMember(IsRequired = true)] public bool selfContained { get; set; }
            [DataMember(IsRequired = true)] public Entry[] files { get; set; }
        }
        [DataContract] internal sealed class Entry
        {
            [DataMember(IsRequired = true)] public string path { get; set; }
            [DataMember(IsRequired = true)] public long length { get; set; }
            [DataMember(IsRequired = true)] public string sha256 { get; set; }
        }

        internal static Entry[] ParseManifest(byte[] bytes, string manifestHash)
        {
            using (var stream = new MemoryStream(bytes, false))
            {
                if (FileSafety.Hash(stream) != manifestHash) throw new UpdateException("INVALID_PACKAGE");
                stream.Position = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
                var model = (InstalledManifest)new DataContractJsonSerializer(typeof(InstalledManifest)).ReadObject(stream);
                if (model == null || !model.selfContained || model.rid != "win-x64" || string.IsNullOrWhiteSpace(model.version) ||
                    model.packageId != "NPEduTools-" + model.version || model.files == null || model.files.Length > 100000)
                    throw new UpdateException("INVALID_PACKAGE");
                var names = new HashSet<string>(FileSafety.Names);
                foreach (var item in model.files)
                    if (item == null || item.length < 0 || !FileSafety.ValidHash(item.sha256) || !names.Add(item.path))
                        throw new UpdateException("INVALID_PACKAGE");
                if (!names.Contains("app/NPEduTools.App.exe") || !names.Contains("app/Host/NPEduTools.Host.exe"))
                    throw new UpdateException("INVALID_PACKAGE");
                return model.files;
            }
        }

        internal static bool Matches(string path, Entry entry)
        {
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                return stream.Length == entry.length && string.Equals(FileSafety.Hash(stream), entry.sha256, StringComparison.OrdinalIgnoreCase);
        }
    }
}
