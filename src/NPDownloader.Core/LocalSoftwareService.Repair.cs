#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    public sealed partial class LocalSoftwareService
    {
        public async Task<LocalUpdateImportResult> PreviewRepairAsync(LocalSoftwareSnapshot snapshot,
            string? archive, IProgress<int> progress, CancellationToken token)
        {
            if (_cache is null || _verifier is null || snapshot.Original is not { } original ||
                snapshot.InstallationState != "INSTALLED")
                return new("无法核实原安装或发布者，请联系管理员。");
            if (!await _operation.WaitAsync(0).ConfigureAwait(false)) return new("已有本机操作在进行。");
            string? temporary = null;
            try
            {
                return await Task.Run(async () =>
                {
                    CheckOriginal();
                    string folder, source;
                    if (archive is not null)
                    {
                        if (!archive.EndsWith(".npupdate.zip", StringComparison.OrdinalIgnoreCase))
                            throw new UpdateException("INVALID_PACKAGE");
                        source = Path.GetFileName(archive);
                        folder = temporary = _cache.StageLocal(archive, progress, token);
                    }
                    else if (_builtIn is { } bundled && bundled.Version == original.Version)
                    {
                        source = "内置安装包";
                        folder = await _cache.PrepareBuiltInAsync(bundled, progress, token).ConfigureAwait(false);
                    }
                    else if (snapshot.Latest is { } latest && latest.Version == original.Version)
                    {
                        source = "软件目录";
                        folder = await PrepareAsync(latest, progress, token).ConfigureAwait(false);
                    }
                    else return new LocalUpdateImportResult($"未找到同版安装包，请选择 {original.Version} 的签名更新包。");

                    using var directories = new WindowsFileLease(folder);
                    using var verified = _verifier.Verify(folder);
                    if (verified.Version != original.Version)
                        return new LocalUpdateImportResult($"修复需要 {original.Version} 的安装包，所选版本为 {verified.Version}。");
                    token.ThrowIfCancellationRequested();
                    bool matches = PackageVerifier.VerifyInstalledFiles(original, verified.Version,
                        verified.PackageManifestSha256, out string failedFile);
                    token.ThrowIfCancellationRequested();
                    CheckOriginal();
                    if (matches) return new LocalUpdateImportResult("安装文件与签名清单一致，无需修复。", filesMatch: true);
                    var preview = new LocalUpdatePreview(this, folder, original, verified, source, temporary is not null, failedFile);
                    temporary = null; // Only imported packages are owned by the preview.
                    return new LocalUpdateImportResult("安装文件未通过核对，请确认是否修复。", preview);
                }, token).ConfigureAwait(false);
            }
            catch (Exception error) when (IsServiceError(error))
            {
                return new(token.IsCancellationRequested ? "已取消核对，未启动修复。" : Message(error));
            }
            finally
            {
                _operation.Release();
                if (temporary is not null) ReleaseCache.DiscardLocal(temporary);
            }

            void CheckOriginal()
            {
                var current = _platform.Inspect();
                if (!WindowsLocalSoftware.SameInstallation(current, original))
                    throw new UpdateException("INSTALLATION_CHANGED");
                if (current.BlockReason is not null) throw new UpdateException("IN_USE");
            }
        }
    }
}
