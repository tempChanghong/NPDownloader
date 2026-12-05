#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace NPDownloader.Core
{
    public sealed class BanjianInstallService
    {
        internal const string ManifestName = "banjian-installer.json";
        internal const string SignatureName = ManifestName + ".sig";
        private readonly Uri? _catalog;
        private readonly bool _invalidCatalog;
        private readonly string? _publisherKey;
        private readonly string _stateRoot;
        private readonly IBanjianInstallPlatform _platform;
        private readonly Func<HttpMessageHandler> _transport;
        private string AttemptPath => FileSafety.Member(_stateRoot, "attempt.json");

        public BanjianInstallService(string? catalogUrl, string? publisherKey)
            : this(ParseCatalog(catalogUrl), publisherKey,
                () => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false },
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NPDownloader", "SoftwareCenter", "Banjian"), new WindowsBanjianInstallPlatform())
        {
            _invalidCatalog = !string.IsNullOrWhiteSpace(catalogUrl) && _catalog is null;
        }

        internal BanjianInstallService(Uri? catalog, string? publisherKey, Func<HttpMessageHandler> transport,
            string stateRoot, IBanjianInstallPlatform platform)
        {
            _catalog = ParseCatalog(catalog?.OriginalString);
            _invalidCatalog = catalog is not null && _catalog is null;
            _publisherKey = publisherKey;
            _stateRoot = Path.GetFullPath(stateRoot);
            _platform = platform;
            _transport = transport;
        }

        private static Uri? ParseCatalog(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            uri.Segments[uri.Segments.Length - 1] == ManifestName ? uri : null;

        public BanjianInstallState ReadLocal()
        {
            bool pending;
            try { pending = HasPending(); }
            catch (Exception error) when (Handled(error))
            { return new("UNKNOWN", null, null, "无法核对本机安装记录。", true); }
            try
            {
                var machine = _platform.Inspect();
                return new(machine.State, machine.Version, machine.FileVersion, machine.Problem, pending);
            }
            catch (Exception error) when (Handled(error))
            { return new("UNKNOWN", null, null, WindowsBanjianInstallPlatform.UnknownHint, pending); }
        }

        private bool HasPending()
        {
            try { _ = File.GetAttributes(AttemptPath); return true; }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }

        public async Task<BanjianSetupListing> ReadCloudAsync(CancellationToken token)
        {
            if (_invalidCatalog) return new(null, "Banjian 安装渠道地址无效。");
            if (_catalog is null) return new(null, null);
            if (string.IsNullOrWhiteSpace(_publisherKey)) return new(null, Message(new UpdateException("BANJIAN_SIGNER_MISSING")));
            try
            {
                using var client = Client();
                return new(await GetRelease(client, token).ConfigureAwait(false), null);
            }
            catch (UpdateException error) when (error.Code == "BANJIAN_CATALOG_ABSENT") { return new(null, null); }
            catch (Exception error) when (Handled(error))
            {
                token.ThrowIfCancellationRequested();
                return new(null, Message(error));
            }
        }

        private HttpClient Client() => new(_transport()) { Timeout = Timeout.InfiniteTimeSpan };

        private async Task<BanjianSetupRelease> GetRelease(HttpClient client, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            var bytes = await GetSmall(client, _catalog!, 16384, deadline.Token, catalog: true).ConfigureAwait(false);
            var signature = await GetSmall(client, new Uri(_catalog!, SignatureName), 1024, deadline.Token, catalog: false).ConfigureAwait(false);
            return BanjianSetupRelease.Verify(bytes, signature, _publisherKey);
        }

        private static async Task<byte[]> GetSmall(HttpClient client, Uri uri, int limit, CancellationToken token, bool catalog)
        {
            using var response = await Get(client, uri, token, catalog).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > limit) throw new UpdateException("BANJIAN_MANIFEST_INVALID");
            using var destination = new MemoryStream();
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var cancel = token.Register(stream.Dispose);
            var buffer = new byte[2048];
            int read;
            while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
            {
                if (destination.Length + read > limit) throw new UpdateException("BANJIAN_MANIFEST_INVALID");
                destination.Write(buffer, 0, read);
            }
            return destination.ToArray();
        }

        private static async Task<HttpResponseMessage> Get(HttpClient client, Uri uri, CancellationToken token, bool catalog = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode == 200 && uri.Equals(response.RequestMessage?.RequestUri ?? uri)) return response;
            int status = (int)response.StatusCode;
            response.Dispose();
            throw new UpdateException(catalog && status is 404 or 410 ? "BANJIAN_CATALOG_ABSENT" : "BANJIAN_DOWNLOAD_FAILED");
        }

        public async Task<BanjianInstallResult> InstallAsync(BanjianSetupRelease release,
            IProgress<BanjianInstallProgress> progress, CancellationToken token)
        {
            if (_catalog is null || string.IsNullOrWhiteSpace(_publisherKey)) return new("Banjian 安装渠道尚不可用。");
            try { return await Task.Run(() => InstallCore(release, progress, token), token).ConfigureAwait(false); }
            catch (Exception error) when (Handled(error))
            {
                token.ThrowIfCancellationRequested();
                return new(Message(error));
            }
        }

        private async Task<BanjianInstallResult> InstallCore(BanjianSetupRelease requested,
            IProgress<BanjianInstallProgress> progress, CancellationToken token)
        {
            string root = PrepareRoot();
            using var directories = new WindowsFileLease(root);
            using var operation = OperationLock(root);
            if (HasPending()) return PendingResult();
            var before = _platform.Inspect();
            if (before.Problem is not null) return new(before.Problem);
            if (before.State == "UNKNOWN" || before.FileVersion >= requested.FileVersion)
                return new("本机安装状态已变化，请刷新后核对。");

            using var client = Client();
            progress.Report(new("VERIFY"));
            var release = await GetRelease(client, token).ConfigureAwait(false);
            if (!release.SameRelease(requested)) return new("Banjian 发行件已变化，请刷新后重试。");
            string nonce = Guid.NewGuid().ToString("N");
            string folder = FileSafety.Member(root, nonce);
            Directory.CreateDirectory(folder);
            string installer = FileSafety.Member(folder, release.FileName);
            bool retain = false;
            try
            {
                using var stage = new WindowsFileLease(folder);
                await Download(client, release, installer, progress, token).ConfigureAwait(false);

                using var setup = new FileStream(WindowsFileLease.ProtectFile(installer), FileAccess.Read);
                if (!FileSafety.Names.Equals(FileSafety.Hash(setup), release.Hash))
                    throw new UpdateException("BANJIAN_PACKAGE_INVALID");
                _platform.VerifyInstaller(installer, release);
                var current = _platform.Inspect();
                if (!current.SameInstallation(before)) return new("本机安装状态已变化，请刷新后核对。");
                if (current.Problem is not null) return new(current.Problem);
                token.ThrowIfCancellationRequested();
                progress.Report(new("INSTALL"));
                token.ThrowIfCancellationRequested();
                var attempt = Attempt.Capture(nonce, release, before, _platform.ReadBootIdentity());
                token.ThrowIfCancellationRequested();
                SaveAttempt(attempt);
                retain = true;
                try
                {
                    attempt.NativeExit = _platform.Install(installer, before, FileSafety.Member(folder, "setup.log"));
                }
                catch (Win32Exception error) when (error.NativeErrorCode == 1223)
                {
                    File.Delete(AttemptPath);
                    return new("已取消管理员权限请求，安装未开始。");
                }
                catch (UpdateException error) when (error.Code == "BANJIAN_INSTALLATION_CHANGED")
                {
                    File.Delete(AttemptPath);
                    return new("本机安装状态已变化，请刷新后核对。");
                }
                catch (Exception error) when (Handled(error)) { return PendingResult(); }

                if (attempt.NativeExit is null) return PendingResult();
                try
                {
                    SaveAttempt(attempt);
                    progress.Report(new("CHECK"));
                    return Reconcile(attempt);
                }
                catch (Exception error) when (Handled(error)) { return PendingResult(); }
            }
            finally
            {
                // Release the installer and directory leases before removing the stage.
                try { if (!retain || !HasPending()) RemoveStage(folder, release.FileName); }
                catch (Exception error) when (Handled(error)) { }
            }
        }

        private async Task Download(HttpClient client, BanjianSetupRelease release, string installer,
            IProgress<BanjianInstallProgress> progress, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            progress.Report(new("DOWNLOAD", 0));
            var source = new Uri(_catalog!, release.FileName);
            using (var response = await Get(client, source, deadline.Token).ConfigureAwait(false))
            {
                if (response.Content.Headers.ContentLength is long announced && announced != release.Size)
                    throw new UpdateException("BANJIAN_PACKAGE_INVALID");
                using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var destination = new FileStream(installer, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await VerifiedDownload.CopyAsync(stream, destination, release.Size, release.Hash, new TransferProgress(progress), deadline.Token)
                    .ConfigureAwait(false);
                destination.Flush(true);
            }
            progress.Report(new("VERIFY"));
            if (!release.SameRelease(await GetRelease(client, deadline.Token).ConfigureAwait(false)))
                throw new UpdateException("BANJIAN_CATALOG_CHANGED");
            try { await _platform.PrepareDownload(installer, source).ConfigureAwait(false); }
            catch (Exception error) when (error is COMException or InvalidCastException)
            { throw new UpdateException("BANJIAN_WINDOWS_BLOCKED"); }
        }

        public BanjianInstallResult InspectPending()
        {
            try
            {
                if (!HasPending()) return new("本机没有待核对的 Banjian 安装。");
                string root = PrepareRoot();
                using var directories = new WindowsFileLease(root);
                using var operation = OperationLock(root);
                if (!HasPending()) return new("本机没有待核对的 Banjian 安装。");
                var attempt = Journal().Deserialize<Attempt>(FileSafety.Utf8.GetString(FileSafety.Read(AttemptPath, 4096)));
                if (attempt is null || !attempt.IsValid()) return PendingResult();
                var result = Reconcile(attempt);
                if (!HasPending()) RemoveStage(FileSafety.Member(root, attempt.Folder), attempt.FileName);
                return result;
            }
            catch (Exception error) when (Handled(error)) { return PendingResult(); }
        }

        public BanjianInstallResult OpenInstalled()
        {
            try
            {
                if (HasPending()) return PendingResult();
                var current = _platform.Inspect();
                if (current.State != "INSTALLED") return new(current.Problem ?? "本机尚未安装 Banjian。");
                _platform.Open(current);
                return new("已打开 Banjian。", true);
            }
            catch (Exception error) when (Handled(error)) { return new(Message(error)); }
        }

        private BanjianInstallResult Reconcile(Attempt attempt)
        {
            if (_platform.IsSetupActive(attempt.FileName)) return PendingResult();
            var actual = _platform.Inspect();
            if (actual.State == "UNKNOWN" || _platform.IsSetupActive(attempt.FileName)) return PendingResult();
            if (attempt.TargetMatches(actual) && attempt.NativeExit is null or 0)
            {
                File.Delete(AttemptPath);
                return new($"已核实安装 Banjian {attempt.Version}。", true);
            }
            if (attempt.NativeExit == 0 || !actual.SameInstallation(attempt.Original()) ||
                attempt.NativeExit is null && !InstallerLogClosed(attempt) && !RebootedSince(attempt)) return PendingResult();
            File.Delete(AttemptPath);
            string original = actual.Version is null ? "本机仍未安装。" : $"原版本仍为 {actual.Version}。";
            return new((attempt.NativeExit == 7 ? "安装准备未通过。请核对班笺是否仍在运行。" : "未核实目标版本安装成功。") + original);
        }

        private bool RebootedSince(Attempt attempt) => attempt.BootIdentity is { } before &&
            _platform.ReadBootIdentity() is { } now && before != now;

        private bool InstallerLogClosed(Attempt attempt)
        {
            string directory = FileSafety.Member(_stateRoot, attempt.Folder);
            string logPath = FileSafety.Member(directory, "setup.log");
            try
            {
                using var log = File.Open(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                log.Position = Math.Max(0, log.Length - 1024);
                var tail = new byte[(int)(log.Length - log.Position)];
                return log.Read(tail, 0, tail.Length) == tail.Length &&
                    System.Text.Encoding.UTF8.GetString(tail).TrimEnd('\r', '\n').EndsWith("   Log closed.", StringComparison.Ordinal);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }

        private string PrepareRoot()
        {
            string root = FileSafety.DirectoryPath(_stateRoot);
            Directory.CreateDirectory(root);
            return root;
        }

        private static FileStream OperationLock(string root) =>
            new(FileSafety.Member(root, "operation.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        private void SaveAttempt(Attempt attempt) =>
            FileSafety.Write(AttemptPath, FileSafety.Utf8.GetBytes(Journal().Serialize(attempt)));

        private static JavaScriptSerializer Journal() => new() { MaxJsonLength = 4096, RecursionLimit = 4 };

        private static void RemoveStage(string folder, string fileName)
        {
            try
            {
                FileSafety.NoLinks(folder);
                if (!Directory.Exists(folder)) return;
                File.Delete(FileSafety.Member(folder, fileName));
                File.Delete(FileSafety.Member(folder, "setup.log"));
                Directory.Delete(folder);
            }
            catch (Exception error) when (Handled(error)) { }
        }

        private static BanjianInstallResult PendingResult() =>
            new("Banjian 安装结果待核对。请结束原安装或授权窗口，再点「核对本机」。若仍待核对，可重启后再查。");
        private static bool Handled(Exception error) => WindowsLocalSoftware.IsMachineError(error) ||
            error is CryptographicException or HttpRequestException or OperationCanceledException;

        private static string Message(Exception error) => error is UpdateException issue ? issue.Code switch
        {
            "BANJIAN_SIGNATURE_INVALID" or "BANJIAN_SIGNER_MISSING" => "Banjian 安装清单验签失败。请联系发行方核对。",
            "BANJIAN_MANIFEST_INVALID" => "Banjian 安装清单格式错误。",
            "BANJIAN_PACKAGE_INVALID" or "INVALID_PACKAGE" => "Banjian 安装包校验失败，未启动安装。",
            "BANJIAN_WINDOWS_BLOCKED" => "Windows 未允许保存 Banjian 安装包。请核对本机安全提示。",
            "BANJIAN_CATALOG_CHANGED" or "BANJIAN_CATALOG_ABSENT" => "Banjian 发行件已变化，请刷新后重试。",
            "BANJIAN_DOWNLOAD_FAILED" or "DOWNLOAD_FAILED" => "暂时无法下载 Banjian 安装包，请检查网络。",
            "BANJIAN_OPEN_STANDARD_USER" => "请从当前 Windows 用户的桌面正常打开 NPDownloader，再打开 Banjian。",
            _ => "无法完成 Banjian 操作，请刷新本机状态后重试。"
        } : error is CryptographicException ? "Banjian 安装清单验签失败。" :
            error is HttpRequestException or OperationCanceledException or ObjectDisposedException ? "暂时无法连接 Banjian 发行站。" :
            "无法访问 Banjian 本机安装。请核对本机状态后重试。";

        private sealed class TransferProgress(IProgress<BanjianInstallProgress> progress) : IProgress<int>
        {
            public void Report(int value) => progress.Report(new("DOWNLOAD", value));
        }

        private sealed class Attempt
        {
            public string Folder { get; set; } = "";
            public string Version { get; set; } = "";
            public string FileVersion { get; set; } = "";
            public string AppHash { get; set; } = "";
            public string DllHash { get; set; } = "";
            public string? PriorVersion { get; set; }
            public string? PriorFileVersion { get; set; }
            public string? PriorAppHash { get; set; }
            public string? PriorDllHash { get; set; }
            public string? BootIdentity { get; set; }
            public int? NativeExit { get; set; }
            internal string FileName => BanjianSetupRelease.SetupFileName(Version);

            internal static Attempt Capture(string folder, BanjianSetupRelease target, BanjianMachineState original, string? bootIdentity) => new()
            {
                Folder = folder, Version = target.Version, FileVersion = target.FileVersion.ToString(4),
                AppHash = target.AppHash, DllHash = target.AppDllHash, PriorVersion = original.Version,
                PriorFileVersion = original.FileVersion?.ToString(4), PriorAppHash = original.AppHash, PriorDllHash = original.DllHash,
                BootIdentity = bootIdentity
            };

            internal bool IsValid() => Guid.TryParseExact(Folder, "N", out _) &&
                FileSafety.ValidVersion(FileVersion) && BanjianSetupRelease.DisplayMatches(Version, new Version(FileVersion)) &&
                FileSafety.ValidHash(AppHash) && FileSafety.ValidHash(DllHash) &&
                (BootIdentity is null || BootIdentity.Length <= 64) &&
                (PriorVersion is null ? PriorFileVersion is null && PriorAppHash is null && PriorDllHash is null :
                    FileSafety.ValidVersion(PriorFileVersion!) && BanjianSetupRelease.DisplayMatches(PriorVersion, new Version(PriorFileVersion!)) &&
                    new Version(PriorFileVersion!) < new Version(FileVersion) &&
                    FileSafety.ValidHash(PriorAppHash!) && FileSafety.ValidHash(PriorDllHash!));

            internal bool TargetMatches(BanjianMachineState actual) => actual.State == "INSTALLED" &&
                actual.Version == Version && actual.FileVersion?.ToString(4) == FileVersion &&
                FileSafety.Names.Equals(actual.AppHash, AppHash) && FileSafety.Names.Equals(actual.DllHash, DllHash);

            internal BanjianMachineState Original() => PriorVersion is null ? new("NOT_INSTALLED") :
                new("INSTALLED", PriorVersion, new Version(PriorFileVersion!), PriorAppHash, PriorDllHash);
        }
    }
}
