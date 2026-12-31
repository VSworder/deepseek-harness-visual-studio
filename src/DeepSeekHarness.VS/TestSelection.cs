using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DeepSeekHarness.VS
{
    // One selection per dotnet job. Only VS resolves project names to files.
    // The runner never accepts command lines, filter expressions or display names.
    internal sealed class TestSelection
    {
        private static readonly Regex PlainMethod = new Regex(
            @"\A[_\p{L}][_\p{L}\p{Nd}]*(?:\.[_\p{L}][_\p{L}\p{Nd}]*)+\z", RegexOptions.CultureInvariant);
        private readonly string _previousSolution;
        public readonly string project, failedJobId;
        public string projectPath { get; private set; }
        public readonly Method[] methods;

        internal sealed class Method
        {
            public readonly string fullyQualifiedName, assembly;
            public bool executed { get; internal set; }
            internal Method(string name, string codeBase = null)
            {
                fullyQualifiedName = name;
                assembly = codeBase;
            }
        }

        internal TestSelection() { methods = Array.Empty<Method>(); }

        private TestSelection(string name, string projectName) : this()
        {
            project = projectName;
            if (name != null) methods = new[] { new Method(name) };
        }

        private TestSelection(string id, TestReports report)
        {
            if (report == null)
                throw new ArgumentException("failedJobId must identify a completed dotnet run_tests job.");
            if (report.failed == 0 || report.failed != report.failures.Count || report.other != 0 ||
                report.warnings.Count != 0 || report.failures.Any(f => f.outcome != "Failed" ||
                    f.fullyQualifiedName == null || string.IsNullOrWhiteSpace(f.assembly) || f.assemblyClipped))
                throw new ArgumentException("Need a complete set of 1 to 20 failures with plain TRX class, method and assembly names. Check get_job or select one fullyQualifiedName.");
            failedJobId = id;
            _previousSolution = report.solution;
            project = report.selection.project;
            projectPath = report.selection.projectPath;
            // Keep no references to a prior report or its assertion text.
            methods = report.failures.Select(f => new { f.fullyQualifiedName, f.assembly }).Distinct()
                .Select(f => new Method(f.fullyQualifiedName, f.assembly)).ToArray();
        }

        internal static TestSelection Parse(IReadOnlyDictionary<string, string> args, JobQueue jobs)
        {
            foreach (var key in args.Keys)
                if (key != "runner" && key != "timeoutSeconds" && key != "project" &&
                    key != "fullyQualifiedName" && key != "failedJobId")
                    throw new ArgumentException("Unexpected run_tests argument: " + key);
            if (args.TryGetValue("runner", out var runner) && runner != "dotnet" && runner != "test_explorer")
                throw new ArgumentException("runner must be dotnet or test_explorer.");
            bool scoped = args.TryGetValue("project", out var project);
            bool named = args.TryGetValue("fullyQualifiedName", out var name);
            bool retry = args.TryGetValue("failedJobId", out var id);
            if (runner == "test_explorer")
            {
                if (scoped || named || retry)
                    throw new ArgumentException("test_explorer runs all tests. Use dotnet for targeted runs.");
                return null;
            }
            if (retry)
            {
                if (named || scoped || !Guid.TryParseExact(id, "N", out var guid) || id != guid.ToString("N"))
                    throw new ArgumentException("Use failedJobId alone with the jobId of a previous dotnet run.");
                return new TestSelection(id, jobs.CompletedTestResult(id) as TestReports);
            }
            if (scoped && (string.IsNullOrWhiteSpace(project) || project.Length > 512 || project.Any(char.IsControl)))
                throw new ArgumentException("Use a loaded project name or uniqueName from get_solution_info.");
            if (named && !IsPlainMethod(name))
                throw new ArgumentException("fullyQualifiedName requires a plain dotted Class.Method name, up to 512 characters.");
            return new TestSelection(name, project);
        }

        internal static bool IsPlainMethod(string name) => name != null && name.Length <= 512 && PlainMethod.IsMatch(name);

        // Resolve before and after approval, and keep the exact file for a rerun.
        internal void Bind(string solution, Func<string, string> resolveProject)
        {
            if (failedJobId != null && !string.Equals(solution, _previousSolution, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The previous test job belongs to a different solution.");
            if (project == null) return;
            string path = resolveProject(project);
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || Path.GetFullPath(path) != path ||
                !new[] { ".csproj", ".fsproj", ".vbproj" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) ||
                !File.Exists(path))
                throw new ArgumentException("Choose a loaded .csproj, .fsproj or .vbproj saved on disk.");
            if ((failedJobId != null || projectPath != null) && path != projectPath)
                throw new InvalidOperationException("The selected project changed. Request a new run.");
            projectPath = path;
        }

        internal string Target(string solution) => project == null ? solution :
            projectPath ?? throw new InvalidOperationException("The selected project has not been resolved.");

        internal IEnumerable<string> Names => methods.Select(m => m.fullyQualifiedName).Distinct(StringComparer.Ordinal);

        // VSTest can match multiple data rows, projects and target frameworks.
        // For retries also require evidence from each previously failed assembly.
        internal bool Observe(string name, string assembly, string outcome)
        {
            bool matched = false;
            foreach (var method in methods)
            {
                if (name != method.fullyQualifiedName || (method.assembly != null &&
                    !string.Equals(method.assembly, assembly, StringComparison.OrdinalIgnoreCase))) continue;
                matched = true;
                if (outcome == "Passed" || outcome == "Failed") method.executed = true;
            }
            return matched;
        }
    }
}
