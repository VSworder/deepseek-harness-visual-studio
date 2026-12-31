using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;

namespace DeepSeekHarness.VS
{
    // Static, bounded reverse call graph. Do not trigger discovery, execute an
    // adapter, or equate a call path with observed coverage.
    internal sealed class RelatedTestQuery
    {
        private const int MaxDepth = 3, MaxMethods = 48, MaxSites = 1024, MaxTests = 100;
        private readonly Dictionary<SyntaxTree, SemanticModel> _models = new Dictionary<SyntaxTree, SemanticModel>();
        private readonly HashSet<(DocumentId, int)> _visited = new HashSet<(DocumentId, int)>();
        private readonly Queue<(IMethodSymbol, object[])> _queue = new Queue<(IMethodSymbol, object[])>();
        private readonly HashSet<string> _projectAssemblies;

        private RelatedTestQuery(Solution snapshot)
        {
            solution = snapshot.FilePath;
            _projectAssemblies = new HashSet<string>(snapshot.Projects.Select(p => p.AssemblyName), StringComparer.OrdinalIgnoreCase);
        }

        public sealed class Candidate
        {
            public string file, project, language, framework, attribute, assembly, fullyQualifiedName;
            public int line, column;
            public object[] path;
            public int depth => path.Length;
            public object runTests { get; internal set; }
            internal string ProjectPath;
            internal bool CanSuggest;
        }

        public string solution, symbol;
        public int maxDepth => MaxDepth;
        public int inspectedMethods, inspectedSites;
        public bool truncated;
        public List<Candidate> tests = new List<Candidate>();
        public SortedSet<string> warnings = new SortedSet<string>(StringComparer.Ordinal)
        {
            "Static C# and VB test candidates only. Verify discovery and filters before running. No tests were executed.",
            "Only explicit calls up to three edges are followed. Dynamic dispatch, delegates, reflection and test setup may be missed."
        };

        private static string Framework(INamedTypeSymbol type)
        {
            switch (type?.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat))
            {
                case "Xunit.FactAttribute":
                case "Xunit.TheoryAttribute":
                    return "xUnit";
                case "Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute":
                case "Microsoft.VisualStudio.TestTools.UnitTesting.DataTestMethodAttribute":
                    return "MSTest";
                case "NUnit.Framework.TestAttribute":
                case "NUnit.Framework.TestCaseAttribute":
                case "NUnit.Framework.TestCaseSourceAttribute":
                case "NUnit.Framework.TheoryAttribute":
                    return "NUnit";
                default: return null;
            }
        }

        private Candidate Test(IMethodSymbol method, Document document, FileLinePositionSpan span, object[] path)
        {
            foreach (var attribute in method.GetAttributes())
            {
                var type = attribute.AttributeClass;
                if (type == null || type.TypeKind == TypeKind.Error || attribute.AttributeConstructor == null)
                {
                    warnings.Add("Skipped unresolved method attributes. Check project references.");
                    continue;
                }
                // A user-defined attribute can derive from a test attribute.
                // Limit ancestry in malformed or cyclic source.
                var marker = type;
                for (int i = 0; marker != null && i < 16; i++, marker = marker.BaseType)
                {
                    var framework = Framework(marker);
                    if (framework == null) continue;
                    string id = method.GetDocumentationCommentId();
                    string name = id?.StartsWith("M:", StringComparison.Ordinal) == true
                        ? id.Substring(2).Split('(')[0] : null;
                    // Roslyn exposes cross-language project references as metadata.
                    // A matching solution assembly name is enough to withhold a filter.
                    bool local = marker.Locations.Any(l => l.IsInSource) ||
                        _projectAssemblies.Contains(marker.ContainingAssembly.Name);
                    if (local)
                        warnings.Add("A test marker may be defined in solution source. Confirm that the test adapter recognizes it.");
                    bool unique = method.ContainingType.GetMembers().OfType<IMethodSymbol>()
                        .Count(m => string.Equals(m.Name, method.Name, StringComparison.OrdinalIgnoreCase)) == 1;
                    return new Candidate
                    {
                        project = document.Project.Name, ProjectPath = document.Project.FilePath,
                        language = document.Project.Language, file = span.Path, framework = framework,
                        line = span.StartLinePosition.Line + 1, column = span.StartLinePosition.Character + 1,
                        attribute = type.ToDisplayString(), assembly = marker.ContainingAssembly.Name,
                        fullyQualifiedName = name, path = path,
                        CanSuggest = !local && unique && method.MethodKind == MethodKind.Ordinary &&
                            !method.IsGenericMethod && !method.ContainingType.IsGenericType &&
                            method.ContainingType.ContainingType == null
                    };
                }
            }
            return null;
        }

        private void Visit(Solution snapshot, IMethodSymbol method, object[] path)
        {
            var location = method.Locations.FirstOrDefault(l => l.IsInSource);
            var document = location == null ? null : snapshot.GetDocument(location.SourceTree);
            var span = location?.GetLineSpan() ?? default;
            if (document == null || !span.IsValid || !Path.IsPathRooted(span.Path))
            {
                if (path.Length == 0) throw new ArgumentException("Select a source method in a loaded C# or VB project.");
                warnings.Add("Skipped a caller without a loaded source location.");
                return;
            }
            if (!_visited.Add((document.Id, location.SourceSpan.Start))) return;
            var test = Test(method, document, span, path);
            if (test != null)
            {
                if (tests.Count == MaxTests) { truncated = true; return; }
                tests.Add(test);
            }
            if (path.Length < MaxDepth)
                _queue.Enqueue((method, path));
            else if (test == null)
                warnings.Add("The three-call search depth was reached. More distant tests may exist.");
        }

        private static IMethodSymbol Original(IMethodSymbol method) =>
            (method.ReducedFrom ?? method).OriginalDefinition;

        private async Task CollectAsync(IMethodSymbol target, object[] path, Solution snapshot, CancellationToken token)
        {
            var callers = await SymbolFinder.FindCallersAsync(target, snapshot, token).ConfigureAwait(false);
            foreach (var caller in callers)
            {
                token.ThrowIfCancellationRequested();
                if (!caller.IsDirect)
                {
                    warnings.Add("Skipped indirect interface or virtual dispatch.");
                    continue;
                }
                foreach (var site in caller.Locations)
                {
                    token.ThrowIfCancellationRequested();
                    if (inspectedSites == MaxSites) { truncated = true; return; }
                    inspectedSites++;
                    var doc = site.IsInSource ? snapshot.GetDocument(site.SourceTree) : null;
                    if (doc == null) { warnings.Add("Skipped a call without a loaded source document."); continue; }
                    if (!_models.TryGetValue(site.SourceTree, out var model))
                    {
                        model = await doc.GetSemanticModelAsync(token).ConfigureAwait(false);
                        _models.Add(site.SourceTree, model);
                    }
                    if (model == null) { warnings.Add("Skipped a call without a semantic model."); continue; }

                    // Roslyn can report method groups, nameof and calls inside
                    // nested lambdas under the containing method. Require an
                    // actual invocation and use its innermost enclosing method.
                    var node = site.SourceTree.GetRoot(token).FindToken(site.SourceSpan.Start).Parent;
                    var op = node?.AncestorsAndSelf().Select(n => model.GetOperation(n, token)).FirstOrDefault(o => o != null);
                    var invoked = (op as IInvocationOperation)?.TargetMethod ?? (op as IObjectCreationOperation)?.Constructor;
                    if (invoked == null || op.IsImplicit) continue;
                    var original = Original(invoked);
                    if (!SymbolEqualityComparer.Default.Equals(original, target) &&
                        (target.GetDocumentationCommentId() == null ||
                         target.GetDocumentationCommentId() != original.GetDocumentationCommentId() ||
                         !target.ContainingAssembly.Identity.Equals(original.ContainingAssembly.Identity))) continue;
                    var enclosing = model.GetEnclosingSymbol(site.SourceSpan.Start, token) as IMethodSymbol;
                    if (enclosing == null || enclosing.MethodKind == MethodKind.AnonymousFunction) continue;
                    var span = site.GetLineSpan();
                    if (!span.IsValid || !Path.IsPathRooted(span.Path)) continue;
                    var edge = new
                    {
                        project = doc.Project.Name, file = span.Path, line = span.StartLinePosition.Line + 1,
                        column = span.StartLinePosition.Character + 1, caller = enclosing.ToDisplayString(),
                        callee = target.ToDisplayString()
                    };
                    Visit(snapshot, Original(enclosing), new object[] { edge }.Concat(path).ToArray());
                    if (truncated) return;
                }
            }
        }

        internal static async Task<RelatedTestQuery> FindAsync(Solution snapshot, ISymbol symbol, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!(symbol is IMethodSymbol method))
                throw new ArgumentException("Select a C# or VB method declaration or a call.");
            method = Original(method);
            var source = await SymbolFinder.FindSourceDefinitionAsync(method, snapshot, token).ConfigureAwait(false);
            var target = source as IMethodSymbol ?? method;
            var report = new RelatedTestQuery(snapshot) { symbol = target.ToDisplayString() };
            report.Visit(snapshot, target, Array.Empty<object>());
            while (!report.truncated && report._queue.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                if (report.inspectedMethods == MaxMethods) { report.truncated = true; break; }
                var (current, path) = report._queue.Dequeue();
                report.inspectedMethods++;
                await report.CollectAsync(current, path, snapshot, token).ConfigureAwait(false);
            }
            if (report.truncated)
                report.warnings.Add("Partial results. Limits are 48 searched methods, 1024 caller locations and 100 tests.");
            if (report.tests.Count == 0)
                report.warnings.Add("No supported test path found. This does not establish that the method is untested.");
            report.tests = report.tests.OrderBy(t => t.depth).ThenBy(t => t.project, StringComparer.Ordinal)
                .ThenBy(t => t.fullyQualifiedName, StringComparer.Ordinal).ToList();
            return report;
        }
    }
}
