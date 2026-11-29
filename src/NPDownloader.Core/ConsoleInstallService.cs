#nullable enable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    public sealed partial class ConsoleInstallService
    {
        internal const string ManifestName = "console-installer.json";
        internal const string SignatureName = ManifestName + ".sig";
        internal const string BuiltInExe = "NPEduConsole-setup.exe";
        private readonly Uri? _catalog;
        private readonly string? _bundle;
        private readonly string? _key;
        private readonly Func<HttpMessageHandler> _transport;
        private readonly CloudRequestPolicy _requests;
        private readonly CloudCheck<ConsoleSetupRelease> _checks = new();
        private readonly string _stateRoot;
        private readonly string _installation;
        private readonly bool _mayInstall;

        internal ConsoleInstallService(Uri? zipManifest, string? bundle, string? key, Func<HttpMessageHandler> transport,
            CloudRequestPolicy? requests = null)
        {
            _catalog = zipManifest is null ? null : new Uri(zipManifest, ManifestName);
            _bundle = bundle;
            _key = key;
            _transport = transport;
            _requests = requests ?? new CloudRequestPolicy();
            string localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _installation = Path.Combine(localData, "Programs", "NPEduConsole");
            _stateRoot = Path.Combine(localData, "NPDownloader", "SoftwareCenter", "Console");
            _mayInstall = IsStandardLaunch();
        }

        public ConsoleSetupRelease? BuiltIn
        {
            get
            {
                try { return ReadBundled(); }
                catch (Exception error) when (Handled(error)) { return null; }
            }
        }

        private ConsoleSetupRelease? ReadBundled()
        {
            if (_bundle is null || !Directory.Exists(_bundle)) return null;
            string root = FileSafety.DirectoryPath(_bundle);
            using var directories = new WindowsFileLease(root);
            string manifest = FileSafety.Member(root, ManifestName);
            if (!File.Exists(manifest)) return null;
            var release = ConsoleSetupRelease.Verify(FileSafety.Read(manifest, 16 * 1024),
                FileSafety.Read(FileSafety.Member(root, SignatureName), 1024), _key);
            if (new FileInfo(FileSafety.Member(root, BuiltInExe)).Length != release.Size)
                throw new UpdateException("CONSOLE_PACKAGE_INVALID");
            return release;
        }

        public async Task<ConsoleSetupListing> ReadCloudAsync(CancellationToken token)
        {
            if (_catalog is null || string.IsNullOrEmpty(_key)) return new(null, null);
            try
            {
                return new(await _checks.ReadAsync(ReadListingAsync, token).ConfigureAwait(false), null);
            }
            catch (UpdateException error) when (error.Code == "CONSOLE_CATALOG_ABSENT") { return new(null, null); }
            catch (Exception error) when (Handled(error))
            {
                token.ThrowIfCancellationRequested();
                return new(null, Message(error));
            }
        }

        private HttpClient Client() => new(_transport()) { Timeout = Timeout.InfiniteTimeSpan };

        private async Task<ConsoleSetupRelease> ReadListingAsync(CancellationToken token)
        {
            using var client = Client();
            return await GetRelease(client, token).ConfigureAwait(false);
        }

        private async Task<ConsoleSetupRelease> GetRelease(HttpClient client, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            var bytes = await GetSmall(client, _catalog!, 16384, deadline.Token, catalog: true).ConfigureAwait(false);
            var signature = await GetSmall(client, new Uri(_catalog!, SignatureName), 1024, deadline.Token, catalog: false).ConfigureAwait(false);
            return ConsoleSetupRelease.Verify(bytes, signature, _key);
        }

        private async Task<byte[]> GetSmall(HttpClient client, Uri uri, int limit, CancellationToken token, bool catalog)
        {
            using var response = await Get(client, uri, token, catalog).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > limit) throw new UpdateException("CONSOLE_MANIFEST_INVALID");
            using var bytes = new MemoryStream();
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var cancel = token.Register(stream.Dispose);
            byte[] buffer = new byte[2048];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
            {
                if (bytes.Length + read > limit) throw new UpdateException("CONSOLE_MANIFEST_INVALID");
                bytes.Write(buffer, 0, read);
            }
            return bytes.ToArray();
        }

        private async Task<HttpResponseMessage> Get(HttpClient client, Uri uri, CancellationToken token, bool catalog = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            var response = await _requests.SendAsync(client, request, token).ConfigureAwait(false);
            if ((int)response.StatusCode == 200 && uri.Equals(response.RequestMessage?.RequestUri ?? uri)) return response;
            int status = (int)response.StatusCode;
            response.Dispose();
            throw new UpdateException(catalog && status is 404 or 410 ? "CONSOLE_CATALOG_ABSENT" : "CONSOLE_DOWNLOAD_FAILED");
        }

        public async Task<ConsoleInstallResult> InstallAsync(ConsoleSetupRelease release, bool builtIn,
            IProgress<ConsoleInstallProgress> progress, CancellationToken token)
        {
            if (!_mayInstall) return new(ElevationMessage);
            try
            {
                return await Task.Run(() => InstallCore(release, builtIn, progress, token), token).ConfigureAwait(false);
            }
            catch (Exception error) when (Handled(error))
            {
                token.ThrowIfCancellationRequested();
                return new(Message(error));
            }
        }

        private async Task<ConsoleInstallResult> InstallCore(ConsoleSetupRelease requested, bool builtIn,
            IProgress<ConsoleInstallProgress> progress, CancellationToken token)
        {
            string root = PrepareRoot();
            using var directories = new WindowsFileLease(root);
            using var global = OperationLock(root);
            if (File.Exists(AttemptPath)) return PendingResult();
            var before = Inspect();
            if (before.State == "UNKNOWN" || before.FileVersion >= requested.FileVersion || builtIn && before.State != "NOT_INSTALLED")
                return new("本机安装状态已变化，请刷新后核对。");
            if (before.Problem is not null) return new(before.Problem);
            using var client = builtIn || _catalog is null ? null : Client();
            progress.Report(new("VERIFY"));
            var release = builtIn ? ReadBundled() : client is null ? null : await GetRelease(client, token).ConfigureAwait(false);
            if (release is null || !SameRelease(requested, release)) return new("发行件已变化，请刷新后重试。");

            string nonce = Guid.NewGuid().ToString("N");
            string folder = FileSafety.Member(root, nonce);
            Directory.CreateDirectory(folder);
            string installer = FileSafety.Member(folder, release.FileName);
            bool retain = false;
            try
            {
                using var stageLease = new WindowsFileLease(folder);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(10));
                if (builtIn)
                {
                    using var sourceLease = new WindowsFileLease(_bundle!);
                    using var protectedSource = WindowsFileLease.ProtectFile(FileSafety.Member(_bundle!, BuiltInExe));
                    using var source = new FileStream(protectedSource, FileAccess.Read);
                    await Copy(source, installer, release, null, deadline.Token).ConfigureAwait(false);
                }
                else
                {
                    progress.Report(new("DOWNLOAD", 0));
                    var source = new Uri(_catalog!, release.FileName);
                    using var response = await Get(client!, source, deadline.Token).ConfigureAwait(false);
                    if (response.Content.Headers.ContentLength is long announced && announced != release.Size)
                        throw new UpdateException("CONSOLE_PACKAGE_INVALID");
                    using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    await Copy(stream, installer, release, new TransferProgress(progress), deadline.Token).ConfigureAwait(false);
                    progress.Report(new("VERIFY"));
                    if (!SameRelease(release, await GetRelease(client!, deadline.Token).ConfigureAwait(false)))
                        throw new UpdateException("CONSOLE_CATALOG_CHANGED");
                    try { await WindowsAttachmentManager.SaveAsync(installer, source).ConfigureAwait(false); }
                    catch (Exception error) when (error is COMException or InvalidCastException)
                    { throw new UpdateException("CONSOLE_WINDOWS_BLOCKED"); }
                }

                using var protectedSetup = WindowsFileLease.ProtectFile(installer);
                using var setupBytes = new FileStream(protectedSetup, FileAccess.Read);
                if (!string.Equals(FileSafety.Hash(setupBytes), release.Hash, StringComparison.OrdinalIgnoreCase) ||
                    ConsoleSetupRelease.ReadFileVersion(installer) != release.FileVersion)
                    throw new UpdateException("CONSOLE_PACKAGE_INVALID");
                token.ThrowIfCancellationRequested();
                var current = Inspect();
                if (current.State != before.State || current.FileVersion != before.FileVersion || current.Version != before.Version)
                    return new("本机安装状态已变化，请刷新后核对。");
                if (current.Problem is not null) return new(current.Problem);

                var attempt = new Attempt { Folder = nonce, Version = release.Version, FileVersion = release.FileVersion.ToString(4), AppHash = release.AppHash };
                SaveAttempt(attempt);
                retain = true;
                progress.Report(new("INSTALL"));
                int exit;
                try
                {
                    using var process = Process.Start(StartInfo(installer, "/VERYSILENT /SP- /LANG=chinesesimplified /SUPPRESSMSGBOXES /NORESTART /NOCLOSEAPPLICATIONS /NORESTARTAPPLICATIONS"))
                        ?? throw new UpdateException("CONSOLE_LAUNCH_INDETERMINATE");
                    if (!process.WaitForExit(180000)) return PendingResult();
                    exit = process.ExitCode;
                }
                catch (Win32Exception error) when (error.NativeErrorCode == 1223)
                {
                    File.Delete(AttemptPath);
                    retain = false;
                    return new("已取消。安装程序未运行。");
                }
                catch (Exception error) when (Handled(error)) { return PendingResult(); }

                progress.Report(new("CHECK"));
                var result = Reconcile(attempt, exit);
                retain = File.Exists(AttemptPath);
                return result;
            }
            finally { if (!retain) RemoveStage(folder, release.FileName); }
        }

        private static async Task Copy(Stream input, string installer, ConsoleSetupRelease release, IProgress<int>? progress, CancellationToken token)
        {
            using var output = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await VerifiedDownload.CopyAsync(input, output, release.Size, release.Hash, progress, token).ConfigureAwait(false);
            output.Flush(true);
        }

        private sealed class TransferProgress(IProgress<ConsoleInstallProgress> progress) : IProgress<int>
        {
            public void Report(int value) => progress.Report(new("DOWNLOAD", value));
        }

        private static bool SameRelease(ConsoleSetupRelease a, ConsoleSetupRelease b) => a.Version == b.Version && a.FileVersion == b.FileVersion &&
            a.FileName == b.FileName && a.Size == b.Size && FileSafety.Names.Equals(a.Hash, b.Hash) && FileSafety.Names.Equals(a.AppHash, b.AppHash);

        private static bool Handled(Exception error) => WindowsLocalSoftware.IsMachineError(error) ||
            error is CryptographicException or HttpRequestException or OperationCanceledException or ObjectDisposedException;

        private static string Message(Exception error) => error is UpdateException issue ? issue.Code switch
        {
            CloudRequestPolicy.RateLimited => CloudRequestPolicy.RateLimitedMessage,
            "CONSOLE_SIGNATURE_INVALID" or "CONSOLE_SIGNER_MISSING" => "NPEduConsole 安装清单验签失败。请联系发行方核对。",
            "CONSOLE_MANIFEST_INVALID" => "NPEduConsole 安装清单格式错误。",
            "CONSOLE_PACKAGE_INVALID" or "INVALID_PACKAGE" => "NPEduConsole 安装包校验失败，未启动安装。",
            "CONSOLE_WINDOWS_BLOCKED" => "Windows 未允许保存此安装包，尚未启动安装。请核对本机安全提示。",
            "CONSOLE_CATALOG_CHANGED" or "CONSOLE_CATALOG_ABSENT" => "NPEduConsole 发行件已变化，请刷新后重试。",
            "DOWNLOAD_FAILED" or "CONSOLE_DOWNLOAD_FAILED" => "暂时无法下载 NPEduConsole 安装包，请检查网络。",
            _ => "无法准备 NPEduConsole 安装，请刷新本机状态后重试。"
        } : error is CryptographicException ? "NPEduConsole 安装清单验签失败。" :
            error is HttpRequestException or OperationCanceledException or ObjectDisposedException ? "暂时无法连接 NPEduConsole 发行站。" :
            "暂时无法访问 NPEduConsole 本机文件，请刷新后核对。";
    }
}
