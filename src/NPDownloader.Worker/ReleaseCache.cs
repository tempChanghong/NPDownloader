using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NPDownloader.Core;

namespace NPDownloader.Worker
{
    internal sealed class ReleaseCache
    {
        private readonly string _root;
        private readonly PackageVerifier _verifier;
        private readonly Func<HttpMessageHandler> _transport;
        internal ReleaseCache(string root, PackageVerifier verifier, Func<HttpMessageHandler> transport = null)
        {
            _root = root; _verifier = verifier;
            _transport = transport ?? (() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false });
        }

        internal async Task<string> PrepareAsync(ReleaseSource source, CancellationToken token)
        {
            string final = Path.Combine(_root, source.Hash);
            if (!Directory.Exists(final))
            {
                string staging = Path.Combine(_root, "fetch-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    string archive = Path.Combine(staging, "download.zip");
                    await DownloadAsync(source, archive, token).ConfigureAwait(false);
                    try { Extract(archive, staging, source.Bytes); }
                    catch (InvalidDataException) { throw new UpdateException("INVALID_PACKAGE"); }
                    File.Delete(archive);
                    CheckVersion(staging, source.Version);
                    Directory.Move(staging, final);
                }
                finally { RemoveDownload(staging); }
            }
            CheckVersion(final, source.Version);
            return final;
        }

        private void CheckVersion(string folder, string version)
        {
            using (var verified = _verifier.Verify(folder))
                if (verified.Version != version) throw new UpdateException("INVALID_PACKAGE");
        }

        private async Task DownloadAsync(ReleaseSource source, string path, CancellationToken token)
        {
            using (var client = new HttpClient(_transport()) { Timeout = Timeout.InfiniteTimeSpan })
            {
                var url = source.Url;
                for (int redirect = 0; redirect < 5; redirect++)
                {
                    using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                    {
                        if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
                        {
                            var location = response.Headers.Location;
                            if (location == null || !Uri.TryCreate(url, location, out var next) || !ReleaseSource.AllowedUrl(next))
                                throw new UpdateException("DOWNLOAD_FAILED");
                            // Permit a same-origin mirror redirect and GitHub's release asset CDN.
                            if (!string.Equals(next.Authority, url.Authority, StringComparison.OrdinalIgnoreCase) &&
                                !(source.Url.IsDefaultPort && source.Url.Host == "github.com" && next.IsDefaultPort &&
                                  next.Host == "release-assets.githubusercontent.com")) throw new UpdateException("DOWNLOAD_FAILED");
                            url = next;
                            continue;
                        }
                        if (response.StatusCode != HttpStatusCode.OK) throw new UpdateException("DOWNLOAD_FAILED");
                        if (response.Content.Headers.ContentLength is long length && length != source.Bytes)
                            throw new UpdateException("INVALID_PACKAGE");
                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (token.Register(stream.Dispose))
                        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        using (var sha = SHA256.Create())
                        {
                            var buffer = new byte[81920];
                            long total = 0;
                            int count;
                            while (true)
                            {
                                try { count = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false); }
                                catch (IOException) { throw new UpdateException("DOWNLOAD_FAILED"); }
                                if (count == 0) break;
                                if ((total += count) > source.Bytes) throw new UpdateException("INVALID_PACKAGE");
                                sha.TransformBlock(buffer, 0, count, buffer, 0);
                                await file.WriteAsync(buffer, 0, count, token).ConfigureAwait(false);
                            }
                            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            if (total < source.Bytes) throw new UpdateException("DOWNLOAD_FAILED");
                            if (!string.Equals(BitConverter.ToString(sha.Hash).Replace("-", ""), source.Hash, StringComparison.OrdinalIgnoreCase))
                                throw new UpdateException("INVALID_PACKAGE");
                        }
                        return;
                    }
                }
            }
            throw new UpdateException("DOWNLOAD_FAILED");
        }

        internal static void Extract(string archive, string directory, long archiveBytes)
        {
            // A release bundle contains one already-compressed installer and two small signature files.
            using (var file = File.OpenRead(archive))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Read))
            {
                var remaining = new Dictionary<string, long>(StringComparer.Ordinal)
                    { ["release.manifest"] = 2048, ["release.sig"] = 1024, ["setup.exe"] = Math.Min(4L << 30, archiveBytes + (16L << 20)) };
                if (zip.Entries.Count != remaining.Count) throw new UpdateException("INVALID_PACKAGE");
                foreach (var entry in zip.Entries)
                {
                    if (!remaining.TryGetValue(entry.FullName, out var limit) || entry.Length <= 0 || entry.Length > limit)
                        throw new UpdateException("INVALID_PACKAGE");
                    remaining.Remove(entry.FullName);
                    using (var input = entry.Open())
                    using (var output = new FileStream(Path.Combine(directory, entry.FullName), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[81920]; int count; long stored = 0;
                        while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if ((stored += count) > entry.Length) throw new UpdateException("INVALID_PACKAGE");
                            output.Write(buffer, 0, count);
                        }
                        if (stored != entry.Length) throw new UpdateException("INVALID_PACKAGE");
                    }
                }
            }
        }

        private static void RemoveDownload(string directory)
        {
            if (!Directory.Exists(directory)) return;
            foreach (var member in new[] { "download.zip", "release.manifest", "release.sig", "setup.exe" })
                File.Delete(Path.Combine(directory, member));
            Directory.Delete(directory);
        }
    }
}
