using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeekHarness.VS
{
    // Providers are extensions and may ignore cancellation. Stop waiting at
    // the deadline but keep their slot until they have actually returned.
    internal static class SuggestionWorker
    {
        private static readonly List<object> Active = new List<object>();
        internal const int Capacity = 4;

        internal static async Task<T> RunAsync<T>(object provider, Func<CancellationToken, Task<T>> collect,
            TimeSpan timeout, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (Active)
            {
                if (Active.Count >= Capacity || Active.Exists(p => ReferenceEquals(p, provider)))
                    throw new InvalidOperationException("A previous suggestion query is still running.");
                Active.Add(provider);
            }

            var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            var work = Task.Run(async () =>
            {
                try
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    return await collect(deadline.Token).ConfigureAwait(false);
                }
                finally
                {
                    deadline.Dispose();
                    lock (Active) Active.RemoveAll(p => ReferenceEquals(p, provider));
                }
            });
            using (var timer = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                if (await Task.WhenAny(work, Task.Delay(timeout, timer.Token)).ConfigureAwait(false) == work)
                {
                    timer.Cancel();
                    try { return await work.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException("Suggestion provider cancelled or timed out.");
                    }
                }
                // Observe a late fault without blocking the editor or mutating
                // results that have already been returned to the caller.
                _ = work.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("Suggestion provider timed out.");
            }
        }
    }
}
