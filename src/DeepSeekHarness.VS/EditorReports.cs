using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

namespace DeepSeekHarness.VS
{
    // VS can return an anchor after the active end when the user selected backwards.
    // Keep buffer coordinates zero-based until they cross the JSON boundary.
    internal readonly struct EditorSpan
    {
        public readonly int Line, Column, EndLine, EndColumn;
        public bool IsCaret => Line == EndLine && Column == EndColumn;

        public EditorSpan(int line, int column, int endLine, int endColumn)
        {
            if (line < 0 || column < 0 || endLine < 0 || endColumn < 0 ||
                line == int.MaxValue || column == int.MaxValue || endLine == int.MaxValue || endColumn == int.MaxValue)
                throw new ArgumentException("The editor returned invalid coordinates.");
            if (line > endLine || (line == endLine && column > endColumn))
            {
                (line, endLine) = (endLine, line);
                (column, endColumn) = (endColumn, column);
            }
            Line = line;
            Column = column;
            EndLine = endLine;
            EndColumn = endColumn;
        }
    }

    internal static class EditorReports
    {
        internal const int MaxPaths = 200;
        internal const int MaxChars = 8000;

        private static string Optional(string path) => string.IsNullOrWhiteSpace(path) ? null : path;

        private static string[] Paths(IEnumerable<string> paths) => paths
            .Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxPaths + 1).ToArray();

        public static string Environment(string solution, string folder, int pid, IEnumerable<string> workspace,
            IEnumerable<string> warnings)
        {
            var paths = Paths(workspace);
            return new JavaScriptSerializer().Serialize(new
            {
                ide = "Visual Studio", solution = Optional(solution), folder = Optional(folder), pid,
                workspaceFolders = paths.Take(MaxPaths), warnings, truncated = paths.Length > MaxPaths
            });
        }

        public static string OpenFiles(string active, IEnumerable<string> documents, IEnumerable<string> warnings)
        {
            var activeFile = Optional(active);
            var paths = Paths(new[] { activeFile }.Concat(documents));
            return new JavaScriptSerializer().Serialize(new
            {
                activeFile,
                files = paths.Take(MaxPaths).Select(file => new { file, active = file == activeFile }),
                warnings, truncated = paths.Length > MaxPaths
            });
        }

        public static string Selection(string file, EditorSpan? span, string text, IEnumerable<string> warnings,
            bool truncated = false)
        {
            if (text != null)
            {
                int start = text.Length > 0 && char.IsLowSurrogate(text[0]) ? 1 : 0;
                int end = Math.Min(text.Length, MaxChars);
                if (end > start && (char.IsHighSurrogate(text[end - 1]) ||
                    (text[end - 1] == '\r' && end < text.Length && text[end] == '\n'))) end--;
                truncated |= start != 0 || end != text.Length;
                text = text.Substring(start, end - start);
            }
            var selection = span.HasValue && !span.Value.IsCaret;
            return new JavaScriptSerializer().Serialize(new
            {
                kind = selection ? "selection" : span.HasValue ? "caret" : "unavailable",
                file = Optional(file), line = span?.Line + 1, column = span?.Column + 1,
                endLine = selection ? span?.EndLine + 1 : null, endColumn = selection ? span?.EndColumn + 1 : null,
                text, maxChars = MaxChars, warnings, truncated
            });
        }
    }
}
