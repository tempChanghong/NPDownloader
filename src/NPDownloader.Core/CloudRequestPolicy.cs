#nullable enable
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    internal sealed class CloudRequestPolicy(Func<DateTimeOffset>? clock = null)
    {
        internal const string RateLimited = "CLOUD_RATE_LIMITED";
        internal const string RateLimitedMessage = "云端请求暂受限，请稍后再试。";
        private readonly object _gate = new();
        private readonly Dictionary<string, Cooldown> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
        private readonly Random _jitter = new();
        private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

        internal async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var origin = request.RequestUri!.GetLeftPart(UriPartial.Authority);
            Cooldown? before;
            lock (_gate)
            {
                _cooldowns.TryGetValue(origin, out before);
                if (before is not null && before.Until > Now) throw new UpdateException(RateLimited);
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((response.RequestMessage?.RequestUri ?? request.RequestUri) == request.RequestUri)
            {
                lock (_gate)
                {
                    _cooldowns.TryGetValue(origin, out var current);
                    if ((int)response.StatusCode == 429)
                    {
                        var now = Now;
                        int failures = current?.Failures ?? 0;
                        if (ReferenceEquals(current, before)) failures = Math.Min(failures + 1, 5);
                        failures = Math.Max(1, failures);
                        var retry = response.Headers.RetryAfter;
                        var delay = retry?.Date is DateTimeOffset retryAt
                            ? retryAt - (response.Headers.Date ?? now)
                            : retry?.Delta;
                        if (delay is null || delay <= TimeSpan.Zero)
                            delay = TimeSpan.FromSeconds(Math.Min(60, 10 << (failures - 1)) + _jitter.NextDouble() * 2);
                        var resume = now.Add(delay.Value);
                        if (current is not null && current.Until > resume) resume = current.Until;
                        _cooldowns[origin] = new Cooldown(resume, failures);
                        response.Dispose();
                        throw new UpdateException(RateLimited);
                    }
                    if ((response.IsSuccessStatusCode || (int)response.StatusCode is 404 or 410) &&
                        before is not null && ReferenceEquals(current, before))
                        _cooldowns.Remove(origin);
                }
            }
            return response;
        }

        private sealed class Cooldown(DateTimeOffset until, int failures)
        {
            internal DateTimeOffset Until { get; } = until;
            internal int Failures { get; } = failures;
        }
    }
}
