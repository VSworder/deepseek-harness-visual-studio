using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using CS = Microsoft.CodeAnalysis.CSharp.Syntax;
using VB = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace DeepSeekHarness.VS
{
    internal static class SemanticQueries
    {
        // An invocation spans its receiver. Both calls in x.Next().Next()
        // therefore start at x, even though each member has its own token.
        private static Location CallLocation(SyntaxNode syntax)
        {
            SyntaxNode target = syntax switch
            {
                CS.InvocationExpressionSyntax call => call.Expression,
                VB.InvocationExpressionSyntax call => call.Expression,
                CS.ObjectCreationExpressionSyntax creation => creation.Type,
                VB.ObjectCreationExpressionSyntax creation => creation.Type,
                _ => syntax
            };
            SyntaxToken name = target switch
            {
                CS.MemberAccessExpressionSyntax access => access.Name.Identifier,
                CS.MemberBindingExpressionSyntax binding => binding.Name.Identifier,
                CS.QualifiedNameSyntax qualified => qualified.Right.Identifier,
                CS.AliasQualifiedNameSyntax alias => alias.Name.Identifier,
                CS.SimpleNameSyntax simple => simple.Identifier,
                CS.ConstructorInitializerSyntax initializer => initializer.ThisOrBaseKeyword,
                VB.MemberAccessExpressionSyntax access => access.Name.Identifier,
                VB.QualifiedNameSyntax qualified => qualified.Right.Identifier,
                VB.SimpleNameSyntax simple => simple.Identifier,
                // A delegate returned by another call (factory()()) has no
                // separate name. Locate the outer invocation's own arguments.
                _ when syntax is CS.InvocationExpressionSyntax call => call.ArgumentList.OpenParenToken,
                _ when syntax is VB.InvocationExpressionSyntax call && call.ArgumentList != null =>
                    call.ArgumentList.OpenParenToken,
                _ => syntax.GetFirstToken()
            };
            return name.GetLocation();
        }

        private static string TypeName(ISymbol symbol) => (symbol switch
        {
            IMethodSymbol method => method.ReturnType,
            IFieldSymbol field => field.Type,
            IPropertySymbol property => property.Type,
            IEventSymbol evt => evt.Type,
            IParameterSymbol parameter => parameter.Type,
            ILocalSymbol local => local.Type,
            ITypeSymbol type => type,
            _ => null
        })?.ToDisplayString();

        public static async Task<string> RunAsync(SourceOperation operation, Document document,
            ISymbol selected, SearchQuery query, CancellationToken token)
        {
            var solution = document.Project.Solution;
            var target = selected is IAliasSymbol alias ? alias.Target : selected;
            var symbol = new SearchHit
            {
                file = document.FilePath, line = query.Line, column = query.Column,
                language = document.Project.Language, project = document.Project.Name,
                kind = target.Kind.ToString(), signature = target.ToDisplayString()
            };
            // A reference in a different project may bind to metadata. Find the
            // source definition in this solution before inspecting its syntax.
            var definition = (target as IMethodSymbol)?.ReducedFrom ?? target;
            definition = await SymbolFinder.FindSourceDefinitionAsync(definition, solution, token)
                .ConfigureAwait(false) ?? definition.OriginalDefinition;
            var warnings = new SortedSet<string>(StringComparer.Ordinal);
            var truncated = false;
            var serializer = new JavaScriptSerializer();
            var rows = new List<SearchHit>();
            var seen = new HashSet<(string, int, int, string, string)>();
            bool Add(Location location, ISymbol other, List<SearchHit> list)
            {
                token.ThrowIfCancellationRequested();
                if (!location.IsInSource) return true;
                var span = location.GetLineSpan();
                var owner = solution.GetDocument(location.SourceTree)?.Project;
                if (owner == null || !span.IsValid || !Path.IsPathRooted(span.Path))
                {
                    warnings.Add("Skipped a result without a loaded source document.");
                    return true;
                }
                int line = span.StartLinePosition.Line + 1, column = span.StartLinePosition.Character + 1;
                var signature = other.ToDisplayString();
                if (!seen.Add((span.Path, line, column, signature, owner.Name))) return true;
                if (list.Count == SearchReports.Limit)
                {
                    truncated = true;
                    return false;
                }
                list.Add(new SearchHit
                {
                    file = span.Path, project = owner.Name, language = owner.Language, line = line,
                    column = column, signature = signature, kind = other.Kind.ToString()
                });
                return true;
            }

            var path = solution.FilePath;
            if (operation == SourceOperation.SymbolInfo)
            {
                foreach (var location in definition.Locations)
                    if (!Add(location, definition, rows)) break;
                if (rows.Count == 0) warnings.Add("No source definition in the loaded projects. The symbol may come from metadata.");
                var documentation = definition.GetDocumentationCommentXml(cancellationToken: token);
                if (documentation?.Length > 4000)
                {
                    documentation = documentation.Substring(0, char.IsHighSurrogate(documentation[3999]) ? 3999 : 4000);
                    truncated = true;
                    warnings.Add("XML documentation was shortened.");
                }
                return serializer.Serialize(new { solution = path, symbol, name = target.Name,
                    type = TypeName(target), container = target.ContainingSymbol?.ToDisplayString(),
                    definitions = rows, documentation, warnings, truncated });
            }
            if (operation == SourceOperation.Implementations)
            {
                IEnumerable<ISymbol> matches;
                if (definition is INamedTypeSymbol type && type.TypeKind == TypeKind.Class)
                    matches = await SymbolFinder.FindDerivedClassesAsync(type, solution, true, null, token).ConfigureAwait(false);
                else if (definition is INamedTypeSymbol contract && contract.TypeKind == TypeKind.Interface)
                {
                    var implementations = await SymbolFinder.FindImplementationsAsync(contract, solution, true, null, token)
                        .ConfigureAwait(false);
                    matches = implementations.Cast<ISymbol>().Concat(await SymbolFinder.FindDerivedInterfacesAsync(
                        contract, solution, true, null, token).ConfigureAwait(false));
                }
                else if (definition.ContainingType?.TypeKind == TypeKind.Interface)
                    matches = await SymbolFinder.FindImplementationsAsync(definition, solution, null, token).ConfigureAwait(false);
                else if (definition.IsVirtual || definition.IsAbstract || definition.IsOverride)
                    matches = await SymbolFinder.FindOverridesAsync(definition, solution, null, token).ConfigureAwait(false);
                else throw new ArgumentException("Select a class, interface, interface member, or overridable member.");

                foreach (var match in matches)
                {
                    foreach (var location in match.Locations)
                        if (!Add(location, match, rows)) break;
                    if (truncated) break;
                }
                return serializer.Serialize(new { solution = path, symbol, implementations = rows, warnings, truncated });
            }

            if (!(definition is IMethodSymbol method))
                throw new ArgumentException("Select a method declaration or a call for get_call_hierarchy.");
            var callers = await SymbolFinder.FindCallersAsync(method, solution, token).ConfigureAwait(false);
            var models = new Dictionary<SyntaxTree, SemanticModel>();
            foreach (var caller in callers)
            {
                foreach (var location in caller.Locations)
                {
                    if (!location.IsInSource) continue;
                    if (!models.TryGetValue(location.SourceTree, out var model))
                    {
                        var owner = solution.GetDocument(location.SourceTree);
                        if (owner != null) model = await owner.GetSemanticModelAsync(token).ConfigureAwait(false);
                        models.Add(location.SourceTree, model);
                    }
                    if (model == null)
                    {
                        warnings.Add("Skipped a caller without a semantic model.");
                        continue;
                    }
                    // Roslyn also reports method groups and nameof expressions.
                    // Only the nearest operation can establish a call at this site.
                    var site = location.SourceTree.GetRoot(token).FindToken(location.SourceSpan.Start).Parent;
                    var bound = site.AncestorsAndSelf().Select(node => model.GetOperation(node, token))
                        .FirstOrDefault(op => op != null);
                    if (!(bound is IInvocationOperation || bound is IObjectCreationOperation) || bound.IsImplicit) continue;
                    if (!caller.IsDirect) warnings.Add("Roslyn included calls through a related interface or virtual member.");
                    if (!Add(location, caller.CallingSymbol, rows)) break;
                }
                if (truncated) break;
            }

            seen.Clear();
            var callees = new List<SearchHit>();
            method = method.PartialImplementationPart ?? method;
            if (method.DeclaringSyntaxReferences.IsEmpty)
                warnings.Add("Method body is unavailable. No outgoing calls could be inspected.");
            foreach (var reference in method.DeclaringSyntaxReferences)
            {
                var declaration = await reference.GetSyntaxAsync(token).ConfigureAwait(false);
                var owner = solution.GetDocument(reference.SyntaxTree);
                var model = owner == null ? null : await owner.GetSemanticModelAsync(token).ConfigureAwait(false);
                if (model == null)
                {
                    warnings.Add("Skipped a method body without a semantic model.");
                    continue;
                }
                // In VB, the symbol points at the Sub/Function statement. Its
                // containing block owns the method body.
                var body = model.GetOperation(declaration, token);
                if (body == null && owner.Project.Language == LanguageNames.VisualBasic && declaration.Parent != null)
                    body = model.GetOperation(declaration.Parent, token);
                if (body == null)
                {
                    warnings.Add("No operation tree for this declaration. Outgoing calls are unavailable.");
                    continue;
                }
                foreach (var node in body.DescendantsAndSelf())
                {
                    token.ThrowIfCancellationRequested();
                    if (node is IDynamicInvocationOperation || node is IInvalidOperation)
                        warnings.Add("Dynamic or invalid operations cannot be resolved statically.");
                    var callee = (node as IInvocationOperation)?.TargetMethod ?? (node as IObjectCreationOperation)?.Constructor;
                    if (callee == null || node.IsImplicit) continue;
                    var enclosing = model.GetEnclosingSymbol(node.Syntax.SpanStart, token);
                    if (!SymbolEqualityComparer.Default.Equals(enclosing, method)) continue;
                    if (!Add(CallLocation(node.Syntax), callee, callees)) break;
                }
                if (callees.Count == SearchReports.Limit) break;
            }
            warnings.Add("Calls include explicit invocations and object creation only. Dispatch is resolved statically.");
            return serializer.Serialize(new { solution = path, symbol, callers = rows, callees, warnings, truncated });
        }
    }
}
