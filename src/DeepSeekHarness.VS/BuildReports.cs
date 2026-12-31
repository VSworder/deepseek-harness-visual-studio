using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DeepSeekHarness.VS
{
    // Build events are solution-wide. A Begin nested in our Start call identifies
    // a run. A delayed Begin needs the same fresh build ID seen on return.
    internal sealed class BuildObservation
    {
        private bool _starting;
        private int? _before;
        private int? _beganWith;
        private int? _id;
        private readonly ProjectBuild _scope;
        private readonly List<ProjectEvent> _observed = new List<ProjectEvent>();
        private bool _verified = true;

        private sealed class ProjectEvent
        {
            internal ProjectBuild.Entry Entry;
            public string project => Entry.UniqueName;
            public string configuration => Entry.Configuration;
            public bool inScope, completed, cancelled;
            public bool? succeeded;
        }

        public BuildObservation(ProjectBuild scope = null) { _scope = scope; }

        public bool Began { get; private set; }
        public bool Lost { get; private set; }
        public bool Completed { get; private set; }
        public bool Cancelled { get; private set; }
        public bool Succeeded { get; private set; }
        public bool Modified { get; private set; }
        public bool ProjectObserved { get; private set; }
        public bool BuildFailed { get; private set; }
        public bool Pending => !Lost && !Completed;
        public bool CancelSent;
        public bool CancelObserved;
        public int FailedCount;
        public readonly HashSet<string> FailedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Warnings = new List<string>();

        public void Start(int? before)
        {
            _before = before;
            _starting = true;
        }

        public void Begin(int? id)
        {
            if (!Pending) return;
            if (Began || (!_starting && (!_id.HasValue || _id != id)))
            {
                Lost = true;
                return;
            }
            _beganWith = id;
            Began = true;
        }

        public void Accepted(int? after)
        {
            _starting = false;
            if (!Pending) return;
            // BuildId is an opaque signed int. Both 17.14 and 18.13 use
            // negative IDs for live builds and return zero while idle.
            if (after.HasValue && after != 0 && _before.HasValue && after != _before) _id = after;
            if (!Began && !_id.HasValue) Lost = true;
            if (_beganWith.HasValue && _beganWith != 0 && _beganWith != _before && _id.HasValue && _beganWith != _id)
                Lost = true;
        }

        public bool CanCancel(int? current) => Pending && Began && !_starting && _id.HasValue &&
            _id == current && !CancelObserved && !CancelSent;

        // Track Begin as well as Done. Even an unexpected project that never
        // completes must invalidate a scoped result.
        public void ObserveProject(ProjectBuild.Entry entry, bool? success, bool cancelled)
        {
            if (_scope == null || !Pending || !Began) return;
            var target = _scope.Target.Matches(entry);
            var row = _observed.FirstOrDefault(e => e.Entry.Matches(entry));
            if (row == null)
            {
                if (_observed.Count >= IdeReports.MaxProjects)
                {
                    Unverified("Too many observed build configurations. The project list was truncated.");
                    return;
                }
                row = new ProjectEvent { Entry = entry, inScope = target || _scope.Dependencies.Any(d => d.Matches(entry)) };
                _observed.Add(row);
                if (!row.inScope)
                    Unverified("VS reported a project or configuration outside the approved scope. Check observedProjects.");
            }
            if (!success.HasValue) return;
            row.completed = true;
            row.cancelled |= cancelled;
            row.succeeded = (row.succeeded ?? true) && success.Value && !cancelled;
            ProjectObserved |= target;
            Cancelled |= cancelled;
            CancelObserved |= cancelled;
        }

        public void Unverified(string warning)
        {
            if (_scope == null || !Pending || !Began) return;
            _verified = false;
            if (!Warnings.Contains(warning) && Warnings.Count < 20) Warnings.Add(warning);
        }

        public void Done(bool success, bool modified, bool cancelled)
        {
            if (!Pending) return;
            if (!Began) { Lost = true; return; }
            Completed = true;
            Cancelled |= cancelled;
            BuildFailed = !success || FailedCount > 0 || _observed.Any(e => e.succeeded == false);
            if (_scope != null && !ProjectObserved && !Cancelled)
                Warnings.Add("No completion event for the approved target configuration. It may be up to date, skipped or blocked by a dependency. Verify the build output.");
            Succeeded = !BuildFailed && !Cancelled && (_scope == null || (_verified && ProjectObserved));
            Modified = modified;
        }

        public object Report(string solution, string configuration, bool cancellationRequested,
                             object errorList, object outputDiagnostics, object jobDiagnostics = null)
        {
            if (Lost) Warnings.Add("Cannot identify this request's Visual Studio build. Ignored unrelated events.");
            if (!Completed) Warnings.Add("Build completion is unconfirmed. The build may still be running in Visual Studio.");
            if (errorList != null)
                Warnings.Add("The Error List snapshot reflects IDE filters and may include unrelated or delayed diagnostics.");
            return new
            {
                solution, configuration, source = "Visual Studio solution build events", completed = Completed,
                project = _scope?.Target.UniqueName, projectPath = _scope?.Target.File,
                projectConfiguration = _scope?.Target.Configuration,
                dependencies = _scope?.Dependencies.Select(e => e.UniqueName).ToArray(),
                observedProjects = _scope == null ? null : _observed,
                projectObserved = _scope == null ? (bool?)null : ProjectObserved,
                succeeded = Completed ? Succeeded : (bool?)null, modified = Completed ? Modified : (bool?)null,
                cancelled = Cancelled, cancellationRequested, cancellationSent = CancelSent,
                mayStillBeRunning = !Completed, failedProjectCount = FailedCount,
                failedProjects = FailedProjects, jobDiagnostics, outputDiagnostics, errorList, warnings = Warnings
            };
        }
    }

    internal static class BuildReports
    {
        private static readonly Regex Header = Pattern(
            @"^\s*(?<slot>\d+)>-+.*?(?:Project|项目)\s*[:：]\s*(?<name>.+?)[,，]\s*(?:Configuration|配置)\s*[:：]");
        private static readonly Regex Error = Pattern(
            @"^\s*(?:(?<slot>\d+)>)?\s*(?:(?<origin>.*?)\s*[:：]\s*)?(?:(?<warning>warning|警告)|fatal\s+error|error|致命错误|错误)\s+(?<code>[A-Z][A-Z0-9_]*\d)\s*[:：]\s*(?<message>.*)$");
        private static readonly Regex Location = Pattern(
            @"^(?<file>.+)\((?<line>\d+)(?:,(?<column>\d+))?(?:,\d+,\d+)?\)$");

        private static Regex Pattern(string expression) => new Regex(expression,
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

        private static int? Positive(string value) =>
            int.TryParse(value, out var number) && number > 0 ? number : (int?)null;

        // This is supplementary evidence only. The pane can be cleared, truncated,
        // localized, or written by other components. Never infer success from it.
        public static object Output(string tail)
        {
            var diagnostics = Parse(tail, false, out var truncated);
            return new
            {
                source = "Visual Studio Build output tail (best effort, may omit errors or include earlier builds)",
                diagnostics, truncated
            };
        }

        // Compare samples from inside one owned build. Never attribute the
        // entire error list or a previous output tail to the new job. VS may
        // append, clear its pane or evict the start of a long build.
        public static object ForJob(string before, string after)
        {
            string status = "unavailable", delta = "";
            bool incomplete = false;
            if (before != null && after != null)
            {
                if (after == before) status = "unchanged";
                else if (after.StartsWith(before, StringComparison.Ordinal))
                {
                    status = "appended";
                    delta = after.Substring(before.Length);
                    if (before.Length > 0 && !before.EndsWith("\n", StringComparison.Ordinal))
                    {
                        incomplete = true;
                        int newline = delta.IndexOf('\n');
                        delta = newline < 0 ? "" : delta.Substring(newline + 1);
                    }
                }
                else
                {
                    // When the buffer is replaced we can only prove a change
                    // for lines absent from the baseline. Repeated diagnostics
                    // are deliberately not assigned to the new job.
                    status = "replaced";
                    var previous = new HashSet<string>(before.Split('\n').Select(s => s.TrimEnd('\r')), StringComparer.Ordinal);
                    delta = string.Join("\n", after.Split('\n').Where(s => Header.IsMatch(s) || !previous.Contains(s.TrimEnd('\r'))));
                    incomplete = true;
                }
                if (after.Length > 32768 || before.Length > 32768)
                {
                    // The older portion is unknown. Do not treat an arbitrary
                    // overlapping tail as a fresh job.
                    status = "unverified";
                    delta = "";
                }
            }
            var diagnostics = Parse(delta, true, out var truncated);
            return new
            {
                source = "VS Build pane changes during this job", status, diagnostics,
                truncated = truncated || incomplete || status == "unverified",
                warning = "Best effort. A replaced pane omits repeated lines. Delayed, localized or concurrent output may be missing or unrelated. Use build events for success."
            };
        }

        private static List<Diagnostic> Parse(string tail, bool includeWarnings, out bool truncated)
        {
            var slots = new Dictionary<string, string>();
            var diagnostics = new List<Diagnostic>();
            truncated = false;
            foreach (var line in tail.Split('\n'))
            {
                var header = Header.Match(line);
                if (header.Success)
                {
                    slots[header.Groups["slot"].Value] = header.Groups["name"].Value.Trim();
                    continue;
                }
                var error = Error.Match(line);
                if (!error.Success || (!includeWarnings && error.Groups["warning"].Success)) continue;
                if (diagnostics.Count == IdeReports.MaxDiagnostics) { truncated = true; break; }
                var origin = error.Groups["origin"].Value.Trim();
                var location = Location.Match(origin);
                slots.TryGetValue(error.Groups["slot"].Value, out var project);
                diagnostics.Add(new Diagnostic
                {
                    project = project, severity = error.Groups["warning"].Success ? "warning" : "error", code = error.Groups["code"].Value,
                    message = error.Groups["message"].Value.Trim(),
                    file = location.Success ? location.Groups["file"].Value :
                        origin.Contains("\\") || origin.Contains("/") ? origin : null,
                    line = Positive(location.Groups["line"].Value),
                    column = Positive(location.Groups["column"].Value)
                });
            }
            return diagnostics;
        }
    }
}
