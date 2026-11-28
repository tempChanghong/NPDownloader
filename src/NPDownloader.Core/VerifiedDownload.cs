using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    internal static class VerifiedDownload
    {
        internal static async Task CopyAsync(Stream input, Stream output, long expectedBytes, string expectedHash,
            IProgress<int> progress, CancellationToken token)
        {
            using var cancelRead = token.Register(input.Dispose);
            using var sha = SHA256.Create();
            var buffer = new byte[81920];
            long total = 0;
            int lastPercent = -1;
            while (true)
            {
                int count;
                try { count = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false); }
                catch (IOException) { throw new UpdateException("DOWNLOAD_FAILED"); }
                if (count == 0) break;
                total += count;
                if (total > expectedBytes) throw new UpdateException("INVALID_PACKAGE");
                sha.TransformBlock(buffer, 0, count, buffer, 0);
                await output.WriteAsync(buffer, 0, count, token).ConfigureAwait(false);
                int percent = (int)(total * 100 / expectedBytes);
                if (percent != lastPercent) { progress?.Report(percent); lastPercent = percent; }
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            if (total < expectedBytes) throw new UpdateException("DOWNLOAD_FAILED");
            if (!string.Equals(BitConverter.ToString(sha.Hash).Replace("-", ""), expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("INVALID_PACKAGE");
        }
    }
}
