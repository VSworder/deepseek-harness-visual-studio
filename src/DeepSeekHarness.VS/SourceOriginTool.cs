using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.Bridge;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    internal sealed class SourceOriginTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly CancellationToken _shutdown;
        private const int DocumentLimit = 500;
        private const int ResultLimit = 200;

        internal SourceOriginTool(IServiceProvider services, CancellationToken shutdown)
        {
            _services = services;
            _shutdown = shutdown;
        }

        public string Name => "get_source_origin";
        public string Description => "Before editing C# or VB, check a loaded file for generation evidence or " +
            "list generated candidates by exact project name. Uses document headers and cached Roslyn trees, " +
            "without running generators. relatedSources are hints. Check warnings and truncated.";
        public string InputSchemaJson => new JavaScriptSerializer().Serialize(new
        {
            type = "object", additionalProperties = false,
            properties = new
            {
                file = new { type = "string", minLength = 1, description = "Absolute or solution-relative file, or a generated path returned by this tool." },
                project = new { type = "string", minLength = 1, description = "Exact project name. Required for a project listing or linked file." }
            },
            anyOf = new[] { new { required = new[] { "file" } }, new { required = new[] { "project" } } }
        });

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            if (arguments == null || arguments.Count == 0)
                throw new ArgumentException("Specify file or project.");
            foreach (var pair in arguments)
                if ((pair.Key != "project" && pair.Key != "file") || string.IsNullOrWhiteSpace(pair.Value) ||
                    pair.Value.Any(char.IsControl))
                    throw new ArgumentException("Supply only file and/or project as non-empty single-line values.");
            arguments.TryGetValue("project", out var project);
            var query = arguments.ContainsKey("file") ? SearchQuery.Parse(true, arguments, fileOnly: true) : null;

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    return ThreadHelper.JoinableTaskFactory.Run(() => ReadAsync(query, project, timeout.Token));
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    throw new InvalidOperationException(_shutdown.IsCancellationRequested
                        ? "The solution closed or Visual Studio is shutting down."
                        : "get_source_origin timed out after 20 seconds. Try an individual file.");
                }
            }
        }

        private async Task<string> ReadAsync(SearchQuery query, string projectName, CancellationToken token)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var model = _services.GetService(typeof(SComponentModel)) as IComponentModel;
            var workspace = model?.GetService<VisualStudioWorkspace>();
            var solution = workspace?.CurrentSolution;
            if (string.IsNullOrWhiteSpace(solution?.FilePath))
                throw new InvalidOperationException("A saved solution and the Visual Studio Roslyn workspace are required.");
            await TaskScheduler.Default;

            var projects = solution.Projects.Where(p => p.SupportsCompilation &&
                (p.Language == LanguageNames.CSharp || p.Language == LanguageNames.VisualBasic) &&
                (projectName == null || p.Name == projectName)).ToArray();
            if (projects.Length == 0 || (projectName != null && projects.Length != 1))
                throw new ArgumentException("Select a unique, loaded C# or Visual Basic project by its exact name.");

            var warnings = new HashSet<string>();
            bool truncated = false;
            var documents = new List<Document>();
            if (query != null)
            {
                var path = query.ResolveFile(solution.FilePath);
                var ids = new HashSet<ProjectId>(projects.Select(p => p.Id));
                documents.AddRange(solution.GetDocumentIdsWithFilePath(path)
                    .Where(id => ids.Contains(id.ProjectId)).Select(id => solution.GetDocument(id))
                    .Where(d => d != null));
                if (documents.Count == 0)
                {
                    foreach (var project in projects)
                    foreach (var document in CachedOutputs(project, warnings, token))
                        if (string.Equals(document.FilePath, path, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(document.FilePath, query.File, StringComparison.OrdinalIgnoreCase))
                            documents.Add(document);
                }
                if (documents.Count == 0)
                    throw new ArgumentException("No loaded C# or VB document or cached generator output matches this file. " +
                        "Generators were not run.");
                if (documents.Count > 1)
                    throw new ArgumentException("The file belongs to multiple documents. Supply a unique project name.");
            }
            else
            {
                var project = projects.Single();
                documents.AddRange(CachedOutputs(project, warnings, token).Concat(project.Documents)
                    .Take(DocumentLimit + 1));
                if (documents.Count > DocumentLimit)
                {
                    documents.RemoveAt(DocumentLimit);
                    truncated = true;
                    warnings.Add("Stopped after 500 documents. Query an individual file for further evidence.");
                }
            }

            var selected = query == null ? projects.Single() : documents.Single().Project;
            var known = new HashSet<string>(selected.Documents.Select(d => d.FilePath)
                .Concat(selected.AdditionalDocuments.Select(d => d.FilePath))
                .Where(p => !string.IsNullOrEmpty(p)), StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(selected.FilePath)) known.Add(selected.FilePath);
            var files = new List<SourceOrigin>();
            var examined = 0;
            foreach (var document in documents)
            {
                token.ThrowIfCancellationRequested();
                ++examined;
                if (string.IsNullOrWhiteSpace(document.FilePath))
                {
                    warnings.Add("Skipped a document without a file path.");
                    continue;
                }
                var generated = document as SourceGeneratedDocument;
                string type = null, assembly = null, header = null;
                if (generated != null) GeneratorIdentity(generated, out type, out assembly, warnings);
                try
                {
                    if (!document.TryGetText(out var text))
                        text = await document.GetTextAsync(token).ConfigureAwait(false);
                    header = text.ToString(new TextSpan(0, Math.Min(SourceOrigin.HeaderLimit, text.Length)));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    warnings.Add("Some workspace document headers could not be read. Filename evidence only for those files.");
                }
                var row = SourceOrigin.Inspect(selected.Name, selected.FilePath, document.FilePath,
                    header, known, generated != null, generated?.HintName, type, assembly);
                if (query == null && (row.origin == "ordinary" || row.origin == "unknown")) continue;
                if (files.Count == ResultLimit)
                {
                    warnings.Add("Only the first 200 generated candidates are returned.");
                    truncated = true;
                    break;
                }
                files.Add(row);
            }
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(solution, workspace.CurrentSolution))
                throw new InvalidOperationException("The solution changed while checking source origins. Retry on the current workspace.");
            return new JavaScriptSerializer().Serialize(new
            {
                solution = solution.FilePath, project = selected.Name, examined, files, truncated, warnings,
                headerLimit = SourceOrigin.HeaderLimit,
                interpretation = "ordinary means no evidence in the header or path. Filename and directory conventions " +
                    "are weak evidence. Up to 8 relatedSources are inferred from loaded paths and line mappings."
            });
        }

        // Neither GetCompilationAsync nor GetSourceGeneratedDocumentsAsync is
        // appropriate here. Both can run generators to satisfy the request.
        private static IEnumerable<SourceGeneratedDocument> CachedOutputs(Project project,
            HashSet<string> warnings, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!project.TryGetCompilation(out var compilation))
            {
                warnings.Add("No cached compilation. Generator outputs may be missing. No generators were run.");
                yield break;
            }
            foreach (var tree in compilation.SyntaxTrees)
            {
                token.ThrowIfCancellationRequested();
                var document = project.GetDocument(tree);
                if (document is SourceGeneratedDocument generated) yield return generated;
                else if (document == null) warnings.Add("Some cached syntax trees could not be matched to workspace documents.");
            }
        }

        // HintName is public on both supported hosts. Generator identity is
        // optional Roslyn metadata and may be absent or change across builds.
        private static void GeneratorIdentity(SourceGeneratedDocument document, out string type,
            out string assembly, HashSet<string> warnings)
        {
            type = assembly = null;
            try
            {
                var identity = typeof(SourceGeneratedDocument).GetProperty("Identity",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(document);
                var generator = identity?.GetType().GetProperty("Generator")?.GetValue(identity);
                type = generator?.GetType().GetProperty("TypeName")?.GetValue(generator) as string;
                assembly = generator?.GetType().GetProperty("AssemblyName")?.GetValue(generator) as string;
            }
            catch (Exception ex) when (ex is MemberAccessException || ex is TargetInvocationException ||
                ex is AmbiguousMatchException || ex is TargetException)
            {
                warnings.Add("Reading Roslyn generator metadata failed: " + ex.GetType().Name);
            }
            if (type == null || assembly == null)
                warnings.Add("This host did not expose a complete generator identity for every generated document.");
        }
    }
}
