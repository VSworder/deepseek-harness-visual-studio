using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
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
        internal static object Read(object value, string property)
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
            if (fail > 0) warnings.Add("Inspect Test Explorer or call get_test_failures for its current cached failures.");
        }
    }

    // VS 17.14 and 18.13 export IUnitTestNotifyChanged on the same MEF part
    // as the internal IVsTestService. Query the existing store only. Do not
    // request discovery, activate the window or issue any test command.
    internal sealed class ExplorerCatalog
    {
        internal readonly List<object> Rows = new List<object>();
        internal readonly List<string> Warnings = new List<string>();
        internal bool Truncated;

        private string Text(object value, string field, int limit = 512)
        {
            var text = ExplorerReports.Read(value, field) as string;
            if (text == null || text.Length <= limit) return text;
            Truncated = true;
            return text.Substring(0, char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit);
        }

        private static async Task<IEnumerable> QueryAsync(object service, MethodInfo method, params object[] args)
        {
            if (!(method.Invoke(service, args) is Task task))
                throw new InvalidOperationException("Unsupported Test Explorer query contract.");
            await task.ConfigureAwait(false);
            return ExplorerReports.Read(task, "Result") as IEnumerable
                ?? throw new InvalidOperationException("Test Explorer did not return a cached result.");
        }

        private static bool Matches(string text, string filter) =>
            filter == null || text?.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

        private void AddFailure(object node, object result, string outcome)
        {
            Rows.Add(new
            {
                name = Text(result, "DisplayName") ?? Text(node, "DisplayName"),
                fullyQualifiedName = Text(node, "FullyQualifiedName"), project = Text(node, "ProjectName"),
                targetFramework = Text(node, "TargetFramework", 120), outcome,
                stale = ExplorerReports.Read(node, "IsStale") as bool?,
                message = Text(result, "ErrorMessage", 1536), stackTrace = Text(result, "ErrorStackTrace", 3072)
            });
        }

        internal async Task ReadAsync(object service, Type contract, Type details, bool failuresOnly,
            string filter, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var read = contract?.GetMethod("GetTestsAsync");
            var all = read?.GetParameters()[0].ParameterType.GetProperty("AllTests",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null);
            if (read == null || all == null)
                throw new InvalidOperationException("This Visual Studio version lacks the Test Explorer query API.");
            if (contract.GetProperty("IsServiceAvailable")?.GetValue(service) as bool? != true)
                throw new InvalidOperationException("Test Explorer has no active store. Wait for discovery or pass a completed dotnet test jobId.");
            var queryDetails = details?.GetMethod("GetTestResultDetailsAsync");
            var nodes = await QueryAsync(service, read, all, token).ConfigureAwait(false);
            int seen = 0;
            bool missingDetails = false;
            foreach (var node in nodes)
            {
                token.ThrowIfCancellationRequested();
                if (!(ExplorerReports.Read(node, "IsTest") is bool isTest))
                    throw new InvalidOperationException("Unsupported Test Explorer row schema.");
                if (!isTest) continue;
                seen++;
                var outcome = ExplorerReports.Read(node, "Outcome")?.ToString()
                    ?? throw new InvalidOperationException("Test Explorer did not report outcomes.");
                if (failuresOnly && outcome != "Failed") continue;
                var full = ExplorerReports.Read(node, "FullyQualifiedName") as string;
                var display = ExplorerReports.Read(node, "DisplayName") as string;
                bool parentMatches = Matches(display, filter) || Matches(full, filter);
                if (!failuresOnly)
                {
                    if (!parentMatches) continue;
                    if (Rows.Count == 200) { Truncated = true; break; }
                    Rows.Add(new { name = Text(node, "DisplayName"), fullyQualifiedName = Text(node, "FullyQualifiedName"),
                        project = Text(node, "ProjectName"), targetFramework = Text(node, "TargetFramework", 120),
                        outcome, stale = ExplorerReports.Read(node, "IsStale") as bool?,
                        running = ExplorerReports.Read(node, "IsRunning") as bool?,
                        pending = ExplorerReports.Read(node, "IsPending") as bool? });
                    continue;
                }
                bool hasFailures = false, atLimit = false;
                if (queryDetails != null)
                {
                    // A data row may match the filter even when its parent does not.
                    // viewId is nullable. No view is active on the caller's behalf.
                    var results = await QueryAsync(service, queryDetails, node, null, token).ConfigureAwait(false);
                    foreach (var result in results)
                    {
                        token.ThrowIfCancellationRequested();
                        if (ExplorerReports.Read(result, "Outcome")?.ToString() != "Failed") continue;
                        hasFailures = true;
                        if (!parentMatches && !Matches(ExplorerReports.Read(result, "DisplayName") as string, filter)) continue;
                        if (Rows.Count == 20) { atLimit = true; break; }
                        AddFailure(node, result, outcome);
                    }
                }
                if (atLimit) { Truncated = true; break; }
                if (!hasFailures)
                {
                    missingDetails = true;
                    if (!parentMatches) continue;
                    if (Rows.Count == 20) { Truncated = true; break; }
                    AddFailure(node, null, outcome);
                }
            }
            if (seen == 0) Warnings.Add("No tests in the current Test Explorer snapshot. No discovery was requested.");
            if (missingDetails) Warnings.Add("Some failing tests have no cached result details.");
            if (failuresOnly) Warnings.Add("Current Test Explorer snapshot. It can include earlier runs and does not establish a job outcome.");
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
