using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    // HTTP worker. Neither polling nor cancellation needs the VS dispatcher.
    internal class JobStatusTool : IIdeTool
    {
        private readonly JobQueue _jobs;
        public JobStatusTool(JobQueue jobs) { _jobs = jobs; }
        public virtual string Name => "get_job";
        public virtual string Description =>
            "Poll a build_solution or run_tests job by jobId every few seconds. Check state, progress, " +
            "error and result. awaiting_approval, running and cancelling are not final.";
        public string InputSchemaJson =>
            "{\"type\":\"object\",\"properties\":{\"jobId\":{\"type\":\"string\",\"pattern\":\"^[0-9a-f]{32}$\"}}," +
            "\"required\":[\"jobId\"],\"additionalProperties\":false}";

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            if (arguments.Count != 1 || !arguments.TryGetValue("jobId", out var id))
                throw new ArgumentException("Supply only the jobId from build_solution or run_tests.");
            return _jobs.Inspect(id, this is CancelJobTool);
        }
    }

    internal sealed class CancelJobTool : JobStatusTool, IIdeAction
    {
        public CancelJobTool(JobQueue jobs) : base(jobs) { }
        public override string Name => "cancel_job";
        public override string Description =>
            "Request cancellation of a specific bridge job, including a pending approval. Poll get_job " +
            "until final. Check the result for a VS build that could still be running.";
    }

    internal sealed class StartJobTool : IIdeAction
    {
        private readonly IServiceProvider _services;
        private readonly IWorkspaceMatcher _matcher;
        private readonly JobQueue _jobs;
        private readonly Action<string> _log;
        private readonly bool _test;

        public StartJobTool(IServiceProvider services, IWorkspaceMatcher matcher, JobQueue jobs,
            Action<string> log, bool test)
        {
            _services = services;
            _matcher = matcher;
            _jobs = jobs;
            _log = log;
            _test = test;
        }

        public string Name => _test ? "run_tests" : "build_solution";
        public string Description => (_test
            ? "Run tests in the saved solution. Use dotnet (default) for TRX failures and stacks, " +
              "or test_explorer to run all tests with the IDE's adapters and report counts. "
            : "Build the saved solution in the active VS configuration for a fresh outcome and diagnostics. ") +
            "Runs project code. Requires separate VS confirmation each time. Returns a jobId immediately. " +
            "Poll get_job for the result. timeoutSeconds includes approval time.";
        public string InputSchemaJson =>
            "{\"type\":\"object\",\"properties\":{" + (_test
                ? "\"runner\":{\"type\":\"string\",\"enum\":[\"dotnet\",\"test_explorer\"],\"default\":\"dotnet\"},"
                : "") + "\"timeoutSeconds\":{\"type\":\"integer\",\"minimum\":1," +
            "\"maximum\":3600,\"default\":600}},\"additionalProperties\":false}";

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            int timeout = 600;
            foreach (var key in arguments.Keys)
                if (key != "timeoutSeconds" && (!_test || key != "runner"))
                    throw new ArgumentException("Unexpected " + Name + " argument: " + key);
            if (arguments.TryGetValue("timeoutSeconds", out var value) &&
                !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out timeout))
                throw new ArgumentException("timeoutSeconds must be an integer.");
            if (arguments.TryGetValue("runner", out var runner) && runner != "dotnet" && runner != "test_explorer")
                throw new ArgumentException("runner must be dotnet or test_explorer.");
            bool explorer = runner == "test_explorer";

            string solution = null, configuration = null;
            return _jobs.Start(Name, timeout, async token =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                solution = Validate(out configuration);
                return await ActionApproval.ShowAsync(_test, explorer, solution, configuration, timeout, token);
            }, async (progress, token) =>
            {
                // The user can edit or change solutions while the modeless window is up.
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                var current = Validate(out var now);
                if (!string.Equals(current, solution, StringComparison.OrdinalIgnoreCase) || now != configuration)
                    throw new InvalidOperationException("The solution or configuration changed. Request a new approval.");
                token.ThrowIfCancellationRequested();
                if (!_test)
                    return await BuildRunner.RunAsync(_services, solution, configuration, progress, _log, token);
                if (explorer)
                    return await ExplorerRunner.RunAsync(_services, solution, progress, _log, token);
                await TaskScheduler.Default;
                token.ThrowIfCancellationRequested();
                return await TestRunner.RunAsync(solution, progress, token).ConfigureAwait(false);
            });
        }

        private string Validate(out string configuration)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var path = SolutionInfoTool.RequireSolution(_services, out _);
            if (!_matcher.WorkspaceFolders.Contains(Path.GetDirectoryName(path)?.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("The solution has moved outside this bridge's workspace. Reopen VS.");
            if (!File.Exists(path) || (_test && !path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                                             && !path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Open a saved solution on disk. Tests require a .sln or .slnx.");
            var dte = _services.GetService(typeof(SDTE)) as EnvDTE.DTE;
            var solution = dte?.Solution ?? throw new InvalidOperationException("Solution automation is unavailable.");
            var active = solution.SolutionBuild.ActiveConfiguration as EnvDTE80.SolutionConfiguration2
                ?? throw new InvalidOperationException("No active solution configuration.");
            configuration = active.Name + "|" + active.PlatformName;
            if (!solution.Saved || HasUnsavedDocuments())
                throw new InvalidOperationException("Save or discard unsaved changes yourself before requesting a build or test.");
            var manager = _services.GetService(typeof(SVsSolutionBuildManager)) as IVsSolutionBuildManager2
                ?? throw new InvalidOperationException("Visual Studio build manager unavailable.");
            ErrorHandler.ThrowOnFailure(manager.QueryBuildManagerBusy(out var busy));
            if (busy != 0) throw new InvalidOperationException("Visual Studio is already building.");
            return path;
        }

        private bool HasUnsavedDocuments()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var table = _services.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable
                ?? throw new InvalidOperationException("The running document table is unavailable.");
            if (!(table is IVsRunningDocumentTable4 state))
                throw new InvalidOperationException("Cannot check unsaved documents.");
            ErrorHandler.ThrowOnFailure(table.GetRunningDocumentsEnum(out var documents));
            var batch = new uint[32];
            while (true)
            {
                ErrorHandler.ThrowOnFailure(documents.Next((uint)batch.Length, batch, out var count));
                for (int i = 0; i < count; i++)
                    if (state.IsDocumentDirty(batch[i])) return true;
                if (count == 0) return false;
            }
        }
    }
}
