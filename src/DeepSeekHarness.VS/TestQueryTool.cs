using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.TestWindow.Extensibility;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    internal sealed class TestQueryTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly JobQueue _jobs;
        private readonly bool _failures;

        public TestQueryTool(IServiceProvider services, JobQueue jobs, bool failures)
        {
            _services = services;
            _jobs = jobs;
            _failures = failures;
        }

        public string Name => _failures ? "get_test_failures" : "list_tests";
        public string Description => (_failures
            ? "Read up to 20 failed tests with available messages and stack traces. "
            : "List up to 200 discovered tests and their cached outcomes. Use get_test_failures for failure details. ") +
            "Use {} for the current Test Explorer snapshot (can include older runs), or jobId for the TRX " +
            "of a completed dotnet run_tests job. Optional name substring. Never starts discovery, builds or tests.";
        public string InputSchemaJson =>
            "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":256}," +
            "\"jobId\":{\"type\":\"string\",\"pattern\":\"^[0-9a-f]{32}$\"}},\"additionalProperties\":false}";

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            foreach (var key in arguments.Keys)
                if (key != "name" && key != "jobId") throw new ArgumentException("Unexpected " + Name + " argument: " + key);
            if (arguments.TryGetValue("name", out var filter) && (string.IsNullOrWhiteSpace(filter) || filter.Length > 256))
                throw new ArgumentException("name must contain 1 to 256 characters.");
            if (arguments.TryGetValue("jobId", out var id) && !Guid.TryParseExact(id, "N", out _))
                throw new ArgumentException("Supply the jobId from a completed dotnet run_tests request.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                return ThreadHelper.JoinableTaskFactory.Run(() => ReadAsync(id, filter, deadline.Token));
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new InvalidOperationException(Name + " timed out. Wait until Test Explorer is ready.");
            }
        }

        private async Task<string> ReadAsync(string id, string filter, CancellationToken token)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            string solution = SolutionInfoTool.RequireSolution(_services, out _);
            if (id != null)
            {
                if (!(_jobs.CompletedTestResult(id) is TestReports report))
                    throw new ArgumentException("Only dotnet jobs retain per-job TRX details. Omit jobId for the current Test Explorer snapshot.");
                if (!string.Equals(solution, report.solution, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This job belongs to a different solution.");
                await TaskScheduler.Default;
                var rows = report.Select(_failures, filter);
                // A TRX run-level warning can quote project or adapter output.
                var warnings = !_failures && report.warnings.Count > 0
                    ? new List<string> { "The test report has warnings. Check get_job for details before relying on this list." }
                    : new List<string>(report.warnings);
                if (report.exitCode != 0 && report.failed == 0)
                    warnings.Add("dotnet did not exit successfully. No failing rows in the retained TRX files does not mean the run passed. Check get_job.");
                return Serialize("dotnet TRX", solution, id, rows, rows.Length,
                    report.truncated || (!_failures && report.casesTruncated), warnings, report.exitCode);
            }
            return await ExplorerAsync(solution, filter, token);
        }

        private async Task<string> ExplorerAsync(string solution, string filter, CancellationToken token)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var model = _services.GetService(typeof(SComponentModel)) as IComponentModel
                ?? throw new InvalidOperationException("The Visual Studio component model is unavailable.");
            var service = model.GetService<IUnitTestNotifyChanged>()
                ?? throw new InvalidOperationException("Test Explorer is unavailable. Pass a completed dotnet jobId for its TRX report.");
            var type = service.GetType();
            var snapshot = new ExplorerCatalog();
            await TaskScheduler.Default;
            var query = snapshot.ReadAsync(service,
                type.GetInterface("Microsoft.VisualStudio.TestWindow.Extensibility.IVsTestService"),
                type.GetInterface("Microsoft.VisualStudio.TestWindow.Extensibility.IVsTestServiceInternal"),
                _failures, filter, token);
            await Task.WhenAny(query, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await query.ConfigureAwait(false);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (!string.Equals(solution, SolutionInfoTool.RequireSolution(_services, out _), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The active solution changed during the test query.");
            await TaskScheduler.Default;
            return Serialize("Test Explorer snapshot", solution, null, snapshot.Rows,
                snapshot.Rows.Count, snapshot.Truncated, snapshot.Warnings);
        }

        private string Serialize(string source, string solution, string jobId, object rows, int count,
            bool truncated, List<string> warnings, int? exitCode = null) =>
            new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                ["solution"] = solution, ["source"] = source, ["jobId"] = jobId, ["exitCode"] = exitCode,
                [_failures ? "failures" : "tests"] = rows, ["count"] = count,
                ["warnings"] = warnings, ["truncated"] = truncated
            });
    }
}
