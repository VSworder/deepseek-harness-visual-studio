using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Web.Script.Serialization;
using Json = System.Collections.Generic.Dictionary<string, object>;

namespace DeepSeekHarness.VS
{
    // Only project-relative restore metadata is read. Never forward raw restore
    // messages, source URLs, package cache paths or arbitrary JSON subtrees.
    internal sealed class NuGetReport
    {
        internal const int MaxBytes = 8 * 1024 * 1024;
        private const int MaxTargets = 32, MaxPackages = 500, MaxEdges = 1000, MaxIssues = 100;
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private readonly SortedSet<string> _warnings = new SortedSet<string>(StringComparer.Ordinal)
        {
            "Last restore snapshot. It can be stale after changes to projects, imported properties, package sources or unsaved files."
        };
        private readonly List<object> _conflicts = new List<object>();
        private readonly List<object> _issues = new List<object>();
        private readonly List<object> _targets = new List<object>();
        private int _packages, _edges;
        private bool _truncated;
        private MethodInfo _version, _range, _satisfies;

        private static InvalidOperationException Invalid() =>
            new InvalidOperationException("Invalid or unsupported NuGet project.assets.json. Restore the selected project and retry.");

        private static Json Object(object value) => value as Json ?? throw Invalid();
        private static Json Map(Json value, string key, bool optional = false) =>
            value.TryGetValue(key, out var found) ? Object(found) : optional ? new Json() : throw Invalid();
        private static string Text(Json value, string key) =>
            value.TryGetValue(key, out var item) ? item as string : null;

        private NuGetReport(string ide)
        {
            // VS 17 and 18 ship different NuGet versions. Resolve only the
            // installed host assembly, never a DLL from the project or cache.
            try
            {
                var dll = Path.Combine(ide, @"CommonExtensions\Microsoft\NuGet\NuGet.Versioning.dll");
                var assembly = Assembly.LoadFrom(dll);
                var version = assembly.GetType("NuGet.Versioning.NuGetVersion", true);
                var range = assembly.GetType("NuGet.Versioning.VersionRange", true);
                _version = version.GetMethod("Parse", new[] { typeof(string) });
                _range = range.GetMethod("Parse", new[] { typeof(string) });
                _satisfies = range.GetMethod("Satisfies", new[] { version });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is BadImageFormatException || ex is TypeLoadException || ex is AmbiguousMatchException)
            {
                _satisfies = null;
            }
            if (_range == null || _version == null || _satisfies == null)
                _warnings.Add("The host NuGet versioning service is unavailable. Version range comparisons were skipped.");
        }

        // A literal NuGet request such as 1.2.3 expresses a minimum, not
        // equality. Different requests or different TFMs alone are not conflicts.
        private void Compare(string target, string by, string id, string requested, string resolved)
        {
            if (string.IsNullOrEmpty(requested) || resolved == null || _range == null || _version == null || _satisfies == null)
                return;
            try
            {
                var constraint = _range.Invoke(null, new object[] { requested });
                var version = _version.Invoke(null, new object[] { resolved });
                if ((bool)_satisfies.Invoke(constraint, new[] { version })) return;
                if (_conflicts.Count == MaxIssues) { _truncated = true; return; }
                _conflicts.Add(new { target, by, id, requested, resolved });
            }
            catch (TargetInvocationException)
            {
                _warnings.Add("Some NuGet version ranges or resolved versions could not be checked.");
            }
        }

        private static string Token(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 256 || text.Any(char.IsControl))
                throw Invalid();
            return text;
        }

        private static string TargetKey(string text)
        {
            // Keys can be a TFM or a long framework name, optionally with
            // one RID. Do not reflect arbitrary paths or URLs into a report.
            if (Token(text).Any(c => !char.IsLetterOrDigit(c) && ".-+_,= /".IndexOf(c) < 0) ||
                text.Count(c => c == '/') > 1 || text.Split('/').Any(string.IsNullOrWhiteSpace))
                throw Invalid();
            return text;
        }

        private static string PackageId(string text)
        {
            if (Token(text).Any(c => !char.IsLetterOrDigit(c) && "_.-".IndexOf(c) < 0)) throw Invalid();
            return text;
        }

        private static string VersionText(string text)
        {
            if (Token(text).Any(c => !char.IsLetterOrDigit(c) && ".-+*,[]() ".IndexOf(c) < 0)) throw Invalid();
            return text;
        }

        private static string ShortName(string key)
        {
            if (!key.Contains(",Version=")) return key;
            var framework = new FrameworkName(key);
            var v = framework.Version;
            var prefix = v.Major + "." + v.Minor;
            switch (framework.Identifier)
            {
                case ".NETCoreApp": return (v.Major >= 5 ? "net" : "netcoreapp") + prefix;
                case ".NETStandard": return "netstandard" + prefix;
                case ".NETFramework": return "net" + v.Major + v.Minor + (v.Build > 0 ? v.Build.ToString() : "");
                default: return key;
            }
        }

        private void Analyze(string target, Json entries, Json frameworks, CancellationToken token)
        {
            var key = target.Split('/')[0];
            var scope = frameworks.Where(p => Names.Equals(p.Key, key) ||
                Names.Equals(Text(Object(p.Value), "targetAlias"), key) ||
                Names.Equals(p.Key, ShortName(key))).Take(2).ToArray();
            if (scope.Length != 1) throw Invalid();
            var direct = new Dictionary<string, string>(Names);
            foreach (var pair in Map(Object(scope[0].Value), "dependencies", true))
            {
                token.ThrowIfCancellationRequested();
                var dep = Object(pair.Value);
                if (!Names.Equals(Text(dep, "target"), "Package")) continue;
                direct.Add(PackageId(pair.Key), VersionText(Text(dep, "version")));
            }

            var versions = new Dictionary<string, string>(Names);
            var projects = new HashSet<string>(Names);
            var packages = new List<object>();
            var constraints = new List<object>();
            foreach (var pair in entries)
            {
                token.ThrowIfCancellationRequested();
                var entry = Object(pair.Value);
                if (Names.Equals(Text(entry, "type"), "project"))
                {
                    projects.Add(pair.Key.Split('/')[0]);
                    continue;
                }
                if (!Names.Equals(Text(entry, "type"), "package")) continue;
                var parts = pair.Key.Split('/');
                if (parts.Length != 2) throw Invalid();
                var id = PackageId(parts[0]);
                var version = VersionText(parts[1]);
                versions.Add(id, version);
                var isDirect = direct.TryGetValue(id, out var requested);
                if (_packages == MaxPackages) { _truncated = true; continue; }
                _packages++;
                packages.Add(new { id, version, direct = isDirect, requested });
                if (isDirect) Compare(target, "project", id, requested, version);
            }
            foreach (var pair in direct)
            {
                if (versions.ContainsKey(pair.Key)) continue;
                _warnings.Add("Some direct dependencies have no resolved package in a selected target.");
                if (_packages == MaxPackages) { _truncated = true; break; }
                _packages++;
                packages.Add(new { id = pair.Key, version = (string)null, direct = true, requested = pair.Value });
            }
            foreach (var pair in entries)
            {
                token.ThrowIfCancellationRequested();
                var entry = Object(pair.Value);
                var kind = Text(entry, "type");
                if (!Names.Equals(kind, "package") && !Names.Equals(kind, "project")) continue;
                foreach (var dependency in Map(entry, "dependencies", true))
                {
                    token.ThrowIfCancellationRequested();
                    if (_edges == MaxEdges) { _truncated = true; break; }
                    // Project references are separate from NuGet packages.
                    if (!versions.TryGetValue(dependency.Key, out var resolved))
                    {
                        if (!projects.Contains(dependency.Key))
                            _warnings.Add("Some dependency edges lack a resolved package or project in a selected target.");
                        continue;
                    }
                    string by = PackageId(pair.Key.Split('/')[0]);
                    string id = PackageId(dependency.Key);
                    var requested = VersionText(dependency.Value as string);
                    constraints.Add(new { by, id, requested, resolved });
                    Compare(target, by, id, requested, resolved);
                    _edges++;
                }
            }
            _targets.Add(new { target, packages, constraints });
        }

        private void ReadIssues(Json root)
        {
            if (!root.TryGetValue("logs", out var data)) return;
            if (!(data is object[] logs)) throw Invalid();
            foreach (var value in logs)
            {
                var log = Object(value);
                string code = Text(log, "code"), level = Text(log, "level");
                if (code == null || code.Length != 6 || !code.StartsWith("NU", StringComparison.Ordinal) ||
                    !code.Skip(2).All(char.IsDigit)) continue;
                if (_issues.Count == MaxIssues) { _truncated = true; break; }
                _issues.Add(new
                {
                    code, level = level == "Error" || level == "Warning" ? level : "Other",
                    versionConflict = code == "NU1107" || code == "NU1605" || code == "NU1608"
                });
            }
            if (_issues.Count > 0) _warnings.Add("NuGet reported project-wide restore issues. Check the original restore output.");
        }

        internal static string Read(string json, string solution, string project, string projectPath, string target,
            string ide, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var report = new NuGetReport(ide);
            try
            {
                var parser = new JavaScriptSerializer { MaxJsonLength = MaxBytes, RecursionLimit = 48 };
                Json root;
                try { root = Object(parser.DeserializeObject(json)); }
                catch (InvalidOperationException) { throw Invalid(); }
                var metadata = Map(root, "project");
                var restore = Map(metadata, "restore");
                if (!Names.Equals(Text(restore, "projectPath"), projectPath))
                    throw new InvalidOperationException("NuGet assets belong to a different project or lack an owner. Restore the selected project.");
                if (!Names.Equals(Text(restore, "projectStyle"), "PackageReference")) throw Invalid();
                var frameworks = Map(metadata, "frameworks");
                var targets = Map(root, "targets");
                if (targets.Count == 0) throw Invalid();
                var keys = targets.Keys.Select(TargetKey).OrderBy(k => k, StringComparer.Ordinal).ToArray();
                var selected = keys.Where(k => target == null || k == target).Take(MaxTargets).ToArray();
                if (target == null && selected.Length < keys.Length) report._truncated = true;
                if (selected.Length == 0) throw new InvalidOperationException("Unknown NuGet target. Choose an exact key from availableTargets.");
                foreach (var key in selected) report.Analyze(key, Object(targets[key]), frameworks, token);
                report.ReadIssues(root);
                if (keys.Length > 200) report._truncated = true;
                if (report._truncated)
                    report._warnings.Add("Partial report. Limits are 200 target keys, 32 targets, 500 packages, 1000 edges and 100 rows per issue list.");
                token.ThrowIfCancellationRequested();
                return new JavaScriptSerializer().Serialize(new
                {
                    solution, project, source = "obj/project.assets.json", availableTargets = keys.Take(200),
                    targets = report._targets, conflicts = report._conflicts, restoreIssues = report._issues,
                    truncated = report._truncated, warnings = report._warnings
                });
            }
            catch (Exception ex) when (ex is ArgumentException || ex is FormatException || ex is OverflowException)
            {
                throw Invalid();
            }
        }
    }
}
