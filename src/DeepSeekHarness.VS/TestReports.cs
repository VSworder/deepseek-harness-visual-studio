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
        internal const int CaseLimit = 200;
        private const int FileLimit = 128, MaxBytes = 16 * 1024 * 1024;
        private static readonly string[] RunErrors = { "error", "timeout", "aborted", "passedButRunAborted",
                                                       "notRunnable", "disconnected", "inProgress", "pending" };
        public readonly string runner = "dotnet";
        public TestSelection selection = new TestSelection();
        public string solution, output = "";
        public int? exitCode;
        public int reports;
        public long total, passed, failed, skipped, other;
        public bool truncated, outputTruncated;
        public readonly List<Failure> failures = new List<Failure>();
        public readonly List<string> warnings = new List<string>();

        // The temporary TRX directory is removed when the run ends. Retain a
        // bounded index but don't duplicate it in every get_job response.
        internal readonly List<Case> cases = new List<Case>();
        internal bool casesTruncated;
        private bool _unexpectedMethod;

        internal class Case
        {
            public string name, className, methodName, assembly, outcome;
            public string fullyQualifiedName => QualifiedName(className, methodName);
            internal bool assemblyClipped;
        }

        private static string QualifiedName(string type, string method)
        {
            if (type == null || method == null || type.Length + method.Length >= 512 || method.Contains(".")) return null;
            string name = type + "." + method;
            return TestSelection.IsPlainMethod(name) ? name : null;
        }

        // Metadata in list_tests must stay separate from potentially sensitive
        // assertion text and stack traces, even when the same test failed.
        internal sealed class Failure : Case
        {
            public string message, stackTrace;

            public Failure(Case item)
            {
                name = item.name;
                className = item.className;
                methodName = item.methodName;
                assembly = item.assembly;
                assemblyClipped = item.assemblyClipped;
                outcome = item.outcome;
            }
        }

        internal Case[] Select(bool failuresOnly, string name) =>
            (failuresOnly ? (IEnumerable<Case>)failures : cases).Where(item =>
                name == null || item.name?.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (item.className + "." + item.methodName).IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();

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
            if (_unexpectedMethod) Warn("TRX includes unrequested or unidentifiable methods or assemblies. Check filter support and scope.");
            if (selection.methods.Any(m => !m.executed))
                Warn("Some requested methods did not execute. Check selection.methods and the test adapter.");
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
            {
                var id = (string)definition.Attribute("id");
                if (!string.IsNullOrWhiteSpace(id))
                    methods[id] = methods.ContainsKey(id) ? null : definition.Element(ns + "TestMethod");
            }
            int rows = 0, passedRows = 0, failedRows = 0;
            foreach (var row in results.Descendants(ns + "UnitTestResult"))
            {
                token.ThrowIfCancellationRequested();
                var outcome = (string)row.Attribute("outcome");
                if (row.Element(ns + "InnerResults")?.Elements(ns + "UnitTestResult").Any() == true) continue;
                rows++;
                if (outcome == "Passed") passedRows++;
                if (outcome == "Failed") failedRows++;
                bool failedCase = outcome != "Passed" && outcome != "NotExecuted";
                if (cases.Count == CaseLimit) casesTruncated = true;
                if (failedCase && failures.Count == FailureLimit) truncated = true;
                bool retain = cases.Count < CaseLimit || (failedCase && failures.Count < FailureLimit);
                if (!retain && selection.methods.Length == 0) continue;
                methods.TryGetValue((string)row.Attribute("testId") ?? "", out var method);
                string className = (string)method?.Attribute("className"), methodName = (string)method?.Attribute("name"),
                       codeBase = (string)method?.Attribute("codeBase");
                // Verify the full set even after the list_tests retention limit.
                if (selection.methods.Length > 0 && !selection.Observe(QualifiedName(className, methodName), codeBase, outcome))
                    _unexpectedMethod = true;
                if (!retain) continue;
                var item = new Case
                {
                    name = Clip((string)row.Attribute("testName"), 512),
                    className = Clip(className, 512),
                    methodName = Clip(methodName, 512),
                    assembly = Clip(codeBase, 512),
                    assemblyClipped = codeBase?.Length > 512,
                    outcome = Clip(outcome, 64)
                };
                if (cases.Count < CaseLimit) cases.Add(item);
                if (!failedCase || failures.Count == FailureLimit) continue;
                var error = row.Element(ns + "Output")?.Element(ns + "ErrorInfo");
                failures.Add(new Failure(item)
                {
                    message = Clip((string)error?.Element(ns + "Message"), 1536),
                    stackTrace = Clip((string)error?.Element(ns + "StackTrace"), 3072)
                });
            }
            if (rows != count || passedRows != pass || failedRows != fail)
                Warn("TRX result rows do not match counters. The reported test set may be incomplete.");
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
