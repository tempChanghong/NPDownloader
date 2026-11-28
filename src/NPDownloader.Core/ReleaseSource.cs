using System;

namespace NPDownloader.Core
{
    internal sealed class ReleaseSource
    {
        internal ReleaseSource(string version, string hash, string address, long bytes)
        {
            if (!FileSafety.ValidVersion(version) || !FileSafety.ValidHash(hash) || hash != hash.ToLowerInvariant() ||
                bytes < 1 || bytes > 4L * 1024 * 1024 * 1024 ||
                !Uri.TryCreate(address, UriKind.Absolute, out var url) || !AllowedUrl(url))
                throw new UpdateException("INVALID_REQUEST");
            Version = version;
            Hash = hash;
            Url = url;
            Bytes = bytes;
        }

        internal string Version { get; }
        internal string Hash { get; }
        internal Uri Url { get; }
        internal long Bytes { get; }
        internal static bool AllowedUrl(Uri url) => url != null && url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps &&
            string.IsNullOrEmpty(url.UserInfo) && string.IsNullOrEmpty(url.Fragment);
    }
}
