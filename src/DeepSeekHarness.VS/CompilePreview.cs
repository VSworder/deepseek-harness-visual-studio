using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using CompilerDiagnostic = Microsoft.CodeAnalysis.Diagnostic;
using Json = System.Collections.Generic.Dictionary<string, object>;

namespace DeepSeekHarness.VS
{
    // Fork compiler objects, never the workspace. In particular, no proposed
    // input goes through a workspace generator, analyzer, build or file write.
    internal static class CompilePreview
    {
        internal const int EditLimit = 128;
        private const int FileLimit = 16, CharacterLimit = 65536, TextLimit = 2 * 1024 * 1024;
        private const int ProjectLimit = 32, DiagnosticLimit = 10000, RowLimit = 100;

        private sealed class Edit
        {
            internal string File, Old, New, Hash;
            internal int? Offset;
        }

        private sealed class Plan
        {
            internal readonly Dictionary<ProjectId, Dictionary<SyntaxTree, SyntaxTree>> Trees =
                new Dictionary<ProjectId, Dictionary<SyntaxTree, SyntaxTree>>();
            internal readonly Dictionary<SyntaxTree, TextChange[]> Changes = new Dictionary<SyntaxTree, TextChange[]>();
            internal readonly List<object> Files = new List<object>();
        }

        private static Edit[] Parse(string edits, string root)
        {
            if (string.IsNullOrWhiteSpace(edits) || edits.Length > 512 * 1024)
                throw new ArgumentException("Supply an edits array of up to 512 Ki UTF-16 units.");
            var input = new JavaScriptSerializer { RecursionLimit = 5 }.DeserializeObject(edits) as object[];
            if (input == null || input.Length < 1 || input.Length > EditLimit)
                throw new ArgumentException("Supply an array of 1 to 128 edits.");
            var result = new List<Edit>();
            int size = 0;
            foreach (var item in input)
            {
                if (!(item is Json row) || row.Keys.Any(k => k != "file" && k != "oldText" && k != "newText" &&
                        k != "offset" && k != "originalSha256"))
                    throw new ArgumentException("Each edit accepts file, oldText, newText, offset and originalSha256 only.");
                string Required(string field)
                {
                    if (!row.TryGetValue(field, out var value) || !(value is string text) || text.Contains('\0'))
                        throw new ArgumentException("Each edit requires a string " + field + " without NUL.");
                    return text;
                }
                var path = Required("file").Replace('/', '\\');
                if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || path.IndexOfAny(new[] { '*', '?' }) >= 0 ||
                    path.LastIndexOf(':') > 1 || (Path.IsPathRooted(path) && !path.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("file must be a solution-relative or absolute path within the solution directory.");
                var edit = new Edit { File = Path.GetFullPath(Path.Combine(root, path)), Old = Required("oldText"), New = Required("newText") };
                if (!edit.File.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                    !(edit.File.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || edit.File.EndsWith(".vb", StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Use existing .cs or .vb files inside the solution directory.");
                if ((size += edit.Old.Length + edit.New.Length) > CharacterLimit)
                    throw new ArgumentException("Compile preview supports 65536 combined old and new UTF-16 units.");
                if (edit.Old == edit.New) throw new ArgumentException("Each replacement must change the original text.");
                if (row.TryGetValue("offset", out var raw))
                {
                    if (!(raw is int start) || start < 0)
                        throw new ArgumentException("offset must be a non-negative integer.");
                    edit.Offset = start;
                }
                if (row.ContainsKey("originalSha256")) edit.Hash = Required("originalSha256");
                if (edit.Old.Length == 0 && (!edit.Offset.HasValue || edit.Hash == null))
                    throw new ArgumentException("An insertion requires both offset and originalSha256.");
                result.Add(edit);
            }
            return result.ToArray();
        }

        private static TextChange[] Match(SourceText text, IEnumerable<Edit> edits, out string fingerprint)
        {
            var source = text.ToString();
            var utf8 = new UTF8Encoding(false, true);
            using (var hash = SHA256.Create())
                fingerprint = BitConverter.ToString(hash.ComputeHash(utf8.GetBytes(source))).Replace("-", "").ToLowerInvariant();
            bool Split(int pos) => pos > 0 && pos < source.Length &&
                (char.IsLowSurrogate(source[pos]) || (source[pos - 1] == '\r' && source[pos] == '\n'));
            var changes = new List<TextChange>();
            foreach (var edit in edits)
            {
                if (edit.Hash != null && !string.Equals(edit.Hash, fingerprint, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("originalSha256 does not match the current editor text. Refresh the document.");
                int start = edit.Offset ?? source.IndexOf(edit.Old, StringComparison.Ordinal);
                if (start < 0 || start > source.Length - edit.Old.Length ||
                    string.CompareOrdinal(source, start, edit.Old, 0, edit.Old.Length) != 0)
                    throw new ArgumentException("oldText does not match the current source. Check offset and line endings.");
                if (!edit.Offset.HasValue && source.IndexOf(edit.Old, start + 1, StringComparison.Ordinal) >= 0)
                    throw new ArgumentException("oldText is ambiguous. Supply its zero-based UTF-16 offset.");
                if (Split(start) || Split(start + edit.Old.Length))
                    throw new ArgumentException("An edit splits a surrogate pair or CRLF.");
                utf8.GetByteCount(edit.New);
                changes.Add(new TextChange(new TextSpan(start, edit.Old.Length), edit.New));
            }
            var sorted = changes.OrderBy(c => c.Span.Start).ToArray();
            for (int i = 1; i < sorted.Length; i++)
                if (sorted[i].Span.Start < sorted[i - 1].Span.End || sorted[i].Span.Start == sorted[i - 1].Span.Start)
                    throw new ArgumentException("Overlapping edits or duplicate offsets. Use the original document coordinates.");
            return sorted;
        }

        private static async Task<Plan> PrepareAsync(Solution solution, string root, Edit[] edits, CancellationToken token)
        {
            var files = edits.GroupBy(e => e.File, StringComparer.OrdinalIgnoreCase).ToArray();
            if (files.Length > FileLimit) throw new ArgumentException("Limit a compile preview to 16 files.");
            var plan = new Plan();
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                var ids = solution.GetDocumentIdsWithFilePath(file.Key);
                if (ids.Length == 0)
                    throw new ArgumentException("No loaded Roslyn document at the specified file path.");
                if (!(solution.Workspace is AdhocWorkspace))
                    ChangePreview.CheckPath(root, file.Key, File.GetAttributes);
                SourceText original = null;
                var owners = new List<(ProjectId projectId, SyntaxTree tree)>();
                foreach (var id in ids)
                {
                    var doc = solution.GetDocument(id);
                    if (doc == null || doc is SourceGeneratedDocument || doc.SourceCodeKind != SourceCodeKind.Regular ||
                        !Supported(doc.Project) || !string.Equals(doc.FilePath, file.Key, StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Each file must identify regular C# or Visual Basic source in every owning project.");
                    var tree = await doc.GetSyntaxTreeAsync(token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The document has no Roslyn syntax tree.");
                    var text = await tree.GetTextAsync(token).ConfigureAwait(false);
                    if (text.Length > TextLimit) throw new InvalidOperationException("A document exceeds 2 Mi UTF-16 units.");
                    if (original == null) original = text;
                    else if (!text.ContentEquals(original))
                        throw new InvalidOperationException("Linked documents disagree on the current source. Resolve the mismatch first.");
                    owners.Add((id.ProjectId, tree));
                }
                var changes = Match(original, file, out var fingerprint);
                var replacement = original.WithChanges(changes);
                if (replacement.Length > TextLimit)
                    throw new InvalidOperationException("A proposed document exceeds 2 Mi UTF-16 units.");
                if (replacement.ContentEquals(original)) throw new ArgumentException("Combined edits cancel each other.");
                foreach (var (projectId, tree) in owners)
                {
                    if (!plan.Trees.TryGetValue(projectId, out var trees))
                        plan.Trees.Add(projectId, trees = new Dictionary<SyntaxTree, SyntaxTree>());
                    trees.Add(tree, tree.WithChangedText(replacement));
                    // Roslyn can reuse the same immutable syntax tree across project contexts.
                    plan.Changes[tree] = changes;
                }
                plan.Files.Add(new { file = file.Key, originalSha256 = fingerprint, owners = ids.Length });
            }
            return plan;
        }

        private static bool Supported(Project project) => project != null &&
            (project.Language == LanguageNames.CSharp || project.Language == LanguageNames.VisualBasic);

        // Replace only syntax trees in the loaded compilation. Source text
        // can itself name additional files (XML docs, signing attributes).
        // Never resolve those names in a preview. Use the same options for
        // both snapshots so a resolver difference cannot masquerade as a fix.
        internal static Compilation WithFrozenInputs(Compilation compilation) =>
            compilation.WithOptions(compilation.Options.WithXmlReferenceResolver(null)
                .WithSourceReferenceResolver(null).WithMetadataReferenceResolver(null)
                .WithStrongNameProvider(null));

        // Rebind every affected edge in topological order. VS can keep the
        // last built metadata for a different language, so refresh both sides
        // of the comparison. Failure to model an edge skips that consumer and
        // all consumers of it, with no fallback to a stale assembly.
        private sealed class Pair
        {
            internal Compilation Before, After;
            private byte[] _oldImage, _newImage;

            private static MetadataReference Reference(Compilation source, MetadataReference original,
                string language, ref byte[] image, CancellationToken token)
            {
                var props = original.Properties;
                if (source.Language == language)
                    return source.ToMetadataReference(props.Aliases, props.EmbedInteropTypes);
                if (image == null)
                {
                    using (var stream = new MemoryStream())
                    {
                        var emitted = source.Emit(stream, options: new EmitOptions(metadataOnly: true, includePrivateMembers: true),
                            cancellationToken: token);
                        if (!emitted.Success) return null;
                        image = stream.ToArray();
                    }
                }
                return MetadataReference.CreateFromImage(image, props);
            }

            internal bool Rebind(Pair required, CancellationToken token)
            {
                var matches = Before.References.Where(r => Before.GetAssemblyOrModuleSymbol(r) is IAssemblySymbol a &&
                    a.Identity.Equals(required.Before.Assembly.Identity)).ToArray();
                if (matches.Length != 1) return false;
                var match = matches[0];
                var oldRef = Reference(required.Before, match, Before.Language, ref required._oldImage, token);
                var newRef = Reference(required.After, match, After.Language, ref required._newImage, token);
                if (oldRef == null || newRef == null) return false;
                Before = Before.ReplaceReference(match, oldRef);
                After = After.ReplaceReference(match, newRef);
                return true;
            }
        }

        private sealed class Item
        {
            internal CompilerDiagnostic Diagnostic;
            internal string Message;
            internal int Start;
            private string File => Diagnostic.Location.SourceTree?.FilePath;
            internal (string, string, DiagnosticSeverity, string, int, int) Key =>
                (File, Diagnostic.Id, Diagnostic.Severity, Message, Start, Diagnostic.Location.SourceSpan.Length);

            internal object Row(Project project)
            {
                var span = Diagnostic.Location.GetLineSpan();
                return new
                {
                    project = project.Name, projectPath = project.FilePath, file = File,
                    line = span.IsValid ? span.StartLinePosition.Line + 1 : (int?)null,
                    column = span.IsValid ? span.StartLinePosition.Character + 1 : (int?)null,
                    severity = Diagnostic.Severity == DiagnosticSeverity.Error ? "error" : "warning",
                    code = Diagnostic.Id,
                    message = Message.Length <= 1024 ? Message : Message.Substring(0, 1024) + "...",
                    messageTruncated = Message.Length > 1024
                };
            }
        }

        private static Item[] Diagnostics(Compilation compilation, Plan old, CancellationToken token)
        {
            var result = new List<Item>();
            foreach (var d in compilation.GetDiagnostics(token))
            {
                token.ThrowIfCancellationRequested();
                if (d.IsSuppressed || (d.Severity != DiagnosticSeverity.Error && d.Severity != DiagnosticSeverity.Warning))
                    continue;
                if (result.Count == DiagnosticLimit)
                    throw new InvalidOperationException("More than 10000 diagnostics in one project. Narrow the compile preview.");
                int pos = d.Location.SourceSpan.Start;
                // Compare physical ranges in the proposed coordinate space but
                // report resolved diagnostics in the original coordinates.
                var tree = d.Location.SourceTree;
                if (old != null && tree != null && old.Changes.TryGetValue(tree, out var changes))
                    foreach (var change in changes)
                    {
                        if (change.Span.End > d.Location.SourceSpan.Start) break;
                        pos += change.NewText.Length - change.Span.Length;
                    }
                result.Add(new Item { Diagnostic = d, Start = pos, Message = d.GetMessage(CultureInfo.InvariantCulture) });
            }
            return result.ToArray();
        }

        private sealed class Counts
        {
            public int errors, warnings;
            internal void Add(Item[] items)
            {
                var n = items.Count(i => i.Diagnostic.Severity == DiagnosticSeverity.Error);
                errors += n;
                warnings += items.Length - n;
            }
        }

        private sealed class Delta
        {
            internal readonly Counts Before = new Counts(), After = new Counts();
            internal readonly List<object> Added = new List<object>(), Resolved = new List<object>();
            internal int AddedCount, ResolvedCount, Unchanged;

            internal void Compare(Project project, Pair pair, Plan plan, CancellationToken token)
            {
                var original = Diagnostics(pair.Before, plan, token);
                var proposed = Diagnostics(pair.After, null, token);
                Before.Add(original);
                After.Add(proposed);
                var available = original.GroupBy(i => i.Key).ToDictionary(g => g.Key, g => new Queue<Item>(g));
                foreach (var item in proposed)
                {
                    if (available.TryGetValue(item.Key, out var rows) && rows.Count > 0)
                    {
                        rows.Dequeue();
                        Unchanged++;
                    }
                    else if (++AddedCount <= RowLimit) Added.Add(item.Row(project));
                }
                foreach (var item in available.Values.SelectMany(q => q))
                    if (++ResolvedCount <= RowLimit) Resolved.Add(item.Row(project));
            }
        }

        internal static async Task<string> RunAsync(Solution solution, string json, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(solution?.FilePath) || !Path.IsPathRooted(solution.FilePath))
                throw new InvalidOperationException("Open a saved solution before previewing compilation.");
            var root = Path.GetDirectoryName(Path.GetFullPath(solution.FilePath)).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var edits = Parse(json, root);
            var plan = await PrepareAsync(solution, root, edits, token).ConfigureAwait(false);
            var graph = solution.GetProjectDependencyGraph();
            var scope = new HashSet<ProjectId>(plan.Trees.Keys);
            foreach (var id in plan.Trees.Keys)
                scope.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));
            if (scope.Count > ProjectLimit)
                throw new InvalidOperationException("The compile preview exceeds 32 affected projects. Use a targeted build.");

            var projects = new List<object>();
            var skipped = new List<object>();
            var checkedPairs = new Dictionary<ProjectId, Pair>();
            var delta = new Delta();
            foreach (var id in graph.GetTopologicallySortedProjects(token).Where(scope.Contains))
            {
                token.ThrowIfCancellationRequested();
                var project = solution.GetProject(id);
                void Skip(string reason) => skipped.Add(new { project = project.Name, projectPath = project.FilePath, reason });
                if (!Supported(project)) { Skip("Only C# and VB compiler diagnostics are supported."); continue; }
                var original = await project.GetCompilationAsync(token).ConfigureAwait(false);
                if (original == null) { Skip("Roslyn could not supply a compilation."); continue; }
                original = WithFrozenInputs(original);
                var pair = new Pair { Before = original, After = original };
                if (plan.Trees.TryGetValue(id, out var trees))
                    foreach (var tree in trees) pair.After = pair.After.ReplaceSyntaxTree(tree.Key, tree.Value);

                var missing = graph.GetProjectsThatThisProjectDirectlyDependsOn(id).Where(scope.Contains)
                    .FirstOrDefault(dep => !checkedPairs.TryGetValue(dep, out var dependency) ||
                                           !pair.Rebind(dependency, token));
                if (missing != null)
                {
                    Skip("Could not verify a unique current compiler reference to " + solution.GetProject(missing).Name +
                        ". Its declaration metadata may be unavailable.");
                    continue;
                }
                delta.Compare(project, pair, plan, token);
                checkedPairs.Add(id, pair);
                projects.Add(new { project = project.Name, projectPath = project.FilePath, language = project.Language, edited = trees != null });
            }
            token.ThrowIfCancellationRequested();
            if (projects.Count == 0 || projects.Count + skipped.Count != scope.Count)
                throw new InvalidOperationException("Roslyn could not compare the affected project graph.");
            var warnings = new List<string>
            {
                "Compiler snapshot only. Includes current source buffers and loaded Roslyn dependents. Existing generated trees are frozen. No build, generator rerun or additional analyzer pass on the proposed text.",
                "External source, XML, metadata and signing resolvers are disabled for this comparison. Check a real build for projects using these inputs."
            };
            if (skipped.Count > 0) warnings.Add("Incomplete comparison. Counts omit skipped projects and cannot establish success.");
            bool truncated = delta.AddedCount > RowLimit || delta.ResolvedCount > RowLimit;
            if (truncated) warnings.Add("Only the first 100 added and 100 resolved diagnostics are shown. Counts include all compared diagnostics.");
            return new JavaScriptSerializer().Serialize(new
            {
                solution = solution.FilePath, previewOnly = true, editCount = edits.Length, files = plan.Files,
                projects, skippedProjects = skipped, complete = skipped.Count == 0,
                before = delta.Before, after = delta.After, unchanged = delta.Unchanged,
                added = delta.Added, addedCount = delta.AddedCount, resolved = delta.Resolved, resolvedCount = delta.ResolvedCount,
                warnings, truncated
            });
        }
    }
}
