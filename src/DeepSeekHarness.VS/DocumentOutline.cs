using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.CodeAnalysis;

namespace DeepSeekHarness.VS
{
    internal static class DocumentOutline
    {
        private const int Limit = 200;

        public static async Task<string> RenderAsync(Document document, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var project = document.Project;
            if (project.Language != LanguageNames.CSharp && project.Language != LanguageNames.VisualBasic)
                throw new ArgumentException("Document symbols require a C# or Visual Basic document.");
            var model = await document.GetSemanticModelAsync(token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Roslyn has no semantic model for the selected document.");
            var root = await model.SyntaxTree.GetRootAsync(token).ConfigureAwait(false);
            var warnings = new List<string>();
            if (root.ContainsDiagnostics)
                warnings.Add("Roslyn reported syntax diagnostics. Some declarations may be incomplete.");

            var symbols = new SortedDictionary<int, object>();
            var truncated = false;
            // The C# compilation unit can bind to a synthetic top-level entry
            // point even when Roslyn reports IsImplicitlyDeclared == false.
            var pending = new Stack<SyntaxNode>(root.ChildNodes().Reverse());
            while (pending.Count != 0 && !truncated)
            {
                token.ThrowIfCancellationRequested();
                var node = pending.Pop();
                var symbol = model.GetDeclaredSymbol(node, token);
                // Visit declarations in source order, skipping bodies, initializers
                // and accessors once their enclosing member has been identified.
                if (symbol == null || symbol is INamespaceOrTypeSymbol)
                    foreach (var child in node.ChildNodes().Reverse()) pending.Push(child);
                if (!IsDeclaration(symbol)) continue;

                foreach (var location in symbol.Locations)
                {
                    // A partial type can have several declarations even in this
                    // file. VB also binds the block and its header to one name.
                    if (location.SourceTree != model.SyntaxTree || location.SourceSpan.IsEmpty ||
                        !node.Span.Contains(location.SourceSpan)) continue;
                    var offset = location.SourceSpan.Start;
                    if (symbols.ContainsKey(offset)) continue;
                    if (symbols.Count == Limit) { truncated = true; break; }
                    var position = location.GetLineSpan().StartLinePosition;
                    symbols.Add(offset, new
                    {
                        name = symbol.Name, kind = symbol.Kind.ToString(),
                        signature = symbol.ToDisplayString(), container = symbol.ContainingType?.ToDisplayString(),
                        line = position.Line + 1, column = position.Character + 1
                    });
                }
            }
            return new JavaScriptSerializer().Serialize(new
            {
                solution = project.Solution.FilePath, project = project.Name, file = document.FilePath,
                language = project.Language, symbols = symbols.Values, truncated, warnings
            });
        }

        private static bool IsDeclaration(ISymbol symbol)
        {
            if (symbol == null || symbol.IsImplicitlyDeclared || symbol.Name.Length == 0) return false;
            if (symbol is INamedTypeSymbol type) return !type.IsAnonymousType;
            if (!(symbol.ContainingSymbol is INamedTypeSymbol parent) || parent.IsAnonymousType) return false;
            return symbol is IFieldSymbol || symbol is IPropertySymbol || symbol is IEventSymbol ||
                   symbol is IMethodSymbol method && method.AssociatedSymbol == null;
        }
    }
}
