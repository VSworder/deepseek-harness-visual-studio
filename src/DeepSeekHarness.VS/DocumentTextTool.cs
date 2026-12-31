using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    internal sealed class DocumentTextTool : IIdeTool
    {
        private const int Limit = 65536;
        private readonly IServiceProvider _services;

        // The bridge constructs tools per request. Keep opaque page versions across
        // calls, but never retain a snapshot (including its unsaved source text).
        // VS's raw VersionNumber is local to one buffer and can repeat after reopen.
        private static readonly ConditionalWeakTable<ITextSnapshot,
            Dictionary<(string Solution, string Project, string File, uint Cookie), int>> Versions = new();
        private static int _lastVersion = Guid.NewGuid().GetHashCode() & 0x3fffffff;

        private static int PageVersion(ITextSnapshot snapshot, string solution, string project, string file, uint cookie)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var contexts = Versions.GetOrCreateValue(snapshot);
            var key = (solution, project, file, cookie);
            if (!contexts.TryGetValue(key, out var version))
            {
                version = checked(++_lastVersion);
                contexts.Add(key, version);
            }
            return version;
        }

        private readonly CancellationToken _lifetime;
        public DocumentTextTool(IServiceProvider services, CancellationToken lifetime)
        { _services = services; _lifetime = lifetime; }
        public string Name => "get_document_text";
        public string Description =>
            "Pass line and optional contextLines to inspect a diagnostic or usage without opening or focusing a tab. " +
            "Uses the unsaved editor snapshot first, or a verified local project file for closed documents. " +
            "Without line, page an already open source buffer. " +
            "Omit file for the active document. Continue with the returned file, nextOffset as offset, and version. " +
            "Restart at offset 0 if the document or snapshot changes.";

        public string InputSchemaJson => new JavaScriptSerializer().Serialize(new
        {
            type = "object", additionalProperties = false,
            properties = new
            {
                file = new { type = "string", minLength = 1, description = "Absolute or solution-relative path to a C#, VB, C or C++ project document." },
                line = new { type = "integer", minimum = 1, description = "1-based line. Do not combine with offset or version." },
                contextLines = new { type = "integer", minimum = 0, maximum = 100, @default = 3 },
                project = new { type = "string", minLength = 1, description = "Name or uniqueName of the owning project for a linked file." },
                offset = new { type = "integer", minimum = 0, maximum = int.MaxValue, description = "Zero-based UTF-16 offset. Defaults to 0." },
                version = new { type = "integer", minimum = 1, maximum = int.MaxValue, description = "Opaque snapshot identifier returned by the first page. Required for nonzero offsets." },
                maxChars = new { type = "integer", minimum = 2, maximum = Limit, @default = Limit }
            }
        });

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            return ThreadHelper.JoinableTaskFactory.Run(() => ReadAsync(arguments, timeout.Token));
        }

        private async Task<string> ReadAsync(IReadOnlyDictionary<string, string> arguments, CancellationToken token)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var solution = SolutionInfoTool.RequireSolution(_services, out var vsSolution);
            int line = Integer(arguments, "line", 1, int.MaxValue, 0);
            int context = Integer(arguments, "contextLines", 0, 100, 3);
            if (line == 0 && arguments.ContainsKey("contextLines")) throw new ArgumentException("contextLines requires line.");
            if (line != 0 && (arguments.ContainsKey("offset") || arguments.ContainsKey("version")))
                throw new ArgumentException("line cannot be combined with offset or version.");
            int offset = Integer(arguments, "offset", 0, int.MaxValue, 0);
            int maxChars = Integer(arguments, "maxChars", 2, Limit, Limit);
            int expected = Integer(arguments, "version", 1, int.MaxValue, -1);
            if (offset > 0 && expected < 0)
                throw new ArgumentException("A nonzero offset requires the version returned by the first page.");
            var locator = arguments.Where(a => a.Key != "offset" && a.Key != "maxChars" && a.Key != "version" &&
                a.Key != "line" && a.Key != "contextLines")
                .ToDictionary(a => a.Key, a => a.Value);
            if (!locator.ContainsKey("file"))
            {
                var dte = _services.GetService(typeof(SDTE)) as EnvDTE.DTE;
                locator["file"] = dte?.ActiveDocument?.FullName
                    ?? throw new InvalidOperationException("No active source document. Pass file for an open document.");
            }
            var query = SearchQuery.Parse(true, locator, fileOnly: true);
            var file = query.ResolveFile(solution);
            if (!query.Cpp && !file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".vb", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Only C#, VB, C and C++ source documents are supported.");

            var warnings = new HashSet<string>();
            var owner = ProjectScope.Owner(vsSolution, file, query.Project, false, warnings, out _);
            var table = _services.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable4
                ?? throw new InvalidOperationException("The running document table is unavailable.");
            // Asking for document data can initialize a deferred document.
            // A read must leave those tabs alone.
            var cookie = table.IsMonikerValid(file) ? table.GetDocumentCookie(file) : 0u;
            const int maxDocument = 4 * 1024 * 1024;
            if (line > 0 && cookie == 0)
            {
                await TaskScheduler.Default;
                var source = LocalProjectFile.Read(solution, file, maxDocument, token);
                var result = Lines(source, null, false);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                var now = ProjectScope.Owner(vsSolution, file, owner.UniqueName, false, warnings, out _);
                if (now.Hierarchy != owner.Hierarchy || table.IsMonikerValid(file))
                    throw new InvalidOperationException("The project or document changed while reading. Retry the line query.");
                return result;
            }
            if (cookie == 0 || (table.GetDocumentFlags(cookie) & (uint)_VSRDTFLAGS4.RDT_PendingInitialization) != 0 ||
                !string.Equals(table.GetDocumentMoniker(cookie), file, StringComparison.OrdinalIgnoreCase) ||
                !(table.GetDocumentData(cookie) is IVsTextBuffer buffer))
                throw new InvalidOperationException("No open text buffer for this project file. Open the document in VS first.");

            var components = _services.GetService(typeof(SComponentModel)) as IComponentModel;
            var adapters = components?.GetService<IVsEditorAdaptersFactoryService>();
            var snapshot = adapters?.GetDocumentBuffer(buffer)?.CurrentSnapshot
                ?? throw new InvalidOperationException("The open document does not expose a text snapshot.");
            var dirty = table.IsDocumentDirty(cookie);
            int totalChars = snapshot.Length;
            int version = PageVersion(snapshot, solution, owner.UniqueName, table.GetDocumentMoniker(cookie), cookie);
            if (line > 0)
            {
                if (snapshot.Length > maxDocument) throw new InvalidOperationException("Line query limited to 4 Mi UTF-16 units.");
                await TaskScheduler.Default;
                token.ThrowIfCancellationRequested();
                return Lines(snapshot.GetText(), version, dirty);
            }
            if (expected >= 0 && expected != version)
                throw new InvalidOperationException("The document or snapshot version changed. Restart at offset 0 with the intended file.");
            if (offset > totalChars) throw new ArgumentException("offset exceeds the current buffer length.");
            if (SplitsPair(snapshot, offset))
                throw new ArgumentException("offset splits a UTF-16 surrogate pair or CRLF. Use nextOffset.");

            int end = offset + Math.Min(maxChars, totalChars - offset);
            if (SplitsPair(snapshot, end)) end--;
            string text = snapshot.GetText(offset, end - offset);
            bool truncated = end < totalChars;
            return new JavaScriptSerializer().Serialize(new
            {
                solution, project = owner.Name, uniqueName = owner.UniqueName, file, dirty,
                offset, version, text, totalChars, maxChars, nextOffset = truncated ? (int?)end : null, truncated, warnings
            });

            string Lines(string source, int? page, bool modified)
            {
                var window = SourceLines.Read(source, line, context, maxChars);
                return new JavaScriptSerializer().Serialize(new
                {
                    solution, project = owner.Name, uniqueName = owner.UniqueName, file, line, contextLines = context,
                    source = page.HasValue ? "editor" : "disk", dirty = modified, version = page,
                    window.startLine, window.endLine, window.totalLines, window.offset, window.text,
                    totalChars = source.Length, window.truncated, warnings
                });
            }
        }

        private static bool SplitsPair(ITextSnapshot snapshot, int at) =>
            at > 0 && at < snapshot.Length &&
            ((snapshot[at - 1] == '\r' && snapshot[at] == '\n') ||
             (char.IsHighSurrogate(snapshot[at - 1]) && char.IsLowSurrogate(snapshot[at])));

        private static int Integer(IReadOnlyDictionary<string, string> args, string key, int min, int max, int fallback)
        {
            if (!args.TryGetValue(key, out var raw)) return fallback;
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
                throw new ArgumentException($"{key} must be an integer from {min} to {max}.");
            return value;
        }
    }
}
