// Compile with TestRunner.cs, TestSelection.cs, TestProcess.cs, TestReports.cs, JobQueue.cs,
// System.Xml.Linq.dll and System.Web.Extensions.dll. No arguments runs offline
// parser checks. Optional integration mode: <pass|fail|cancel|target> <fixture.sln>.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Json = System.Collections.Generic.Dictionary<string, object>;
using Arguments = System.Collections.Generic.Dictionary<string, string>;

internal static class TestReportsTests
{
    private static int _checks;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static Json Serialize(object value)
    {
        var serializer = new JavaScriptSerializer();
        return (Json)serializer.DeserializeObject(serializer.Serialize(value));
    }

    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { _checks++; return; }
        throw new Exception("Expected " + typeof(T).Name + ": " + label);
    }

    private static TestSelection Retry(object previous)
    {
        using var queue = new JobQueue(_ => { });
        string json = queue.Start("run_tests", 5, _ => Task.FromResult(true),
            (_, token) => Task.FromResult(new JobResult(false, previous)));
        string id = (string)new JavaScriptSerializer().Deserialize<Json>(json)["jobId"];
        if (!SpinWait.SpinUntil(() => queue.Inspect(id, false).Contains("\"state\":\"failed\""), 5000))
            throw new Exception("Prior test job did not finish.");
        return TestSelection.Parse(new Arguments { ["failedJobId"] = id }, queue);
    }

    private const string Passed = "<UnitTestResult testName='Works' outcome='Passed'/>";
    private const string Skip = "<UnitTestResult testName='Ignored' outcome='NotExecuted'/>";
    private const string Failed = "<UnitTestResult testId='abc' testName='Add' outcome='Failed'>" +
        "<Output><ErrorInfo><Message>1 &lt; 2</Message><StackTrace>Call.cs:42</StackTrace></ErrorInfo></Output></UnitTestResult>";

    private static string Trx(string rows = Passed, int total = 1, int executed = 1, int passed = 1,
        int failed = 0, string status = "Completed", string assembly = "A.dll") =>
        "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Results>" + rows +
        "</Results><TestDefinitions><UnitTest id='abc'><TestMethod className='Calc' name='Add' codeBase='" + assembly +
        "'/></UnitTest></TestDefinitions><ResultSummary outcome='" + status + "'>" +
        $"<Counters total='{total}' executed='{executed}' passed='{passed}' failed='{failed}' notExecuted='0'/>" +
        "</ResultSummary></TestRun>";

    private static void Parser(string directory)
    {
        TestReports Read(params string[] xml) => ReadSelected(new TestSelection(), xml);

        TestReports ReadSelected(TestSelection selection, params string[] xml)
        {
            var folder = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString("N")));
            for (int i = 0; i < xml.Length; i++)
                File.WriteAllText(Path.Combine(folder.FullName, i + ".trx"), xml[i]);
            var result = new TestReports { exitCode = 0, solution = "Example.sln", selection = selection };
            result.Read(folder.FullName, CancellationToken.None);
            return result;
        }

        var pass = Read(Trx(Passed + Skip, 2), Trx().Replace("/2010", "/2006"));
        Check(pass.Succeeded && pass.reports == 2 && pass.total == 3 && pass.passed == 2 &&
            pass.skipped == 1 && pass.failed == 0 && pass.other == 0, "multi-project results and real VSTest skipped counter");
        Check(pass.Select(false, null).Length == 3 && pass.Select(false, "ignore").Single().outcome == "NotExecuted",
            "list_tests includes skipped tests without running discovery");
        Check(!Serialize(pass).ContainsKey("cases"), "test index excluded from ordinary job polling");
        pass.exitCode = 1;
        Check(!pass.Succeeded, "nonzero exit wins over successful TRX");
        var mixed = Read(Trx(), Trx(Failed, 1, 1, 0, 1, "Failed"), Trx(Failed, 1, 1, 0, 1, "Failed", "B.dll"));
        Check(!mixed.Succeeded && mixed.failed == 2 && mixed.total == 3, "failure counters");
        Check(mixed.Select(true, "cAlC").Length == 2 && mixed.Select(true, "Works").Length == 0,
            "failed test filtering by class or display name");
        var tests = mixed.Select(false, null).Select(Serialize).ToArray();
        Check(tests.Length == 3 && tests.Count(t => (string)t["outcome"] == "Failed") == 2,
            "list_tests keeps failed test rows");
        Check(tests.All(t => t.Count == 6 && new[] { "name", "className", "methodName", "fullyQualifiedName", "assembly", "outcome" }
            .All(t.ContainsKey)), "list_tests projects only metadata for every outcome");
        Check((string)tests[1]["fullyQualifiedName"] == "Calc.Add" && tests[0]["fullyQualifiedName"] == null,
            "TRX method identity requires the definition, not a display name");
        var filtered = mixed.Select(false, "Calc");
        Check(filtered.Length == 2 && filtered.All(t => !Serialize(t).ContainsKey("message") &&
            !Serialize(t).ContainsKey("stackTrace")), "filtering does not expose failure details");
        var detail = Serialize(mixed.Select(true, "Calc").First());
        Check((string)detail["message"] == "1 < 2" && (string)detail["stackTrace"] == "Call.cs:42",
            "get_test_failures retains details after list_tests");
        var lateFailure = Read(Trx(string.Concat(Enumerable.Repeat(Passed, 205)) + Failed, 206, 206, 205, 1, "Failed"));
        Check(lateFailure.cases.Count == 200 && lateFailure.casesTruncated && lateFailure.failures.Count == 1 &&
            lateFailure.failures[0].stackTrace == "Call.cs:42", "late failure captured after test index limit");
        var failures = ((object[])Serialize(mixed)["failures"]).Cast<Json>().ToArray();
        Check(failures.Length == 2 && (string)failures[0]["assembly"] == "A.dll" &&
            (string)failures[1]["assembly"] == "B.dll", "duplicate test IDs in different reports");
        Check((string)failures[0]["name"] == "Add" && (string)failures[0]["className"] == "Calc" &&
            (string)failures[0]["message"] == "1 < 2" && (string)failures[0]["stackTrace"] == "Call.cs:42",
            "case, message and stack");
        var nested = Read(Trx("<UnitTestResult outcome='Failed'><InnerResults>" + Failed +
                               "</InnerResults></UnitTestResult>", 1, 1, 0, 1, "Failed"));
        Check(nested.failures.Count == 1 && (string)Serialize(nested.failures[0])["name"] == "Add",
            "data-driven tests report leaf failures once");
        Check(nested.cases.Count == 1 && nested.cases[0].name == "Add", "case index excludes data-driven parent");
        Check(!Read().Succeeded, "no TRX");
        Check(!Read(Trx("", 0, 0, 0)).Succeeded, "no tests");
        Check(!Read(Trx(Skip, 1, 0, 0)).Succeeded, "only skipped");
        Check(!Read(Trx(status: "Aborted")).Succeeded, "aborted host");
        Check(!Read(Trx().Replace("<Counters ", "<Counters timeout='1' ")).Succeeded, "nonzero timeout counter");
        Check(!Read(Trx(passed: 0)).Succeeded, "unclassified executed test");
        Check(!Read(Trx(Failed)).Succeeded, "case mismatch cannot pass");
        foreach (string invalid in new[] { "<TestRun>", "<notTRX/>", Trx(""), Trx(total: -1), Trx(passed: 2),
            "<!DOCTYPE TestRun [<!ENTITY x 'bad'>]>" + Trx() })
        {
            var partial = Read(Trx(), invalid);
            Check(!partial.Succeeded && partial.reports == 1 && partial.warnings.Count > 0,
                "bad or unsafe TRX invalidates partial success");
        }
        var many = Read(Trx(string.Concat(Enumerable.Repeat(Failed, 25)), 25, 25, 0, 25, "Failed"));
        Check(many.failed == 25 && many.truncated && many.failures.Count == TestReports.FailureLimit, "bounded details");
        var longText = Read(Trx(Failed.Replace("Call.cs:42", new string('a', 3071) + "\U0001F604"), 1, 1, 0, 1, "Failed"));
        Check(longText.truncated && ((string)Serialize(longText.failures[0])["stackTrace"]).Length == 3071,
            "stack clipping preserves Unicode");
        var capped = Read(Enumerable.Repeat(Trx(), 129).ToArray());
        Check(capped.truncated && capped.reports == 128 && !capped.Succeeded, "bounded report count");

        TestSelection Exact() => TestSelection.Parse(new Arguments { ["fullyQualifiedName"] = "Calc.Add" }, null);
        string success = Trx(Passed.Replace("testName", "testId='abc' testName"));
        string failure = Trx(Failed, 1, 1, 0, 1, "Failed");
        Check(ReadSelected(Exact(), Trx("", 0, 0, 0), success).Succeeded, "empty peer report for a solution filter");
        Check(!ReadSelected(Exact(), success, Trx()).Succeeded, "unidentified extra row fails verification");
        Check(!ReadSelected(Exact(), success.Replace("Calc", "CALC")).Succeeded, "case-only near match fails verification");
        Check(!ReadSelected(Exact(), success.Replace("name='Add'", "name='AddMore'")).Succeeded, "no partial matches");
        var missing = ReadSelected(Exact(), Trx("", 0, 0, 0));
        Check(!missing.Succeeded && !missing.selection.methods.Single().executed && missing.warnings.Count > 0, "empty filter result");
        var skipped = ReadSelected(Exact(), Trx(Skip.Replace("testName", "testId='abc' testName"), 1, 0, 0));
        Check(!skipped.selection.methods.Single().executed, "skips do not satisfy selection");
        var overflow = Trx(string.Concat(Enumerable.Repeat(Passed.Replace("testName", "testId='abc' testName"), 200))
                           + Passed, 201, 201, 201);
        Check(!ReadSelected(Exact(), overflow).Succeeded, "unexpected test beyond list_tests limit");
        Check(!ReadSelected(Exact(), Trx(Passed.Replace("testName", "testId='abc' testName"), 2, 2, 2)).Succeeded,
            "partial result rows cannot pass");
        var two = Read(failure, failure.Replace("A.dll", "B.dll"));
        var retry = Retry(two);
        Reject<InvalidOperationException>(() => retry.Bind("Elsewhere.sln", null), "foreign solution");
        retry.Bind(two.solution, null);
        Check(retry.Names.Single() == "Calc.Add" && retry.methods.Length == 2, "deduplicated name across assemblies");
        var oneMissing = ReadSelected(retry, success);
        Check(!oneMissing.Succeeded && retry.methods.Count(m => m.executed) == 1, "one assembly cannot mask the other");
        var both = ReadSelected(Retry(two), success, success.Replace("A.dll", "B.dll"));
        Check(both.Succeeded && both.selection.methods.All(m => m.executed), "all previously failing assemblies verified");
        var extra = ReadSelected(Retry(Read(failure)), success, success.Replace("A.dll", "B.dll"));
        Check(!extra.Succeeded && extra.warnings.Count > 0, "same method in an unrelated assembly cannot silently extend a retry");
        var twoNames = Read(failure, failure.Replace("name='Add'", "name='Subtract'"));
        var retryReport = new TestReports { selection = Retry(twoNames), solution = twoNames.solution };
        Check(TestProcess.Command("dotnet", retryReport, directory).ToString()
            .EndsWith(" --filter \"FullyQualifiedName=Calc.Add|FullyQualifiedName=Calc.Subtract\""),
            "exact OR filter for retry, no display names");
        Check(!ReadSelected(Retry(twoNames), success).Succeeded, "one matching name does not cover a missing method");
        Check(Retry(lateFailure).Names.Single() == "Calc.Add", "late failures survive the case limit");
        Check(Retry(longText).Names.Single() == "Calc.Add", "clipped stack does not change identity");
        Check(Retry(Read(Trx(Failed + Failed, 2, 2, 0, 2, "Failed"))).methods.Length == 1,
            "data rows rerun once per method");
        foreach (var prior in new object[] { "Explorer result", pass, many, Read(failure, "<bad/>"),
            Read(failure.Replace("name='Add'", "")), Read(failure.Replace("name='Add'", "name='Add|Other.Test'")),
            Read(failure.Replace("A.dll", new string('a', 513))), Read(failure.Replace("A.dll", "")),
            Read(failure.Replace("</TestDefinitions>", "<UnitTest id='abc'><TestMethod name='Other' className='Test'/></UnitTest></TestDefinitions>")) })
            Reject<ArgumentException>(() => Retry(prior), "incomplete, ambiguous or unsafe retry");

        var file = Path.Combine(directory, "Space name.csproj");
        File.WriteAllText(file, "");
        var project = TestSelection.Parse(new Arguments { ["project"] = "Unit", ["fullyQualifiedName"] = "Calc.Add" }, null);
        Reject<InvalidOperationException>(() => project.Target("Example.sln"), "unresolved project cannot run the solution");
        Reject<ArgumentException>(() => project.Bind("Example.sln", _ => null), "project unavailable");
        Reject<ArgumentException>(() => project.Bind("Example.sln", _ => typeof(TestReportsTests).Assembly.Location),
            "non-.NET project file");
        project.Bind("Example.sln", name => name == "Unit" ? file : null);
        var priorProject = ReadSelected(project, failure);
        var selectionJson = (Json)Serialize(priorProject)["selection"];
        var methodJson = (Json)((object[])selectionJson["methods"]).Single();
        Check((string)selectionJson["projectPath"] == file && (string)selectionJson["project"] == "Unit" &&
            (string)methodJson["fullyQualifiedName"] == "Calc.Add" && (bool)methodJson["executed"],
            "structured selection and coverage in job result");
        var again = Retry(priorProject);
        Check(again.Target("Example.sln") == file && again.project == "Unit", "job rerun preserves project file");
        var changed = Path.Combine(directory, "Changed.csproj");
        File.WriteAllText(changed, "");
        Reject<InvalidOperationException>(() => project.Bind("Example.sln", _ => changed), "project moved after prompt");
        Reject<InvalidOperationException>(() => again.Bind("Example.sln", _ => changed), "project moved since earlier job");
        string command = TestProcess.Command("dotnet", priorProject, directory).ToString();
        Check(command.StartsWith("\"dotnet\" test \"" + file + "\" --no-restore") &&
            command.EndsWith("--filter \"FullyQualifiedName=Calc.Add\"") && !command.Contains("Example.sln"),
            "quoted VS project file and exact name");
        Check(!TestProcess.Command("dotnet", pass, directory).ToString().Contains("--filter"), "full solution unaffected");
    }

    private static void ProcessChecks()
    {
        Check(TestSelection.Parse(new Arguments(), null).methods.Length == 0, "default dotnet all");
        Check(TestSelection.Parse(new Arguments { ["runner"] = "test_explorer" }, null) == null, "Explorer all");
        Check(TestSelection.Parse(new Arguments { ["fullyQualifiedName"] = "A_2.\u6d4b\u8bd5.Check" }, null)
            .Names.Single() == "A_2.\u6d4b\u8bd5.Check", "Unicode method identifier");
        foreach (var name in new[] { "", null, " ", "Test", ".Method", "A..Test", "A.B.", "A.Test\n", "A.Test()",
            "A.Test|B.Other", "A.Test&X", "A.B=1", "A.Test%20", "A.Test\" --help", "A.*", "A.Test~", "1.A",
            "A.B\u202eC", "A." + new string('b', 511) })
            Reject<ArgumentException>(() => TestSelection.Parse(new Arguments { ["fullyQualifiedName"] = name }, null),
                "unsupported method name " + name);
        foreach (var key in new[] { "project", "fullyQualifiedName", "failedJobId" })
            Reject<ArgumentException>(() => TestSelection.Parse(new Arguments { ["runner"] = "test_explorer", [key] = "A.B" }, null),
                "Explorer rejects " + key);
        foreach (var invalid in new[] { new Arguments { ["filter"] = "A.B" }, new Arguments { ["runner"] = "other" },
            new Arguments { ["project"] = " " }, new Arguments { ["project"] = "A\nB" },
            new Arguments { ["failedJobId"] = "bad" }, new Arguments { ["failedJobId"] = new string('a', 32), ["project"] = "A" },
            new Arguments { ["failedJobId"] = new string('a', 32), ["fullyQualifiedName"] = "A.Test" } })
            Reject<ArgumentException>(() => TestSelection.Parse(invalid, null), "invalid combination");
        var tail = new TestReports();
        var text = new string('x', 50000) + "\u6d4b\u8bd5";
        using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(text)))
            TestProcess.DrainAsync(stream, tail).GetAwaiter().GetResult();
        Check(tail.outputTruncated && tail.output == text.Substring(text.Length - TestProcess.OutputLimit),
            "bounded output even without newlines");
        foreach (var key in new[] { "DSH_VS_BRIDGE_TOKEN", "DeEpSeEk_API_KEY" })
        {
            var previous = Environment.GetEnvironmentVariable(key);
            try
            {
                Environment.SetEnvironmentVariable(key, "fixture-marker");
                Check(TestProcess.EnvironmentBlock().IndexOf(key + "=", StringComparison.OrdinalIgnoreCase) < 0,
                    "filtered environment " + key);
            }
            finally { Environment.SetEnvironmentVariable(key, previous); }
        }
        try
        {
            TestRunner.RunAsync(typeof(TestReportsTests).Assembly.Location, _ => { }, CancellationToken.None)
                .GetAwaiter().GetResult();
            throw new Exception("Accepted a non-solution input.");
        }
        catch (ArgumentException) { _checks++; }
    }

    // Use the default failing, non-slow two-project fixture.
    private static void Targeted(string path)
    {
        string solution = Path.GetFullPath(path);
        TestReports Run(TestSelection selection, bool expectPass)
        {
            selection.Bind(solution, name => Path.Combine(Path.GetDirectoryName(solution), name, name + ".csproj"));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var job = TestRunner.RunAsync(solution, Console.WriteLine, stop.Token, selection).GetAwaiter().GetResult();
            var report = (TestReports)job.Result;
            Check(!job.Cancelled && job.Succeeded == expectPass, "targeted run: " + report.output);
            return report;
        }

        var project = Run(TestSelection.Parse(new Arguments { ["project"] = "Second" }, null), false);
        Check(project.reports == 1 && project.total == 1 && project.failures.Single().fullyQualifiedName == "SecondCases.Addition",
            "only the selected project ran");
        var retry = Run(Retry(project), false);
        Check(retry.reports == 1 && retry.failed == 1 && retry.selection.methods.Single().executed &&
            retry.warnings.Count == 0, "failed project method rerun");
        var exact = Run(TestSelection.Parse(new Arguments { ["fullyQualifiedName"] = "FirstCases.Works" }, null), true);
        Check(exact.total == 1 && exact.passed == 1 && exact.selection.methods.Single().executed, "selected method across solution");
        var missing = Run(TestSelection.Parse(new Arguments
            { ["project"] = "First", ["fullyQualifiedName"] = "FirstCases.Work" }, null), false);
        Check(missing.total == 0 && !missing.selection.methods.Single().executed && missing.warnings.Count > 0,
            "near-match method in one project executes nothing");
    }

    private static void Integration(string mode, string path)
    {
        if (mode != "fail" && mode != "pass" && mode != "cancel")
            throw new ArgumentException("Expected pass, fail or cancel.");
        var solution = Path.GetFullPath(path);
        var marker = Path.Combine(Path.GetDirectoryName(solution), @"Second\bin\Debug\net9.0\slow.pid");
        var previous = File.GetLastWriteTimeUtc(marker);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var task = TestRunner.RunAsync(solution, Console.WriteLine, stop.Token);
        if (mode == "cancel")
        {
            // Wait for the actual testhost, not a fixed sleep during compilation.
            int pid = 0;
            while (!task.IsCompleted && !stop.IsCancellationRequested)
            {
                Thread.Sleep(100);
                if (File.GetLastWriteTimeUtc(marker) == previous) continue;
                try { if (int.TryParse(File.ReadAllText(marker), out pid)) break; }
                catch (IOException) { /* The test is still writing the marker. */ }
            }
            stop.Cancel();
            Check(pid > 0, "slow test reached the testhost");
            Check(task.Wait(10000), "cancellation returned promptly");
            try
            {
                using var host = Process.GetProcessById(pid);
                Check(host.WaitForExit(3000), "testhost exited");
            }
            catch (ArgumentException) { _checks++; } // Already gone.
        }
        var job = task.GetAwaiter().GetResult();
        var report = (TestReports)job.Result;
        if (mode == "cancel")
        {
            Check(job.Cancelled && !job.Succeeded && report.warnings.Count == 0, "cancelled run and cleanup");
            return;
        }
        Check(!job.Cancelled && job.Succeeded == (mode == "pass") && report.reports == 2 &&
            report.total == 3 && report.skipped == 1 && report.warnings.Count == 0,
            "actual two-project run: " + report.output + string.Join(", ", report.warnings));
        Check(report.output.Length > 0 && report.output.Length <= TestProcess.OutputLimit, "captured command output");
        if (mode == "pass")
            Check(report.exitCode == 0 && report.passed == 2 && report.failed == 0, "real pass");
        else
        {
            Check(report.exitCode == 1 && report.passed == 1 && report.failed == 1, "real failure");
            var failure = Serialize(report.failures.Single());
            Check((string)failure["name"] == "Addition" && ((string)failure["message"]).Contains("fixture assertion") &&
                ((string)failure["stackTrace"]).Contains("SecondCases.Addition"), "real failure details");
        }
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "target") Targeted(args[1]);
            else if (args.Length == 2) Integration(args[0], args[1]);
            else if (args.Length == 0)
            {
                var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "trx-fixture-" + Guid.NewGuid().ToString("N")));
                try { Parser(directory.FullName); ProcessChecks(); }
                finally { directory.Delete(true); }
            }
            else throw new ArgumentException("Use no arguments or <pass|fail|cancel|target> <fixture.sln>.");
            Console.WriteLine(_checks + " test runner checks passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
