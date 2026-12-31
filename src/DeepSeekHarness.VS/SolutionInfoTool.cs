using System;
using System.Collections.Generic;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace DeepSeekHarness.VS
{
    internal sealed class SolutionInfoTool : IIdeTool
    {
        private readonly IServiceProvider _services;

        public SolutionInfoTool(IServiceProvider services) { _services = services; }

        public string Name => "get_solution_info";
        public string Description =>
            "Call before changing project dependencies or choosing a build target. Returns JSON for the " +
            "open solution, active configuration, startup projects and loaded projects with target frameworks " +
            "and reference names where the project system exposes them. Check warnings and truncated.";
        public string InputSchemaJson => ToolSchema.None();

        internal static string RequireSolution(IServiceProvider services, out IVsSolution solution)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            solution = services.GetService(typeof(SVsSolution)) as IVsSolution
                ?? throw new InvalidOperationException("The Visual Studio solution service is unavailable.");
            ErrorHandler.ThrowOnFailure(solution.GetSolutionInfo(out _, out var file, out _));
            if (string.IsNullOrWhiteSpace(file))
                throw new InvalidOperationException("No saved solution is open. Open a solution in Visual Studio first.");
            return file;
        }

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var path = RequireSolution(_services, out var solution);
            var warnings = new List<string>();
            var dte = _services.GetService(typeof(SDTE)) as EnvDTE.DTE;
            string config = null, platform = null;
            string[] startup = null;
            if (dte == null)
                warnings.Add("Visual Studio automation is unavailable. Cannot read configuration or startup projects.");
            else
            {
                var build = dte.Solution.SolutionBuild;
                var active = Optional(() => build.ActiveConfiguration, "Active configuration", warnings);
                if (active != null)
                {
                    config = active.Name;
                    platform = (active as EnvDTE80.SolutionConfiguration2)?.PlatformName;
                }
                startup = Optional(() => IdeReports.StartupProjects(build.StartupProjects), "Startup projects", warnings);
            }
            return IdeReports.Solution(path, config, platform, startup, Projects(solution, warnings), warnings);
        }

        // The solution's hierarchy enumerator is flat, including projects nested
        // under solution folders. Never recurse through individual source files.
        internal static IEnumerable<IVsHierarchy> LoadedHierarchies(IVsSolution solution)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var type = Guid.Empty;
            ErrorHandler.ThrowOnFailure(solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION,
                ref type, out var projects));
            var row = new IVsHierarchy[1];
            while (true)
            {
                ErrorHandler.ThrowOnFailure(projects.Next(1, row, out var count));
                if (count == 0) yield break;
                yield return row[0];
            }
        }

        private static IEnumerable<ProjectInfo> Projects(IVsSolution solution, List<string> warnings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var hierarchy in LoadedHierarchies(solution))
            {
                var info = new ProjectInfo();
                if (solution.GetUniqueNameOfProject(hierarchy, out var unique) >= 0) info.uniqueName = unique;
                // VS adds a virtual project for loose editor documents, even
                // when none of them belongs to the open solution.
                if (string.Equals(unique, EnvDTE.Constants.vsMiscFilesProjectUniqueName,
                                  StringComparison.OrdinalIgnoreCase)) continue;
                if (hierarchy.GetProperty(VSConstants.VSITEMID_ROOT, (int)__VSHPROPID.VSHPROPID_ExtObject,
                        out var ext) >= 0 && ext is EnvDTE.Project project)
                {
                    if (string.Equals(project.Kind, EnvDTE80.ProjectKinds.vsProjectKindSolutionFolder,
                                      StringComparison.OrdinalIgnoreCase)) continue;
                    info.name = project.Name;
                    info.path = Optional(() => project.FullName, info.name + " project path", warnings);
                    info.references = Optional(() => References(project, warnings), info.name + " references", warnings);
                }
                else
                {
                    warnings.Add((unique ?? "A loaded project") + " does not expose an automation project.");
                }
                info.targetFrameworks = Optional(() => Frameworks(hierarchy),
                    (info.name ?? unique ?? "Project") + " target frameworks", warnings);
                yield return info;
            }
        }

        private static string[] Frameworks(IVsHierarchy hierarchy)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (hierarchy is IVsBuildPropertyStorage storage)
            {
                foreach (var key in new[] { "TargetFrameworks", "TargetFramework" })
                {
                    if (storage.GetPropertyValue(key, null, (uint)_PersistStorageType.PST_PROJECT_FILE,
                                                 out var value) >= 0 && !string.IsNullOrWhiteSpace(value))
                        return IdeReports.Frameworks(value);
                }
            }
            // Older project systems expose a moniker such as ".NETFramework,Version=v4.8".
            return hierarchy.GetProperty(VSConstants.VSITEMID_ROOT, (int)__VSHPROPID4.VSHPROPID_TargetFrameworkMoniker,
                                         out var moniker) >= 0 ? IdeReports.Frameworks(moniker as string) : null;
        }

        private static string[] References(EnvDTE.Project project, List<string> warnings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var refs = (project.Object as VSLangProj.VSProject)?.References;
            if (refs == null) return null;
            var count = refs.Count;
            var names = new List<string>();
            for (int i = 1; i <= Math.Min(count, IdeReports.MaxReferences); i++)
                names.Add(refs.Item(i).Name);
            if (count > names.Count) warnings.Add(project.Name + " references limited to " + names.Count + " of " + count + ".");
            return names.ToArray();
        }

        // A project system may not implement a particular DTE property. Report
        // that field explicitly instead of dropping every other project's data.
        private static T Optional<T>(Func<T> read, string label, List<string> warnings) where T : class
        {
            try
            {
                var value = read();
                if (value == null) warnings.Add(label + " unavailable.");
                return value;
            }
            catch (Exception ex)
            {
                warnings.Add(label + " unavailable: " + ex.Message);
                return null;
            }
        }
    }
}
