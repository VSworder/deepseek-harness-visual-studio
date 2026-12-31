using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.CodeAnalysis;

namespace DeepSeekHarness.VS
{
    internal sealed class PreviewTool : SearchTool
    {
        public PreviewTool(IServiceProvider services, CancellationToken shutdown, ActionPreviews previews)
            : base(services, shutdown, SourceOperation.Preview, previews) { }

        public override string Name => "preview_changes";
        public override string Description =>
            "Before editing C# or VB, preview a semantic rename with file, line, column (1-based UTF-16), newName " +
            "and optional project. For a quick fix or refactoring, pass only actionId from get_code_actions instead. " +
            "Returns original ranges and replacement text. Never applies changes. Verify originals and use DSH review for writes.";

        public override string InputSchemaJson
        {
            get
            {
                var json = new JavaScriptSerializer();
                var schema = json.Deserialize<Dictionary<string, object>>(SearchQuery.Schema(true));
                var fields = (Dictionary<string, object>)schema["properties"];
                fields["newName"] = new { type = "string", minLength = 1, description = "Plain identifier for a source symbol." };
                fields["actionId"] = new { type = "string", pattern = "^[0-9a-f]{32}$",
                    description = "A recent VS action ID. Omit every other argument when using it." };
                schema.Remove("required");
                return json.Serialize(schema);
            }
        }

        internal static async Task<string> ComputeAsync(Solution solution, IReadOnlyDictionary<string, string> arguments,
            ActionPreviews previews, CancellationToken token)
        {
            if (arguments.TryGetValue("actionId", out var key))
            {
                if (arguments.Count != 1) throw new ArgumentException("Supply actionId alone for a code action preview.");
                return await previews.PreviewAsync(solution, key, token).ConfigureAwait(false);
            }
            if (!arguments.TryGetValue("newName", out var name) || string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Supply file, line, column and newName for a rename, or only actionId for a code action.");
            var query = SearchQuery.Parse(true, arguments.Where(p => p.Key != "newName").ToDictionary(p => p.Key, p => p.Value));
            if (query.Cpp) throw new ArgumentException("Rename previews support only C# and VB.");
            var document = RoslynSearch.ResolveDocument(solution, query);
            var source = await document.GetTextAsync(token).ConfigureAwait(false);
            if (query.Line > source.Lines.Count) throw new ArgumentException("line is outside the document.");
            var line = source.Lines[query.Line - 1];
            if (query.Column > line.Span.Length || char.IsLowSurrogate(source[line.Start + query.Column - 1]))
                throw new ArgumentException("column must identify a UTF-16 character inside the symbol.");
            var updated = await RenamePreview.ComputeAsync(document, line.Start + query.Column - 1, name, token)
                .ConfigureAwait(false);
            return await ChangePreview.RenderAsync(solution, updated, "rename", "Rename to " + name, token)
                .ConfigureAwait(false);
        }
    }
}
