using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace DeepSeekHarness.VS
{
    // Only plain data crosses this boundary. In particular, never serialize COM
    // objects, which would run arbitrary property getters on the IDE thread.
    internal sealed class ProjectInfo
    {
        public string name;
        public string path;
        public string uniqueName;
        public string[] targetFrameworks;
        public string[] references;
    }

    internal sealed class Diagnostic
    {
        public string file;
        public int? line;
        public int? column;
        public string severity;
        public string code;
        public string message;
        public string project;
    }

    internal static class IdeReports
    {
        internal const int MaxProjects = 200;
        internal const int MaxReferences = 100;
        internal const int MaxDiagnostics = 200;

        public static string[] Frameworks(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var items = value.Split(';').Select(item => item.Trim()).Where(item => item.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            return items.Length == 0 ? null : items;
        }

        public static string[] StartupProjects(object value)
        {
            // DTE exposes a VARIANT: a scalar or a SAFEARRAY, sometimes one-based.
            if (value == null) return new string[0];
            if (value is string name) return name.Length == 0 ? new string[0] : new[] { name };
            if (value is Array items) return items.Cast<string>().Where(s => !string.IsNullOrEmpty(s)).ToArray();
            throw new InvalidOperationException("Unexpected Visual Studio startup project format.");
        }

        public static string Solution(string solution, string configuration, string platform,
                                      string[] startupProjects, IEnumerable<ProjectInfo> projects,
                                      List<string> warnings)
        {
            var rows = projects.Take(MaxProjects + 1).ToList();
            var truncated = rows.Count > MaxProjects;
            if (truncated) rows.RemoveAt(MaxProjects);
            return new JavaScriptSerializer().Serialize(new
            {
                solution, configuration, platform, startupProjects, projects = rows, truncated, warnings
            });
        }

        // StandardTableKeyNames.Line and Column use zero-based coordinates. A
        // provider can omit either field, or use -1 to indicate no location.
        public static int? Position(object value)
        {
            return value is int index && index >= 0 && index < int.MaxValue ? index + 1 : (int?)null;
        }

        public static string Severity(object value)
        {
            // Visual Studio __VSERRORCATEGORY, boxed as either the enum or Int32.
            switch (value?.ToString())
            {
                case "EC_ERROR":   case "0": return "error";
                case "EC_WARNING": case "1": return "warning";
                case "EC_MESSAGE": case "2": return "message";
                default: return null;
            }
        }

        private static string ResolveFile(string path, string solution)
        {
            path = path.Replace('/', '\\');
            if (Path.IsPathRooted(path))
            {
                if (!path.StartsWith(@"\\", StringComparison.Ordinal) &&
                    (path.Length < 3 || path[1] != ':' || path[2] != '\\'))
                    throw new ArgumentException("Use a fully qualified or solution-relative file path.");
                return Path.GetFullPath(path);
            }
            return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(solution), path));
        }

        public static string Errors(string solution, IReadOnlyDictionary<string, string> arguments,
                                    IEnumerable<Diagnostic> entries)
        {
            string filter = null;
            if (arguments != null && arguments.TryGetValue("file", out var file))
            {
                if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException("file must be a non-empty path.");
                filter = ResolveFile(file, solution);
            }

            var diagnostics = new List<Diagnostic>();
            var warnings = new HashSet<string>();
            var truncated = false;
            foreach (var row in entries)
            {
                if (filter != null)
                {
                    if (string.IsNullOrWhiteSpace(row.file)) continue;
                    try
                    {
                        if (!string.Equals(filter, ResolveFile(row.file, solution), StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                    {
                        warnings.Add("Skipped an Error List entry with an invalid file path.");
                        continue;
                    }
                }

                if (diagnostics.Count == MaxDiagnostics) { truncated = true; break; }
                if (row.severity == null || row.message == null)
                    warnings.Add("Some providers omitted severity or message.");
                diagnostics.Add(row);
            }
            return new JavaScriptSerializer().Serialize(new
            {
                source = "Visual Studio Error List (current filters)", solution, file = filter,
                diagnostics, truncated, warnings
            });
        }
    }
}
