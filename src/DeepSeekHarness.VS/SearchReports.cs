using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace DeepSeekHarness.VS
{
    internal sealed class SearchQuery
    {
        public string Name { get; private set; }
        public bool Cpp { get; private set; }
        public string File { get; private set; }
        public string Project { get; private set; }
        public int Line { get; private set; }
        public int Column { get; private set; }

        private SearchQuery() { }

        private static readonly string[] SymbolFields = { "name" };
        private static readonly string[] ReferenceFields = { "file", "line", "column" };
        private static readonly string[] DocumentFields = { "file" };

        public static string Schema(bool references, bool fileOnly = false)
        {
            var project = new
            {
                type = "string", minLength = 1,
                description = references
                    ? "Exact project name to select the starting document when a file belongs to multiple projects."
                    : "Exact project name to limit the declaration search."
            };
            var properties = new Dictionary<string, object>();
            if (references)
            {
                properties["file"] = new { type = "string", minLength = 1,
                    description = "Absolute or solution-relative path to a document in the open workspace." };
                if (!fileOnly)
                {
                    properties["line"] = new { type = "integer", minimum = 1, maximum = int.MaxValue,
                        description = "1-based source line." };
                    properties["column"] = new { type = "integer", minimum = 1, maximum = int.MaxValue,
                        description = "1-based UTF-16 column." };
                }
            }
            else
            {
                properties["name"] = new { type = "string", minLength = 1,
                    description = "Exact short symbol name without qualifiers, signature or wildcards. Case-sensitive in C# and C++, case-insensitive in Visual Basic." };
                properties["language"] = new { type = "string", @enum = new[] { "managed", "cpp" },
                    @default = "managed", description = "Search C# and VB (managed) or the Visual C++ index (cpp)." };
            }
            properties["project"] = project;
            return new JavaScriptSerializer().Serialize(new
            {
                type = "object", properties, required = fileOnly ? DocumentFields : references ? ReferenceFields : SymbolFields,
                additionalProperties = false
            });
        }

        public static SearchQuery Parse(bool references, IReadOnlyDictionary<string, string> args, bool fileOnly = false)
        {
            var required = fileOnly ? DocumentFields : references ? ReferenceFields : SymbolFields;
            if (args == null) throw new ArgumentException("Required arguments are " + string.Join(", ", required) + ".");
            foreach (var key in args.Keys)
                if (key != "project" && (references || key != "language") && !required.Contains(key))
                    throw new ArgumentException("Unexpected search argument '" + key + "'.");

            string Text(string key)
            {
                if (!args.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
                    throw new ArgumentException(key + " must be a non-empty single-line value.");
                return value;
            }
            int Position(string key)
            {
                if (!int.TryParse(Text(key), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 1)
                    throw new ArgumentException(key + " must be a positive 1-based integer.");
                return value;
            }

            var query = new SearchQuery();
            if (args.ContainsKey("project")) query.Project = Text("project");
            if (references)
            {
                query.File = Text("file");
                query.Cpp = NativeExtensions.Contains(Path.GetExtension(query.File));
                if (!fileOnly)
                {
                    query.Line = Position("line");
                    query.Column = Position("column");
                }
            }
            else
            {
                query.Name = Text("name");
                if (args.ContainsKey("language"))
                {
                    var language = Text("language");
                    if (language != "cpp" && language != "managed")
                        throw new ArgumentException("language must be managed or cpp.");
                    query.Cpp = language == "cpp";
                }
                if (query.Name.Any(char.IsWhiteSpace) || query.Name.IndexOfAny(".*?()<>:/\\,".ToCharArray()) >= 0)
                    throw new ArgumentException("name must be an exact short symbol name without a qualifier or signature.");
            }
            return query;
        }

        private static readonly HashSet<string> NativeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".c", ".cpp", ".cxx", ".cc", ".ixx", ".cppm", ".h", ".hpp", ".hh", ".hxx", ".inl" };

        // Resolve only the spelling here. Linked documents may be outside the solution
        // directory. The workspace lookup decides whether this file is searchable.
        public string ResolveFile(string solutionFile)
        {
            if (File == null) return null;
            var path = File.Replace('/', '\\');
            if (string.IsNullOrWhiteSpace(solutionFile) || !Absolute(solutionFile.Replace('/', '\\')))
                throw new ArgumentException("An absolute solution file path is required.");
            const string invalidPath = "file must be a fully qualified or solution-relative document path.";
            if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.IndexOfAny(new[] { '?', '*' }) >= 0 ||
                (Path.IsPathRooted(path) && !Absolute(path)) || path.LastIndexOf(':') > 1)
                throw new ArgumentException(invalidPath);
            var leaf = Path.GetFileName(path);
            if (string.IsNullOrWhiteSpace(leaf) || leaf == "." || leaf == "..")
                throw new ArgumentException(invalidPath);
            try
            {
                return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(solutionFile), path));
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                throw new ArgumentException(invalidPath, ex);
            }
        }

        private static bool Absolute(string path)
        {
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var parts = path.Split('\\');
                return parts.Length >= 5 && parts[2].Length > 0 && parts[3].Length > 0 &&
                       parts[2] != "." && parts[2] != "?";
            }
            return path.Length >= 3 && path[1] == ':' && path[2] == '\\' &&
                   char.ToUpperInvariant(path[0]) >= 'A' && char.ToUpperInvariant(path[0]) <= 'Z';
        }
    }

    internal sealed class SearchHit
    {
        public string project;
        public string language;
        public string file;
        public string kind;
        public string signature;
        public int line;
        public int column;
    }

    internal static class SearchReports
    {
        internal const int Limit = 200;

        public static string Render(bool references, string solutionFile, SearchHit symbol,
                                    IEnumerable<SearchHit> hits, IEnumerable<string> warnings, bool truncated)
        {
            // Keep overloads and linked documents distinct. For duplicate Windows path
            // spellings choose the same representative regardless of discovery order.
            var rows = hits.GroupBy(hit => new
                {
                    hit.project, file = hit.file?.Replace('/', '\\').ToUpperInvariant(),
                    hit.line, hit.column, hit.kind, hit.signature, hit.language
                })
                .OrderBy(group => group.Key.project, StringComparer.Ordinal)
                .ThenBy(group => group.Key.file, StringComparer.Ordinal)
                .ThenBy(group => group.Key.line).ThenBy(group => group.Key.column)
                .ThenBy(group => group.Key.kind, StringComparer.Ordinal)
                .ThenBy(group => group.Key.signature, StringComparer.Ordinal)
                .ThenBy(group => group.Key.language, StringComparer.Ordinal)
                .Take(Limit + 1)
                .Select(group => group.OrderBy(hit => hit.file, StringComparer.Ordinal).First())
                .ToList();
            if (rows.Count > Limit)
            {
                rows.RemoveAt(Limit);
                truncated = true;
            }

            var notes = (warnings ?? Enumerable.Empty<string>()).Where(note => !string.IsNullOrWhiteSpace(note))
                .Distinct(StringComparer.Ordinal).OrderBy(note => note, StringComparer.Ordinal).ToArray();
            var serializer = new JavaScriptSerializer();
            if (references)
                return serializer.Serialize(new { solution = solutionFile, symbol, references = rows, warnings = notes, truncated });
            return serializer.Serialize(new { solution = solutionFile, symbols = rows, warnings = notes, truncated });
        }
    }
}
