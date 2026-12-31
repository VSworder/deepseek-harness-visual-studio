using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DeepSeekHarness.VS
{
    // A candidate is not an instruction to edit. Only return relations that
    // identify another known project document. Never open a path from source.
    internal sealed class SourceOrigin
    {
        internal const int HeaderLimit = 4096;

        public string project;
        public string file;
        public string origin;
        public string[] evidence;
        public string[] relatedSources;
        public string hintName;
        public string generatorType;
        public string generatorAssembly;

        private static readonly Regex Marker = new Regex(@"<auto-?generated(?=[\s/>])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex MappedFile = new Regex(
            @"^[ \t]*#[ \t]*(?:line[ \t]+\d+[ \t]+|ExternalSource[ \t]*\([ \t]*)""([^""\r\n]+)""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline);

        private static bool HasMarker(string header, bool vb)
        {
            if (header == null) return false;
            var offset = 0;
            while (offset < header.Length)
            {
                var c = header[offset];
                if (char.IsWhiteSpace(c) || c == '\uFEFF') { ++offset; continue; }
                int end;
                if (!vb && c == '/' && offset + 1 < header.Length && header[offset + 1] == '*')
                {
                    end = header.IndexOf("*/", offset + 2, StringComparison.Ordinal);
                    end = end < 0 ? header.Length : end + 2;
                }
                else if (vb ? c == '\'' : c == '/' && offset + 1 < header.Length && header[offset + 1] == '/')
                {
                    end = header.IndexOfAny(new[] { '\r', '\n' }, offset);
                    if (end < 0) end = header.Length;
                }
                else break;
                if (Marker.IsMatch(header.Substring(offset, end - offset))) return true;
                offset = end;
            }
            return false;
        }

        internal static SourceOrigin Inspect(string project, string projectFile, string file,
            string header, HashSet<string> known, bool sourceGenerated = false,
            string hintName = null, string generatorType = null, string generatorAssembly = null)
        {
            var evidence = new List<string>();
            var related = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Match(string path)
            {
                if (path != null && !string.Equals(file, path, StringComparison.OrdinalIgnoreCase) &&
                    known.Contains(path) && related.Count < 8)
                    related.Add(path);
            }

            if (header?.Length > HeaderLimit) header = header.Substring(0, HeaderLimit);
            var extension = Path.GetExtension(file);
            bool marked = HasMarker(header, string.Equals(extension, ".vb", StringComparison.OrdinalIgnoreCase));
            if (sourceGenerated) evidence.Add("Roslyn SourceGeneratedDocument");
            if (marked) evidence.Add("Auto-generated header comment");
            var stem = Path.GetFileNameWithoutExtension(file);
            var suffix = new[] { ".designer", ".generated", ".g.i", ".g" }
                .FirstOrDefault(s => stem.EndsWith(s, StringComparison.OrdinalIgnoreCase));
            if (suffix != null)
            {
                evidence.Add("Generated filename convention " + suffix + extension);
                var prefix = Path.Combine(Path.GetDirectoryName(file) ?? "", stem.Substring(0, stem.Length - suffix.Length));
                Match(prefix + extension);
                Match(prefix + ".xaml");
                Match(prefix + ".resx");
            }
            var inObj = file.Replace('/', '\\').IndexOf(@"\obj\", StringComparison.OrdinalIgnoreCase) >= 0;
            if (inObj)
            {
                evidence.Add("Intermediate directory convention (obj)");
                if (stem.EndsWith(".AssemblyInfo", StringComparison.OrdinalIgnoreCase) ||
                    stem.EndsWith(".AssemblyAttributes", StringComparison.OrdinalIgnoreCase) ||
                    stem.EndsWith(".GlobalUsings.g", StringComparison.OrdinalIgnoreCase))
                    Match(projectFile);
            }

            if (evidence.Count != 0 && header != null)
            {
                foreach (Match mapping in MappedFile.Matches(header))
                {
                    var candidate = mapping.Groups[1].Value.Replace('/', '\\');
                    // Match literally against workspace paths. No disk probes,
                    // path expansion, or forwarding untrusted mapping strings.
                    if (candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
                    if (Path.IsPathRooted(candidate)) Match(candidate);
                    else
                    {
                        Match(Path.Combine(Path.GetDirectoryName(file) ?? "", candidate));
                        if (!string.IsNullOrEmpty(projectFile))
                            Match(Path.Combine(Path.GetDirectoryName(projectFile) ?? "", candidate));
                    }
                }
            }
            return new SourceOrigin
            {
                project = project, file = file,
                origin = sourceGenerated ? "sourceGenerated" : marked ? "markedGenerated"
                    : evidence.Count != 0 ? "likelyGenerated" : header == null ? "unknown" : "ordinary",
                evidence = evidence.ToArray(),
                relatedSources = related.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray(),
                hintName = hintName, generatorType = generatorType, generatorAssembly = generatorAssembly
            };
        }
    }
}
