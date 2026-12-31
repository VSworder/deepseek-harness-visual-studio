using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace DeepSeekHarness.VS
{
    // One history per solution bridge. Only the UI thread invokes get_errors.
    // Keep plain values, never table handles, services or a live filter object.
    internal sealed class DiagnosticSnapshots
    {
        internal const int Capacity = 16;
        internal const int MaxTextChars = 128 * 1024;
        private readonly Queue<Snapshot> _history = new Queue<Snapshot>();

        private sealed class Snapshot
        {
            public readonly string Id = Guid.NewGuid().ToString("N");
            public string Solution, File;
            public object FilterStamp;
            public readonly List<Row> Rows = new List<Row>();
        }

        private sealed class Row
        {
            public Diagnostic Value;
            public object Key;
        }

        public string Report(ErrorListReport view, IReadOnlyDictionary<string, string> arguments, object filterStamp)
        {
            Snapshot previous = null;
            if (arguments != null && arguments.TryGetValue("since", out var since))
            {
                previous = _history.FirstOrDefault(item => item.Id == since);
                if (previous == null)
                    throw new ArgumentException("Unknown or expired since snapshotId. Call get_errors without since for a new baseline.");
                if (!string.Equals(previous.Solution, view.solution, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(previous.File, view.file, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Use the same solution and file scope as the since snapshot, or omit since.");
            }

            var current = Capture(view, filterStamp, out var reason);
            if (current == null) view.warnings.Add(reason);
            object delta = null;
            if (previous != null)
            {
                if (current != null && !Equals(previous.FilterStamp, current.FilterStamp))
                    reason = "The Error List filters changed. Use the returned snapshotId as a new baseline.";

                if (reason != null)
                    delta = new { since = previous.Id, status = "unavailable", reason };
                else
                {
                    delta = Compare(previous, current);
                    view.warnings.Add("Resolved means no longer visible at the same location. Edits, filters and analysis refreshes can change rows without fixing the issue.");
                }
            }

            // Do not repeat the unchanged rows on incremental calls. If the
            // comparison is unavailable, show the actual current view instead.
            var json = new JavaScriptSerializer().Serialize(new
            {
                view.source, view.solution, view.file, snapshotId = current?.Id,
                diagnostics = previous != null && reason == null ? null : view.diagnostics,
                delta, view.truncated, view.warnings
            });
            if (current != null)
            {
                if (_history.Count == Capacity) _history.Dequeue();
                _history.Enqueue(current);
            }
            return json;
        }

        private static Snapshot Capture(ErrorListReport view, object filterStamp, out string reason)
        {
            if (view.truncated || view.warnings.Count != 0)
            {
                reason = "Incomplete Error List. No snapshot was saved. Narrow the file scope or retry after the list refreshes.";
                return null;
            }

            var result = new Snapshot { Solution = view.solution, File = view.file, FilterStamp = filterStamp };
            long chars = view.solution.Length + (view.file?.Length ?? 0);
            foreach (var row in view.diagnostics)
            {
                string file = null;
                if (!string.IsNullOrWhiteSpace(row.file))
                {
                    try { file = IdeReports.ResolveFile(row.file, view.solution).ToUpperInvariant(); }
                    catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                    {
                        reason = "Invalid Error List file path. No snapshot was saved.";
                        return null;
                    }
                }
                chars += (long)(row.file?.Length ?? 0) + (file?.Length ?? 0) + (row.severity?.Length ?? 0)
                    + (row.code?.Length ?? 0) + (row.message?.Length ?? 0) + (row.project?.Length ?? 0);
                if (chars > MaxTextChars)
                {
                    reason = "Error List text exceeds the snapshot limit. Narrow the file scope.";
                    return null;
                }
                result.Rows.Add(new Row
                {
                    Value = row.Copy(),
                    Key = new { file, row.line, row.column, row.severity, row.code, row.message, row.project }
                });
            }
            reason = null;
            return result;
        }

        // Identical diagnostics can occur more than once. Consume one match
        // at a time and keep the display order of each side of the difference.
        private static object Compare(Snapshot previous, Snapshot current)
        {
            var remaining = previous.Rows.GroupBy(row => row.Key)
                .ToDictionary(group => group.Key, group => new Queue<Row>(group));
            var added = new List<Diagnostic>();
            foreach (var row in current.Rows)
            {
                if (remaining.TryGetValue(row.Key, out var matches) && matches.Count > 0)
                    matches.Dequeue();
                else
                    added.Add(row.Value);
            }
            var unmatched = new HashSet<Row>(remaining.Values.SelectMany(queue => queue));
            var resolved = previous.Rows.Where(unmatched.Contains).Select(row => row.Value).ToArray();
            return new
            {
                since = previous.Id, status = "compared", added, resolved,
                unchanged = current.Rows.Count - added.Count
            };
        }
    }
}
