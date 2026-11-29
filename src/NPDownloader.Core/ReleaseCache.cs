using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
namespace NPDownloader.Core
{
    internal sealed class ReleaseCache
    {
        private readonly string _root;
        private readonly PackageVerifier _verifier;
        private readonly Func<HttpMessageHandler> _transport;
        private readonly CloudRequestPolicy _requests;
        internal ReleaseCache(string root, PackageVerifier verifier, Func<HttpMessageHandler> transport = null,
            CloudRequestPolicy requests = null)
        {
            _root = root; _verifier = verifier;
            _transport = transport ?? (() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false });
            _requests = requests ?? new CloudRequestPolicy();
        }

        internal string PackageDirectory(ReleaseSource source) => FileSafety.Member(_root, source.Hash);

        internal Task<string> PrepareAsync(ReleaseSource source, CancellationToken token, IProgress<int> progress = null,
            bool replaceInvalidCache = false, Func<CancellationToken, Task> beforePublish = null) =>
            PrepareCoreAsync(source.Version, source.Hash, replaceInvalidCache, token, async staging =>
        {
            string archive = Path.Combine(staging, "download.zip");
            await DownloadAsync(source, archive, token, progress).ConfigureAwait(false);
            using (var file = File.OpenRead(archive))
                Extract(file, staging, source.Bytes, token);
            File.Delete(archive);
        }, beforePublish: beforePublish);

        internal Task<string> PrepareBuiltInAsync(OfflineToolsRelease release, IProgress<int> progress, CancellationToken token) =>
            PrepareCoreAsync(release.Version, release.Hash, true, token, async staging =>
            {
                using var directories = new WindowsFileLease(Path.GetDirectoryName(release.Path));
                using var lease = WindowsFileLease.ProtectFile(release.Path);
                using var file = new FileStream(release.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                await VerifiedDownload.CopyAsync(file, Stream.Null, release.Bytes, release.Hash, progress, token).ConfigureAwait(false);
                file.Position = 0;
                Extract(file, staging, release.Bytes, token);
            }, recheckArchive: true);

        internal string StageLocal(string archive, IProgress<int> progress, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var source = File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
            long bytes = source.Length;
            if (bytes <= 0 || bytes > (4L << 30)) throw new UpdateException("INVALID_PACKAGE");
            string stage = FileSafety.Member(_root, "import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                using var directories = new WindowsFileLease(stage);
                Extract(source, stage, bytes, token, progress);
                return stage;
            }
            catch (InvalidDataException)
            {
                DiscardLocal(stage);
                throw new UpdateException("INVALID_PACKAGE");
            }
            catch
            {
                DiscardLocal(stage);
                throw;
            }
        }

        internal static void DiscardLocal(string directory)
        {
            try { RemoveDownload(directory); }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error)) { }
        }

        private async Task<string> PrepareCoreAsync(string version, string hash, bool replaceInvalidCache,
            CancellationToken token, Func<string, Task> stage, bool recheckArchive = false,
            Func<CancellationToken, Task> beforePublish = null)
        {
            string final = FileSafety.Member(_root, hash);
            if (replaceInvalidCache && Directory.Exists(final))
            {
                try
                {
                    CheckVersion(final, version);
                    if (!recheckArchive) return final;
                }
                catch (Exception error) when (error is UpdateException or FileNotFoundException or DirectoryNotFoundException)
                { RemoveDownload(final); }
            }
            if (!Directory.Exists(final) || recheckArchive)
            {
                string staging = Path.Combine(_root, "fetch-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    try { await stage(staging).ConfigureAwait(false); }
                    catch (InvalidDataException) { throw new UpdateException("INVALID_PACKAGE"); }
                    CheckVersion(staging, version);
                    if (beforePublish is not null) await beforePublish(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    try { Directory.Move(staging, final); }
                    catch (IOException) when (Directory.Exists(final)) { }
                }
                finally { RemoveDownload(staging); }
            }
            CheckVersion(final, version);
            return final;
        }

        private void CheckVersion(string folder, string version)
        {
            using (var verified = _verifier.Verify(folder))
                if (verified.Version != version) throw new UpdateException("INVALID_PACKAGE");
        }

        private async Task DownloadAsync(ReleaseSource source, string path, CancellationToken token, IProgress<int> progress)
        {
            using (var client = new HttpClient(_transport()) { Timeout = Timeout.InfiniteTimeSpan })
            {
                var url = source.Url;
                for (int redirect = 0; redirect < 5; redirect++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                    using (var response = await _requests.SendAsync(client, request, token).ConfigureAwait(false))
                    {
                        if ((int)response.StatusCode is >= 300 and < 400 && response.StatusCode != HttpStatusCode.NotModified)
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
                        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            await VerifiedDownload.CopyAsync(stream, file, source.Bytes, source.Hash, progress, token).ConfigureAwait(false);
                        }
                        return;
                    }
                }
            }
            throw new UpdateException("DOWNLOAD_FAILED");
        }

        internal static void Extract(string archive, string directory, long archiveBytes, CancellationToken token = default)
        {
            using var file = File.OpenRead(archive);
            Extract(file, directory, archiveBytes, token);
        }

        internal static void Extract(Stream file, string directory, long archiveBytes, CancellationToken token = default,
            IProgress<int> progress = null)
        {
            // A release bundle contains one already-compressed installer and two small signature files.
            using (var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true))
            {
                var remaining = new Dictionary<string, long>(StringComparer.Ordinal)
                    { ["release.manifest"] = 2048, ["release.sig"] = 1024, ["setup.exe"] = Math.Min(4L << 30, archiveBytes + (16L << 20)) };
                if (zip.Entries.Count != remaining.Count) throw new UpdateException("INVALID_PACKAGE");
                int lastPercent = 0;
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
                            token.ThrowIfCancellationRequested();
                            if ((stored += count) > entry.Length) throw new UpdateException("INVALID_PACKAGE");
                            output.Write(buffer, 0, count);
                            if (progress != null && entry.FullName == "setup.exe")
                            {
                                int percent = (int)(stored * 100 / entry.Length);
                                if (percent != lastPercent) { progress.Report(percent); lastPercent = percent; }
                            }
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
                File.Delete(FileSafety.Member(directory, member));
            Directory.Delete(directory);
        }
    }
}
