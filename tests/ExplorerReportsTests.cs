// Compile with ExplorerReports.cs, Microsoft.VisualStudio.TestWindow.Interfaces
// and System.Web.Extensions. Pass the path of the host's Interfaces DLL.
// Synthetic notifications only. No tests are launched in Visual Studio.
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using State = Microsoft.VisualStudio.TestWindow.Extensibility.TestOperationStates;

internal static class ExplorerReportsTests
{
    private sealed class RunAllOperation { }
    private sealed class RunSelectedOperation { }

    // The two TestWindow versions expose the operation on the request base
    // class and per-execution counters on a separate response object.
    private class Request
    {
        internal object Operation { get; set; } = new RunAllOperation();
        public bool IsCanceledOrAborted { get; set; }
    }

    private sealed class Run : Request
    {
        public object Response { get; set; } = Counts();
    }

    private static object Counts(long total = 3, long passed = 2, long failed = 0,
                                 long skipped = 1, bool succeeded = true) => new
    {
        TotalTests = total, PassedTests = passed, FailedTests = failed, SkippedTests = skipped,
        IsSucceeded = succeeded, ElapsedTime = TimeSpan.FromMilliseconds(675)
    };

    private static int _checks;
    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static ExplorerObservation Start(object request)
    {
        var observer = new ExplorerObservation();
        observer.Arm();
        observer.Observe(State.TestExecutionStarting, request);
        observer.Observe(State.TestExecutionStarted, request);
        return observer;
    }

    private static ExplorerReports Finish(Run request)
    {
        var observer = Start(request);
        observer.Observe(State.TestExecutionFinished, request);
        Check(observer.Finished.Task.IsCompleted && observer.Report.completed, "paired completion");
        return observer.Report;
    }

    private static void Results()
    {
        var report = Finish(new Run());
        report.solution = @"S:\Tests.sln";
        Check(report.Succeeded && report.total == 3 && report.passed == 2 && report.failed == 0 &&
              report.skipped == 1 && report.other == 0, "fresh execution counts");
        Check(report.durationMs == 675 && report.warnings.Count == 0, "duration");
        var json = new JavaScriptSerializer().Serialize(report);
        Check(json.Contains("\"runner\":\"test_explorer\"") && json.Contains("\"total\":3"),
              "JSON contains plain data");
        report.cancellationRequested = true;
        Check(!report.Succeeded && !report.mayStillBeRunning, "late stop leaves completed run visible");
        Check(!Finish(new Run { Response = Counts(3, 1, 1) }).Succeeded, "one failed");
        Check(!Finish(new Run { Response = Counts(0, 0, 0, 0) }).Succeeded, "no tests");
        Check(!Finish(new Run { Response = Counts(1, 0) }).Succeeded, "all skipped");
        Check(!Finish(new Run { Response = Counts(4, 2) }).Succeeded, "unknown test outcomes");
        Check(!Finish(new Run { Response = Counts(succeeded: false) }).Succeeded, "runner failed");
        Check(!Finish(new Run { IsCanceledOrAborted = true }).Succeeded, "aborted execution");
        Check(!Finish(new Run { Response = Counts(1, 2) }).Succeeded, "invalid total");
        Check(!Finish(new Run { Response = Counts(long.MaxValue, long.MaxValue, 1) }).Succeeded, "overflow");
        Check(!Finish(new Run { Response = Counts(-1) }).Succeeded, "invalid negative count");
        Check(!Finish(new Run { Operation = new RunSelectedOperation() }).Succeeded, "not Run All");
        Check(!Finish(new Run { Response = new { IsSucceeded = true } }).Succeeded, "changed host shape");
        report = Finish(new Run { Response = null });
        report.explorerSnapshot = new { passed = 100, failed = 0 };
        Check(!report.Succeeded && report.total == null && report.warnings.Count > 0, "stale global snapshot");
    }

    private static void Notifications()
    {
        var request = new Run();
        var observer = new ExplorerObservation();
        observer.Observe(State.TestExecutionStarted, request);
        bool rejected = false;
        try { observer.Arm(); } catch (InvalidOperationException) { rejected = true; }
        Check(rejected, "external execution during preflight");
        observer = new ExplorerObservation();
        observer.Arm();
        observer.Observe(State.DiscoveryStarted, null);
        observer.Observe(State.DiscoveryFinished, null);
        Check(!observer.Finished.Task.IsCompleted, "discovery is not execution");
        observer.Observe(State.OperationSetStarted, null);
        observer.Observe(State.OperationSetFinished, null);
        Check(!observer.Finished.Task.IsCompleted, "cold start setup completed before execution");
        observer.Observe(State.OperationSetStarted, null);
        observer.Observe(State.DiscoveryStarted, new object());
        observer.Observe(State.DiscoveryFinished, new object());
        observer.Observe(State.OperationSetFinished, null);
        Check(!observer.Finished.Task.IsCompleted, "additional discovery sets remain non-terminal");
        var cold = new Run { Response = Counts(3, 1, 1, 1) };
        observer.Observe(State.TestExecutionStarted, cold);
        observer.Observe(State.TestExecutionFinished, cold);
        Check(observer.Finished.Task.IsCompleted && observer.Report.completed && !observer.Report.Succeeded &&
              observer.Report.passed == 1 && observer.Report.failed == 1 && observer.Report.skipped == 1,
              "cold execution uses the matched Run All result");
        observer = new ExplorerObservation();
        observer.Arm();
        observer.Observe(State.OperationSetStarted, null);
        observer.Observe(State.OperationSetFinished, null);
        observer.Stop("Timed out without execution.");
        Check(observer.Finished.Task.IsCompleted && observer.Report.mayStillBeRunning &&
              !observer.Report.Succeeded, "no execution is bounded by the calling job");
        observer = Start(request);
        observer.Observe(State.TestExecutionFinished, new Run());
        Check(!observer.Report.completed && !observer.Report.Succeeded, "mismatched completion");
        observer = Start(request);
        observer.Observe(State.TestExecutionStarting, new Run());
        observer.Observe(State.TestExecutionFinished, request);
        Check(!observer.Report.completed && !observer.Report.Succeeded, "overlapping executions");
        observer = Start(request);
        observer.Stop("Timed out");
        observer.Observe(State.TestExecutionFinished, request);
        Check(observer.Report.mayStillBeRunning && !observer.Report.cancellationSent, "no global cancel or late success");
        observer = Start(request);
        observer.Observe(State.TestExecutionCanceling, request);
        Check(!observer.Finished.Task.IsCompleted, "cancel pending");
        observer.Observe(State.TestExecutionCancelAndFinished, request);
        Check(observer.Report.cancelled && !observer.Report.Succeeded, "native cancellation");
        observer = Start(request);
        observer.Observe(State.TestExecutionFinished, request);
        observer.Observe(State.TestExecutionCancelAndFinished, new Run());
        Check(observer.Report.Succeeded, "ignore later unrelated events");
    }

    private sealed class Query
    {
        internal static Query AllTests { get; } = new Query();
    }

    private sealed class CachedService
    {
        public bool IsServiceAvailable { get; set; } = true;
        public int Queries, DetailQueries;
        public object[] Details = {
            new { Outcome = "Passed", DisplayName = "Two(0)" },
            new { Outcome = "Failed", DisplayName = "Two(1)", ErrorMessage = "mismatch", ErrorStackTrace = "At Foo" },
            new { Outcome = "Failed", DisplayName = "Different row", ErrorMessage = "other" }
        };
        public Task<object[]> GetTestsAsync(Query query, CancellationToken token)
        {
            Check(query == Query.AllTests, "read all cached tests");
            Queries++;
            return Task.FromResult(new object[] {
                new { IsTest = false },
                new { IsTest = true, DisplayName = "One", FullyQualifiedName = "Suite.One", Outcome = "Passed" },
                new { IsTest = true, DisplayName = "Two", FullyQualifiedName = "Suite.Two", Outcome = "Failed" }
            });
        }
        public Task<object[]> GetTestResultDetailsAsync(object node, int? viewId, CancellationToken token)
        {
            DetailQueries++;
            Check(viewId == null, "no active view required");
            return Task.FromResult(Details);
        }
        public void RunTestsAsync() => throw new Exception("Must not run tests.");
        public void DiscoverTestsAsync() => throw new Exception("Must not discover tests.");
    }

    private static void Catalog()
    {
        var service = new CachedService();
        ExplorerCatalog QueryCases(bool failures, string filter = null, bool details = true)
        {
            var results = new ExplorerCatalog();
            results.ReadAsync(service, service.GetType(), details ? service.GetType() : null, failures, filter,
                CancellationToken.None).GetAwaiter().GetResult();
            return results;
        }
        Check(QueryCases(false).Rows.Count == 2 && service.DetailQueries == 0, "only test leaves, no detail requests");
        Check(QueryCases(false, "suite.O").Rows.Count == 1, "case-insensitive fully qualified name filter");
        Check(QueryCases(true, "One").Rows.Count == 0 && service.DetailQueries == 1,
            "only failed nodes expanded, even when the parent name differs");
        var failures = QueryCases(true);
        string json = new JavaScriptSerializer().Serialize(failures.Rows);
        Check(failures.Rows.Count == 2 && service.DetailQueries == 2 && json.Contains("mismatch") && json.Contains("At Foo"),
            "Test Explorer failed case, message and stack");
        var row = QueryCases(true, "tWo(1)");
        Check(row.Rows.Count == 1 && (string)ExplorerReports.Read(row.Rows[0], "name") == "Two(1)" &&
            (string)ExplorerReports.Read(row.Rows[0], "message") == "mismatch" && row.Warnings.Count == 1,
            "match a single data row by its own display name");
        Check(QueryCases(true, "Two").Rows.Count == 2 && QueryCases(true, "Suite.Two").Rows.Count == 2,
            "parent name and fully qualified name include all failing rows");
        var miss = QueryCases(true, "Two(0)");
        Check(miss.Rows.Count == 0 && miss.Warnings.Count == 1 && !miss.Truncated,
            "a filtered-out failed row does not imply missing details or a parent fallback");
        var unavailable = QueryCases(true, details: false);
        Check(unavailable.Rows.Count == 1 && unavailable.Warnings.Count > 1, "missing details explicitly reported");
        var unknown = QueryCases(true, "Two(1)", details: false);
        Check(unknown.Rows.Count == 0 && unknown.Warnings.Count > 1, "missing details do not invent a data row match");
        service.Details = Array.Empty<object>();
        var empty = QueryCases(true, "Two");
        Check(empty.Rows.Count == 1 && empty.Warnings.Count > 1 &&
            (string)ExplorerReports.Read(empty.Rows[0], "name") == "Two", "empty cache returns only matching parent");
        service.Details = new object[21];
        for (int i = 0; i < service.Details.Length; i++)
            service.Details[i] = new { Outcome = "Failed", DisplayName = "Two(" + i + ")" };
        var last = QueryCases(true, "Two(20)");
        Check(last.Rows.Count == 1 && !last.Truncated, "apply row limit only after filtering");
        var limited = QueryCases(true, "Two(");
        Check(limited.Rows.Count == 20 && limited.Truncated, "bound matching failure details");
        int queries = service.Queries;
        service.IsServiceAvailable = false;
        try { QueryCases(false); throw new Exception("inactive Test Explorer accepted"); }
        catch (InvalidOperationException) { Check(service.Queries == queries, "inactive store never queried"); }
    }

    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            new AssemblyName(e.Name).Name == "Microsoft.VisualStudio.TestWindow.Interfaces"
                ? Assembly.LoadFrom(args[0]) : null;
        try { Results(); Notifications(); Catalog(); }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        Console.WriteLine("Explorer reports: " + _checks + " checks passed.");
        return 0;
    }
}
