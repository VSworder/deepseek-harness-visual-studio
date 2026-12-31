using System;
using System.Collections.Generic;
using System.Threading;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio.Shell;

namespace DeepSeekHarness.VS
{
    // Keep Roslyn types out of tool discovery. A missing language service must
    // only affect the search request, not the other tools or the review gate.
    internal class SearchTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        protected readonly SourceOperation Operation;
        private readonly CancellationToken _shutdown;
        private readonly ActionPreviews _previews;
        private readonly SearchPages _pages;

        public SearchTool(IServiceProvider services, CancellationToken shutdown, SourceOperation operation,
            ActionPreviews previews = null, SearchPages pages = null)
        {
            _services = services;
            Operation = operation;
            _shutdown = shutdown;
            _previews = previews;
            _pages = pages;
        }

        public virtual string Name => Operation == SourceOperation.Outline ? "get_document_symbols" : Operation == SourceOperation.References ? "find_references" : "find_symbols";

        public virtual string Description => Operation == SourceOperation.Outline
            ? "Inspect types and members of a loaded C# or VB document (including unsaved edits) or indexed C++ file. " +
              "Use exact project for a linked file. Check warnings and truncated."
            : Operation == SourceOperation.References
            ? "Before changing a C#, VB or C++ symbol, find its semantic references in the open solution. " +
              "Use a declaration or usage at file, line and column (1-based UTF-16). Specify project " +
              "for linked documents. Excludes declarations. For C++, start on an indexed declaration " +
              "if the usage is ambiguous. " + Paging
            : "Find C# and VB (default) or indexed C++ (language=cpp) declarations by exact short name " +
              "in the open solution. Optionally restrict by project. Returns signatures and 1-based UTF-16 " +
              "positions for find_references. " + Paging;

        private const string Paging = "Up to 200 per page. Repeat with cursor=nextCursor to read the same " +
            "snapshot for up to 2 minutes. Check warnings and incomplete. Restart after edits.";

        public virtual string InputSchemaJson => SearchQuery.Schema(Operation != SourceOperation.Declarations,
            Operation == SourceOperation.Open || Operation == SourceOperation.Outline, paged: _pages != null);

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            using (var search = CancellationTokenSource.CreateLinkedTokenSource(_shutdown))
            {
                search.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    return ThreadHelper.JoinableTaskFactory.Run(
                        () => RoslynSearch.RunAsync(_services, Operation, arguments, search.Token, _previews, _pages));
                }
                catch (OperationCanceledException) when (search.IsCancellationRequested)
                {
                    throw new InvalidOperationException(_shutdown.IsCancellationRequested
                        ? "The solution closed or Visual Studio is shutting down."
                        : Name + " timed out after 30 seconds. Retry after the solution has loaded.");
                }
            }
        }
    }

    internal sealed class NavigationTool : SearchTool, IIdeAction
    {
        public NavigationTool(IServiceProvider services, CancellationToken shutdown, bool position)
            : base(services, shutdown, position ? SourceOperation.Navigate : SourceOperation.Open) { }

        public override string Name => Operation == SourceOperation.Navigate ? "navigate_to" : "open_file";
        public override string Description => (Operation == SourceOperation.Navigate
            ? "Show the user a declaration, usage or diagnostic in the VS editor at a 1-based line and UTF-16 column. "
            : "Open a source document in the VS editor when the user wants to view the file. ") +
            "Changes editor focus. Loaded C#, VB and C++ project documents only. Specify project for linked files.";
    }
}
