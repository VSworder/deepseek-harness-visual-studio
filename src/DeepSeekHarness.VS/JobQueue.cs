using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DeepSeekHarness.VS
{
    internal sealed class JobResult
    {
        public readonly bool Succeeded, Cancelled;
        public readonly object Result;

        public JobResult(bool succeeded, object result, bool cancelled = false)
        {
            Succeeded = succeeded;
            Result = result;
            Cancelled = cancelled;
        }
    }

    // Per bridge. A stop request retains the slot until its runner has finished
    // cleanup. The approval step also owns the slot and consumes the timeout.
    internal sealed class JobQueue : IDisposable
    {
        private sealed class Job
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
            internal string Tool, State = "awaiting_approval", Progress = "Waiting for Visual Studio approval.";
            internal string StopReason, Error;
            internal int Timeout;
            internal object Result;
        }

        private readonly object _sync = new object();
        private readonly Queue<Job> _recent = new Queue<Job>();
        private readonly Action<string> _log;
        private Job _active;
        private bool _closed;

        public JobQueue(Action<string> log) { _log = log; }

        public string Start(string tool, int seconds, Func<CancellationToken, Task<bool>> approve,
            Func<Action<string>, CancellationToken, Task<JobResult>> run)
        {
            if (seconds < 1 || seconds > 3600)
                throw new ArgumentException("timeoutSeconds must be between 1 and 3600.");
            lock (_sync)
            {
                if (_closed) throw new ObjectDisposedException("The Visual Studio bridge");
                if (_active != null)
                    throw new InvalidOperationException("A build or test job is already pending or running in this instance.");
                var job = new Job { Tool = tool, Timeout = seconds };
                _active = job;
                _recent.Enqueue(job);
                if (_recent.Count > 16) _recent.Dequeue();
                _ = Task.Run(() => ExecuteAsync(job, approve, run));
                return Snapshot(job);
            }
        }

        private async Task ExecuteAsync(Job job, Func<CancellationToken, Task<bool>> approve,
            Func<Action<string>, CancellationToken, Task<JobResult>> run)
        {
            var token = job.Stop.Token;
            string outcome = "failed", error = null;
            JobResult result = null;
            long Remaining() => job.Timeout * 1000L - job.Clock.ElapsedMilliseconds;
            using (var timer = new Timer(_ => RequestStop(job, "timed_out"), null,
                                          Math.Max(0, Remaining()), Timeout.Infinite))
            {
                try
                {
                    if (Remaining() <= 0) RequestStop(job, "timed_out");
                    token.ThrowIfCancellationRequested();
                    if (!await approve(token).ConfigureAwait(false))
                    {
                        outcome = "rejected";
                    }
                    else
                    {
                        if (Remaining() <= 0) RequestStop(job, "timed_out");
                        lock (_sync)
                        {
                            if (job.StopReason != null) return;
                            job.State = "running";
                            job.Progress = "Starting " + job.Tool;
                        }
                        _log("job: approved " + job.Tool);
                        result = await run(message =>
                        {
                            lock (_sync)
                                if (job == _active && job.StopReason == null) job.Progress = message;
                        }, token).ConfigureAwait(false);
                        outcome = result.Cancelled ? "cancelled" : result.Succeeded ? "succeeded" : "failed";
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) { error = ex.GetBaseException().Message; }
                finally
                {
                    lock (_sync)
                    {
                        job.Clock.Stop();
                        job.State = job.StopReason ?? (Remaining() <= 0 ? "timed_out" : outcome);
                        job.Progress = null;
                        job.Result = result?.Result;
                        job.Error = error;
                        _active = null;
                    }
                    job.Stop.Dispose();
                    _log("job: " + job.Tool + " " + job.State + " in " + job.Clock.ElapsedMilliseconds +
                         " ms" + (error == null ? "" : " (" + error + ")"));
                }
            }
        }

        public string Inspect(string id, bool cancel)
        {
            Job job;
            lock (_sync)
                job = _recent.FirstOrDefault(j => j.Id == id)
                    ?? throw new ArgumentException("Unknown or expired jobId for this Visual Studio instance.");
            if (cancel) RequestStop(job, "cancelled");
            lock (_sync) return Snapshot(job);
        }

        // Only published terminal results are immutable. Never substitute the
        // current Test Explorer snapshot for a missing or expired job.
        internal object CompletedTestResult(string id)
        {
            lock (_sync)
            {
                var job = _recent.FirstOrDefault(j => j.Id == id)
                    ?? throw new ArgumentException("Unknown or expired jobId for this Visual Studio instance.");
                if (job.Tool != "run_tests")
                    throw new ArgumentException("Expected a run_tests jobId.");
                if ((job.State != "succeeded" && job.State != "failed") || job.Result == null)
                    throw new InvalidOperationException("No completed test report. Check get_job for the state and error.");
                return job.Result;
            }
        }

        private void RequestStop(Job job, string reason)
        {
            lock (_sync)
            {
                if (job != _active || job.StopReason != null) return;
                job.StopReason = reason;
                job.State = "cancelling";
                job.Progress = reason == "timed_out" ? "Timeout reached. Stopping." : "Cancellation requested.";
            }
            // Cancellation may call back into VS or the process runner.
            try { job.Stop.Cancel(); }
            catch (ObjectDisposedException) { /* Already completed. */ }
            catch (AggregateException ex) { _log("job: cancellation failed: " + ex.GetBaseException().Message); }
        }

        private static string Snapshot(Job job) => new JavaScriptSerializer().Serialize(new
        {
            jobId = job.Id, tool = job.Tool, state = job.State, progress = job.Progress,
            elapsedMs = job.Clock.ElapsedMilliseconds, timeoutSeconds = job.Timeout,
            error = job.Error, result = job.Result
        });

        public void Dispose()
        {
            Job job;
            lock (_sync) { _closed = true; job = _active; }
            if (job != null) RequestStop(job, "cancelled");
        }
    }
}
