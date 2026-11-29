#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NPDownloader.Core
{
    // Share a live catalog read only while it still has callers. No completed result is cached.
    internal sealed class CloudCheck<T>
    {
        private readonly object _gate = new();
        private Read? _active;

        internal async Task<T> ReadAsync(Func<CancellationToken, Task<T>> fetch, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Read read;
            lock (_gate)
            {
                if (_active is null || _active.Result.IsCompleted) _active = new Read(fetch);
                read = _active;
                read.Waiters++;
            }

            int detached = 0;
            void Detach()
            {
                if (Interlocked.Exchange(ref detached, 1) != 0) return;
                bool retire;
                lock (_gate)
                {
                    retire = --read.Waiters == 0;
                    if (retire && ReferenceEquals(_active, read)) _active = null;
                }
                if (retire) read.Retire();
            }

            try
            {
                if (token.CanBeCanceled)
                {
                    var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = token.Register(() =>
                    {
                        // An immediate manual retry may start before the old waiter's continuation runs.
                        try { Detach(); }
                        finally { canceled.TrySetResult(true); }
                    });
                    await Task.WhenAny(read.Result, canceled.Task).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                return await read.Result.ConfigureAwait(false);
            }
            finally { Detach(); }
        }

        private sealed class Read
        {
            private readonly CancellationTokenSource _lifetime = new();

            internal Read(Func<CancellationToken, Task<T>> fetch) => Result = StartAsync(fetch, _lifetime.Token);
            internal Task<T> Result { get; }
            internal int Waiters { get; set; }

            private static async Task<T> StartAsync(Func<CancellationToken, Task<T>> fetch, CancellationToken token) =>
                await fetch(token).ConfigureAwait(false);

            internal void Retire()
            {
                try
                {
                    if (!Result.IsCompleted) _lifetime.Cancel();
                }
                finally
                {
                    _ = Result.ContinueWith(completed =>
                    {
                        _ = completed.Exception;
                        _lifetime.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
    }
}
