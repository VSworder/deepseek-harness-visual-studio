using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace DeepSeekHarness.VS
{
    // UI-thread only. A path under the solution directory is not evidence of
    // project membership. Linked files can also have several different owners.
    internal sealed class ProjectScope
    {
        internal IVsHierarchy Hierarchy { get; }
        internal EnvDTE.Project Project { get; }
        internal string Name { get; }
        internal string UniqueName { get; }

        private ProjectScope(IVsHierarchy hierarchy, EnvDTE.Project project)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Hierarchy = hierarchy;
            Project = project;
            Name = project.Name;
            UniqueName = project.UniqueName;
        }

        internal static IEnumerable<ProjectScope> Loaded(IVsSolution solution, ISet<string> warnings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var hierarchy in SolutionInfoTool.LoadedHierarchies(solution))
            {
                if (solution.GetUniqueNameOfProject(hierarchy, out var key) >= 0 &&
                    string.Equals(key, EnvDTE.Constants.vsMiscFilesProjectUniqueName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (hierarchy.GetProperty(VSConstants.VSITEMID_ROOT, (int)__VSHPROPID.VSHPROPID_ExtObject,
                    out var value) < 0 || !(value is EnvDTE.Project project))
                {
                    warnings.Add("A loaded project has no automation interface and was skipped.");
                    continue;
                }
                if (string.Equals(project.Kind, EnvDTE80.ProjectKinds.vsProjectKindSolutionFolder,
                    StringComparison.OrdinalIgnoreCase)) continue;
                var owner = new ProjectScope(hierarchy, project);
                if (string.IsNullOrWhiteSpace(owner.UniqueName))
                {
                    warnings.Add("A project without a unique name was skipped.");
                    continue;
                }
                yield return owner;
            }
        }

        internal bool Matches(string project) =>
            project == null || Name == project || string.Equals(UniqueName, project, StringComparison.OrdinalIgnoreCase);

        // Use both the project system's membership check and its canonical
        // moniker. A linked item may be outside the solution directory.
        internal bool TryDocument(string file, ISet<string> warnings, out uint item)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            item = VSConstants.VSITEMID_NIL;
            if (!(Hierarchy is IVsProject loaded))
            {
                warnings.Add("A project does not expose document membership.");
                return false;
            }
            if (loaded.IsDocumentInProject(file, out var found, new VSDOCUMENTPRIORITY[1], out var id) < 0)
            {
                warnings.Add("A project could not verify document membership.");
                return false;
            }
            if (found == 0) return false;
            if (id == VSConstants.VSITEMID_NIL || id == VSConstants.VSITEMID_ROOT ||
                loaded.GetMkDocument(id, out var path) < 0 ||
                !string.Equals(path, file, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add("VS could not confirm a matching document path in " + UniqueName + ".");
                return false;
            }
            item = id;
            return true;
        }

        internal static ProjectScope Owner(IVsSolution solution, string file, string project,
            bool cpp, ISet<string> warnings, out uint item)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            item = VSConstants.VSITEMID_NIL;
            ProjectScope owner = null;
            foreach (var candidate in Loaded(solution, warnings).Where(p => p.Matches(project)))
            {
                if (cpp && !candidate.UniqueName.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase)) continue;
                if (!candidate.TryDocument(file, warnings, out var id)) continue;
                if (owner != null)
                    throw new ArgumentException("More than one project owns this document. Specify project by its uniqueName.");
                owner = candidate;
                item = id;
            }
            return owner ?? throw new ArgumentException(cpp
                ? "No matching loaded C++ project document. Check the .vcxproj, file and project name."
                : "No matching document in a loaded project. Check file and project.");
        }
    }
}
