#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace NPDownloader.Core
{
    public sealed class ConsoleReleaseInfo
    {
        internal ConsoleReleaseInfo(string version, string fileName, long sizeBytes, string sha256)
        { Version = version; FileName = fileName; SizeBytes = sizeBytes; Sha256 = sha256; }
        public string Version { get; }
        public string FileName { get; }
        public long SizeBytes { get; }
        internal string Sha256 { get; }
        internal bool SameRelease(ConsoleReleaseInfo other) => Version == other.Version && FileName == other.FileName &&
            SizeBytes == other.SizeBytes && StringComparer.OrdinalIgnoreCase.Equals(Sha256, other.Sha256);
    }

    public sealed class ConsoleDownloadListing
    {
        internal ConsoleDownloadListing(ConsoleReleaseInfo? release, string? problem) { Release = release; Problem = problem; }
        public ConsoleReleaseInfo? Release { get; }
        public string? Problem { get; }
    }

    public sealed class ConsoleDownloadService
    {
        private const int ManifestLimit = 16384;
        internal const string ManifestName = "console-release.json";
        internal const string BuiltInArchiveName = "NPEduConsole.zip";
        private readonly string? _bundleRoot;
        private readonly Uri? _manifest;
        private readonly string _configurationProblem;
        private readonly Func<HttpMessageHandler> _transport;
        private readonly SemaphoreSlim _download = new(1, 1);
        private readonly CloudRequestPolicy _requests;
        private readonly CloudCheck<ConsoleReleaseInfo> _checks = new();

        public ConsoleDownloadService(string? manifestUri, string? publisherKey = null)
            : this(manifestUri, publisherKey, new CloudRequestPolicy()) { }

        internal ConsoleDownloadService(string? manifestUri, string? publisherKey, CloudRequestPolicy requests)
            : this(manifestUri, () => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false },
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bundled"), publisherKey, requests) { }

        internal ConsoleDownloadService(string? manifestUri, Func<HttpMessageHandler> transport, string? bundleRoot = null,
            string? publisherKey = null)
            : this(manifestUri, transport, bundleRoot, publisherKey, new CloudRequestPolicy()) { }

        internal ConsoleDownloadService(string? manifestUri, Func<HttpMessageHandler> transport, string? bundleRoot,
            string? publisherKey, CloudRequestPolicy requests)
        {
            _bundleRoot = bundleRoot;
            BuiltInRelease = ReadBuiltIn(bundleRoot);
            _transport = transport;
            _requests = requests;
            _configurationProblem = "尚未配置 NPEduConsole 的可信发布地址。";
            if (!string.IsNullOrEmpty(manifestUri))
            {
                if (manifestUri!.Length <= 2048 && Uri.TryCreate(manifestUri, UriKind.Absolute, out var address) &&
                    ReleaseSource.AllowedUrl(address) && address.Query.Length == 0 &&
                    Path.GetFileName(address.AbsolutePath) == ManifestName)
                    _manifest = address;
                else
                    _configurationProblem = "NPEduConsole 发布地址无效，请核对 HTTPS 发行清单配置。";
            }
            if (!string.IsNullOrWhiteSpace(publisherKey))
                Installer = new ConsoleInstallService(_manifest, bundleRoot, publisherKey, transport, _requests);
        }

        public ConsoleReleaseInfo? BuiltInRelease { get; }
        public ConsoleInstallService? Installer { get; }

        private static ConsoleReleaseInfo? ReadBuiltIn(string? root)
        {
            if (root is null) return null;
            try
            {
                var release = ParseManifest(OfflineToolsRelease.ReadManifest(root, ManifestName));
                return new FileInfo(FileSafety.Member(root, BuiltInArchiveName)).Length == release.SizeBytes ? release : null;
            }
            catch (Exception error) when (Handled(error)) { return null; }
        }

        public async Task<LocalSoftwareResult> SaveBuiltInAsync(string destination, IProgress<int> progress,
            CancellationToken token)
        {
            if (_bundleRoot is null || BuiltInRelease is not { } release) return new("内置 ZIP 不可用。");
            if (!await _download.WaitAsync(0, token).ConfigureAwait(false)) return new("已有 NPEduConsole 保存操作在进行。");
            try
            {
                string target = Destination(destination);
                string directory = Path.GetDirectoryName(target)!;
                using var directories = new WindowsFileLease(directory);
                using var sourceDir = new WindowsFileLease(_bundleRoot);
                string source = FileSafety.Member(_bundleRoot, BuiltInArchiveName);
                using var inputLease = WindowsFileLease.ProtectFile(source);
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                return await SaveVerifiedAsync(input, target, release, progress, token, () => Task.CompletedTask,
                    "内置 ZIP 已保存并通过 SHA-256 核对。").ConfigureAwait(false);
            }
            catch (Exception error) when (Handled(error))
            {
                token.ThrowIfCancellationRequested();
                return new(Message(error));
            }
            finally { _download.Release(); }
        }

        public async Task<ConsoleDownloadListing> ReadAsync(CancellationToken token)
        {
            if (_manifest is null) return new(null, _configurationProblem);
            try { return new(await _checks.ReadAsync(ReadListingAsync, token).ConfigureAwait(false), null); }
            catch (UpdateException error) when (error.Code == "RELEASE_UNAVAILABLE")
            {
                token.ThrowIfCancellationRequested();
                return new(null, null);
            }
            catch (Exception error) when (Handled(error))
            {
                token.ThrowIfCancellationRequested();
                return new(null, Message(error));
            }
        }

        public async Task<LocalSoftwareResult> DownloadAsync(ConsoleReleaseInfo release, string destination, IProgress<int> progress,
            CancellationToken token)
        {
            if (_manifest is null) return new(_configurationProblem);
            if (!await _download.WaitAsync(0, token).ConfigureAwait(false)) return new("已有 NPEduConsole 下载在进行。");
            try
            {
                string target = Destination(destination);
                using var directories = new WindowsFileLease(Path.GetDirectoryName(target)!);
                using var client = Client();
                if (!release.SameRelease(await ReadManifestAsync(client, token).ConfigureAwait(false)))
                    throw new UpdateException("RELEASE_CHANGED");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                var packageUri = new Uri(_manifest, release.FileName);
                using var response = await GetAsync(client, packageUri, deadline.Token).ConfigureAwait(false);
                string? contentType = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
                if (contentType is not ("application/zip" or "application/x-zip-compressed" or "application/octet-stream") ||
                    response.Content.Headers.ContentLength is long announced && announced != release.SizeBytes)
                    throw new UpdateException("INVALID_PACKAGE");

                using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                return await SaveVerifiedAsync(body, target, release, progress, deadline.Token, async () =>
                {
                    // A withdrawal or replacement while streaming must not publish the old archive.
                    if (!release.SameRelease(await ReadManifestAsync(client, deadline.Token).ConfigureAwait(false)))
                        throw new UpdateException("RELEASE_CHANGED");
                }, "ZIP 已下载并通过 SHA-256 核对。").ConfigureAwait(false);
            }
            catch (Exception error) when (Handled(error))
            {
                token.ThrowIfCancellationRequested();
                return new(Message(error));
            }
            finally { _download.Release(); }
        }

        private static string Destination(string destination)
        {
            string directory = FileSafety.DirectoryPath(Path.GetDirectoryName(destination));
            string target = FileSafety.Member(directory, Path.GetFileName(destination));
            if (!Path.IsPathRooted(destination) || !string.Equals(target, Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(target), ".zip", StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("INVALID_DESTINATION");
            if (File.Exists(target) || Directory.Exists(target)) throw new UpdateException("DESTINATION_EXISTS");
            return target;
        }

        private static async Task<LocalSoftwareResult> SaveVerifiedAsync(Stream input, string target, ConsoleReleaseInfo release,
            IProgress<int> progress, CancellationToken token, Func<Task> beforePublish, string success)
        {
            string temporary = FileSafety.Member(Path.GetDirectoryName(target)!, ".npconsole-" + Guid.NewGuid().ToString("N") + ".part");
            var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            try
            {
                using (output)
                {
                    await VerifiedDownload.CopyAsync(input, output, release.SizeBytes, release.Sha256, progress, token).ConfigureAwait(false);
                    output.Flush(true);
                }
                await beforePublish().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                WindowsFileLease.MarkInternetDownload(temporary);
                token.ThrowIfCancellationRequested();
                if (File.Exists(target) || Directory.Exists(target)) throw new UpdateException("DESTINATION_EXISTS");
                try { File.Move(temporary, target); }
                catch (IOException) when (File.Exists(target) || Directory.Exists(target))
                { throw new UpdateException("DESTINATION_EXISTS"); }
                return new(success, true, target);
            }
            finally { File.Delete(temporary); }
        }

        private HttpClient Client() => new(_transport()) { Timeout = Timeout.InfiniteTimeSpan };

        private async Task<ConsoleReleaseInfo> ReadListingAsync(CancellationToken token)
        {
            using var client = Client();
            return await ReadManifestAsync(client, token).ConfigureAwait(false);
        }

        private async Task<ConsoleReleaseInfo> ReadManifestAsync(HttpClient client, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            using var response = await GetAsync(client, _manifest!, deadline.Token).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > ManifestLimit) throw new UpdateException("INVALID_MANIFEST");
            using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var interrupt = deadline.Token.Register(body.Dispose);
            using var bytes = new MemoryStream();
            var buffer = new byte[4096];
            int count;
            while ((count = await body.ReadAsync(buffer, 0, buffer.Length, deadline.Token).ConfigureAwait(false)) != 0)
            {
                if (bytes.Length + count > ManifestLimit) throw new UpdateException("INVALID_MANIFEST");
                bytes.Write(buffer, 0, count);
            }
            return ParseManifest(bytes.ToArray());
        }

        private async Task<HttpResponseMessage> GetAsync(HttpClient client, Uri address, CancellationToken token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            var response = await _requests.SendAsync(client, request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK && address.Equals(response.RequestMessage?.RequestUri ?? address))
                return response;
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new UpdateException(status is 404 or 410 ? "RELEASE_UNAVAILABLE" : "PUBLISHER_UNAVAILABLE");
        }

        internal static ConsoleReleaseInfo ParseManifest(byte[] data)
        {
            Dictionary<string, object>? fields;
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = ManifestLimit, RecursionLimit = 6 };
                fields = json.Deserialize<Dictionary<string, object>>(FileSafety.Utf8.GetString(data));
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { throw new UpdateException("INVALID_MANIFEST"); }
            object? Field(string key) => fields is not null && fields.TryGetValue(key, out var value) ? value : null;
            if (Field("schemaVersion") is not 1 || Field("platform") is not "win-x64" ||
                Field("version") is not string version || !Regex.IsMatch(version, @"\A[0-9][A-Za-z0-9.+-]{0,63}\z", RegexOptions.CultureInvariant) ||
                Field("fileName") is not string fileName || fileName != $"NPEduConsole-{version}-win-x64.zip" ||
                Field("sizeBytes") is not int size || size is < 1 or > 256 * 1024 * 1024 ||
                Field("sha256") is not string hash || !FileSafety.ValidHash(hash))
                throw new UpdateException("INVALID_MANIFEST");
            return new(version, fileName, size, hash);
        }

        private static bool Handled(Exception error) =>
            WindowsLocalSoftware.IsMachineError(error) || error is HttpRequestException or OperationCanceledException or WebException;

        private static string Message(Exception error) => error switch
        {
            UpdateException { Code: CloudRequestPolicy.RateLimited } => CloudRequestPolicy.RateLimitedMessage,
            UpdateException { Code: "RELEASE_UNAVAILABLE" } => "发布站当前未提供这份 ZIP。请刷新发行信息。",
            UpdateException { Code: "RELEASE_CHANGED" } => "发行信息已变化。请刷新，核对新版本后再下载。",
            UpdateException { Code: "INVALID_MANIFEST" } => "发行清单无法核实。请检查发布地址后刷新。",
            UpdateException { Code: "DOWNLOAD_FAILED" } => "ZIP 下载中断。请检查网络后重试。",
            UpdateException { Code: "INVALID_PACKAGE" } => "ZIP 未通过完整性核对。请检查发布件后重试。",
            UpdateException { Code: "DESTINATION_EXISTS" } => "保存位置已有同名文件，请另选文件名。",
            UpdateException { Code: "INVALID_DESTINATION" or "INVALID_PATH" } => "请为 ZIP 选择有效的本机保存位置。",
            UpdateException { Code: "PUBLISHER_UNAVAILABLE" } or HttpRequestException or OperationCanceledException or WebException =>
                "暂时无法连接 NPEduConsole 发布站。请检查网络后刷新。",
            _ => "未能完成 ZIP 下载或保存。请核对网络、目录权限和剩余空间。"
        };
    }
}
