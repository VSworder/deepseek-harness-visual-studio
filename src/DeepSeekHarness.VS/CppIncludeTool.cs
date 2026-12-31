using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.CodeStore.Internal;
using Microsoft.VisualStudio.CppSvc.Internal;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using VC = Microsoft.VisualStudio.VCProjectEngine;

namespace DeepSeekHarness.VS
{
    internal sealed class CppIncludeTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly CancellationToken _lifetime;

        public CppIncludeTool(IServiceProvider services, CancellationToken lifetime)
        {
            _services = services;
            _lifetime = lifetime;
        }

        public string Name => "get_cpp_includes";
        public string Description =>
            "Before editing a C++ header, check its direct includes, direct includers and transitively affected files " +
            "in one loaded .vcxproj's active configuration. Specify project for shared files. Uses the Visual C++ " +
            "browsing index. Check dirtyFiles, warnings and truncated before relying on these estimates.";
        public string InputSchemaJson => SearchQuery.Schema(true, fileOnly: true);

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            var query = SearchQuery.Parse(true, arguments, fileOnly: true);
            if (!query.Cpp) throw new ArgumentException("Specify a C or C++ file in a loaded .vcxproj.");
            if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PrivateAssemblies",
                    "Microsoft.VisualStudio.CppSvc.Internal.dll")))
                throw new InvalidOperationException("The C++ language service is unavailable. Install the Desktop development with C++ workload in this Visual Studio instance.");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try { return ThreadHelper.JoinableTaskFactory.Run(() => ReadAsync(query, timeout.Token)); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    throw new InvalidOperationException(_lifetime.IsCancellationRequested
                        ? "The solution closed during C++ include analysis."
                        : "C++ include analysis timed out. Retry after indexing.");
                }
                catch (COMException ex)
                {
                    throw new InvalidOperationException($"Cannot query C++ includes (0x{ex.ErrorCode:x8}). Check the active configuration and retry after indexing.", ex);
                }
            }
        }

        private async Task<string> ReadAsync(SearchQuery query, CancellationToken token)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var solution = SolutionInfoTool.RequireSolution(_services, out var vsSolution);
            var file = query.ResolveFile(solution);
            var report = new CppIncludes { Solution = solution, File = file };
            var owner = ProjectScope.Owner(vsSolution, file, query.Project, true, report.Warnings, out _);
            ErrorHandler.ThrowOnFailure(vsSolution.GetGuidOfProject(owner.Hierarchy, out var guid));
            report.Project = owner.Name;
            report.UniqueName = owner.UniqueName;
            var active = owner.Project.ConfigurationManager.ActiveConfiguration
                ?? throw new InvalidOperationException("The C++ project has no active configuration.");
            report.Configuration = active.ConfigurationName;
            report.Platform = active.PlatformName;
            var paths = ProjectFiles(owner, report, token, out var itemCount);

            var identity = typeof(IVsSolution).Assembly.GetName();
            identity.Name = "Microsoft.VisualStudio.VisualC.Utilities";
            var services = Assembly.Load(identity).GetType("Microsoft.VisualStudio.VC.Services", true);
            var manager = services.GetProperty("IVCCodeStoreManager")?.GetValue(null) as IVCCodeStoreManager
                ?? throw new InvalidOperationException("The Visual C++ browsing database is unavailable.");
            await TaskScheduler.Default;
            ReadIndex(manager, guid, paths, report, token);
            token.ThrowIfCancellationRequested();

            // Ask the editor only after releasing the native database lock.
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (!string.Equals(solution, SolutionInfoTool.RequireSolution(_services, out var current), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The solution changed. Retry the include query.");
            var now = ProjectScope.Owner(current, file, report.UniqueName, true, report.Warnings, out _);
            ErrorHandler.ThrowOnFailure(current.GetGuidOfProject(now.Hierarchy, out var currentGuid));
            var config = now.Project.ConfigurationManager.ActiveConfiguration;
            if (guid != currentGuid || now.Hierarchy != owner.Hierarchy || config == null ||
                config.ConfigurationName != report.Configuration || config.PlatformName != report.Platform)
                throw new InvalidOperationException("The C++ project or configuration changed. Retry the include query.");
            var currentPaths = ProjectFiles(now, report, token, out var currentCount);
            if (currentCount != itemCount || !paths.SetEquals(currentPaths))
                throw new InvalidOperationException("C++ project membership changed. Retry the include query.");

            var table = _services.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable4
                ?? throw new InvalidOperationException("The running document table is unavailable.");
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (table.IsMonikerValid(path) && table.IsDocumentDirty(table.GetDocumentCookie(path)))
                    report.DirtyFiles.Add(path);
            }
            await TaskScheduler.Default;
            token.ThrowIfCancellationRequested();
            return report.Render();
        }

        private static HashSet<string> ProjectFiles(ProjectScope owner, CppIncludes report, CancellationToken token,
            out int itemCount)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { report.File };
            var project = owner.Project.Object as VC.VCProject;
            if (!(project?.Files is VC.IVCCollection files))
                throw new InvalidOperationException("Cannot enumerate files in the selected Visual C++ project.");
            itemCount = files.Count;
            int visited = 0;
            foreach (var entry in files)
            {
                token.ThrowIfCancellationRequested();
                if (++visited > CppIncludes.MaxFiles || paths.Count == CppIncludes.MaxFiles)
                {
                    report.Truncated = true;
                    break;
                }
                if (!(entry is VC.VCFile item)) continue;
                var type = item.ItemType;
                if (!string.Equals(type, "ClInclude", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(type, "ClCompile", StringComparison.OrdinalIgnoreCase)) continue;
                string path = item.FullPath;
                if (!string.IsNullOrWhiteSpace(path)) paths.Add(path);
            }
            return paths;
        }

        // No file contents, path probes, editor calls or project automation
        // under the index lock. Only selected project IDs enter the graph.
        private static void ReadIndex(IVCCodeStoreManager manager, Guid guid, HashSet<string> paths,
            CppIncludes report, CancellationToken token)
        {
            if (!manager.IsCodeStoreEnabled || !manager.IsCodeStoreReady)
                throw new InvalidOperationException("The Visual C++ index is not ready. Retry after indexing.");
            var store = manager.RequestQueryCodeStore()
                ?? throw new InvalidOperationException("The Visual C++ index is busy. Retry after indexing.");
            try
            {
                var project = new ProjectRec();
                var config = new ConfigRec();
                string name = report.Configuration + "|" + report.Platform;
                if (!store.GetProjectByGuid(ref guid, ref project) ||
                    !store.GetConfigByProjectIdName(project.id, name, ref config) || config.idProject.row != project.id.row)
                    throw new InvalidOperationException($"The active C++ configuration {name} was not found in the native index. Retry after indexing.");

                var files = new List<long>();
                long? focus = null;
                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    var source = new FileRec();
                    if (!store.GetFileByName(path, ref source) ||
                        !string.Equals(path, source.bstrName, StringComparison.OrdinalIgnoreCase))
                    {
                        report.Warnings.Add("Some project files are not in the Visual C++ index. Impact may be incomplete.");
                        continue;
                    }
                    if (string.Equals(path, report.File, StringComparison.OrdinalIgnoreCase)) focus = source.id.row;
                    report.AddFile(source.id.row, path);
                    files.Add(source.id.row);
                }
                if (!focus.HasValue)
                    throw new InvalidOperationException("The requested file is absent from the C++ index. Retry after indexing.");
                var configs = new QueryFilter { qfk = QueryFilterKind.QFK_Config, rg = new[] { config.id.row } };
                var scope = new QueryFilter { qfk = QueryFilterKind.QFK_File, rg = files.ToArray() };
                var kinds = new QueryFilter { qfk = QueryFilterKind.QFK_CodeItemKind, rg = new[] { (long)CodeItemKind.CIK_Include } };
                long unresolved = store.UnresolvedFileId.row;
                var rows = store.GetIncludeItems(ref configs, ref scope, ref kinds, false, false, CppIncludes.MaxEdges + 1);
                try
                {
                    int count = 0, positions = 0;
                    while (rows.MoveNext())
                    {
                        token.ThrowIfCancellationRequested();
                        if (++count > CppIncludes.MaxEdges) { report.Truncated = true; break; }
                        var item = new IncludeItemRec();
                        rows.GetData(ref item);
                        if (item.IdConfig.row != config.id.row || item.cik != CodeItemKind.CIK_Include)
                            throw new InvalidOperationException("The C++ include index did not honor the configuration or directive filter.");
                        long from = item.IdFile.row, to = item.idFileMapFile.row;
                        int line = 0;
                        if ((from == focus || to == focus) && ++positions <= CppIncludes.Limit * 2)
                        {
                            var detail = new FullCodeItemRec();
                            store.GetFullCodeItem(item.id, ref detail);
                            if (detail.IdFile.row == from) line = detail.ssItem.iStartLine;
                        }
                        report.Add(from, to, to <= 0 || to == unresolved, item.bstrName,
                            (item.cial & CodeItemAttrLow.CIA_SystemInclude) != 0, line);
                    }
                }
                finally { rows.Close(); }
            }
            finally { store.Unlock(); }
        }
    }
}
