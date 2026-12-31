using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.CppSvc.Internal;
using Microsoft.VisualStudio.CodeStore.Internal;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;
using Category = Microsoft.VisualStudio.CppSvc.Internal.VCCallHierarchySearchCategory;
using Options = Microsoft.VisualStudio.CppSvc.Internal.VCCallHierarchySearchOptions;
using Status = Microsoft.VisualStudio.CppSvc.Internal.VCCallHierarchyItemStatus;

namespace DeepSeekHarness.VS
{
    // C++ is an optional VS component. Keep its managed services out of the
    // package's load path and use only the running host's implementation.
    internal static class CppReferences
    {
        public static async Task<Results> FindAsync(IdItem id, SearchHit symbol, IEnumerable<SearchHit> declarations,
            CancellationToken token, Category category = Category.VCCallHierarchySearchCategory_References,
            int limit = SearchReports.Limit)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            token.ThrowIfCancellationRequested();
            var stage = "load the installed C++ language service";
            try
            {
                var identity = typeof(IVsSolution).Assembly.GetName();
                identity.Name = "Microsoft.VisualStudio.VisualC.Utilities";
                var utilities = Assembly.Load(identity);
                var serviceType = utilities.GetType("Microsoft.VisualStudio.VC.Services", true);
                var factory = serviceType.GetProperty("IVCCallHierarchyMemberItemFactory")?.GetValue(null)
                    as IVCCallHierarchyMemberItemFactory
                    ?? throw new InvalidOperationException("C++ call hierarchy is unavailable.");
                var cancellation = (IVCCancellationToken)Activator.CreateInstance(
                    utilities.GetType("Microsoft.VisualStudio.VC.VCCancellationToken", true), token);

                stage = "resolve the indexed C++ declaration";
                var member = factory.CreateMemberItem(id);
                if (member == null || !member.Valid)
                    throw new InvalidOperationException("No C++ symbol at this position. Check the index and location.");
                bool hierarchy = category != Category.VCCallHierarchySearchCategory_References;
                stage = hierarchy ? "search the C++ call hierarchy" : "search the C++ solution for confirmed references";
                token.ThrowIfCancellationRequested();
                var results = new Results(symbol, declarations, hierarchy, limit);
                if (hierarchy)
                {
                    member.GetData(out _, out _, out _, out _, out var supported, out _, out _);
                    if ((supported & category) == 0)
                    {
                        results.Unsupported(category);
                        return results;
                    }
                }
                using (token.Register(() => results.Done.TrySetCanceled()))
                {
                    member.StartSearch(category,
                        VCCallHierarchySearchScope.VCCallHierarchySearchScope_EntireSolution,
                        Options.VCCallHierarchySearchOptions_SkipComments |
                        Options.VCCallHierarchySearchOptions_SkipStrings |
                        Options.VCCallHierarchySearchOptions_SkipPPIf0,
                        hierarchy ? VCCallHierarchySearchReason.VCCallHierarchySearchReason_CallHierarchy
                                  : VCCallHierarchySearchReason.VCCallHierarchySearchReason_FindReferences,
                        results, cancellation);
                    await results.Done.Task.ConfigureAwait(false);
                    GC.KeepAlive(member);
                    GC.KeepAlive(cancellation);
                }
                token.ThrowIfCancellationRequested();
                return results;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                var cause = ex.GetBaseException();
                throw new InvalidOperationException($"Could not {stage} (0x{cause.HResult:X8}): {cause.Message}", ex);
            }
        }

        // Read the active buffer through an invisible editor without moving focus.
        // The word only narrows the index query. A usage must also be confirmed by VS.
        internal static string ValidatePosition(IServiceProvider services, string file, int line, int column,
            bool symbol = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var manager = services.GetService(typeof(SVsInvisibleEditorManager)) as IVsInvisibleEditorManager
                ?? throw new InvalidOperationException("The Visual Studio invisible editor is unavailable.");
            ErrorHandler.ThrowOnFailure(manager.RegisterInvisibleEditor(file, null, 0, null, out var editor));
            IntPtr data = IntPtr.Zero;
            try
            {
                var iid = typeof(IVsTextLines).GUID;
                ErrorHandler.ThrowOnFailure(editor.GetDocData(0, ref iid, out data));
                var buffer = (IVsTextLines)Marshal.GetObjectForIUnknown(data);
                if (line < 1 || column < 1 || buffer.GetLengthOfLine(line - 1, out var length) != VSConstants.S_OK ||
                    column - 1 > length || (symbol && column > length))
                    throw new ArgumentException("line and column are outside the C++ document.");
                ErrorHandler.ThrowOnFailure(buffer.GetLineText(line - 1, 0, line - 1, length, out var text));
                var start = column - 1;
                if (start < length && char.IsLowSurrogate(text[start]))
                    throw new ArgumentException("column is inside a UTF-16 surrogate pair.");
                if (!symbol) return null;
                bool Identifier(char ch) => ch == '_' || char.IsLetterOrDigit(ch);
                if (!Identifier(text[start])) throw new ArgumentException("Point at a C++ identifier.");
                int end = start + 1;
                while (start > 0 && Identifier(text[start - 1])) start--;
                while (end < length && Identifier(text[end])) end++;
                return text.Substring(start, end - start);
            }
            finally
            {
                if (data != IntPtr.Zero) Marshal.Release(data);
                if (editor != null) Marshal.ReleaseComObject(editor);
            }
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        internal sealed class Results : IVCCallHierarchySearchCallback
        {
            internal readonly TaskCompletionSource<bool> Done =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly SearchHit _symbol;
            private readonly List<SearchHit> _hits = new List<SearchHit>();
            private readonly HashSet<(string, string, int, int)> _locations =
                new HashSet<(string, string, int, int)>();
            private readonly HashSet<string> _warnings = new HashSet<string>();
            private int _unresolved, _ignored, _definitions;
            private bool _truncated;
            private readonly bool _hierarchy;
            private readonly int _limit;

            private readonly HashSet<(string, int, int)> _declarations = new HashSet<(string, int, int)>();

            internal Results(SearchHit symbol, IEnumerable<SearchHit> declarations = null,
                bool hierarchy = false, int limit = SearchReports.Limit)
            {
                _symbol = symbol;
                _hierarchy = hierarchy;
                _limit = limit;
                if (declarations != null)
                    foreach (var d in declarations) _declarations.Add((Key(d.file), d.line, d.column));
            }

            private static string Key(string file) => file.Replace('/', '\\').ToUpperInvariant();

            internal bool ConfirmsUsage(string file, int line, int column, int length)
            {
                lock (_hits)
                {
                    var key = Key(file);
                    if (_hits.Exists(hit => hit.line == line && hit.column <= column &&
                        column - hit.column < length && Key(hit.file) == key)) return true;
                    // A missing position beyond the collection cap cannot rule
                    // out this candidate, even if a different overload matched.
                    if (_truncated)
                        throw new InvalidOperationException("A C++ candidate's reference list was truncated before " +
                            "the usage could be verified. Use a declaration from find_symbols.");
                    return false;
                }
            }

            public void AddMemberItemResult(IVCCallHierarchyMemberItem item) => Collect(() =>
            {
                item.GetData(out var name, out var signature, out var owner, out _, out _, out _, out var rows);
                return (Qualify(owner, signature, name), rows);
            });

            public void AddSymbolItemResult(IVCCallHierarchySymbolItem item) => Collect(() =>
            {
                item.GetData(out var name, out var signature, out var owner, out _, out _, out var rows);
                return (Qualify(owner, signature, name), rows);
            });

            public void AddScopeItemResult(IVCCallHierarchyScopeItem item) => Collect(() =>
            {
                item.GetData(out var name, out _, out _, out var rows);
                return (name, rows);
            });

            private static string Qualify(string owner, string signature, string name) =>
                (string.IsNullOrEmpty(owner) ? "" : owner + "::") + (string.IsNullOrEmpty(signature) ? name : signature);

            private void Collect(Func<(string, IVCCallHierarchyItemDetails[])> read)
            {
                if (Done.Task.IsCompleted) return;
                try
                {
                    var (signature, rows) = read();
                    if (rows == null) return;
                    lock (_hits)
                    {
                        foreach (var row in rows)
                        {
                            row.GetData(out var status, out var path, out var span);
                            if (status != Status.VCCallHierarchyItemStatus_Confirmed)
                            {
                                if (status == Status.VCCallHierarchyItemStatus_Failed ||
                                    status == Status.VCCallHierarchyItemStatus_None) _unresolved++;
                                else _ignored++;
                                continue;
                            }
                            row.GetData2(out var declaration, out _, out _);
                            if (declaration) { _definitions++; continue; }
                            if (_truncated) return;
                            var file = path?.Value;
                            if (string.IsNullOrEmpty(file) || span.iStartLine < 0 || span.iStartIndex < 0)
                                throw new InvalidOperationException("Missing C++ reference location.");
                            // Warm databases may return a confirmed definition with
                            // pfIsDeclOrDefn unset. Cross-check indexed name positions.
                            if (_declarations.Contains((Key(file), span.iStartLine + 1, span.iStartIndex + 1)))
                            {
                                _definitions++;
                                continue;
                            }
                            string project = null;
                            try
                            {
                                row.GetProjectInfo(out _, out var projectName);
                                project = projectName?.Value;
                            }
                            catch (COMException ex) { _warnings.Add("C++ project name unavailable: " + ex.Message); }
                            if (!_locations.Add((project, file.Replace('/', '\\').ToUpperInvariant(),
                                                 span.iStartLine, span.iStartIndex))) continue;
                            if (_hits.Count >= _limit) { _truncated = true; return; }
                            _hits.Add(new SearchHit
                            {
                                project = project, file = file, language = "C++", line = span.iStartLine + 1,
                                column = span.iStartIndex + 1, signature = _hierarchy ? signature : _symbol.signature,
                                kind = _hierarchy ? "Call" : _symbol.kind
                            });
                        }
                    }
                }
                catch (Exception ex) { Done.TrySetException(ex); }
            }

            public void ReportProgress(int current, int maximum) { }
            public void InvalidateResults() => SearchFailed("The C++ search was invalidated. Retry after indexing.");
            public void SearchFailed(string message) => Done.TrySetException(
                new InvalidOperationException(string.IsNullOrEmpty(message) ? "C++ search failed." : message));
            public void SearchSucceeded() => Done.TrySetResult(true);

            internal void Unsupported(Category category)
            {
                _warnings.Add(category == Category.VCCallHierarchySearchCategory_CallsTo
                    ? "The native member does not support incoming calls."
                    : "The native member does not support outgoing calls.");
                Done.TrySetResult(true);
            }

            internal SearchHit[] Confirmed(ISet<string> warnings, ref bool truncated)
            {
                lock (_hits)
                {
                    warnings.UnionWith(_warnings);
                    if (_unresolved != 0) warnings.Add("Unconfirmed native references were excluded.");
                    truncated |= _truncated;
                    return _hits.ToArray();
                }
            }

            internal string Render(string solution, Action<string> log, SearchQuery query = null)
            {
                lock (_hits)
                {
                    log?.Invoke($"C++ references: {_hits.Count} confirmed, {_definitions} declarations, " +
                                $"{_ignored} excluded, {_unresolved} unresolved.");
                    if (_unresolved > 0)
                        _warnings.Add($"C++ could not confirm {_unresolved} candidate(s). Results may be incomplete.");
                    // The declaration index can refresh before native reference
                    // search after an edit is discarded. VS may report success
                    // with only a declaration and no unresolved candidates.
                    if (_hits.Count == 0)
                        _warnings.Add("No usages confirmed by Visual C++. The reference index can lag edits, including discarded changes. Verify indexing before treating this symbol as unused.");
                    return SearchReports.Render(true, solution, _symbol, _hits, _warnings, _truncated, query);
                }
            }
        }
    }
}
