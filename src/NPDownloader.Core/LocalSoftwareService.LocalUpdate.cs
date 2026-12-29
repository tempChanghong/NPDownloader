#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    public sealed class LocalUpdateImportResult
    {
        internal LocalUpdateImportResult(string message, LocalUpdatePreview? preview = null, bool filesMatch = false)
        { Message = message; Preview = preview; FilesMatch = filesMatch; }

        public string Message { get; }
        public LocalUpdatePreview? Preview { get; }
        public bool FilesMatch { get; }
    }

    public sealed class LocalUpdatePreview : IDisposable
    {
        private readonly LocalSoftwareService _owner;
        private string? _stage;

        internal LocalUpdatePreview(LocalSoftwareService owner, string stage, InnoInstallation original,
            VerifiedRelease release, string fileName, bool temporary = true, string? failedFile = null)
        {
            _owner = owner;
            _stage = stage;
            Original = original;
            TargetVersion = release.Version;
            ReleaseIdentity = release.Identity;
            SupportsRunningUpgrade = release.SupportsRunningUpgrade;
            FileName = fileName;
            Temporary = temporary;
            FailedFile = failedFile;
        }

        public string InstalledVersion => Original.Version;
        public string TargetVersion { get; }
        public string FileName { get; }
        public bool IsReinstall => Original.ReinstallReason != null;
        public bool IsRepair => !IsReinstall && InstalledVersion == TargetVersion;
        public string? FailedFile { get; }
        internal bool Temporary { get; }
        public bool SupportsRunningUpgrade { get; }
        internal InnoInstallation Original { get; }
        internal string ReleaseIdentity { get; }
        internal string? TakeStage(LocalSoftwareService owner) =>
            ReferenceEquals(owner, _owner) ? Interlocked.Exchange(ref _stage, null) : null;

        public void Dispose()
        {
            string? stage = Interlocked.Exchange(ref _stage, null);
            if (Temporary && stage is not null) ReleaseCache.DiscardLocal(stage);
        }
    }

    public sealed partial class LocalSoftwareService
    {
        public bool SupportsLocalUpdate => _cache is not null;

        public async Task<LocalUpdateImportResult> PreviewLocalUpdateAsync(string path, string expectedInstalledVersion,
            IProgress<int> progress, CancellationToken token)
        {
            if (!await _operation.WaitAsync(0).ConfigureAwait(false)) return new("已有本机操作在进行。");
            try
            {
                return await Task.Run(() => PreviewLocalUpdate(path, expectedInstalledVersion, progress, token), token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (IsServiceError(error))
            {
                if (token.IsCancellationRequested) return new("已取消导入，未启动安装。");
                return new(error switch
                {
                    UpdateException { Code: "VERSION_NOT_NEWER" } => "所选更新包的版本必须高于当前安装版本。",
                    IOException or UnauthorizedAccessException => "无法读取或暂存更新包。请检查 U 盘连接、本机权限和剩余空间。",
                    _ => Message(error)
                });
            }
            finally { _operation.Release(); }
        }

        private LocalUpdateImportResult PreviewLocalUpdate(string path, string expectedInstalledVersion,
            IProgress<int> progress, CancellationToken token)
        {
            if (_cache is null || _verifier is null) throw new UpdateException("UNTRUSTED_PACKAGE");
            string fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName) || !fileName.EndsWith(".npupdate.zip", StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("INVALID_PACKAGE");
            var original = RequireExpected(expectedInstalledVersion, checkBlocked: false) ??
                throw new UpdateException("INSTALLATION_CHANGED");
            string? stage = _cache.StageLocal(path, progress, token);
            try
            {
                using var directories = new WindowsFileLease(stage);
                using var verified = _verifier.Verify(stage);
                if (Version.Parse(verified.Version) <= Version.Parse(original.Version))
                    throw new UpdateException("VERSION_NOT_NEWER");
                if (!WindowsLocalSoftware.SameInstallation(_platform.Inspect(), original))
                    throw new UpdateException("INSTALLATION_CHANGED");
                token.ThrowIfCancellationRequested();
                var preview = new LocalUpdatePreview(this, stage, original, verified, fileName);
                stage = null;
                return new("更新包已验签，请确认版本后安装。", preview);
            }
            finally
            {
                if (stage is not null) ReleaseCache.DiscardLocal(stage);
            }
        }

        public Task<LocalSoftwareResult> InstallLocalUpdateAsync(LocalUpdatePreview preview,
            CancellationToken token, IProgress<LocalSoftwareStage>? stage = null) => RunAsync(async () =>
        {
            string? folder = preview.TakeStage(this);
            if (folder is null) throw new UpdateException("INVALID_PACKAGE");
            try
            {
                return await InstallPreparedAsync(preview.TargetVersion, preview.Original, folder, token, stage,
                    preview.ReleaseIdentity).ConfigureAwait(false);
            }
            finally { if (preview.Temporary) ReleaseCache.DiscardLocal(folder); }
        }, token);
    }
}
