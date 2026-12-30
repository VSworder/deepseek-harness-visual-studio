using System;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace DeepSeekHarness.VS
{
    internal static class BuildRunner
    {
        public static async Task<JobResult> RunAsync(IServiceProvider services, string solution,
            string configuration, Action<string> progress, Action<string> log, CancellationToken token)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            token.ThrowIfCancellationRequested();
            var manager = services.GetService(typeof(SVsSolutionBuildManager)) as IVsSolutionBuildManager2
                ?? throw new InvalidOperationException("The Visual Studio solution build manager is unavailable.");
            var events = new Listener(manager, progress, log);
            var run = events.Run;
            Check(manager.AdviseUpdateSolutionEvents(events, out var cookie), "subscribe to build events");
            try
            {
                var before = events.ReadId();
                Check(manager.QueryBuildManagerBusy(out var busy), "query build manager");
                Check(manager.UpdateSolutionConfigurationIsActive(out var active), "check active build");
                if (busy != 0 || active != 0 || run.Lost)
                    throw new InvalidOperationException("Visual Studio is already running a build operation.");

                // No yield between the idle check and Start. A zero default for
                // the save query means YES, even with the UI suppressed.
                token.ThrowIfCancellationRequested();
                run.Start(before);
                Check(manager.StartSimpleUpdateSolutionConfiguration(
                    (uint)(VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_BUILD |
                           VSSOLNBUILDUPDATEFLAGS.SBF_SUPPRESS_SAVEBEFOREBUILD_QUERY),
                    (uint)VSSOLNBUILDQUERYRESULTS.VSSBQR_SAVEBEFOREBUILD_QUERY_NO, 1), "start the solution build");
                var after = events.ReadId();
                run.Accepted(after);
                log($"build: id before={before}, accepted={after}, begin={run.Began}");
                if (run.Pending)
                {
                    progress("Building " + configuration);
                    var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (token.Register(() => stop.TrySetResult(true)))
                        await Task.WhenAny(events.Finished.Task, stop.Task).ConfigureAwait(false);
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (run.Pending && token.IsCancellationRequested)
                    {
                        try
                        {
                            if (!run.CancelObserved && SameSolution(services, solution, run))
                                events.TryCancel();
                        }
                        catch (Exception ex) { run.Warnings.Add("Cannot cancel the build: " + ex.Message); }
                        if (run.Pending && (run.CancelSent || run.CancelObserved))
                            await Task.WhenAny(events.Finished.Task, Task.Delay(5000)).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                // Cancellation must never skip unsubscription or release the job
                // slot while another request can still target this listener.
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                try { Check(manager.UnadviseUpdateSolutionEvents(cookie), "unsubscribe from build events"); }
                catch (Exception ex) { log("build: " + ex.Message); run.Warnings.Add(ex.Message); }
            }

            object errors = null, output = null;
            if (run.Completed && !run.Succeeded && !run.Cancelled && SameSolution(services, solution, run))
            {
                try { errors = new JavaScriptSerializer().DeserializeObject(new ErrorListTool(services).Invoke(null)); }
                catch (Exception ex) { run.Warnings.Add("Error List unavailable: " + ex.Message); }
                try { output = BuildReports.Output(OutputWindowTool.ReadTail(services, "build", 32768)); }
                catch (Exception ex) { run.Warnings.Add("Build output unavailable: " + ex.Message); }
            }
            var requested = token.IsCancellationRequested;
            return new JobResult(run.Succeeded, run.Report(solution, configuration, requested, errors, output),
                                 run.Cancelled || (!run.Completed && requested));
        }

        private static bool SameSolution(IServiceProvider services, string solution, BuildObservation run)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (string.Equals(solution, SolutionInfoTool.RequireSolution(services, out _),
                                  StringComparison.OrdinalIgnoreCase)) return true;
                run.Warnings.Add("The active solution has changed.");
            }
            catch (Exception ex) { run.Warnings.Add("Cannot verify the active solution: " + ex.Message); }
            return false;
        }

        private static void Check(int hr, string operation)
        {
            if (hr != VSConstants.S_OK)
                throw new InvalidOperationException($"Visual Studio could not {operation} (0x{hr:X8}).");
        }

        private sealed class Listener : IVsUpdateSolutionEvents2
        {
            private readonly IVsSolutionBuildManager2 _manager;
            private readonly Action<string> _progress, _log;
            public readonly BuildObservation Run = new BuildObservation();
            public readonly TaskCompletionSource<bool> Finished =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public Listener(IVsSolutionBuildManager2 manager, Action<string> progress, Action<string> log)
            {
                _manager = manager;
                _progress = progress;
                _log = log;
            }

            public int? ReadId()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try { return (_manager as IVsSolutionBuildManager7)?.BuildId; }
                catch (Exception ex) { _log("build: ID unavailable: " + ex.Message); return null; }
            }

            public void TryCancel()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                // CancelUpdateSolutionConfiguration has no ID argument. Require
                // fresh ownership evidence again after the COM calls below.
                if (Run.CanCancel(ReadId()) &&
                    _manager is IVsSolutionBuildManager3 details &&
                    details.QueryBuildManagerBusyEx(out var flags) == VSConstants.S_OK &&
                    ((VSSOLNBUILDUPDATEFLAGS)flags & VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_MASK)
                        == VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_BUILD &&
                    _manager.UpdateSolutionConfigurationIsActive(out var active) == VSConstants.S_OK && active != 0 &&
                    _manager.CanCancelUpdateSolutionConfiguration(out var can) == VSConstants.S_OK && can != 0 &&
                    Run.CanCancel(ReadId()))
                {
                    Check(_manager.CancelUpdateSolutionConfiguration(), "cancel the solution build");
                    Run.CancelSent = true;
                }
                else if (Run.Pending)
                    Run.Warnings.Add("Cannot verify that the active build is ours and cancellable. No global cancel was sent.");
            }

            public int UpdateSolution_Begin(ref int cancel)
            {
                var id = ReadId();
                Run.Begin(id);
                _log("build: begin id=" + id);
                if (Run.Lost) Finished.TrySetResult(false);
                return VSConstants.S_OK;
            }

            public int UpdateSolution_Done(int success, int modified, int cancelled)
            {
                Run.Done(success != 0, modified != 0, cancelled != 0);
                Finished.TrySetResult(true);
                _log($"build: done success={success}, modified={modified}, cancelled={cancelled}");
                return VSConstants.S_OK;
            }

            public int UpdateSolution_Cancel()
            {
                if (Run.Pending && Run.Began) Run.CancelObserved = true;
                return VSConstants.S_OK;
            }

            public int UpdateProjectCfg_Done(IVsHierarchy project, IVsCfg cfg, IVsCfg solutionCfg,
                                             uint action, int success, int cancelled)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!Run.Pending || !Run.Began || success != 0 || cancelled != 0) return VSConstants.S_OK;
                Run.FailedCount++;
                try
                {
                    Check(project.GetProperty(VSConstants.VSITEMID_ROOT, (int)__VSHPROPID.VSHPROPID_Name,
                                              out var name), "identify failed project");
                    if (name is string text && text.Length > 0) Run.FailedProjects.Add(text);
                    else Run.Warnings.Add("Visual Studio omitted a failed project's name.");
                }
                catch (Exception ex) { Run.Warnings.Add("Failed project name unavailable: " + ex.Message); }
                _progress("Failed project configurations: " + Run.FailedCount);
                return VSConstants.S_OK;
            }

            public int UpdateSolution_StartUpdate(ref int cancel) => VSConstants.S_OK;
            public int OnActiveProjectCfgChange(IVsHierarchy project) => VSConstants.S_OK;
            public int UpdateProjectCfg_Begin(IVsHierarchy project, IVsCfg cfg, IVsCfg solutionCfg,
                                              uint action, ref int cancel) => VSConstants.S_OK;
        }
    }
}
