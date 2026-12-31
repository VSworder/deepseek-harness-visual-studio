using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;
using CS = Microsoft.CodeAnalysis.CSharp;
using VB = Microsoft.CodeAnalysis.VisualBasic;

namespace DeepSeekHarness.VS
{
    internal static class RenamePreview
    {
        // Renamer works on an immutable solution, including any unsaved edits.
        // Never re-read the workspace during the operation.
        public static async Task<Solution> ComputeAsync(Document document, int position, string newName,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (document == null || document is SourceGeneratedDocument ||
                (document.Project.Language != LanguageNames.CSharp && document.Project.Language != LanguageNames.VisualBasic))
                throw new ArgumentException("Select a loaded C# or Visual Basic source document.");

            var solution = document.Project.Solution;
            var root = await document.GetSyntaxRootAsync(token).ConfigureAwait(false);
            if (root == null || !root.FullSpan.Contains(position))
                throw new ArgumentException("The rename position is outside the document.");
            var syntax = root.FindToken(position);
            bool basic = document.Project.Language == LanguageNames.VisualBasic;
            // SymbolFinder also accepts caret positions following a name, and
            // can pick the first candidate for an unresolved overload group.
            if (!syntax.Span.Contains(position) || syntax.RawKind !=
                (basic ? (int)VB.SyntaxKind.IdentifierToken : (int)CS.SyntaxKind.IdentifierToken))
                throw new ArgumentException("Place the position inside an identifier to rename.");
            var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Roslyn has no semantic model for this document.");
            if (model.GetSymbolInfo(syntax.Parent, token).CandidateReason != CandidateReason.None)
                throw new ArgumentException("Choose a declaration or an unambiguous reference to rename.");
            var symbol = await SymbolFinder.FindSymbolAtPositionAsync(document, position, token).ConfigureAwait(false)
                ?? throw new ArgumentException("Roslyn could not resolve an identifier at this position.");
            if (symbol is IMethodSymbol method)
                symbol = method.MethodKind == MethodKind.Constructor || method.MethodKind == MethodKind.StaticConstructor
                    ? method.ContainingType : method.ReducedFrom ?? method;

            // A reference from another project can bind to a metadata view of
            // the declaration. Validate names in the declaring language.
            symbol = await SymbolFinder.FindSourceDefinitionAsync(symbol, solution, token).ConfigureAwait(false)
                ?? symbol.OriginalDefinition;
            if (symbol.IsImplicitlyDeclared || !symbol.CanBeReferencedByName || symbol.Locations.IsEmpty ||
                symbol.Locations.Any(location => !location.IsInSource ||
                    !(solution.GetDocument(location.SourceTree) is Document owner) || owner is SourceGeneratedDocument))
                throw new ArgumentException("Only explicitly declared symbols in loaded source documents can be renamed.");
            if (!string.Equals(syntax.ValueText, symbol.Name, basic ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("Select the symbol by its declared name.");
            if (!ValidName(newName, symbol.Language))
                throw new ArgumentException("newName must be a plain, non-keyword identifier in the declaration language.");
            if (newName == symbol.Name)
                throw new ArgumentException("newName is identical to the declared name.");

            var options = new SymbolRenameOptions(RenameOverloads: false, RenameInStrings: false,
                RenameInComments: false, RenameFile: false);
            var renamed = await Renamer.RenameSymbolAsync(solution, symbol, options, newName, token).ConfigureAwait(false);
            foreach (var change in renamed.GetChanges(solution).GetProjectChanges())
            {
                foreach (var id in change.GetChangedDocuments())
                {
                    var updated = await renamed.GetDocument(id).GetSyntaxRootAsync(token).ConfigureAwait(false);
                    if (updated.GetAnnotatedNodesAndTokens(ConflictAnnotation.Kind).Any())
                        throw new ArgumentException("Roslyn reported an unresolved rename conflict.");
                }
                await CheckErrorsAsync(change, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            return renamed;
        }

        private static bool ValidName(string name, string language)
        {
            if (string.IsNullOrEmpty(name) || name.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.Format))
                return false;
            if (language == LanguageNames.CSharp)
                return CS.SyntaxFacts.IsValidIdentifier(name) && CS.SyntaxFacts.GetKeywordKind(name) == CS.SyntaxKind.None;
            return language == LanguageNames.VisualBasic && VB.SyntaxFacts.IsValidIdentifier(name) &&
                VB.SyntaxFacts.GetKeywordKind(name) == VB.SyntaxKind.None && VB.SyntaxFacts.MakeHalfWidthIdentifier(name) != "_";
        }

        // In a live VS workspace a cross-language reference can still point at
        // the last emitted API. Validate against metadata from the proposed
        // producer, without loading an assembly, writing a file or building.
        private static async Task<Compilation> RefreshReferencesAsync(ProjectChanges change,
            Compilation compilation, CancellationToken token)
        {
            var proposed = change.NewProject;
            var edited = proposed.Solution.GetChanges(change.OldProject.Solution)
                .GetProjectChanges().Select(p => p.ProjectId).ToHashSet();
            foreach (var reference in proposed.ProjectReferences)
            {
                var project = proposed.Solution.GetProject(reference.ProjectId);
                if (project == null || project.Language == proposed.Language || !edited.Contains(project.Id)) continue;
                var producer = await project.GetCompilationAsync(token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Cannot read the referenced project for rename validation.");
                var matches = compilation.References.Where(r =>
                    compilation.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol symbol &&
                    symbol.Identity.Equals(producer.Assembly.Identity)).ToArray();
                if (matches.Length == 0) continue;
                using (var stream = new MemoryStream())
                {
                    var emitted = producer.Emit(stream, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(
                        metadataOnly: true, includePrivateMembers: true), cancellationToken: token);
                    if (!emitted.Success)
                        throw new InvalidOperationException("Cannot verify the renamed API of " + project.Name +
                            ". Resolve outstanding declaration errors and retry.");
                    var bytes = stream.ToArray();
                    foreach (var match in matches)
                        compilation = compilation.ReplaceReference(match, MetadataReference.CreateFromImage(bytes, match.Properties));
                }
            }
            return compilation;
        }

        // Renamer can return duplicate declarations without conflict annotations.
        // Match existing errors by physical line and code. A rename can shift
        // columns and change a containing type's name in diagnostic messages.
        private static async Task CheckErrorsAsync(ProjectChanges change, CancellationToken token)
        {
            var after = await change.NewProject.GetCompilationAsync(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Roslyn cannot check the renamed project.");
            after = await RefreshReferencesAsync(change, after, token).ConfigureAwait(false);
            var errors = after.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            if (errors.Length == 0) return;

            var before = await change.OldProject.GetCompilationAsync(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Roslyn cannot check the original project.");
            (string, int, string) Key(Microsoft.CodeAnalysis.Diagnostic d)
            {
                var span = d.Location.GetLineSpan();
                return (span.Path, span.StartLinePosition.Line, d.Id);
            }
            var existing = before.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error)
                .GroupBy(Key).ToDictionary(group => group.Key, group => group.Count());
            foreach (var error in errors)
            {
                token.ThrowIfCancellationRequested();
                var key = Key(error);
                if (!existing.TryGetValue(key, out var count) || count == 0)
                    throw new ArgumentException("Rename conflict in " + change.NewProject.Name + ": " + error);
                existing[key] = count - 1;
            }
        }
    }
}
