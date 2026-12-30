using System;
using System.Collections.Generic;
using System.Threading;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio.Shell;

namespace DeepSeekHarness.VS
{
    // Keep Roslyn types out of tool discovery. A missing language service must
    // only affect the search request, not the other tools or the review gate.
    internal sealed class SearchTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly bool _references;
        private readonly CancellationToken _shutdown;

        public SearchTool(IServiceProvider services, bool references, CancellationToken shutdown)
        {
            _services = services;
            _references = references;
            _shutdown = shutdown;
        }

        public string Name => _references ? "find_references" : "find_symbols";

        public string Description => _references
            ? "Before changing a C# or VB symbol, find its semantic references in the open solution. " +
              "Use a declaration or usage at file, line and column (1-based UTF-16). Specify project " +
              "for linked documents. Returns up to 200 source references, excluding declarations. " +
              "Check warnings and truncated."
            : "Before editing a C# or VB type or member, find its declarations by exact short name " +
              "in the open solution. Optionally restrict by project. Returns up to 200 locations " +
              "with signatures and 1-based UTF-16 positions for find_references. Check warnings and truncated.";

        public string InputSchemaJson => SearchQuery.Schema(_references);

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            using (var search = CancellationTokenSource.CreateLinkedTokenSource(_shutdown))
            {
                search.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    return ThreadHelper.JoinableTaskFactory.Run(
                        () => RoslynSearch.RunAsync(_services, _references, arguments, search.Token));
                }
                catch (OperationCanceledException) when (search.IsCancellationRequested)
                {
                    throw new InvalidOperationException(_shutdown.IsCancellationRequested
                        ? "Visual Studio is shutting down."
                        : Name + " timed out after 30 seconds. Retry after the solution has loaded.");
                }
            }
        }
    }
}
