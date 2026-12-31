using System;
using System.Threading;

namespace DeepSeekHarness.VS
{
    // Source operations share SearchTool's argument validation, worker dispatch,
    // solution membership checks, cancellation and UTF-16 position convention.
    internal sealed class SemanticTool : SearchTool
    {
        public SemanticTool(IServiceProvider services, CancellationToken shutdown, SourceOperation operation, ActionPreviews previews = null)
            : base(services, shutdown, operation, previews)
        {
            if (!Handles(operation)) throw new ArgumentOutOfRangeException(nameof(operation));
        }

        internal static bool Handles(SourceOperation operation) =>
            operation == SourceOperation.SymbolInfo || operation == SourceOperation.Implementations ||
            operation == SourceOperation.CallHierarchy || operation == SourceOperation.CodeActions;

        public override string Name => Operation switch
        {
            SourceOperation.SymbolInfo => "get_symbol_info",
            SourceOperation.Implementations => "find_implementations",
            SourceOperation.CallHierarchy => "get_call_hierarchy",
            _ => "get_code_actions"
        };

        public override string Description => (Operation switch
        {
            SourceOperation.SymbolInfo => "Resolve a symbol at a declaration or usage. Get its signature, source location(s), " +
                "and, for C# and VB, type and XML documentation. C++ uses the native index.",
            SourceOperation.Implementations => "Locate C# and VB interface implementations, derived types or overrides " +
                "before changing a contract. For C++, query a class or struct for indexed derived types.",
            SourceOperation.CallHierarchy => "Inspect one level of callers and callees at a method or call in C#, VB or C++. " +
                "Results point to call sites. Check warnings for unresolved or indirect calls.",
            _ => "List available quick fixes and refactoring titles at a position in the active text editor. " +
                 "For C# or VB pass a returned actionId to preview_changes for text edits. Never executes an action."
        }) + " Use a loaded file, 1-based line and UTF-16 column; supply project for linked files. Check warnings and truncated.";
    }
}
