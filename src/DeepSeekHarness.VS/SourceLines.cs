using System;
using System.Collections.Generic;

namespace DeepSeekHarness.VS
{
    internal sealed class SourceLines
    {
        public int startLine, endLine, totalLines, offset;
        public string text;
        public bool truncated;

        // Retain original line endings. Prefer the requested line over context
        // if a neighboring line is too long for the response.
        internal static SourceLines Read(string source, int line, int context, int limit)
        {
            var starts = new List<int> { 0 };
            for (int i = 0; i < source.Length; i++)
            {
                // Match VS/Roslyn line numbering, including Unicode line breaks.
                char c = source[i];
                if (c != '\r' && c != '\n' && c != '\u0085' && c != '\u2028' && c != '\u2029') continue;
                if (c == '\r' && i + 1 < source.Length && source[i + 1] == '\n') i++;
                if (starts.Count >= 500000) throw new ArgumentException("Line query limited to 500000 lines.");
                starts.Add(i + 1);
            }
            if (line < 1 || line > starts.Count) throw new ArgumentException("line is outside the document.");
            int first = Math.Max(1, line - context);
            int last = Math.Min(starts.Count, line + context);
            int End(int number) => number < starts.Count ? starts[number] : source.Length;
            bool cut = End(last) - starts[first - 1] > limit;
            while (End(last) - starts[first - 1] > limit && (first < line || last > line))
                if (line - first >= last - line) first++;
                else last--;
            int start = starts[first - 1];
            int end = Math.Min(End(last), start + limit);
            if (end < source.Length && (char.IsLowSurrogate(source[end]) ||
                (end > 0 && source[end - 1] == '\r' && source[end] == '\n'))) end--;
            return new SourceLines { startLine = first, endLine = last, totalLines = starts.Count,
                offset = start, text = source.Substring(start, end - start), truncated = cut };
        }
    }
}
