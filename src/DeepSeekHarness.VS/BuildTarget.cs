using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace DeepSeekHarness.VS
{
    // UI-thread only. Build the hierarchy itself, never a shell selection,
    // user-provided path, command line or an inferred project name.
    internal sealed class BuildTarget
    {
        internal readonly IVsHierarchy Hierarchy;
        internal readonly ProjectBuild Scope;
        private readonly IVsSolution _solution;

        private BuildTarget(IVsSolution solution, IVsHierarchy hierarchy, ProjectBuild scope)
        {
            _solution = solution;
            Hierarchy = hierarchy ?? throw new ArgumentNullException(nameof(hierarchy));
            Scope = scope;
        }

        // Never look up the active configuration to identify a build event.
        // It could differ from the configuration VS actually executed.
        internal ProjectBuild.Entry Observed(IVsHierarchy hierarchy, IVsCfg cfg)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (hierarchy == null || !(cfg is IVsProjectCfg projectCfg))
                throw new InvalidOperationException("VS omitted the project or its actual configuration.");
            return Describe(_solution, hierarchy, projectCfg);
        }

        private static ProjectBuild.Entry Describe(IVsSolution solution, IVsHierarchy hierarchy, IVsProjectCfg cfg)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Check(solution.GetUniqueNameOfProject(hierarchy, out var name), "identify a project");
            Check(solution.GetGuidOfProject(hierarchy, out var id), "read a project ID");
            Check(hierarchy.GetProperty(VSConstants.VSITEMID_ROOT, (int)__VSHPROPID.VSHPROPID_ExtObject,
                out var value), "read a build project");
            var path = (value as EnvDTE.Project)?.FullName;
            Check(cfg.get_CanonicalName(out var configuration), "read the project configuration");
            return new ProjectBuild.Entry(id, name, path, configuration);
        }

        internal static BuildTarget Resolve(IVsSolution solution, IVsSolutionBuildManager2 manager,
            ProjectScope target, CancellationToken token)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            token.ThrowIfCancellationRequested();
            Check(manager.CalculateProjectDependencies(), "refresh project dependencies");
            var entries = new Dictionary<IVsHierarchy, ProjectBuild.Entry>();

            ProjectBuild.Entry Active(IVsHierarchy hierarchy)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                token.ThrowIfCancellationRequested();
                if (hierarchy == null) throw new InvalidOperationException("Missing build dependency hierarchy.");
                if (entries.TryGetValue(hierarchy, out var known)) return known;
                var configs = new IVsProjectCfg[1];
                Check(manager.FindActiveProjectCfg(IntPtr.Zero, IntPtr.Zero, hierarchy, configs),
                    "resolve the active project configuration");
                if (configs[0] == null)
                    throw new InvalidOperationException("No active project configuration.");
                // VS owns the loaded project. No synchronous filesystem probes
                // of possibly remote project paths on the UI thread.
                var item = Describe(solution, hierarchy, configs[0]);
                entries.Add(hierarchy, item);
                return item;
            }

            IEnumerable<IVsHierarchy> Dependencies(IVsHierarchy hierarchy)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                token.ThrowIfCancellationRequested();
                var count = new uint[1];
                Check(manager.GetProjectDependencies(hierarchy, 0, null, count), "count project dependencies");
                if (count[0] == 0) return Array.Empty<IVsHierarchy>();
                if (count[0] > IdeReports.MaxProjects)
                    throw new InvalidOperationException("Cannot verify more than 200 project dependencies.");
                var rows = new IVsHierarchy[count[0]];
                Check(manager.GetProjectDependencies(hierarchy, (uint)rows.Length, rows, count), "read project dependencies");
                if (count[0] != rows.Length)
                    throw new InvalidOperationException("Project dependencies changed. Request a new approval.");
                return rows;
            }

            return new BuildTarget(solution, target.Hierarchy, ProjectBuild.Capture(target.Hierarchy, Active, Dependencies));
        }

        private static void Check(int hr, string operation)
        {
            if (hr != VSConstants.S_OK)
                throw new InvalidOperationException($"Visual Studio could not {operation} (0x{hr:X8}).");
        }
    }
}
