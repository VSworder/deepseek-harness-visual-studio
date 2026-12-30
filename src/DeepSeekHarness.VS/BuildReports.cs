using System;
using System.Collections.Generic;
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

        public bool Began { get; private set; }
        public bool Lost { get; private set; }
        public bool Completed { get; private set; }
        public bool Cancelled { get; private set; }
        public bool Succeeded { get; private set; }
        public bool Modified { get; private set; }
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

        public void Done(bool success, bool modified, bool cancelled)
        {
            if (!Pending) return;
            if (!Began) { Lost = true; return; }
            Completed = true;
            Cancelled = cancelled;
            Succeeded = success && !cancelled && FailedCount == 0;
            Modified = modified;
        }

        public object Report(string solution, string configuration, bool cancellationRequested,
                             object errorList, object outputDiagnostics)
        {
            if (Lost) Warnings.Add("Cannot identify this request's Visual Studio build. Ignored unrelated events.");
            if (!Completed) Warnings.Add("Build completion is unconfirmed. The build may still be running in Visual Studio.");
            if (errorList != null)
                Warnings.Add("The Error List snapshot reflects IDE filters and may include unrelated or delayed diagnostics.");
            return new
            {
                solution, configuration, source = "Visual Studio solution build events", completed = Completed,
                succeeded = Completed ? Succeeded : (bool?)null, modified = Completed ? Modified : (bool?)null,
                cancelled = Cancelled, cancellationRequested, cancellationSent = CancelSent,
                mayStillBeRunning = !Completed, failedProjectCount = FailedCount,
                failedProjects = FailedProjects, outputDiagnostics, errorList, warnings = Warnings
            };
        }
    }

    internal static class BuildReports
    {
        private static readonly Regex Header = Pattern(
            @"^\s*(?<slot>\d+)>-+.*?(?:Project|项目)\s*[:：]\s*(?<name>.+?)[,，]\s*(?:Configuration|配置)\s*[:：]");
        private static readonly Regex Error = Pattern(
            @"^\s*(?:(?<slot>\d+)>)?\s*(?:(?<origin>.*?)\s*[:：]\s*)?(?:fatal\s+error|error|致命错误|错误)\s+(?<code>[A-Z][A-Z0-9_]*\d)\s*[:：]\s*(?<message>.*)$");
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
            var slots = new Dictionary<string, string>();
            var diagnostics = new List<Diagnostic>();
            var truncated = false;
            foreach (var line in tail.Split('\n'))
            {
                var header = Header.Match(line);
                if (header.Success)
                {
                    slots[header.Groups["slot"].Value] = header.Groups["name"].Value.Trim();
                    continue;
                }
                var error = Error.Match(line);
                if (!error.Success) continue;
                if (diagnostics.Count == IdeReports.MaxDiagnostics) { truncated = true; break; }
                var origin = error.Groups["origin"].Value.Trim();
                var location = Location.Match(origin);
                slots.TryGetValue(error.Groups["slot"].Value, out var project);
                diagnostics.Add(new Diagnostic
                {
                    project = project, severity = "error", code = error.Groups["code"].Value,
                    message = error.Groups["message"].Value.Trim(),
                    file = location.Success ? location.Groups["file"].Value :
                        origin.Contains("\\") || origin.Contains("/") ? origin : null,
                    line = Positive(location.Groups["line"].Value),
                    column = Positive(location.Groups["column"].Value)
                });
            }
            return new
            {
                source = "Visual Studio Build output tail (best effort, may omit errors or include earlier builds)",
                diagnostics, truncated
            };
        }
    }
}
