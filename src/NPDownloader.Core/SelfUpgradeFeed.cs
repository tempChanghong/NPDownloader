#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace NPDownloader.Core
{
    internal sealed class SelfUpgradeFeed
    {
        private const int ManifestLimit = 16384;
        private const int PayloadLimit = 4096;
        private static readonly TimeSpan MaximumValidity = TimeSpan.FromDays(31);
        private readonly Uri _manifest;
        private readonly string _publisher;
        private readonly string _stateDirectory;
        private readonly Func<HttpMessageHandler> _transport;
        private readonly Func<DateTimeOffset> _clock;
        private readonly CloudRequestPolicy _requests;
        private readonly CloudCheck<Release?> _checks = new();
        private readonly object _ledgerGate = new();

        internal SelfUpgradeFeed(Uri manifest, string publisher, string stateDirectory,
            Func<HttpMessageHandler>? transport = null, Func<DateTimeOffset>? clock = null,
            CloudRequestPolicy? requests = null)
        {
            if (!ReleaseSource.AllowedUrl(manifest) || manifest.Query.Length != 0 ||
                !manifest.AbsolutePath.EndsWith("/stable/latest.json", StringComparison.Ordinal))
                throw new ArgumentException("Expected a fixed HTTPS stable manifest.", nameof(manifest));
            _manifest = manifest;
            _publisher = publisher;
            _stateDirectory = stateDirectory;
            _transport = transport ?? (() => new HttpClientHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
            });
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _requests = requests ?? new CloudRequestPolicy();
        }

        internal Task<Release?> ReadAsync(CancellationToken token) => _checks.ReadAsync(ReadFreshAsync, token);

        private async Task<Release?> ReadFreshAsync(CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var client = CreateClient();
            using var response = await GetAsync(client, _manifest, timeout.Token).ConfigureAwait(false);
            if (IsMissing(response)) return null;
            if (response.StatusCode != HttpStatusCode.OK) throw new UpdateException("SELF_CLOUD_UNAVAILABLE");
            byte[] body = await ReadManifestAsync(response, timeout.Token).ConfigureAwait(false);
            var manifest = Verify(body, _publisher, _clock());
            lock (_ledgerGate)
            {
                timeout.Token.ThrowIfCancellationRequested();
                Remember(manifest);
            }
            return manifest.Release;
        }

        internal async Task<Release> RequireCurrentAsync(Release expected, CancellationToken token)
        {
            Release? current = await ReadFreshAsync(token).ConfigureAwait(false);
            if (current == null || !current.SameAsset(expected)) throw new UpdateException("SELF_CLOUD_CHANGED");
            return current;
        }

        internal async Task DownloadAsync(Release expected, string path, IProgress<int> progress, CancellationToken token)
        {
            var release = await RequireCurrentAsync(expected, token).ConfigureAwait(false);
            var url = new Uri(_manifest, release.ObjectKey);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            using var client = CreateClient();
            using var response = await GetAsync(client, url, timeout.Token).ConfigureAwait(false);
            if (IsMissing(response)) throw new UpdateException("SELF_CLOUD_CHANGED");
            if (response.StatusCode != HttpStatusCode.OK) throw new UpdateException("SELF_CLOUD_UNAVAILABLE");
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new UpdateException("SELF_CLOUD_PACKAGE");
            using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var directories = new WindowsFileLease(Path.GetDirectoryName(path));
            string partial = path + ".partial";
            FileSafety.NoLinks(partial);
            bool created = false;
            try
            {
                using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    created = true;
                    await VerifiedDownload.CopyAsync(input, output, release.Size, release.Hash, progress, timeout.Token).ConfigureAwait(false);
                    timeout.Token.ThrowIfCancellationRequested();
                }
                WindowsFileLease.MarkInternetDownload(partial);
                timeout.Token.ThrowIfCancellationRequested();
                File.Move(partial, path);
            }
            catch
            {
                if (created) File.Delete(partial);
                throw;
            }
        }

        private HttpClient CreateClient() => new HttpClient(_transport()) { Timeout = Timeout.InfiniteTimeSpan };

        private async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri address, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            var response = await _requests.SendAsync(client, request, token).ConfigureAwait(false);
            if (response.RequestMessage?.RequestUri != address)
            {
                response.Dispose();
                throw new UpdateException("SELF_CLOUD_UNAVAILABLE");
            }
            return response;
        }

        private static bool IsMissing(HttpResponseMessage response) =>
            response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;

        private static async Task<byte[]> ReadManifestAsync(HttpResponseMessage response, CancellationToken token)
        {
            if (response.Content.Headers.ContentLength > ManifestLimit)
                throw new UpdateException("SELF_CLOUD_MANIFEST");
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var cancel = token.Register(stream.Dispose);
            using var result = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                int count = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (count == 0) return result.ToArray();
                if (result.Length + count > ManifestLimit) throw new UpdateException("SELF_CLOUD_MANIFEST");
                result.Write(buffer, 0, count);
            }
        }

        private static SignedManifest Verify(byte[] body, string publisher, DateTimeOffset now)
        {
            var envelope = Parse(body, ManifestLimit);
            byte[] payload = Decode(envelope, "payload", PayloadLimit);
            byte[] signature = Decode(envelope, "signature", 1024);
            try
            {
                using var key = new RSACryptoServiceProvider { PersistKeyInCsp = false };
                key.FromXmlString(publisher);
                if (key.KeySize is < 3072 or > 8192 || signature.Length != key.KeySize / 8 ||
                    !key.VerifyData(payload, "SHA256", signature))
                    throw new UpdateException("SELF_CLOUD_SIGNATURE");
            }
            catch (CryptographicException) { throw new UpdateException("SELF_CLOUD_SIGNATURE"); }

            var fields = Parse(payload, PayloadLimit);
            object? Field(string name) => fields.TryGetValue(name, out var value) ? value : null;
            if (Field("schemaVersion") is not 1 || Field("product") is not "NPDownloader" ||
                Field("kind") is not "self-upgrade" || Field("platform") is not "win-x64" ||
                Field("channel") is not "stable" || Field("revision") is not int revision || revision <= 0 ||
                !ReadUtc(Field("issuedAt"), out var issued) || !ReadUtc(Field("expiresAt"), out var expires) ||
                expires <= issued || expires - issued > MaximumValidity)
                throw new UpdateException("SELF_CLOUD_MANIFEST");
            if (issued > now.AddMinutes(5) || expires <= now) throw new UpdateException("SELF_CLOUD_EXPIRED");

            using var bytes = new MemoryStream(payload);
            string fingerprint = FileSafety.Hash(bytes);
            if (Field("state") is "withdrawn")
            {
                if (fields.Count != 9) throw new UpdateException("SELF_CLOUD_MANIFEST");
                return new SignedManifest(revision, fingerprint, null);
            }
            if (fields.Count != 13 || Field("state") is not "available" ||
                Field("version") is not string version || !FileSafety.ValidVersion(version) ||
                Field("objectKey") is not string objectKey || objectKey != $"releases/{version}/NPDownloader-{version}-win-x64-upgrade.exe" ||
                Field("sizeBytes") is not int size || size <= 0 || size > SelfUpgrade.MaxSize ||
                Field("sha256") is not string hash || !FileSafety.ValidHash(hash))
                throw new UpdateException("SELF_CLOUD_MANIFEST");
            return new SignedManifest(revision, fingerprint, new Release(version, objectKey, size, hash.ToLowerInvariant()));
        }

        private void Remember(SignedManifest current)
        {
            Directory.CreateDirectory(_stateDirectory);
            using var directories = new WindowsFileLease(_stateDirectory);
            string ledger = FileSafety.Member(_stateDirectory, "cloud-feed.txt");
            using var gate = new FileStream(FileSafety.Member(_stateDirectory, "cloud-feed.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            string version = current.Release?.Version ?? "-";
            string hash = current.Release?.Hash ?? "-";
            if (File.Exists(ledger))
            {
                var prior = FileSafety.Utf8.GetString(FileSafety.Read(ledger, 280)).Split('|');
                if (prior.Length != 4 || !int.TryParse(prior[0], NumberStyles.None, CultureInfo.InvariantCulture, out int revision) ||
                    revision <= 0 || !FileSafety.ValidHash(prior[1]) ||
                    !(prior[2] == "-" && prior[3] == "-" || FileSafety.ValidVersion(prior[2]) && FileSafety.ValidHash(prior[3])))
                    throw new UpdateException("SELF_CLOUD_MANIFEST");
                if (current.Revision < revision || (current.Revision == revision && prior[1] != current.Fingerprint))
                    throw new UpdateException("SELF_CLOUD_REPLAY");
                if (current.Revision == revision) return;
                if (current.Release != null && prior[2] != "-" &&
                    (Version.Parse(version) < Version.Parse(prior[2]) || (version == prior[2] && hash != prior[3])))
                    throw new UpdateException("SELF_CLOUD_REPLAY");
                if (current.Release == null)
                {
                    version = prior[2];
                    hash = prior[3];
                }
            }
            FileSafety.Write(ledger, FileSafety.Utf8.GetBytes(string.Join("|",
                current.Revision.ToString(CultureInfo.InvariantCulture), current.Fingerprint, version, hash)));
        }

        private static Dictionary<string, object> Parse(byte[] bytes, int limit)
        {
            try
            {
                return new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 4 }
                    .Deserialize<Dictionary<string, object>>(FileSafety.Utf8.GetString(bytes))
                    ?? throw new UpdateException("SELF_CLOUD_MANIFEST");
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { throw new UpdateException("SELF_CLOUD_MANIFEST"); }
        }

        private static byte[] Decode(Dictionary<string, object> values, string field, int limit)
        {
            if (!values.TryGetValue(field, out var value) || value is not string text)
                throw new UpdateException("SELF_CLOUD_MANIFEST");
            try
            {
                byte[] bytes = Convert.FromBase64String(text);
                if (bytes.Length <= 0 || bytes.Length > limit) throw new UpdateException("SELF_CLOUD_MANIFEST");
                return bytes;
            }
            catch (FormatException) { throw new UpdateException("SELF_CLOUD_MANIFEST"); }
        }

        private static bool ReadUtc(object? value, out DateTimeOffset date)
        {
            date = default;
            return value is string text && DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss'Z'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date);
        }

        private sealed class SignedManifest(int revision, string fingerprint, Release? release)
        {
            internal int Revision { get; } = revision;
            internal string Fingerprint { get; } = fingerprint;
            internal Release? Release { get; } = release;
        }

        internal sealed class Release(string version, string objectKey, int size, string hash)
        {
            internal string Version { get; } = version;
            internal string ObjectKey { get; } = objectKey;
            internal int Size { get; } = size;
            internal string Hash { get; } = hash;
            internal string FileName => Path.GetFileName(ObjectKey);
            internal bool SameAsset(Release other) =>
                Version == other.Version && ObjectKey == other.ObjectKey && Size == other.Size && Hash == other.Hash;
        }
    }
}
