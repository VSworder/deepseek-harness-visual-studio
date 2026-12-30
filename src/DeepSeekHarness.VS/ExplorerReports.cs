using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestWindow.Extensibility;

namespace DeepSeekHarness.VS
{
    internal sealed class ExplorerReports
    {
        public readonly string runner = "test_explorer";
        public readonly string source = "Visual Studio Test Explorer execution events";
        public string solution, operation, requestType;
        public bool completed, cancelled, cancellationRequested;
        public bool mayStillBeRunning => !completed;
        public readonly bool cancellationSent = false;
        public bool? runSucceeded, canceledOrAborted;
        public long? total, passed, failed, skipped, other, durationMs;
        public object explorerSnapshot;
        public readonly List<string> warnings = new List<string>();

        internal bool Succeeded => completed && !cancelled && !cancellationRequested &&
            runSucceeded == true && canceledOrAborted == false && passed > 0 && failed == 0 && other == 0;

        // The public IOperation contract exposes lifecycle and duration, but
        // no per-run counts. Read only the known TestWindow response shape.
        // Missing or changed metadata cannot turn a global snapshot into a pass.
        private static object Read(object value, string property)
        {
            for (var type = value?.GetType(); type != null; type = type.BaseType)
            {
                var info = type.GetProperty(property, BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (info != null) return info.GetValue(value);
            }
            return null;
        }

        internal static string OperationName(object request) => Read(request, "Operation")?.GetType().Name;

        internal void ReadResponse(object request)
        {
            requestType = request?.GetType().FullName;
            operation = operation ?? OperationName(request);
            if (operation != "RunAllOperation" && operation != "RunAllWithoutHotReloadOperation")
            {
                warnings.Add("Could not associate this execution with Run All Tests. Outcome unconfirmed.");
                return;
            }
            var response = Read(request, "Response");
            canceledOrAborted = Read(request, "IsCanceledOrAborted") as bool?;
            runSucceeded = Read(response, "IsSucceeded") as bool?;
            if (Read(response, "ElapsedTime") is TimeSpan time && time >= TimeSpan.Zero)
                durationMs = (long)time.TotalMilliseconds;
            if (!(Read(response, "TotalTests") is long all) || !(Read(response, "PassedTests") is long pass) ||
                !(Read(response, "FailedTests") is long fail) || !(Read(response, "SkippedTests") is long skip))
            {
                warnings.Add("Test Explorer did not expose per-run result counts.");
                return;
            }
            if (all < 0 || pass < 0 || fail < 0 || skip < 0 || pass > all || fail > all - pass ||
                skip > all - pass - fail)
            {
                warnings.Add("Test Explorer returned inconsistent per-run counts.");
                return;
            }
            total = all;
            passed = pass;
            failed = fail;
            skipped = skip;
            other = all - pass - fail - skip;
            if (runSucceeded == null || canceledOrAborted == null)
                warnings.Add("Test Explorer did not confirm the execution outcome.");
            else if (canceledOrAborted == true) warnings.Add("Test execution was cancelled or aborted.");
            else if (pass + fail == 0) warnings.Add("No tests passed or failed.");
            else if (other > 0) warnings.Add("Some tests have an unknown outcome.");
            else if (runSucceeded == false && fail == 0) warnings.Add("Test Explorer reported an unsuccessful run.");
            if (fail > 0) warnings.Add("Inspect Test Explorer for individual failures and stack traces.");
        }
    }

    // MEF notifications can arrive on worker threads. Only pair a terminal
    // notification with the request object whose start we actually witnessed.
    internal sealed class ExplorerObservation
    {
        private readonly object _sync = new object();
        private object _request;
        private bool _armed;
        public readonly ExplorerReports Report = new ExplorerReports();
        public readonly TaskCompletionSource<bool> Finished =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Arm()
        {
            lock (_sync)
            {
                if (Finished.Task.IsCompleted) throw new InvalidOperationException("Another test execution is active.");
                _armed = true;
            }
        }

        internal void Stop(string reason)
        {
            lock (_sync)
            {
                if (Finished.Task.IsCompleted) return;
                Report.warnings.Add(reason);
                Finished.TrySetResult(false);
            }
        }

        internal void Observe(TestOperationStates state, object request)
        {
            lock (_sync)
            {
                if (Finished.Task.IsCompleted) return;
                // A cold Run All may finish several setup/discovery operation sets
                // before the first test starts. Only an execution event can finish
                // this observation. The job token bounds the wait if none arrives.
                switch (state)
                {
                    case TestOperationStates.TestExecutionStarting:
                    case TestOperationStates.TestExecutionStarted:
                        if (!_armed || (_request != null && !ReferenceEquals(request, _request)))
                        {
                            Stop("Another test execution was observed. Cannot confirm the result.");
                            break;
                        }
                        if (request == null) break;
                        _request = request;
                        Report.operation = ExplorerReports.OperationName(request);
                        break;
                    case TestOperationStates.TestExecutionFinished:
                    case TestOperationStates.TestExecutionCancelAndFinished:
                        if (request == null || !ReferenceEquals(request, _request))
                        {
                            Stop("Test Explorer completion could not be matched to a started request.");
                            break;
                        }
                        Report.completed = true;
                        Report.cancelled = state == TestOperationStates.TestExecutionCancelAndFinished;
                        Report.ReadResponse(request);
                        Finished.TrySetResult(true);
                        break;
                }
            }
        }
    }
}
