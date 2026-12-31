using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    internal static class RoslynSearch
    {
        public static async Task<string> RunAsync(IServiceProvider services, SourceOperation operation,
            IReadOnlyDictionary<string, string> arguments, CancellationToken token, ActionPreviews previews = null,
            SearchPages pages = null)
        {
            bool fileOnly = operation == SourceOperation.Open || operation == SourceOperation.Outline;
            var query = operation == SourceOperation.Preview ? null :
                SearchQuery.Parse(operation != SourceOperation.Declarations, arguments, fileOnly, pages);
            token.ThrowIfCancellationRequested();
            if (query?.Cursor != null) return pages.Next(query);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            token.ThrowIfCancellationRequested();
            if (query?.Cpp == true) return await CppSearch.RunAsync(services, operation, query, token);
            var model = services.GetService(typeof(SComponentModel)) as IComponentModel;
            var workspace = model?.GetService<VisualStudioWorkspace>();
            if (workspace == null)
                throw new InvalidOperationException("The Visual Studio Roslyn workspace is unavailable.");

            // Use one immutable snapshot, including any unsaved editor buffers.
            var solution = workspace.CurrentSolution;
            await TaskScheduler.Default;
            if (operation == SourceOperation.Preview)
            {
                var report = await PreviewTool.ComputeAsync(solution, arguments, previews, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(solution, workspace.CurrentSolution))
                    throw new InvalidOperationException("The solution changed during preview. Repeat on the current source.");
                return report;
            }
            if (SemanticTool.Handles(operation))
            {
                var document = ResolveDocument(solution, query);
                if (operation == SourceOperation.CodeActions)
                {
                    var text = await document.GetTextAsync(token).ConfigureAwait(false);
                    bool CurrentContext() => ReferenceEquals(solution, workspace.CurrentSolution) &&
                        (document.GetLinkedDocumentIds().Length == 0 ||
                         workspace.GetDocumentIdInCurrentContext(text.Container) == document.Id);
                    if (!CurrentContext())
                        throw new InvalidOperationException("The editor project or solution changed. Check the active context and retry.");
                    return await SuggestedActions.ReadAsync(services, solution.FilePath, document.FilePath,
                        document.Project.Name, query, token, CurrentContext, solution, previews).ConfigureAwait(false);
                }
                var symbol = await ResolveSymbolAsync(document, query, token).ConfigureAwait(false);
                return await SemanticQueries.RunAsync(operation, document, symbol, query, token).ConfigureAwait(false);
            }
            if (fileOnly || operation == SourceOperation.Navigate)
            {
                var document = ResolveDocument(solution, query);
                if (operation == SourceOperation.Outline) return await DocumentOutline.RenderAsync(document, token).ConfigureAwait(false);
                return await EditorNavigation.OpenAsync(services, workspace, document, query, token).ConfigureAwait(false);
            }
            return await SearchAsync(solution, operation == SourceOperation.References, query, token).ConfigureAwait(false);
        }

        internal static async Task<string> SearchAsync(Solution solution, bool references,
            SearchQuery query, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var projects = Scope(solution, query);

            var hits = new List<SearchHit>();
            var seen = new HashSet<(ProjectId, SyntaxTree, int, string, string)>();
            var warnings = new HashSet<string>();
            SearchHit symbol = null;
            bool Add(Project project, Location location, string kind, string signature)
            {
                token.ThrowIfCancellationRequested();
                // Physical coordinates must round-trip through find_references even
                // in a file containing #line or #ExternalSource directives.
                var span = location.IsInSource ? location.GetLineSpan() : default;
                if (!span.IsValid || !Path.IsPathRooted(span.Path))
                {
                    warnings.Add("Skipped locations without a physical source path.");
                    return true;
                }
                // Related symbols (e.g. a type and its constructor) can report
                // the same use. Count a source position once per signature.
                if (!seen.Add((project.Id, location.SourceTree, location.SourceSpan.Start, kind, signature)))
                    return true;
                if (hits.Count == query.CollectionLimit) return false;
                hits.Add(new SearchHit
                {
                    project = project.Name, language = project.Language, file = span.Path,
                    line = span.StartLinePosition.Line + 1, column = span.StartLinePosition.Character + 1,
                    kind = kind, signature = signature
                });
                return true;
            }

            string Render(bool truncated) =>
                SearchReports.Render(references, solution.FilePath, symbol, hits, warnings, truncated, query);

            if (!references)
            {
                foreach (var project in projects)
                {
                    var declarations = await SymbolFinder.FindSourceDeclarationsAsync(project, query.Name,
                        project.Language == LanguageNames.VisualBasic, SymbolFilter.TypeAndMember, token)
                        .ConfigureAwait(false);
                    foreach (var declaration in declarations)
                    {
                        if (declaration.IsImplicitlyDeclared) continue;
                        var signature = declaration.ToDisplayString();
                        foreach (var location in declaration.Locations)
                            if (!Add(project, location, declaration.Kind.ToString(), signature)) return Render(true);
                    }
                }
                return Render(false);
            }

            var document = ResolveDocument(solution, query, projects);
            var target = await ResolveSymbolAsync(document, query, token).ConfigureAwait(false);
            symbol = new SearchHit
            {
                project = document.Project.Name, language = document.Project.Language, file = document.FilePath,
                line = query.Line, column = query.Column, kind = target.Kind.ToString(), signature = target.ToDisplayString()
            };
            // The project argument disambiguates the input. Callers may be in other projects.
            var groups = await SymbolFinder.FindReferencesAsync(target, solution, token).ConfigureAwait(false);
            foreach (var group in groups)
            foreach (var reference in group.Locations)
            {
                token.ThrowIfCancellationRequested();
                if (!Supported(reference.Document.Project)) continue;
                if (reference.IsCandidateLocation)
                {
                    warnings.Add("Skipped candidate references that Roslyn could not bind conclusively.");
                    continue;
                }
                if (!Add(reference.Document.Project, reference.Location, symbol.kind, symbol.signature))
                    return Render(true);
            }
            return Render(false);
        }

        private static Project[] Scope(Solution solution, SearchQuery query)
        {
            if (string.IsNullOrWhiteSpace(solution?.FilePath))
                throw new InvalidOperationException("Open a saved solution in Visual Studio before searching.");

            var projects = solution.Projects.Where(p => Supported(p) &&
                (query.Project == null || p.Name == query.Project)).ToArray();
            if (projects.Length == 0)
                throw new InvalidOperationException(query.Project == null
                    ? "No C# or Visual Basic projects are loaded in the current solution."
                    : "No loaded C# or Visual Basic project has the exact project name supplied.");
            if (query.Project != null && projects.Length > 1)
                throw new InvalidOperationException("The project name is ambiguous in the current solution.");
            return projects;
        }

        internal static Document ResolveDocument(Solution solution, SearchQuery query, Project[] projects = null)
        {
            projects = projects ?? Scope(solution, query);
            var ids = new HashSet<ProjectId>(projects.Select(p => p.Id));
            var documents = solution.GetDocumentIdsWithFilePath(query.ResolveFile(solution.FilePath))
                .Where(id => ids.Contains(id.ProjectId)).Select(id => solution.GetDocument(id))
                .Where(doc => doc != null).ToArray();
            if (documents.Length == 0)
                throw new ArgumentException("The file is not a loaded C# or Visual Basic document in the selected scope.");
            if (documents.Length > 1)
                throw new ArgumentException("The file belongs to multiple documents. Supply a unique project name.");

            return documents[0];
        }

        private static bool Supported(Project project) => project.SupportsCompilation &&
            (project.Language == LanguageNames.CSharp || project.Language == LanguageNames.VisualBasic);

        internal static async Task<ISymbol> ResolveSymbolAsync(Document document, SearchQuery query,
            CancellationToken token)
        {
            var text = await document.GetTextAsync(token).ConfigureAwait(false);
            if (query.Line > text.Lines.Count)
                throw new ArgumentException("line is outside the current document.");
            var line = text.Lines[query.Line - 1];
            if (query.Column > line.Span.Length)
                throw new ArgumentException("column is outside the specified line.");
            var position = line.Start + (query.Column - 1);
            var root = await document.GetSyntaxRootAsync(token).ConfigureAwait(false);
            var syntax = root?.FindToken(position) ?? default;
            // SymbolFinder accepts caret positions just past an identifier and
            // may choose the first candidate of an unresolved overload group.
            if (!syntax.Span.Contains(position) ||
                (syntax.Text.Length == 1 && ".,;:(){}[]".IndexOf(syntax.Text[0]) >= 0))
                throw new ArgumentException("Place the position inside a symbol in the current document.");
            var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false);
            if (model == null)
                throw new InvalidOperationException("Roslyn has no semantic model for the selected document.");
            if (model.GetSymbolInfo(syntax.Parent, token).CandidateReason != CandidateReason.None)
                throw new ArgumentException("Roslyn could not bind a unique symbol here. Use a declaration or an unambiguous reference.");
            return await SymbolFinder.FindSymbolAtPositionAsync(document, position, token).ConfigureAwait(false)
                ?? throw new ArgumentException("Roslyn could not resolve a symbol at this position.");
        }
    }
}
