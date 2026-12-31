using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.LanguageServices;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    internal sealed class RelatedTestTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly CancellationToken _lifetime;
        internal RelatedTestTool(IServiceProvider services, CancellationToken lifetime)
        {
            _services = services;
            _lifetime = lifetime;
        }

        public string Name => "find_related_tests";
        public string Description =>
            "Before changing a C# or VB method, locate candidate xUnit, NUnit and MSTest tests within three static calls. " +
            "Give a declaration or call at a 1-based line and UTF-16 column. Check call paths, warnings and truncated. " +
            "Compare optional runTests arguments with list_tests. Does not discover, run or measure coverage.";
        public string InputSchemaJson => SearchQuery.Schema(true);

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            var query = SearchQuery.Parse(true, arguments);
            if (query.Cpp) throw new ArgumentException("Related test queries support C# and VB methods only.");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                try { return ThreadHelper.JoinableTaskFactory.Run(() => ReadAsync(query, timeout.Token)); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    throw new InvalidOperationException(_lifetime.IsCancellationRequested
                        ? "The solution closed during test analysis."
                        : "Related test query timed out. Retry after solution loading.");
                }
            }
        }

        private async Task<string> ReadAsync(SearchQuery query, CancellationToken token)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var model = _services.GetService(typeof(SComponentModel)) as IComponentModel;
            var workspace = model?.GetService<VisualStudioWorkspace>()
                ?? throw new InvalidOperationException("The Visual Studio Roslyn workspace is unavailable.");
            var snapshot = workspace.CurrentSolution;
            await TaskScheduler.Default;
            var document = RoslynSearch.ResolveDocument(snapshot, query);
            var symbol = await RoslynSearch.ResolveSymbolAsync(document, query, token).ConfigureAwait(false);
            var report = await RelatedTestQuery.FindAsync(snapshot, symbol, token).ConfigureAwait(false);

            if (report.tests.Any(t => t.CanSuggest))
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                var file = SolutionInfoTool.RequireSolution(_services, out var solution);
                if (!string.Equals(file, snapshot.FilePath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The current solution changed. Retry the query.");
                var projects = ProjectScope.Loaded(solution, report.warnings).Take(IdeReports.MaxProjects + 1).ToArray();
                if (projects.Length <= IdeReports.MaxProjects)
                {
                    var targets = projects.Where(p => p.UniqueName.Length <= 512 && !p.UniqueName.Any(char.IsControl) &&
                        (p.UniqueName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                         p.UniqueName.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)))
                        .Select(p => new { p.UniqueName, path = p.Project.FullName }).ToArray();
                    foreach (var test in report.tests.Where(t => t.CanSuggest && TestSelection.IsPlainMethod(t.fullyQualifiedName)))
                    {
                        if (string.IsNullOrWhiteSpace(test.ProjectPath)) continue;
                        var matches = targets.Where(p => string.Equals(p.path, test.ProjectPath, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (matches.Length != 1 || projects.Count(p => p.Matches(matches[0].UniqueName)) != 1) continue;
                        test.runTests = new { project = matches[0].UniqueName, test.fullyQualifiedName };
                    }
                }
                await TaskScheduler.Default;
            }
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(snapshot, workspace.CurrentSolution))
                throw new InvalidOperationException("The solution changed during test analysis. Retry the query.");
            if (report.tests.Any(t => t.runTests == null))
                report.warnings.Add("Some markers or project and method selectors could not be verified. Check Test Explorer before choosing a filter.");
            return new JavaScriptSerializer().Serialize(report);
        }
    }
}
