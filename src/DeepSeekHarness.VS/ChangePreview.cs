using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace DeepSeekHarness.VS
{
    // Never apply changes to the workspace. A partial plan looks actionable, so
    // reject unsupported operations or excessive previews as a whole.
    internal static class ChangePreview
    {
        private const int FileLimit = 32, EditLimit = 256, CharacterLimit = 65536;

        private static InvalidOperationException Unsupported() => new InvalidOperationException(
            "This preview requires more than text edits to existing C# or VB files in the solution directory. Review it in Visual Studio.");

        internal static void CheckPath(string root, string path, Func<string, FileAttributes> attributes)
        {
            var full = Path.GetFullPath(path);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw Unsupported();
            // The solution directory is the selected root. Do not follow a linked
            // child directory or a linked source file into another workspace.
            var current = root;
            foreach (var segment in full.Substring(root.Length).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, segment);
                if ((attributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("A source path crosses a link. Review it in Visual Studio.");
            }
        }

        private static string Fingerprint(SourceText text)
        {
            // Use the exact buffer text. A BOM belongs to the encoding, not to the buffer.
            using (var hash = SHA256.Create())
            {
                var bytes = new UTF8Encoding(false, true).GetBytes(text.ToString());
                return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }
        }

        internal static async Task<string> RenderAsync(Solution original, Solution proposed,
            string kind, string title, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (proposed == null || original.Id != proposed.Id || string.IsNullOrEmpty(original.FilePath))
                throw Unsupported();
            var root = Path.GetDirectoryName(Path.GetFullPath(original.FilePath)).TrimEnd('\\','/') + Path.DirectorySeparatorChar;
            var delta = proposed.GetChanges(original);
            if (delta.GetAddedProjects().Any() || delta.GetRemovedProjects().Any() ||
                delta.GetAddedAnalyzerReferences().Any() || delta.GetRemovedAnalyzerReferences().Any())
                throw Unsupported();

            var files = new SortedDictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            var edits = 0;
            var characters = 0;
            foreach (var changes in delta.GetProjectChanges())
            {
                token.ThrowIfCancellationRequested();
                var a = changes.OldProject;
                var b = changes.NewProject;
                if (a.Name != b.Name || a.AssemblyName != b.AssemblyName || a.FilePath != b.FilePath ||
                    a.OutputFilePath != b.OutputFilePath || a.OutputRefFilePath != b.OutputRefFilePath ||
                    a.DefaultNamespace != b.DefaultNamespace ||
                    !Equals(a.ParseOptions, b.ParseOptions) || !Equals(a.CompilationOptions, b.CompilationOptions) ||
                    changes.GetAddedProjectReferences().Any() || changes.GetRemovedProjectReferences().Any() ||
                    changes.GetAddedMetadataReferences().Any() || changes.GetRemovedMetadataReferences().Any() ||
                    changes.GetAddedAnalyzerReferences().Any() || changes.GetRemovedAnalyzerReferences().Any() ||
                    changes.GetAddedDocuments().Any() || changes.GetRemovedDocuments().Any() ||
                    changes.GetAddedAdditionalDocuments().Any() || changes.GetRemovedAdditionalDocuments().Any() ||
                    changes.GetChangedAdditionalDocuments().Any() || changes.GetAddedAnalyzerConfigDocuments().Any() ||
                    changes.GetRemovedAnalyzerConfigDocuments().Any() || changes.GetChangedAnalyzerConfigDocuments().Any())
                    throw Unsupported();

                foreach (var id in changes.GetChangedDocuments())
                {
                    token.ThrowIfCancellationRequested();
                    var before = original.GetDocument(id);
                    var after = proposed.GetDocument(id);
                    var path = before?.FilePath;
                    if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) || after == null ||
                        path != after.FilePath || before.Name != after.Name || before.SourceCodeKind != after.SourceCodeKind ||
                        !before.Folders.SequenceEqual(after.Folders) ||
                        !Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                        !(path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                          path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase))) throw Unsupported();
                    if (files.ContainsKey(path)) continue;
                    if (!(original.Workspace is AdhocWorkspace)) CheckPath(root, path, File.GetAttributes);
                    var oldText = await before.GetTextAsync(token).ConfigureAwait(false);
                    var newText = await after.GetTextAsync(token).ConfigureAwait(false);
                    if (oldText.ContentEquals(newText)) continue;
                    if (oldText.Length > 2 * 1024 * 1024 || newText.Length > 2 * 1024 * 1024)
                        throw new InvalidOperationException("A document exceeds the 2 Mi UTF-16 preview limit.");
                    foreach (var linked in original.GetDocumentIdsWithFilePath(path))
                    {
                        if (linked == id) continue;
                        if (!oldText.ContentEquals(await original.GetDocument(linked).GetTextAsync(token).ConfigureAwait(false)) ||
                            !newText.ContentEquals(await proposed.GetDocument(linked).GetTextAsync(token).ConfigureAwait(false)))
                            throw new InvalidOperationException("Linked documents disagree about the edit. Review the file in VS.");
                    }
                    var rows = new List<object>();
                    var differences = await after.GetTextChangesAsync(before, token).ConfigureAwait(false);
                    foreach (var change in differences)
                    {
                        token.ThrowIfCancellationRequested();
                        var replacement = change.NewText ?? "";
                        characters += change.Span.Length + replacement.Length;
                        if (files.Count >= FileLimit || ++edits > EditLimit || characters > CharacterLimit)
                            throw new InvalidOperationException("The complete preview exceeds 32 files, 256 edits or 65536 changed UTF-16 units. Review it in VS.");
                        var point = oldText.Lines.GetLinePosition(change.Span.Start);
                        rows.Add(new { line = point.Line + 1, column = point.Character + 1,
                            offset = change.Span.Start, length = change.Span.Length,
                            oldText = oldText.ToString(change.Span), newText = replacement });
                    }
                    if (rows.Count == 0) throw Unsupported();
                    files.Add(path, new { file = path, originalSha256 = Fingerprint(oldText), edits = rows });
                }
            }
            if (files.Count == 0) throw new InvalidOperationException("No source text edits are available for this preview.");
            return new JavaScriptSerializer().Serialize(new
            {
                kind, title, solution = original.FilePath, previewOnly = true,
                fileCount = files.Count, editCount = edits, files = files.Values.ToArray(),
                offsets = "UTF-16 offsets in original text. Verify UTF-8 text SHA-256 without BOM, then process edits from last to first.",
                warnings = new[] { "Preview only. May include unsaved text. Recheck files before submitting changes through DSH review." },
                truncated = false
            });
        }
    }
}
