using System;
using System.Collections.Generic;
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
    internal sealed class CompilePreviewTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly CancellationToken _lifetime;

        public CompilePreviewTool(IServiceProvider services, CancellationToken lifetime)
        {
            _services = services;
            _lifetime = lifetime;
        }

        public string Name => "preview_compile";
        public string Description =>
            "Before editing existing C# or VB files, check proposed replacements against the current Roslyn snapshot " +
            "and its loaded dependents. Edits refer to original text, including unsaved changes. " +
            "Compares compiler errors and warnings in memory. No build or workspace changes. " +
            "Generated code stays at its baseline. Check complete, skippedProjects, warnings and truncated.";

        public string InputSchemaJson => new JavaScriptSerializer().Serialize(new
        {
            type = "object", additionalProperties = false, required = new[] { "edits" },
            properties = new
            {
                edits = new
                {
                    type = "array", minItems = 1, maxItems = CompilePreview.EditLimit,
                    description = "Up to 16 files and 65536 combined old and new UTF-16 units. Non-overlapping edits.",
                    items = new
                    {
                        type = "object", additionalProperties = false, required = new[] { "file", "oldText", "newText" },
                        properties = new
                        {
                            file = new { type = "string", minLength = 1,
                                description = "Loaded .cs or .vb path under the solution folder. Includes all linked owners." },
                            oldText = new { type = "string", description = "Exact original text. Must be unique unless offset is supplied." },
                            newText = new { type = "string", description = "Literal replacement text. Empty to delete." },
                            offset = new { type = "integer", minimum = 0,
                                description = "Zero-based UTF-16 offset into the original document." },
                            originalSha256 = new { type = "string", pattern = "^[0-9a-fA-F]{64}$",
                                description = "SHA-256 of UTF-8 buffer text without BOM. Required with offset for empty oldText." }
                        }
                    }
                }
            }
        });

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            if (arguments.Count != 1 || !arguments.TryGetValue("edits", out var edits))
                throw new ArgumentException("Supply only an edits array.");
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime))
            {
                stop.CancelAfter(TimeSpan.FromSeconds(30));
                try { return ThreadHelper.JoinableTaskFactory.Run(() => ReadAsync(edits, stop.Token)); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    throw new InvalidOperationException(_lifetime.IsCancellationRequested
                        ? "The solution closed during the compile preview."
                        : "Compile preview timed out. Reduce the scope or wait for the solution to load.");
                }
            }
        }

        private async Task<string> ReadAsync(string edits, CancellationToken token)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var model = _services.GetService(typeof(SComponentModel)) as IComponentModel;
            var workspace = model?.GetService<VisualStudioWorkspace>()
                ?? throw new InvalidOperationException("The Visual Studio Roslyn workspace is unavailable.");
            var solution = workspace.CurrentSolution;
            await TaskScheduler.Default;
            var report = await CompilePreview.RunAsync(solution, edits, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(solution, workspace.CurrentSolution))
                throw new InvalidOperationException("The solution changed during compile preview. Retry on the current snapshot.");
            return report;
        }
    }
}
