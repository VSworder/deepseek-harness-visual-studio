using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    internal sealed class ProjectDependenciesTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly CancellationToken _lifetime;
        public ProjectDependenciesTool(IServiceProvider services, CancellationToken lifetime)
        {
            _services = services;
            _lifetime = lifetime;
        }
        public string Name => "get_project_dependencies";
        public string Description =>
            "Before editing, pass file or files to find all owning projects and downstream build candidates, " +
            "including a shortest dependency path via each step's via field. Use uniqueName with build_solution. " +
            "Alternatively pass project for its dependents, or {} for the loaded VS build graph. " +
            "Excludes packages and runtime usage. Check warnings and truncated.";
        public string InputSchemaJson => new JavaScriptSerializer().Serialize(new
        {
            type = "object", additionalProperties = false, maxProperties = 1,
            properties = new
            {
                project = new { type = "string", minLength = 1, description = "Exact project name or uniqueName from get_solution_info." },
                file = new { type = "string", minLength = 1, description = "Absolute or solution-relative project document. Omit project to include every owner." },
                files = new { type = "array", minItems = 1, maxItems = 32, uniqueItems = true,
                    items = new { type = "string", minLength = 1 },
                    description = "Project documents in one proposed change. Returns owners per file, affected dependency edges and suggested build targets." }
            }
        });

        public string Invoke(IReadOnlyDictionary<string, string> arguments) =>
            ThreadHelper.JoinableTaskFactory.Run(() => ReadAsync(arguments));

        private async Task<string> ReadAsync(IReadOnlyDictionary<string, string> arguments)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(_lifetime);
            if (arguments.Keys.Any(k => k != "project" && k != "file" && k != "files") || arguments.Count > 1)
                throw new ArgumentException("Supply either file, files or project, or omit all to get the build graph.");
            if (arguments.TryGetValue("project", out var project) &&
                (string.IsNullOrWhiteSpace(project) || project.Any(char.IsControl)))
                throw new ArgumentException("project must be a non-empty, single-line name.");
            string solution = SolutionInfoTool.RequireSolution(_services, out var vsSolution);
            void CheckSolution()
            {
                if (!string.Equals(solution, SolutionInfoTool.RequireSolution(_services, out _), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The solution changed. Retry the dependency query.");
            }
            var file = arguments.ContainsKey("file")
                ? SearchQuery.Parse(true, arguments, fileOnly: true).ResolveFile(solution) : null;
            var batch = arguments.TryGetValue("files", out var raw)
                ? new JavaScriptSerializer().Deserialize<string[]>(raw) : null;
            if (batch != null && (batch.Length < 1 || batch.Length > 32))
                throw new ArgumentException("files must contain 1 to 32 project documents.");
            var dte = _services.GetService(typeof(SDTE)) as EnvDTE.DTE;
            var dependencies = dte?.Solution.SolutionBuild.BuildDependencies
                ?? throw new InvalidOperationException("Visual Studio build dependencies are unavailable.");

            var warnings = new HashSet<string>();
            var loaded = ProjectScope.Loaded(vsSolution, warnings).Take(IdeReports.MaxProjects + 1).ToList();
            var truncated = loaded.Count > IdeReports.MaxProjects;
            if (truncated)
            {
                loaded.RemoveAt(IdeReports.MaxProjects);
                warnings.Add("Only the first 200 loaded projects were inspected. Impact may be incomplete.");
            }
            var graph = new ProjectImpact();
            foreach (var entry in loaded) graph.Add(entry.Name, entry.UniqueName);
            string[] owners = null;
            var documents = new SortedDictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            if (file != null || batch != null)
            {
                int probes = 0;
                foreach (var entry in batch ?? new[] { file })
                {
                    var path = SearchQuery.Parse(true, new Dictionary<string, string> { ["file"] = entry }, fileOnly: true)
                        .ResolveFile(solution);
                    if (documents.ContainsKey(path)) throw new ArgumentException("Duplicate document in files.");
                    var found = new List<string>();
                    foreach (var candidate in loaded)
                    {
                        if (++probes % 64 == 0)
                        {
                            await TaskScheduler.Default;
                            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(_lifetime);
                            CheckSolution();
                        }
                        if (candidate.TryDocument(path, warnings, out _)) found.Add(candidate.UniqueName);
                    }
                    var matches = found.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
                    if (matches.Length == 0)
                        throw new ArgumentException("No verified owner among the inspected loaded projects for " + entry + ". " +
                            (warnings.Count > 0 ? "Project coverage is incomplete. " + string.Join(" ", warnings) : "Check file and get_solution_info."));
                    documents.Add(path, matches);
                }
                owners = documents.Values.SelectMany(names => names).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            }
            string focus = null;
            if (project != null)
            {
                var matches = loaded.Where(p => p.Matches(project)).ToArray();
                if (matches.Length != 1) throw new ArgumentException(matches.Length == 0
                    ? "No matching loaded project in the inspected set. Check get_solution_info."
                    : "Ambiguous project name. Use the project's uniqueName.");
                focus = matches[0].UniqueName;
            }

            // BuildDependencies covers explicit solution ordering as well as
            // project references. Never derive an edge from an assembly name.
            var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int rows = dependencies.Count;
            int remaining = 2000;
            for (int i = 1; i <= rows && i <= IdeReports.MaxProjects; i++)
            {
                if (i % 32 == 0)
                {
                    await TaskScheduler.Default;
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(_lifetime);
                    CheckSolution();
                }
                try
                {
                    var dependency = dependencies.Item(i);
                    var source = dependency.Project?.UniqueName;
                    if (!graph.Contains(source)) continue;
                    var required = dependency.RequiredProjects;
                    if (required != null && !(required is Array))
                    {
                        warnings.Add("Unexpected build dependency data for " + source + ".");
                        continue;
                    }
                    inspected.Add(source);
                    if (required == null) continue;
                    foreach (var item in (Array)required)
                    {
                        if (remaining == 0) { truncated = true; break; }
                        remaining--;
                        string target = (item as EnvDTE.Project)?.UniqueName;
                        if (!graph.Connect(source, target))
                            warnings.Add("Some build dependencies point outside the inspected project set.");
                    }
                }
                catch (COMException ex)
                {
                    warnings.Add($"A VS build dependency could not be read (0x{ex.ErrorCode:x8}). Impact may be incomplete.");
                }
                if (remaining == 0 && i < rows) { truncated = true; break; }
            }
            if (rows > IdeReports.MaxProjects || (truncated && remaining == 0))
            {
                truncated = true;
                warnings.Add("Build dependency scan limited to 200 projects and 2000 edges.");
            }
            if (inspected.Count != graph.Count)
                warnings.Add("VS did not return build dependency rows for all loaded projects. Impact may be incomplete.");
            await TaskScheduler.Default;
            _lifetime.ThrowIfCancellationRequested();
            var impact = owners != null ? graph.Trace(owners) : focus != null ? graph.Trace(new[] { focus }) : null;
            var affectedProjects = impact?.Where(step => step.depth > 0).Select(step => step.uniqueName);
            if (batch != null)
                return new JavaScriptSerializer().Serialize(new
                {
                    solution, files = documents.Select(d => new { file = d.Key, owningProjects = d.Value }),
                    owningProjects = impact.Where(s => s.depth == 0).Select(s => s.uniqueName),
                    affectedProjects, impact, dependencies = graph.AffectedEdges(impact),
                    suggestedBuilds = impact.Select(s => new { project = s.uniqueName }),
                    warnings, truncated
                });
            if (file != null)
                return new JavaScriptSerializer().Serialize(new
                {
                    solution, file, owningProjects = impact.Where(step => step.depth == 0).Select(step => step.uniqueName),
                    affectedProjects, impact, warnings, truncated
                });
            return new JavaScriptSerializer().Serialize(new
            {
                solution, project = focus, projects = graph.Projects, affectedProjects, impact, warnings, truncated
            });
        }
    }
}
