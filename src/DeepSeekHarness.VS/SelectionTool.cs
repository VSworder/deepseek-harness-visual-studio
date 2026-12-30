using System;
using System.Collections.Generic;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.TextManager.Interop;

namespace DeepSeekHarness.VS
{
    internal sealed class SelectionTool : IIdeTool
    {
        private readonly IServiceProvider _services;

        public SelectionTool(IServiceProvider services) { _services = services; }

        public string Name => "get_current_selection";
        public string Description =>
            "Read the active text buffer including unsaved edits. JSON kind is selection, caret (whole line) " +
            "or unavailable. file may be null. line and UTF-16 column are 1-based. endLine and endColumn " +
            "are exclusive for selections. text is capped at 8000 UTF-16 units. Check warnings and truncated.";
        public string InputSchemaJson => ToolSchema.None();

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var warnings = new List<string>();
            EditorSpan? span = null;
            string file = null, text = null;
            bool truncated = false;
            try
            {
                var manager = _services.GetService(typeof(SVsTextManager)) as IVsTextManager
                    ?? throw new InvalidOperationException("The Visual Studio text manager is unavailable.");
                // Ask for the last active text view so the terminal can have focus.
                int hr = manager.GetActiveView(0, null, out var view);
                if (hr != 0 || view == null)
                    throw new InvalidOperationException($"No active text view (0x{hr:x8}). Open a file and click in it.");

                // A failed caret lookup shouldn't hide a known file path, and a
                // failed buffer lookup shouldn't hide a known selection range.
                hr = view.GetBuffer(out var buffer);
                if (hr == 0 && buffer != null) file = DocumentPath(buffer, warnings);
                else warnings.Add($"The editor buffer is unavailable (0x{hr:x8}).");
                span = Location(view, warnings);
                if (hr == 0 && buffer != null) text = ReadText(buffer, span.Value, out truncated);
            }
            catch (Exception ex) { warnings.Add("Cannot read the active editor. " + ex.Message); }
            return EditorReports.Selection(file, span, text, warnings, truncated);
        }

        private static EditorSpan Location(IVsTextView view, List<string> warnings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            int hr = view.GetSelection(out int line, out int column, out int endLine, out int endColumn);
            if (hr == 0 && (line != endLine || column != endColumn))
                return new EditorSpan(line, column, endLine, endColumn);
            // Both supported editors return S_FALSE for a collapsed selection.
            if (hr != VSConstants.S_OK && hr != VSConstants.S_FALSE)
                warnings.Add($"Selection unavailable (0x{hr:x8}). Reading the caret line.");
            Check(view.GetCaretPos(out line, out column), "caret position");
            return new EditorSpan(line, column, line, column);
        }

        private static void Check(int hr, string field)
        {
            if (hr != 0) throw new InvalidOperationException($"Cannot read the {field} (0x{hr:x8}).");
        }

        private static string DocumentPath(IVsTextLines buffer, List<string> warnings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var key = VSConstants.VsTextBufferUserDataGuid.VsBufferMoniker_guid;
                if (buffer is IVsUserData data && data.GetData(ref key, out var path) == 0 &&
                    path is string file && !string.IsNullOrWhiteSpace(file)) return file;
                warnings.Add("The buffer has no file path. It may be unsaved.");
            }
            catch (Exception ex) { warnings.Add("Cannot read the buffer's file path. " + ex.Message); }
            return null;
        }

        private static string ReadText(IVsTextLines buffer, EditorSpan span, out bool truncated)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            int line = span.Line, column = span.Column, endLine = span.EndLine, endColumn = span.EndColumn;
            if (span.IsCaret)
            {
                column = 0;
                Check(buffer.GetLengthOfLine(line, out endColumn), "caret line length");
            }

            // Bound the actual read, even for Select All. Keep one extra UTF-16
            // unit to detect a split CRLF or surrogate pair at the wire limit.
            truncated = false;
            const int probe = EditorReports.MaxChars + 1;
            if (line == endLine)
            {
                if (column == endColumn) return "";
                truncated = endColumn - column > EditorReports.MaxChars;
                endColumn = column + Math.Min(endColumn - column, probe);
            }
            else
            {
                Check(buffer.GetPositionOfLineIndex(line, column, out var start), "selection start");
                Check(buffer.GetPositionOfLineIndex(endLine, endColumn, out var end), "selection end");
                truncated = end - start > EditorReports.MaxChars;
                if (end - start > probe)
                {
                    Check(buffer.GetLineIndexOfPosition(start + probe, out endLine, out endColumn), "selection limit");
                }
            }
            Check(buffer.GetLineText(line, column, endLine, endColumn, out var text), "buffer text");
            if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("The buffer returned no text for the range.");
            return text;
        }
    }
}
