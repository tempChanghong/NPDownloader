#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    internal sealed class CloudRequestPolicy(Func<DateTimeOffset>? utcClock = null, Func<TimeSpan>? elapsedClock = null)
    {
        internal const string RateLimited = "CLOUD_RATE_LIMITED";
        internal const string RateLimitedMessage = "云端请求暂受限，请稍后再试。";
        private readonly object _gate = new();
        private readonly Dictionary<string, Cooldown> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
        private readonly Random _jitter = new();
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private TimeSpan Elapsed => elapsedClock?.Invoke() ?? _stopwatch.Elapsed;

        internal async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var origin = request.RequestUri!.GetLeftPart(UriPartial.Authority);
            Cooldown? before;
            lock (_gate)
            {
                _cooldowns.TryGetValue(origin, out before);
                if (before is not null && before.Until > Elapsed) throw new UpdateException(RateLimited);
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((response.RequestMessage?.RequestUri ?? request.RequestUri) == request.RequestUri)
            {
                lock (_gate)
                {
                    _cooldowns.TryGetValue(origin, out var current);
                    if ((int)response.StatusCode == 429)
                    {
                        int failures = current?.Failures ?? 0;
                        if (ReferenceEquals(current, before)) failures = Math.Min(failures + 1, 5);
                        failures = Math.Max(1, failures);
                        var retry = response.Headers.RetryAfter;
                        var delay = retry?.Date is DateTimeOffset retryAt
                            ? retryAt - (response.Headers.Date ?? utcClock?.Invoke() ?? DateTimeOffset.UtcNow)
                            : retry?.Delta;
                        if (delay is null || delay <= TimeSpan.Zero)
                            delay = TimeSpan.FromSeconds(Math.Min(60, 10 << (failures - 1)) + _jitter.NextDouble() * 2);
                        var resume = Elapsed + delay.Value;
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

        private sealed class Cooldown(TimeSpan until, int failures)
        {
            internal TimeSpan Until { get; } = until;
            internal int Failures { get; } = failures;
        }
    }
}
