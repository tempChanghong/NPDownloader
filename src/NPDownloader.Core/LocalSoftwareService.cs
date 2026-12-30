#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    public sealed class LocalRelease
    {
        internal LocalRelease(ReleaseSource source) => Source = source;
        internal ReleaseSource Source { get; }
        public string Version => Source.Version;
        public long SizeBytes => Source.Bytes;
        public bool MatchesPackage(LocalRelease other) => Source.Version == other.Source.Version &&
            Source.Hash == other.Source.Hash && Source.Bytes == other.Source.Bytes;
    }

    public sealed class LocalSoftwareSnapshot
    {
        internal LocalSoftwareSnapshot(LocalInstallation local, LocalRelease? latest, bool packageReady, string? catalogProblem)
        {
            InstallationState = local.State;
            InstalledVersion = local.Installation?.Version;
            Original = local.Installation;
            InstallationIssue = local.InstallationIssue;
            Latest = latest;
            PackageReady = packageReady;
            BlockReason = local.BlockReason;
            CanStartInstall = local.CanStartInstall;
            UninstallProtection = local.UninstallProtection;
            CatalogProblem = catalogProblem;
        }

        public string InstallationState { get; }
        public bool NeedsReinstall => InstallationState == "REINSTALL";
        public bool CanRepairWith(string? target) => target != null && InstalledVersion is { } installed &&
            (target == installed || (NeedsReinstall && Version.Parse(target) > Version.Parse(installed)));
        internal InnoInstallation? Original { get; }
        public string? InstallationIssue { get; }
        public string? InstalledVersion { get; }
        public LocalRelease? Latest { get; }
        public bool HasUpdate => InstalledVersion is { } installed && Latest is { } latest && Version.Parse(latest.Version) > Version.Parse(installed);
        public bool PackageReady { get; }
        public string? BlockReason { get; }
        public bool CanStartInstall { get; }
        public string UninstallProtection { get; }
        public bool WaitingForToolsExit => BlockReason == WindowsLocalSoftware.RunningHint;
        public string? CatalogProblem { get; }
    }

    public enum LocalSoftwareStage { VerifyingPackage, WaitingForWindows, Running, CheckingInstallation, HandingOff, CheckingHost }

    public enum LocalSoftwareOutcome { BeforeNative, Confirmed, CanceledBeforeNative, DownloadInterrupted, NeedsInspection }

    internal sealed class LocalSoftwareAttempt(string version, string? originalRoot, string? manifestHash,
        bool restartUnconfirmed = false)
    {
        internal string Version { get; } = version;
        internal string? OriginalRoot { get; } = originalRoot;
        internal string? ManifestHash { get; } = manifestHash;
        internal bool RestartUnconfirmed { get; set; } = restartUnconfirmed;
        internal bool ExpectHost { get; set; }
        internal string? OriginalVersion { get; set; }
        internal string? UpgradeContext { get; set; }
        internal string ResultCode { get; set; } = "PREPARE";
        internal string? FailureNote { get; set; }
        internal bool IsUninstall => ManifestHash is null;
    }

    public sealed class LocalSoftwareResult
    {
        internal LocalSoftwareResult(string message, LocalSoftwareOutcome outcome = LocalSoftwareOutcome.BeforeNative,
            string? savedPath = null, LocalSoftwareAttempt? attempt = null, LocalInstallation? observed = null,
            bool? hostReady = null)
        { HostReady = hostReady; Message = message; Outcome = outcome; SavedPath = savedPath; Attempt = attempt; Observed = observed; }
        internal LocalSoftwareResult(string message, bool succeeded, string? savedPath = null)
            : this(message, succeeded ? LocalSoftwareOutcome.Confirmed : LocalSoftwareOutcome.BeforeNative, savedPath) { }
        public string Message { get; }
        public LocalSoftwareOutcome Outcome { get; }
        public bool Succeeded => Outcome == LocalSoftwareOutcome.Confirmed;
        // A later pipe probe can resolve slow startup, never Setup's session/task warning.
        internal bool? HostReady { get; }
        public bool RestartUnconfirmed => Succeeded && (HostReady == false || Attempt?.RestartUnconfirmed == true);
        internal string? UpgradeDiagnostic => Attempt?.UpgradeContext is { } context
            ? $"{context} · {Attempt.ResultCode}" + (HostReady is null ? "" : HostReady.Value ? "_HOST_OK" : "_HOST_PENDING") : null;
        public string? SavedPath { get; }
        internal LocalSoftwareAttempt? Attempt { get; }
        internal LocalInstallation? Observed { get; }
        public string? ObservedInstallationState => Observed?.State;
        public string? ObservedVersion => Observed?.Installation?.Version;

        public LocalSoftwareSnapshot? WithObservedInstallation(LocalSoftwareSnapshot? snapshot) => Observed is { } local
            ? new(local, snapshot?.Latest, snapshot?.PackageReady == true, snapshot?.CatalogProblem)
            : snapshot;
    }

    public sealed partial class LocalSoftwareService
    {
        private readonly LocalSoftwareCatalog? _catalog;
        private readonly OfflineToolsRelease? _builtIn;
        private readonly PackageVerifier? _verifier;
        private readonly ReleaseCache? _cache;
        private readonly ILocalSoftwarePlatform _platform;
        internal Func<CancellationToken, Task<string?>>? ReadHostVersionAsync { get; set; }
        private readonly string? _configurationProblem;
        private readonly SemaphoreSlim _operation = new(1, 1);
        private readonly CloudCheck<LocalRelease?> _catalogChecks = new();

        public LocalSoftwareService(string? catalogUri, string? publicKey, string cacheRoot)
            : this(catalogUri, publicKey, cacheRoot, new CloudRequestPolicy()) { }

        internal LocalSoftwareService(string? catalogUri, string? publicKey, string cacheRoot, CloudRequestPolicy requests)
            : this(catalogUri, publicKey, cacheRoot, new WindowsLocalSoftware(), CreateTransport,
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bundled"), requests) { }

        internal LocalSoftwareService(string? catalogUri, string? publicKey, string cacheRoot,
            ILocalSoftwarePlatform platform, Func<HttpMessageHandler> transport, string? bundleRoot = null,
            CloudRequestPolicy? requests = null)
        {
            _platform = platform;
            requests ??= new CloudRequestPolicy();
            if (string.IsNullOrWhiteSpace(publicKey))
            { _configurationProblem = "此版本未配置可信发布者，暂不能下载安装包。"; return; }
            try
            {
                _verifier = new PackageVerifier(publicKey);
                _cache = new ReleaseCache(FileSafety.DirectoryPath(cacheRoot), _verifier, transport, requests);
                _builtIn = OfflineToolsRelease.Read(bundleRoot);
            }
            catch (Exception error) when (WindowsLocalSoftware.IsMachineError(error))
            { _configurationProblem = "无法使用本机下载目录或可信发布者配置。"; return; }
            if (string.IsNullOrWhiteSpace(catalogUri))
            { _configurationProblem = "尚未配置云端软件目录。"; return; }
            if (!Uri.TryCreate(catalogUri, UriKind.Absolute, out var address) || !ReleaseSource.AllowedUrl(address) ||
                !string.IsNullOrEmpty(address.Query))
            { _configurationProblem = "软件目录地址无效。请核对安装包的 HTTPS 目录设置。"; return; }
            _catalog = new LocalSoftwareCatalog(address, transport, requests);
        }

        public string? BuiltInVersion => _builtIn?.Version;

        public Task<LocalSoftwareResult> InstallBuiltInAsync(IProgress<int> progress, CancellationToken token,
            IProgress<LocalSoftwareStage>? stage = null) =>
            RunAsync(async () =>
            {
                if (_builtIn is not { } release || _cache is null)
                    throw new UpdateException("INVALID_PACKAGE");
                var before = RequireExpected(null, checkBlocked: true);
                var folder = await Task.Run(() => _cache.PrepareBuiltInAsync(release, progress, token), token).ConfigureAwait(false);
                return await InstallPreparedAsync(release.Version, before, folder, token, stage).ConfigureAwait(false);
            }, token);

        private static HttpMessageHandler CreateTransport() =>
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false };

        public async Task<LocalSoftwareSnapshot> ReadLocalAsync(CancellationToken token) =>
            new(await Task.Run(_platform.Inspect, token).ConfigureAwait(false), null, false, null);

        public async Task<LocalSoftwareSnapshot> ReadAsync(CancellationToken token, IProgress<LocalSoftwareSnapshot>? localReady = null)
        {
            var local = await Task.Run(_platform.Inspect, token).ConfigureAwait(false);
            if (_catalog is null) return new(local, null, false, _configurationProblem);
            localReady?.Report(new(local, null, false, null));
            try
            {
                var latest = await _catalogChecks.ReadAsync(ReadLatestAsync, token).ConfigureAwait(false);
                if (latest is null) return new(local, null, false, null);
                bool ready = await Task.Run(() => IsCached(latest), token).ConfigureAwait(false);
                return new(local, latest, ready, null);
            }
            catch (Exception error) when (IsServiceError(error))
            {
                token.ThrowIfCancellationRequested();
                return new(local, null, false, error is UpdateException { Code: CloudRequestPolicy.RateLimited }
                    ? CloudRequestPolicy.RateLimitedMessage : "未能读取软件目录。请检查网络后刷新。");
            }
        }

        public Task<LocalSoftwareResult> DownloadAsync(LocalRelease release, string? savePath,
            IProgress<int> progress, CancellationToken token) => RunAsync(async () =>
        {
            var folder = await PrepareAsync(release, progress, token).ConfigureAwait(false);
            if (savePath is null) return new("安装包已下载并验签，尚未安装。", LocalSoftwareOutcome.Confirmed);
            using var verified = Verify(release.Version, folder);
            await Task.Run(() => Export(verified, savePath, token), token).ConfigureAwait(false);
            return new("安装包已保存并验签，尚未启动安装。", LocalSoftwareOutcome.Confirmed, savePath);
        }, token, downloading: true);

        public Task<LocalSoftwareResult> InstallAsync(LocalRelease release, string? expectedInstalledVersion,
            IProgress<int> progress, CancellationToken token, IProgress<LocalSoftwareStage>? stage = null) => RunAsync(async () =>
        {
            var before = RequireExpected(expectedInstalledVersion, checkBlocked: true, allowRunningUpgrade: true);
            if (before is not null && Version.Parse(release.Version) <= Version.Parse(before.Version))
                throw new UpdateException("VERSION_NOT_NEWER");
            var folder = await PrepareAsync(release, progress, token).ConfigureAwait(false);
            return await InstallPreparedAsync(release.Version, before, folder, token, stage).ConfigureAwait(false);
        }, token);

        private Task<LocalSoftwareResult> InstallPreparedAsync(string version, InnoInstallation? before, string folder,
            CancellationToken token, IProgress<LocalSoftwareStage>? stage, string? expectedReleaseIdentity = null) => Task.Run(async () =>
        {
            stage?.Report(LocalSoftwareStage.VerifyingPackage);
            using var directories = new WindowsFileLease(folder);
            string installer = FileSafety.Member(folder, "setup.exe");
            using var file = WindowsFileLease.ProtectFile(installer);
            using var verified = Verify(version, folder);
            if (expectedReleaseIdentity is not null && verified.Identity != expectedReleaseIdentity)
                throw new UpdateException("INVALID_PACKAGE");
            WindowsFileLease.MarkInternetDownload(installer);
            var live = _platform.Inspect();
            bool localUpgrade = WindowsLocalSoftware.CheckInstallHandoff(live, before, verified);
            if (before?.ReinstallReason == null && before?.Version == version && (expectedReleaseIdentity is null ||
                PackageVerifier.VerifyInstalledFiles(before, version, verified.PackageManifestSha256)))
                return new("安装状态已变化，请重新检查。未启动修复。");
            token.ThrowIfCancellationRequested();
            var attempt = new LocalSoftwareAttempt(version, before?.Root, verified.PackageManifestSha256)
            {
                ExpectHost = localUpgrade && live.WaitingForToolsExit,
                OriginalVersion = before?.Version,
                UpgradeContext = before is null ? null :
                    $"{(expectedReleaseIdentity is null ? "在线更新" : "本地导入")} · {before.Version} → {version} · 原目录 · " +
                    $"本机协议 {(live.SupportsRunningUpgrade ? 1 : 0)} · 安装包协议 {(verified.SupportsRunningUpgrade ? 1 : 0)}"
            };
            var result = RunNative(attempt, (starting, started) => _platform.Install(verified, before, starting, started), stage, localUpgrade);
            return await CheckRestoredHostAsync(result, stage).ConfigureAwait(false);
        }, token);

        public Task<LocalSoftwareResult> UninstallAsync(string expectedInstalledVersion, CancellationToken token,
            IProgress<LocalSoftwareStage>? stage = null, Guid? uninstallAttempt = null) =>
            RunAsync(() => Task.Run(() =>
            {
                var installed = RequireExpected(expectedInstalledVersion, checkBlocked: true)!;
                token.ThrowIfCancellationRequested();
                var attempt = new LocalSoftwareAttempt(installed.Version, installed.Root, null);
            return RunNative(attempt, (starting, started) => _platform.Uninstall(installed, starting, started, uninstallAttempt), stage);
            }, token), token);

        public Task<LocalSoftwareResult> RecheckAsync(LocalSoftwareResult previous, CancellationToken token) =>
            previous is { Attempt: { } attempt } &&
            (previous.Outcome == LocalSoftwareOutcome.NeedsInspection || previous.HostReady == false)
                ? Task.Run(() => CheckRestoredHostAsync(InspectAttempt(attempt, "已重新核对本机。"), null), token)
                : throw new ArgumentException("A pending local operation is required.", nameof(previous));

        private LocalSoftwareResult RunNative(LocalSoftwareAttempt attempt, Func<Action, Action, int> run,
            IProgress<LocalSoftwareStage>? stage, bool localUpgrade = false)
        {
            bool launchRequested = false;
            bool started = false;
            string? note;
            try
            {
                int exit = run(() =>
                {
                    launchRequested = true;
                    stage?.Report(LocalSoftwareStage.WaitingForWindows);
                }, () =>
                {
                    started = true;
                    stage?.Report(attempt.ExpectHost ? LocalSoftwareStage.HandingOff : LocalSoftwareStage.Running);
                });
                attempt.ResultCode = $"SETUP_{exit}";
                if (!attempt.IsUninstall && exit == 2)
                    return new("安装程序在开始写入前已取消。", LocalSoftwareOutcome.CanceledBeforeNative);
                if (localUpgrade && exit == WindowsLocalSoftware.RestartUnconfirmedExitCode)
                {
                    attempt.RestartUnconfirmed = true;
                    note = null;
                }
                else note = exit switch
                {
                    0 => null,
                    7 when localUpgrade => "安装器未返回具体交接原因。请核对课堂占用、管理验证和原桌面后台状态。",
                    7 when !attempt.IsUninstall => "安装准备检查未通过，安装程序已停止。",
                    8 when !attempt.IsUninstall => "安装准备检查要求重启 Windows，本次尚未安装。",
                    _ => $"Windows 程序退出代码 {exit}。"
                };
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 1223 && !started)
            { return new(Message(error), LocalSoftwareOutcome.CanceledBeforeNative); }
            catch (UpdateException error) when (started && localUpgrade && error.Code.StartsWith("LOCAL_UPGRADE_", StringComparison.Ordinal))
            {
                attempt.ResultCode = error.Code;
                note = Message(error);
            }
            catch (Exception error) when (launchRequested && IsServiceError(error))
            { attempt.ResultCode = "SETUP_UNKNOWN"; note = "无法确认 Windows 程序的执行结果。"; }

            attempt.FailureNote = note;
            stage?.Report(LocalSoftwareStage.CheckingInstallation);
            return InspectAttempt(attempt, note);
        }

        private async Task<LocalSoftwareResult> CheckRestoredHostAsync(LocalSoftwareResult result, IProgress<LocalSoftwareStage>? stage)
        {
            if (result.Attempt is not { ExpectHost: true } attempt) return result;
            // SNAPSHOT also covers the exclusive-open check after EXITED. Probe the old
            // pair in either case. A reply never proves installation or changes the failure.
            if (!result.Succeeded && (attempt.ResultCode is not ("LOCAL_UPGRADE_RECOVERY" or "LOCAL_UPGRADE_EXIT_TIMEOUT"
                    or "LOCAL_UPGRADE_CHECK_RELEASE" or "LOCAL_UPGRADE_SNAPSHOT") || result.Observed is not { State: "INSTALLED", Installation: { } original }
                || original.Version != attempt.OriginalVersion || attempt.OriginalRoot is null
                || !FileSafety.SamePath(original.Root, attempt.OriginalRoot))) return result;
            string? expected = result.Succeeded ? attempt.Version : attempt.OriginalVersion;
            stage?.Report(LocalSoftwareStage.CheckingHost);
            bool ready = false;
            // A pipe reply alone cannot establish that the original desktop is still present.
            if (result.Observed?.WaitingForToolsExit == true && ReadHostVersionAsync is { } read)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try { ready = await read(deadline.Token).ConfigureAwait(false) == expected; }
                catch (Exception error) when (IsServiceError(error) || error is TimeoutException) { }
            }
            if (!result.Succeeded)
                return new(result.Message + (ready ? $"原版后台 {expected} 已响应。" : "原版后台仍待核对。"),
                    result.Outcome, attempt: attempt, observed: result.Observed, hostReady: ready);
            // A pipe reply cannot override Setup's warning about desktop/task recovery.
            if (ready && !attempt.RestartUnconfirmed)
                return new(result.Message, result.Outcome, attempt: attempt, observed: result.Observed, hostReady: true);
            return new($"版本 {attempt.Version} 的文件已核对。" +
                (ready ? "后台版本一致，原桌面或登录启动登记待确认。" : "原会话的桌面、后台连接或运行版本待确认。") +
                "请打开 NPEduTools 核对，无需重复安装。", LocalSoftwareOutcome.Confirmed,
                attempt: attempt, observed: result.Observed, hostReady: ready);
        }

        private LocalSoftwareResult InspectAttempt(LocalSoftwareAttempt attempt, string? note)
        {
            LocalInstallation observed;
            try
            {
                observed = _platform.Inspect();
                if (attempt.IsUninstall && observed.State == "NOT_INSTALLED")
                    return new((note ?? "") + "Windows 已无 NPEduTools 安装登记。", LocalSoftwareOutcome.Confirmed, observed: observed);
                if (!attempt.IsUninstall && observed.State == "INSTALLED" && observed.Installation is { } installed &&
                    (attempt.OriginalRoot is null || FileSafety.SamePath(attempt.OriginalRoot, installed.Root)) &&
                    PackageVerifier.VerifyInstalledFiles(installed, attempt.Version, attempt.ManifestHash!))
                {
                    if (attempt.RestartUnconfirmed)
                        return new($"版本 {attempt.Version} 的文件已核对。原会话启动尚未确认，请打开 NPEduTools 核对。",
                            LocalSoftwareOutcome.Confirmed, attempt: attempt, observed: observed);
                    return new((note ?? "") + $"本机版本 {attempt.Version}，安装文件已核对。", LocalSoftwareOutcome.Confirmed,
                        attempt: attempt, observed: observed);
                }
            }
            catch (Exception error) when (IsServiceError(error))
            { observed = new("UNKNOWN"); }

            string evidence = observed.State switch
            {
                "INSTALLED" when observed.Installation is { } installed => $"Windows 当前登记版本 {installed.Version}。",
                "NOT_INSTALLED" => "Windows 当前没有 NPEduTools 安装登记。",
                _ => "暂时无法读取可信的 Windows 安装登记。"
            };
            string pendingNote = attempt.RestartUnconfirmed ? "安装程序未能确认原会话已重新启动。" : attempt.FailureNote ?? note ?? "";
            return new(pendingNote + evidence, LocalSoftwareOutcome.NeedsInspection,
                attempt: attempt, observed: observed);
        }

        public LocalSoftwareResult OpenInstalled(string expectedInstalledVersion)
        {
            try
            {
                _platform.Open(RequireExpected(expectedInstalledVersion, checkBlocked: false)!);
                return new("已请求打开 NPEduTools。", LocalSoftwareOutcome.Confirmed);
            }
            catch (Exception error) when (IsServiceError(error)) { return new(Message(error)); }
        }

        private async Task<LocalSoftwareResult> RunAsync(Func<Task<LocalSoftwareResult>> run, CancellationToken token,
            bool downloading = false)
        {
            token.ThrowIfCancellationRequested();
            if (!await _operation.WaitAsync(0).ConfigureAwait(false)) return new("已有本机操作在进行。");
            try { return await run().ConfigureAwait(false); }
            catch (Exception error) when (IsServiceError(error))
            {
                if (token.IsCancellationRequested) return new("已取消，未启动 Windows 程序。", LocalSoftwareOutcome.CanceledBeforeNative);
                if (downloading && error is (HttpRequestException or OperationCanceledException or System.Net.WebException
                    or UpdateException { Code: "DOWNLOAD_FAILED" }))
                    return new("下载未完成。请检查网络后重试。", LocalSoftwareOutcome.DownloadInterrupted);
                return new(Message(error));
            }
            finally { _operation.Release(); }
        }

        private InnoInstallation? RequireExpected(string? version, bool checkBlocked, bool allowRunningUpgrade = false)
        {
            var state = _platform.Inspect();
            if (state.State is "UNKNOWN" or "REINSTALL") throw new UpdateException("INSTALLATION_UNSUPPORTED");
            if (state.Installation?.Version != version) throw new UpdateException("INSTALLATION_CHANGED");
            if (checkBlocked && state.BlockReason is not null && !(allowRunningUpgrade && state.CanStartInstall))
                throw new UpdateException(allowRunningUpgrade && state.WaitingForToolsExit ? "TOOLS_EXIT_REQUIRED" : "IN_USE");
            return state.Installation;
        }

        private async Task<LocalRelease?> ReadLatestAsync(CancellationToken token)
        {
            if (_catalog is null) throw new UpdateException("CATALOG_UNAVAILABLE");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            var latest = await _catalog.LatestAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return latest;
        }

        private async Task<string> PrepareAsync(LocalRelease release, IProgress<int> progress, CancellationToken token)
        {
            if (_cache is null) throw new UpdateException("UNTRUSTED_PACKAGE");
            var current = await RequireCurrentReleaseAsync(release, token).ConfigureAwait(false);
            return await Task.Run(async () =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(15));
                return await _cache.PrepareAsync(current.Source, deadline.Token, progress, replaceInvalidCache: true,
                    beforePublish: cancellation => RequireCurrentReleaseAsync(current, cancellation)).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }

        private async Task<LocalRelease> RequireCurrentReleaseAsync(LocalRelease release, CancellationToken token)
        {
            LocalRelease? current;
            try { current = await ReadLatestAsync(token).ConfigureAwait(false); }
            catch (Exception error) when (IsServiceError(error) &&
                error is not UpdateException { Code: CloudRequestPolicy.RateLimited })
            {
                token.ThrowIfCancellationRequested();
                throw new UpdateException("CATALOG_UNAVAILABLE");
            }
            if (current is null || !release.MatchesPackage(current))
                throw new UpdateException("RELEASE_CHANGED");
            return current;
        }

        private VerifiedRelease Verify(string version, string folder)
        {
            var verified = _verifier!.Verify(folder);
            if (verified.Version == version) return verified;
            verified.Dispose();
            throw new UpdateException("INVALID_PACKAGE");
        }

        private bool IsCached(LocalRelease release)
        {
            try
            {
                string directory = _cache!.PackageDirectory(release.Source);
                if (!Directory.Exists(directory)) return false;
                using var verified = Verify(release.Version, directory);
                return true;
            }
            catch (Exception error) when (IsServiceError(error)) { return false; }
        }

        private static void Export(VerifiedRelease verified, string destination, CancellationToken token)
        {
            string path = Path.GetFullPath(destination);
            string directory = Path.GetDirectoryName(path) ?? throw new UpdateException("INVALID_PATH");
            using var directories = new WindowsFileLease(directory);
            path = FileSafety.Member(directory, Path.GetFileName(path));
            if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) || File.Exists(path))
                throw new UpdateException("DESTINATION_EXISTS");
            string temporary = FileSafety.Member(directory, ".npdownload-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    verified.CopyInstaller(stream);
                    stream.Flush(true);
                }
                token.ThrowIfCancellationRequested();
                WindowsFileLease.MarkInternetDownload(temporary);
                File.Move(temporary, path);
            }
            finally { File.Delete(temporary); }
        }

        private static bool IsServiceError(Exception error) => WindowsLocalSoftware.IsMachineError(error) ||
            error is HttpRequestException or OperationCanceledException or System.Net.WebException or CryptographicException;

        private static string Message(Exception error) => error switch
        {
            Win32Exception { NativeErrorCode: 1223 } => "已取消 Windows 确认，本次操作未开始。",
            UpdateException { Code: "INVALID_PACKAGE" or "UNTRUSTED_PACKAGE" } => "安装包校验失败，未启动安装。请检查软件来源并重试。",
            UpdateException { Code: "TOOLS_EXIT_REQUIRED" } => WindowsLocalSoftware.LegacyHint,
            UpdateException { Code: "PACKAGE_EXIT_REQUIRED" } => WindowsLocalSoftware.LegacyPackageHint,
            UpdateException { Code: "REPAIR_EXIT_REQUIRED" } => "同版本修复前请保存课堂工作并从托盘完整退出。",
            UpdateException { Code: "LOCAL_UPGRADE_DRAFT" } => "请先保存或还原 ClassIsland 路径，再更新。",
            UpdateException { Code: "LOCAL_UPGRADE_WINDOW" } => "请先处理桌面通知、关闭编辑或管理窗口，并移开侧栏焦点后重试。",
            UpdateException { Code: "LOCAL_UPGRADE_RECORDING" } => "正在录课或保存录像。请等待保存完成后重试。",
            UpdateException { Code: "LOCAL_UPGRADE_STUDY" } => "自习或考试进行中。请在结束后重试。",
            UpdateException { Code: "LOCAL_UPGRADE_ACTIVITY" } => "课堂操作尚未完成。请等待操作结束后重试。",
            UpdateException { Code: "LOCAL_UPGRADE_RUNTIME" } => WindowsLocalSoftware.RuntimeHint,
            UpdateException { Code: "LOCAL_UPGRADE_BUSY" } => "课堂仍在使用。请等待录课保存、结束自习，关闭编辑或管理窗口后重试。",
            UpdateException { Code: "LOCAL_UPGRADE_POLICY" } => "管理验证未通过或学校策略不允许。请在原桌面完成验证，或联系管理员。",
            UpdateException { Code: "LOCAL_UPGRADE_RECOVERY" } => "更新中断，原会话或守护恢复待核对。请管理员检查维护记录。",
            UpdateException { Code: "LOCAL_UPGRADE_SNAPSHOT" } => "原安装文件被占用或发生变化，未开始写入。请等待文件释放后重试。",
            UpdateException { Code: "LOCAL_UPGRADE_NO_REPLY" } => "未收到原桌面答复。请查看 NPEduTools 管理验证窗口及后台连接，本次未更新。",
            UpdateException { Code: "LOCAL_UPGRADE_EXPIRED" } => "准备时间过长，本次未更新。请重新发起更新并完成验证。",
            UpdateException { Code: "LOCAL_UPGRADE_EXIT_TIMEOUT" } => "原程序未及时退出，未开始写入。请先核对原桌面与后台状态。",
            UpdateException { Code: "LOCAL_UPGRADE_TIMEOUT" } => "交接等待超时。请检查原桌面的验证窗口和后台响应后重试。",
            UpdateException { Code: "LOCAL_UPGRADE_UNAVAILABLE" } => "未能确认原桌面与后台的连接。请在原账号打开 NPEduTools 并检查登录启动登记。",
            UpdateException { Code: "LOCAL_UPGRADE_PREFLIGHT" } => "安装前检查未通过。请核对原安装目录和系统权限。",
            UpdateException { Code: "LOCAL_UPGRADE_CHECK_RELEASE" } => "仍有组件或启动任务未完成交接。请管理员核对安装状态。",
            UpdateException { Code: "LOCAL_UPGRADE_HANDOFF" } => "未能安全完成后台交接。请管理员核对维护记录。",
            UpdateException { Code: "IN_USE" } => "本机有正在运行或等待核对的操作，请查看刷新后的提示再重试。",
            UpdateException { Code: "INSTALLATION_CHANGED" or "INSTALLATION_UNSUPPORTED" or "VERSION_NOT_NEWER" } =>
                "本机安装状态或版本已变化，请刷新核对后再操作。",
            UpdateException { Code: "INSTALL_UNCONFIRMED" or "UNINSTALL_UNCONFIRMED" or "OPERATION_UNCONFIRMED" } =>
                "无法确认操作已完成。请核对本机版本和 Windows 安装登记。",
            UpdateException { Code: "DESTINATION_EXISTS" } => "目标位置已有文件或不是 EXE 路径。请另选文件名。",
            UpdateException { Code: "UNSAFE_LOCATION" or "INVALID_PATH" } => "无法核实本机文件位置，本次操作已停止。",
            UpdateException { Code: "RELEASE_CHANGED" } => "云端发行信息已变化，请刷新并确认当前版本后再试。",
            UpdateException { Code: "CATALOG_UNAVAILABLE" } => "暂时无法核对云端发行信息，请检查网络后重试。",
            UpdateException { Code: CloudRequestPolicy.RateLimited } => CloudRequestPolicy.RateLimitedMessage,
            UpdateException { Code: "DOWNLOAD_FAILED" } or HttpRequestException or OperationCanceledException or System.Net.WebException =>
                "下载未完成。请检查网络后重试。",
            _ => "操作未完成。请核对本机权限、文件和安装程序提示。"
        };
    }
}
