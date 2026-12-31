using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.CodeStore.Internal;
using Microsoft.VisualStudio.CppSvc.Internal;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Category = Microsoft.VisualStudio.CppSvc.Internal.VCCallHierarchySearchCategory;

namespace DeepSeekHarness.VS
{
    internal static class CppSearch
    {
        private sealed class Project
        {
            public IVsProject Hierarchy;
            public string Name;

            public bool Contains(string path)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                ErrorHandler.ThrowOnFailure(Hierarchy.IsDocumentInProject(path, out var found,
                    new VSDOCUMENTPRIORITY[1], out var item));
                if (found == 0 || item == VSConstants.VSITEMID_NIL) return false;
                ErrorHandler.ThrowOnFailure(Hierarchy.GetMkDocument(item, out var actual));
                return string.Equals(actual, path, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static List<Project> Scope(IVsSolution solution, SearchQuery query, string file, CancellationToken token,
            bool codeActions = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var type = Guid.Empty;
            ErrorHandler.ThrowOnFailure(solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION,
                ref type, out var projects));
            var row = new IVsHierarchy[1];
            var scope = new List<Project>();
            int owners = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                ErrorHandler.ThrowOnFailure(projects.Next(1, row, out var count));
                if (count == 0) break;
                if (!(row[0] is IVsProject hierarchy) ||
                    solution.GetUniqueNameOfProject(row[0], out var unique) < 0 ||
                    unique?.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase) != true) continue;
                ErrorHandler.ThrowOnFailure(row[0].GetProperty(VSConstants.VSITEMID_ROOT,
                    (int)__VSHPROPID.VSHPROPID_Name, out var name));
                var project = new Project { Name = (string)name, Hierarchy = hierarchy };
                if (!codeActions && query.Project != null && query.Project != project.Name) continue;
                if (file != null && !project.Contains(file)) continue;
                // The Light Bulb broker exposes a view and a buffer, not the
                // active C++ translation unit. A caller's project argument
                // cannot establish which IntelliSense context owns the view.
                if (codeActions && ++owners > 1)
                    throw new InvalidOperationException("Cannot verify the active C++ project context for a shared source file. " +
                        "Query code actions on a file owned by a single loaded C++ project.");
                if (query.Project == null || query.Project == project.Name) scope.Add(project);
            }
            if (scope.Count == 0)
                throw new ArgumentException("No matching loaded C++ project or document. Open a .vcxproj and check the file and project name.");
            if (scope.Count > 1 && (file != null || query.Project != null))
                throw new ArgumentException("More than one C++ project matches. Specify a unique project name.");
            return scope;
        }

        public static Task<string> RunAsync(IServiceProvider services, SourceOperation operation, SearchQuery query,
            CancellationToken token)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PrivateAssemblies",
                    "Microsoft.VisualStudio.CppSvc.Internal.dll")))
                throw new InvalidOperationException("The C++ language service is unavailable. Install the Desktop development with C++ workload in this Visual Studio instance.");
            var solution = SolutionInfoTool.RequireSolution(services, out var vsSolution);
            var file = query.ResolveFile(solution);
            var scope = Scope(vsSolution, query, file, token, operation == SourceOperation.CodeActions);
            token.ThrowIfCancellationRequested();
            if (file != null && !File.Exists(file))
                throw new ArgumentException("The C++ source file is unavailable on disk.");
            if (operation == SourceOperation.Open || operation == SourceOperation.Navigate)
            {
                if (query.Line > 0) CppReferences.ValidatePosition(services, file, query.Line, query.Column);
                return Task.FromResult(EditorNavigation.Open(services, file, solution, scope[0].Name, query));
            }

            if (operation == SourceOperation.CodeActions)
                return SuggestedActions.ReadAsync(services, solution, file, scope[0].Name, query, token,
                    () => Scope(vsSolution, query, file, token, codeActions: true)[0].Hierarchy == scope[0].Hierarchy);
            var identifier = query.Line > 0
                ? CppReferences.ValidatePosition(services, file, query.Line, query.Column, true) : query.Name;
            return SearchAsync(services, solution, scope, file, identifier, query, operation, token);
        }

        private static async Task<string> SearchAsync(IServiceProvider provider, string solution, List<Project> scope,
            string file, string identifier, SearchQuery query, SourceOperation operation, CancellationToken token)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var identity = typeof(IVsSolution).Assembly.GetName();
            identity.Name = "Microsoft.VisualStudio.VisualC.Utilities";
            var services = Assembly.Load(identity).GetType("Microsoft.VisualStudio.VC.Services", true);
            var manager = services.GetProperty("IVCCodeStoreManager")?.GetValue(null) as IVCCodeStoreManager
                ?? throw new InvalidOperationException("The Visual C++ browsing database is unavailable.");
            await TaskScheduler.Default;
            List<Declaration> rows;
            bool truncated;
            try { rows = ReadIndex(manager, identifier, identifier == null ? file : null, query.CollectionLimit, token, out truncated); }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                DeepSeekHarnessPackage.Log("C++ index: " + ex);
                throw new InvalidOperationException("Could not query the Visual C++ index. " + ex.Message, ex);
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (!string.Equals(solution, SolutionInfoTool.RequireSolution(provider, out _), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The solution changed. Retry the C++ search.");
            if (query.Line > 0)
                return await ReferencesAsync(provider, solution, scope[0].Name, file, identifier, query, rows,
                    truncated, operation, manager, token);
            var warnings = new[] { "Visual C++ index snapshot. Results may lag behind edits or changes to the active configuration." };
            if (file != null)
                return new JavaScriptSerializer().Serialize(new
                {
                    solution, file, project = scope[0].Name, language = "C++", truncated, warnings,
                    symbols = rows.Select(item => new
                    {
                        name = item.Name, item.Hit.kind, item.Hit.signature, container = item.Container,
                        item.Hit.line, item.Hit.column
                    }).ToArray()
                });

            var hits = new List<SearchHit>();
            int probes = 0;
            foreach (var group in rows.GroupBy(row => row.Hit.file, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var project in scope)
                {
                    token.ThrowIfCancellationRequested();
                    // Membership probes require the UI thread. A paged search may
                    // span thousands of files, each in a different project.
                    if (++probes % 128 == 0)
                    {
                        await TaskScheduler.Default;
                        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                        if (!string.Equals(solution, SolutionInfoTool.RequireSolution(provider, out _), StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("The solution changed. Retry the C++ search.");
                    }
                    if (!project.Contains(group.Key)) continue;
                    foreach (var row in group)
                    {
                        var hit = row.Hit;
                        hits.Add(new SearchHit
                        {
                            project = project.Name, language = "C++", file = hit.file, kind = hit.kind,
                            signature = hit.signature, line = hit.line, column = hit.column
                        });
                        if (hits.Count > query.CollectionLimit) break;
                    }
                    if (hits.Count > query.CollectionLimit) break;
                }
                if (hits.Count > query.CollectionLimit) { truncated = true; break; }
            }
            await TaskScheduler.Default;
            token.ThrowIfCancellationRequested();
            return SearchReports.Render(false, solution, null, hits, warnings, truncated, query);
        }

        private sealed class Declaration
        {
            public IdItem Id;
            public string Name, Container, Type;
            public SearchHit Hit;
        }

        private static async Task<string> ReferencesAsync(IServiceProvider provider, string solution, string project,
            string file, string identifier, SearchQuery query, List<Declaration> rows, bool truncated,
            SourceOperation operation, IVCCodeStoreManager manager, CancellationToken token)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var declarations = rows.Select(row => row.Hit).ToArray();
            var targets = rows.Where(row => string.Equals(row.Hit.file, file, StringComparison.OrdinalIgnoreCase) &&
                row.Hit.line == query.Line && row.Hit.column <= query.Column &&
                query.Column - row.Hit.column < identifier.Length).ToList();
            var fromUsage = targets.Count == 0;
            if (fromUsage) targets = rows;
            if (truncated)
                throw new InvalidOperationException("Too many C++ index entries for this name to verify all declarations. Use Visual Studio Find All References.");
            if (targets.Count == 0)
                throw new InvalidOperationException("No indexed C++ declaration for this identifier. Check the active configuration and retry after indexing.");
            if (targets.Count > 8)
                throw new InvalidOperationException("More than eight C++ candidates. Use a declaration from find_symbols.");
            CppReferences.Results match = null;
            Declaration resolved = null;
            foreach (var target in targets)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                if (!string.Equals(solution, SolutionInfoTool.RequireSolution(provider, out _), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The solution changed. Retry the C++ search.");
                var symbol = new SearchHit { file = file, line = query.Line, column = query.Column, language = "C++",
                    project = project, kind = target.Hit.kind, signature = target.Hit.signature };
                if (fromUsage || operation == SourceOperation.References)
                {
                    var result = await CppReferences.FindAsync(target.Id, symbol, declarations, token, limit: query.CollectionLimit);
                    if (fromUsage && !result.ConfirmsUsage(file, query.Line, query.Column, identifier.Length)) continue;
                    match = result;
                }
                if (resolved != null)
                    throw new InvalidOperationException("Several C++ symbols match. Use a declaration from find_symbols.");
                resolved = target;
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (!string.Equals(solution, SolutionInfoTool.RequireSolution(provider, out _), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The solution changed. Retry the C++ search.");
            if (resolved == null)
                throw new InvalidOperationException("No confirmed C++ reference at this position. Use a declaration from find_symbols.");
            if (operation == SourceOperation.References)
            {
                await TaskScheduler.Default;
                token.ThrowIfCancellationRequested();
                return match.Render(solution, DeepSeekHarnessPackage.Log, query);
            }

            var selected = new SearchHit { file = file, line = query.Line, column = query.Column, language = "C++",
                project = project, kind = resolved.Hit.kind, signature = resolved.Hit.signature };
            var warnings = new SortedSet<string>(StringComparer.Ordinal)
                { "Visual C++ index snapshot. Results may lag behind edits or configuration changes." };
            var serializer = new JavaScriptSerializer();
            if (operation == SourceOperation.SymbolInfo)
            {
                if (string.Equals(resolved.Hit.file, file, StringComparison.OrdinalIgnoreCase))
                    resolved.Hit.project = project;
                return serializer.Serialize(new { solution, symbol = selected, name = resolved.Name, type = resolved.Type,
                    container = resolved.Container, definitions = new[] { resolved.Hit }, documentation = (string)null,
                    warnings, truncated });
            }
            if (operation == SourceOperation.Implementations)
            {
                if (selected.kind != "Class" && selected.kind != "Struct" && selected.kind != "Interface")
                    throw new ArgumentException("C++ implementations require a class, struct or interface. Member overrides are unavailable.");
                var references = match ?? await CppReferences.FindAsync(resolved.Id, selected, declarations, token);
                var confirmed = references.Confirmed(warnings, ref truncated);
                if (truncated) warnings.Add("Only the first 200 confirmed references were checked for direct inheritance.");
                await TaskScheduler.Default;
                var derived = DerivedTypes(manager, confirmed, token);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                EnsureSolution(provider, solution);
                warnings.Add("Only direct derived types reported by the native inheritance index are included.");
                return serializer.Serialize(new { solution, symbol = selected, implementations = derived, warnings, truncated });
            }
            if (selected.kind != "MemberFunc" && selected.kind != "Function")
                throw new ArgumentException("Select a C++ function for get_call_hierarchy.");
            var incoming = await CppReferences.FindAsync(resolved.Id, selected, declarations, token,
                Category.VCCallHierarchySearchCategory_CallsTo);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            EnsureSolution(provider, solution);
            var outgoing = await CppReferences.FindAsync(resolved.Id, selected, declarations, token,
                Category.VCCallHierarchySearchCategory_CallsFrom);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            EnsureSolution(provider, solution);
            var callers = incoming.Confirmed(warnings, ref truncated);
            var callees = outgoing.Confirmed(warnings, ref truncated);
            return serializer.Serialize(new { solution, symbol = selected, callers, callees, warnings, truncated });
        }

        private static void EnsureSolution(IServiceProvider provider, string solution)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!string.Equals(solution, SolutionInfoTool.RequireSolution(provider, out _), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The solution changed. Retry the C++ search.");
        }

        private static List<SearchHit> DerivedTypes(IVCCodeStoreManager manager, SearchHit[] references,
            CancellationToken token)
        {
            var hits = new List<SearchHit>();
            if (references.Length == 0) return hits;
            var store = manager.RequestQueryCodeStore()
                ?? throw new InvalidOperationException("The Visual C++ index is busy. Retry after indexing.");
            try
            {
                // IQT_Derivations with idFilter alone returns unrelated classes.
                // Match a native reference to this exact symbol ID against the
                // indexed base specifier, then follow its parent to the derived type.
                var files = new Dictionary<long, Dictionary<(int, int), SearchHit>>();
                foreach (var group in references.GroupBy(r => r.file, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    var source = new FileRec();
                    if (!store.GetFileByName(group.Key, ref source))
                        throw new InvalidOperationException("A referenced file left the native index. Retry after indexing.");
                    var positions = new Dictionary<(int, int), SearchHit>();
                    foreach (var hit in group) positions[(hit.line, hit.column)] = hit;
                    files[source.id.row] = positions;
                }
                var search = new CodeItemQueryParams
                {
                    fUseFileFilter = true, qfFile = new QueryFilter { qfk = QueryFilterKind.QFK_File, rg = files.Keys.ToArray() },
                    fUseKindFilter = true, qfKind = new QueryFilter { qfk = QueryFilterKind.QFK_CodeItemKind,
                        rg = new[] { (long)CodeItemKind.CIK_BaseClass } },
                    qo = QueryOption.QO_ExcludeImplicitFiles, cio = CodeItemOrder.CIO_Position
                };
                var rows = store.GetFullCodeItems(ref search);
                try
                {
                    var seen = new HashSet<long>();
                    while (rows.MoveNext())
                    {
                        token.ThrowIfCancellationRequested();
                        var row = new FullCodeItemRec();
                        rows.GetData(ref row);
                        if (row.cik != CodeItemKind.CIK_BaseClass ||
                            !files.TryGetValue(row.IdFile.row, out var positions) ||
                            !positions.TryGetValue((row.ssName.iStartLine, row.ssName.iStartCol), out var reference) ||
                            !seen.Add(row.idParent.row)) continue;
                        var item = new FullCodeItemRec();
                        store.GetFullCodeItem(row.idParent, ref item);
                        if (item.cik != CodeItemKind.CIK_Class && item.cik != CodeItemKind.CIK_Struct &&
                            item.cik != CodeItemKind.CIK_Interface)
                            throw new InvalidOperationException("The native inheritance index returned an unsupported declaration.");
                        var source = new FileRec();
                        store.GetFileById(item.IdFile, ref source);
                        hits.Add(new SearchHit
                        {
                            file = source.bstrName, project = reference.project,
                            line = item.ssName.iStartLine, column = item.ssName.iStartCol,
                            language = "C++", kind = item.cik.ToString().Substring(4),
                            signature = store.FormatFullCodeItemName(ref item, CodeItemNameOption.CINO_FullyQualifiedName)
                        });
                    }
                    return hits;
                }
                finally { rows.Close(); }
            }
            finally { store.Unlock(); }
        }

        // Do not call the project system or move the editor while holding the native index lock.
        private static List<Declaration> ReadIndex(IVCCodeStoreManager manager, string name, string file,
            int limit, CancellationToken token, out bool truncated)
        {
            if (!manager.IsCodeStoreEnabled || !manager.IsCodeStoreReady)
                throw new InvalidOperationException("The Visual C++ index is not ready. Check the browsing database and retry after indexing.");
            var list = new List<Declaration>();
            truncated = false;
            var store = manager.RequestQueryCodeStore()
                ?? throw new InvalidOperationException("The Visual C++ index is busy. Retry after indexing.");
            try
            {
                var search = new CodeItemQueryParams
                {
                    bstrName = name, cMaxResults = limit + 1,
                    qo = QueryOption.QO_ExcludeImplicitFiles, cio = CodeItemOrder.CIO_Position
                };
                if (file != null)
                {
                    var source = new FileRec();
                    if (!store.GetFileByName(file, ref source))
                        throw new InvalidOperationException("File not found in the C++ index. Retry after indexing.");
                    search.fUseFileFilter = true;
                    search.qfFile = new QueryFilter { qfk = QueryFilterKind.QFK_File, rg = new[] { source.id.row } };
                }
                var rows = store.GetFullCodeItems(ref search);
                try
                {
                    int visited = 0;
                    while (rows.MoveNext())
                    {
                        token.ThrowIfCancellationRequested();
                        if (++visited > limit) { truncated = true; break; }
                        var item = new FullCodeItemRec();
                        rows.GetData(ref item);
                        if (!IsDeclaration(item.cik) || string.IsNullOrEmpty(item.bstrName)) continue;
                        var source = new FileRec();
                        store.GetFileById(item.IdFile, ref source);
                        var signature = store.FormatFullCodeItemName(ref item, CodeItemNameOption.CINO_FullyQualifiedName |
                            CodeItemNameOption.CINO_Parameters | CodeItemNameOption.CINO_ReturnType);
                        var qualified = store.FormatFullCodeItemName(ref item, CodeItemNameOption.CINO_FullyQualifiedName);
                        var last = qualified?.LastIndexOf("::", StringComparison.Ordinal) ?? -1;
                        // CodeStore uses 1-based positions. Call hierarchy callbacks use 0-based spans.
                        list.Add(new Declaration
                        {
                            Id = item.id, Name = item.bstrName, Type = item.bstrType,
                            Container = last <= 0 ? null : qualified.Substring(0, last),
                            Hit = new SearchHit
                            {
                                file = source.bstrName, line = item.ssName.iStartLine, column = item.ssName.iStartCol, language = "C++",
                                kind = item.cik.ToString().Substring(4), signature = signature
                            }
                        });
                    }
                }
                finally { rows.Close(); }
            }
            finally { store.Unlock(); }
            return list;
        }

        private static bool IsDeclaration(CodeItemKind kind)
        {
            switch (kind)
            {
                case CodeItemKind.CIK_Class: case CodeItemKind.CIK_Struct: case CodeItemKind.CIK_Union:
                case CodeItemKind.CIK_Enum: case CodeItemKind.CIK_EnumMember: case CodeItemKind.CIK_Interface:
                case CodeItemKind.CIK_Namespace: case CodeItemKind.CIK_Module: case CodeItemKind.CIK_UsingAlias:
                case CodeItemKind.CIK_Typedef: case CodeItemKind.CIK_Function: case CodeItemKind.CIK_Variable:
                case CodeItemKind.CIK_MemberFunc: case CodeItemKind.CIK_MemberVar: case CodeItemKind.CIK_Property:
                case CodeItemKind.CIK_Event: case CodeItemKind.CIK_Concept: case CodeItemKind.CIK_Macro:
                    return true;
                default: return false;
            }
        }
    }
}
