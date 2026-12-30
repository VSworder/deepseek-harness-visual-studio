using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DeepSeekHarness.Bridge;
using DeepSeekHarness.Setup;

namespace DeepSeekHarness.VS
{
    /// <summary>
    /// Answers "is the gate actually armed?" by inspecting the installation rather than
    /// trusting the session.
    /// </summary>
    /// <remarks>
    /// Necessary because the interesting failure is silent: a session whose bridge never
    /// loaded still starts, still runs the agent, and still edits files — it just never
    /// asks. Every check below therefore looks for positive evidence, and the report always
    /// ends with where the log is and what to do next.
    /// </remarks>
    internal sealed class StatusReporter
    {
        private readonly Action<string> _log;

        public StatusReporter(Action<string> log)
        {
            _log = log ?? (_ => { });
        }

        public string BuildReport(int? port, InstallResult install, IEnumerable<KeyValuePair<string, int>> calls)
        {
            var report = new StringBuilder();
            report.AppendLine("DeepSeek Harness for Visual Studio");
            report.AppendLine();
            var available = port.HasValue && File.Exists(BridgeLock.PathFor(BridgeInstaller.HookDirectory, port.Value));
            Line(report, "VS bridge", available ? "listening on 127.0.0.1:" + port : "unavailable or lock missing");
            Line(report, "gate plugin", File.Exists(BridgeInstaller.PluginEntryPath) ? BridgeInstaller.PluginEntryPath : "MISSING");
            Line(report, "bridge patch", File.Exists(BridgeInstaller.HookPatchPath) ? BridgeInstaller.HookPatchPath : "MISSING");
            Line(report, "Start session", install?.CanStartSession == true ? "DSH Web" : "unavailable (check dsh.cmd and patch)");
            Line(report, "Optional TUI", install?.CanStartTuiSession == true ? "available" : "unavailable (Web does not require it)");
            report.AppendLine();
            report.AppendLine("A running DSH session needs the gate plugin loaded to use this bridge.");
            report.AppendLine("Verify a test edit in the native diff before relying on review.");
            report.AppendLine();
            report.AppendLine("Tool calls in this VS instance");
            if (!calls.Any()) report.AppendLine("  No calls yet.");
            foreach (var call in calls.OrderBy(c => c.Key))
                Line(report, call.Key, call.Value.ToString());
            report.AppendLine();
            ReportLogTail(report);
            return report.ToString();
        }

        private void ReportLogTail(StringBuilder report)
        {
            report.AppendLine("Recent log");

            var path = LogPath;
            Line(report, "file", path);

            try
            {
                if (!File.Exists(path))
                {
                    report.AppendLine("  (no log written yet)");
                    report.AppendLine();
                    return;
                }

                // Read with sharing: the package appends to this file while it runs.
                string[] lines;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    var all = new List<string>();
                    string line;
                    while ((line = reader.ReadLine()) != null) all.Add(line);
                    lines = all.ToArray();
                }

                var tail = lines.Length > 20 ? lines.Skip(lines.Length - 20).ToArray() : lines;
                foreach (var line in tail) report.AppendLine("  " + line);
            }
            catch (Exception ex)
            {
                report.AppendLine("  (could not read the log: " + ex.Message + ")");
            }

            report.AppendLine();
        }

        private static void Line(StringBuilder report, string label, string value)
        {
            report.Append("  ");
            report.Append(label.PadRight(16));
            report.Append(value ?? "(null)");
            report.AppendLine();
        }

        /// <summary>Full path of the extension log.</summary>
        internal static string LogPath =>
            Path.Combine(BridgeInstaller.RootDirectory, "vs-extension.log");

        /// <summary>Writes the report to the log, so a bug report carries it.</summary>
        public void LogReport(string report)
        {
            _log("status report requested:");
            foreach (var line in report.Split('\n')) _log("  " + line.TrimEnd('\r'));
        }
    }
}
