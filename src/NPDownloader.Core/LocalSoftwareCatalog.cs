#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace NPDownloader.Core
{
    internal sealed class LocalSoftwareCatalog(Uri address, Func<HttpMessageHandler> transport)
    {
        private const int MaxBytes = 256 * 1024;

        internal async Task<LocalRelease?> LatestAsync(CancellationToken token)
        {
            using var client = new HttpClient(transport()) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes)
                throw new UpdateException("CATALOG_UNAVAILABLE");
            using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var cancel = token.Register(body.Dispose);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int count;
            while ((count = await body.ReadAsync(chunk, 0, chunk.Length, token).ConfigureAwait(false)) != 0)
            {
                if (buffer.Length + count > MaxBytes) throw new UpdateException("INVALID_CATALOG");
                buffer.Write(chunk, 0, count);
            }
            return Parse(buffer.ToArray());
        }

        private static LocalRelease? Parse(byte[] data)
        {
            try
            {
                var json = new JavaScriptSerializer { MaxJsonLength = MaxBytes, RecursionLimit = 6 };
                var root = json.Deserialize<Dictionary<string, object>>(FileSafety.Utf8.GetString(data));
                if (root is null || root.Count != 1 || !root.TryGetValue("releases", out var releases) ||
                    releases is not System.Collections.IList entries || entries.Count > 256)
                    throw new UpdateException("INVALID_CATALOG");
                var versions = new Dictionary<string, ReleaseSource>(StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    if (entry is not Dictionary<string, object> row || row.Count != 4 ||
                        row["version"] is not string version || row["url"] is not string url ||
                        row["sha256"] is not string hash || row["sizeBytes"] is not (int or long) ||
                        versions.ContainsKey(version))
                        throw new UpdateException("INVALID_CATALOG");
                    versions.Add(version, new ReleaseSource(version, hash, url, Convert.ToInt64(row["sizeBytes"])));
                }
                var latest = versions.Values.OrderByDescending(release => Version.Parse(release.Version)).FirstOrDefault();
                return latest is null ? null : new LocalRelease(latest);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException or UpdateException)
            { throw new UpdateException("INVALID_CATALOG"); }
        }
    }
}
