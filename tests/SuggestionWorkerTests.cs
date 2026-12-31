using System;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekHarness.VS;

internal static class SuggestionWorkerTests
{
    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Suggestion worker test failed.");
    }

    private static void Main()
    {
        var caller = Thread.CurrentThread.ManagedThreadId;
        var provider = new object();
        var entered = new ManualResetEventSlim();
        var barrier = new ManualResetEventSlim();
        var done = new ManualResetEventSlim();
        var limit = TimeSpan.FromMilliseconds(500);
        int worker = 0;
        var slow = SuggestionWorker.RunAsync(provider, token =>
        {
            worker = Thread.CurrentThread.ManagedThreadId;
            entered.Set();
            barrier.Wait(TimeSpan.FromSeconds(5)); // ignores cancellation like a synchronous extension
            done.Set();
            return Task.FromResult(1);
        }, limit, CancellationToken.None);
        try
        {
            Check(entered.Wait(TimeSpan.FromSeconds(2)) && worker != caller);
            try { slow.GetAwaiter().GetResult(); throw new Exception("Expected deadline."); }
            catch (TimeoutException) { Check(!done.IsSet); }
            try
            {
                SuggestionWorker.RunAsync(provider, t => Task.FromResult(2), limit, CancellationToken.None)
                    .GetAwaiter().GetResult();
                throw new Exception("Provider entered twice.");
            }
            catch (InvalidOperationException ex) { Check(ex.Message.Contains("still running")); }
            Check(SuggestionWorker.RunAsync(new object(), t => Task.FromResult(3), limit, CancellationToken.None)
                .GetAwaiter().GetResult() == 3);
        }
        finally { barrier.Set(); }
        Check(done.Wait(TimeSpan.FromSeconds(2)));
        try
        {
            SuggestionWorker.RunAsync(provider, t => Task.FromResult(4), limit, new CancellationToken(true))
                .GetAwaiter().GetResult();
            throw new Exception("Expected cancellation.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("Suggestion worker: 6 checks passed.");
    }
}
