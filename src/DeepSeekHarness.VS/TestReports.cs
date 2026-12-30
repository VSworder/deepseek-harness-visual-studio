using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;

namespace DeepSeekHarness.VS
{
    // The public fields are the job's JSON result. Keep raw TRX and unbounded
    // console text out of the in-memory job history.
    internal sealed class TestReports
    {
        internal const int FailureLimit = 20;
        private const int FileLimit = 128, MaxBytes = 16 * 1024 * 1024;
        private static readonly string[] RunErrors = { "error", "timeout", "aborted", "passedButRunAborted",
                                                       "notRunnable", "disconnected", "inProgress", "pending" };
        public string solution, output = "";
        public int? exitCode;
        public int reports;
        public long total, passed, failed, skipped, other;
        public bool truncated, outputTruncated;
        public readonly List<object> failures = new List<object>();
        public readonly List<string> warnings = new List<string>();

        internal bool Succeeded => exitCode == 0 && passed > 0 && failed == 0 && other == 0 &&
                                   failures.Count == 0 && warnings.Count == 0;

        internal void Read(string directory, CancellationToken token)
        {
            var root = new DirectoryInfo(directory);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Invalid results directory.");
            var files = root.EnumerateFiles("*.trx")
                .Where(f => string.Equals(f.Extension, ".trx", StringComparison.OrdinalIgnoreCase))
                .Take(FileLimit + 1).OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
            if (files.Length > FileLimit)
            {
                warnings.Add("Too many TRX reports. Counts are partial.");
                truncated = true;
            }
            long budget = 128L * 1024 * 1024;
            foreach (var file in files.Take(FileLimit))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        file.Length > MaxBytes || (budget -= file.Length) < 0)
                        throw new InvalidDataException("Oversized or linked TRX report.");
                    using var stream = file.OpenRead();
                    using var reader = XmlReader.Create(stream, new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxBytes
                    });
                    Add(XElement.Load(reader), token);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                           ex is XmlException || ex is InvalidDataException)
                {
                    Warn("Cannot read " + file.Name + ". Counts are partial. " + ex.Message);
                }
            }
            if (reports == 0) Warn("No usable TRX reports. Check the command output, SDK and test adapter.");
            else if (passed + failed + other == 0) Warn("No tests executed.");
        }

        private void Add(XElement run, CancellationToken token)
        {
            var ns = run.Name.Namespace;
            var summary = run.Element(ns + "ResultSummary");
            var counters = summary?.Element(ns + "Counters");
            var results = run.Element(ns + "Results");
            if (run.Name.LocalName != "TestRun" || counters == null)
                throw new InvalidDataException("Missing TestRun or result counters.");
            int Count(string key)
            {
                if (int.TryParse((string)counters.Attribute(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    return n;
                throw new InvalidDataException("Invalid counter " + key + ".");
            }

            int count = Count("total"), executed = Count("executed"), pass = Count("passed"), fail = Count("failed");
            if (executed > count || pass > executed || fail > executed - pass ||
                (count > 0 && results?.Descendants(ns + "UnitTestResult").Any() != true))
                throw new InvalidDataException("Inconsistent result counters or missing test cases.");
            foreach (var key in RunErrors)
                if (counters.Attribute(key) != null && Count(key) > 0)
                    Warn("TRX reports " + key + " test outcomes.");
            reports++;
            total += count;
            passed += pass;
            failed += fail;
            skipped += count - executed; // Some VSTest versions emit notExecuted=0 even for skipped tests.
            other += executed - pass - fail;
            var status = (string)summary.Attribute("outcome");
            if (status != "Completed" && status != "Passed" && !(status == "Failed" && fail > 0))
                Warn("TRX run outcome: " + (status ?? "unknown") + ". " + (string)summary.Descendants(ns + "Text").FirstOrDefault());
            if (results == null) return;

            // Scope the definition lookup to one report. The same test ID may be
            // run by multiple projects or target frameworks in the same solution.
            var methods = new Dictionary<string, XElement>();
            foreach (var definition in run.Element(ns + "TestDefinitions")?.Elements(ns + "UnitTest") ?? Enumerable.Empty<XElement>())
                if (definition.Attribute("id") != null)
                    methods[(string)definition.Attribute("id")] = definition.Element(ns + "TestMethod");
            foreach (var row in results.Descendants(ns + "UnitTestResult"))
            {
                token.ThrowIfCancellationRequested();
                var outcome = (string)row.Attribute("outcome");
                if (outcome == "Passed" || outcome == "NotExecuted" ||
                    row.Element(ns + "InnerResults")?.Elements(ns + "UnitTestResult").Any() == true) continue;
                if (failures.Count == FailureLimit) { truncated = true; break; }
                methods.TryGetValue((string)row.Attribute("testId") ?? "", out var method);
                var error = row.Element(ns + "Output")?.Element(ns + "ErrorInfo");
                failures.Add(new
                {
                    name = Clip((string)row.Attribute("testName"), 512),
                    className = Clip((string)method?.Attribute("className"), 512),
                    assembly = Clip((string)method?.Attribute("codeBase"), 512),
                    outcome = Clip(outcome, 64),
                    message = Clip((string)error?.Element(ns + "Message"), 1536),
                    stackTrace = Clip((string)error?.Element(ns + "StackTrace"), 3072)
                });
            }
        }

        private void Warn(string text)
        {
            if (warnings.Count < 8) warnings.Add(Clip(text, 512));
            else truncated = true;
        }

        private string Clip(string text, int max)
        {
            if (text == null || text.Length <= max) return text;
            truncated = true;
            return text.Substring(0, char.IsHighSurrogate(text[max - 1]) ? max - 1 : max);
        }
    }
}
