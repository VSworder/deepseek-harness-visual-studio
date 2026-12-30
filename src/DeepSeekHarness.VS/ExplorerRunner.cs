using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TestWindow.Extensibility;

namespace DeepSeekHarness.VS
{
    internal static class ExplorerRunner
    {
        private const string Command = "TestExplorer.RunAllTests";

        public static async Task<JobResult> RunAsync(IServiceProvider services, string solution,
            Action<string> progress, Action<string> log, CancellationToken token)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            token.ThrowIfCancellationRequested();
            var dte = services.GetService(typeof(SDTE)) as EnvDTE.DTE
                ?? throw new InvalidOperationException("Visual Studio automation is unavailable.");
            var model = services.GetService(typeof(SComponentModel)) as IComponentModel
                ?? throw new InvalidOperationException("The Visual Studio component model is unavailable.");
            var state = model.GetService<IOperationState>()
                ?? throw new InvalidOperationException("Test Explorer operation events are unavailable.");
            var run = new ExplorerObservation { Report = { solution = solution } };
            void Changed(object sender, OperationStateChangedEventArgs args)
            {
                try
                {
                    log("explorer: " + args.State + " " + args.Operation?.GetType().FullName);
                    run.Observe(args.State, args.Operation);
                    if (args.State == TestOperationStates.TestExecutionStarted)
                        progress("Test Explorer is running tests.");
                }
                catch (Exception ex) { run.Stop("Cannot inspect the test execution: " + ex.GetBaseException().Message); }
            }

            state.StateChanged += Changed;
            try
            {
                if (!dte.Commands.Item(Command, 0).IsAvailable)
                    throw new InvalidOperationException("Run All Tests is unavailable. Check the solution and any active test run.");
                if (!string.Equals(SolutionInfoTool.RequireSolution(services, out _), solution, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The active solution changed before the test run.");
                progress("Starting Test Explorer Run All Tests.");
                token.ThrowIfCancellationRequested();
                run.Arm();
                dte.ExecuteCommand(Command, "");
                // The native command does not return a cancellable request ID.
                // Calling Test Explorer's global Stop could cancel a user's run.
                using (token.Register(() => run.Stop("Stopped waiting. No global Test Explorer cancellation was sent.")))
                    await run.Finished.Task.ConfigureAwait(false);
            }
            finally
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                state.StateChanged -= Changed;
            }

            var report = run.Report;
            report.cancellationRequested = token.IsCancellationRequested;
            if (report.completed && report.total == null && !report.cancelled)
            {
                try
                {
                    var stats = model.GetService<ITestExplorerStatsService>();
                    if (stats?.IsTestExplorerStatsServiceRunning == true)
                    {
                        var snapshot = stats.TestExplorerStats;
                        report.explorerSnapshot = new
                        {
                            source = "Global Test Explorer snapshot, may include earlier runs",
                            passed = snapshot.PassedTestCount, failed = snapshot.FailedTestCount,
                            skipped = snapshot.SkippedTestCount, notRun = snapshot.NotRunTestCount
                        };
                    }
                }
                catch (Exception ex) { report.warnings.Add("Test Explorer snapshot unavailable: " + ex.Message); }
            }
            log($"explorer: operation={report.operation}, completed={report.completed}, total={report.total}");
            return new JobResult(report.Succeeded, report, report.cancelled || report.cancellationRequested);
        }
    }
}
