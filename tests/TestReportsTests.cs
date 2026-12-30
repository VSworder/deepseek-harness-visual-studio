// Compile with TestRunner.cs, TestProcess.cs, TestReports.cs, JobQueue.cs,
// System.Xml.Linq.dll and System.Web.Extensions.dll. No arguments runs offline
// parser checks. Optional integration mode: <pass|fail|cancel> <fixture.sln>.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Json = System.Collections.Generic.Dictionary<string, object>;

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

    private const string Passed = "<UnitTestResult testName='Works' outcome='Passed'/>";
    private const string Skip = "<UnitTestResult testName='Ignored' outcome='NotExecuted'/>";
    private const string Failed = "<UnitTestResult testId='abc' testName='Add' outcome='Failed'>" +
        "<Output><ErrorInfo><Message>1 &lt; 2</Message><StackTrace>Call.cs:42</StackTrace></ErrorInfo></Output></UnitTestResult>";

    private static string Trx(string rows = Passed, int total = 1, int executed = 1, int passed = 1,
        int failed = 0, string status = "Completed", string assembly = "A.dll") =>
        "<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Results>" + rows +
        "</Results><TestDefinitions><UnitTest id='abc'><TestMethod className='Calc' codeBase='" + assembly +
        "'/></UnitTest></TestDefinitions><ResultSummary outcome='" + status + "'>" +
        $"<Counters total='{total}' executed='{executed}' passed='{passed}' failed='{failed}' notExecuted='0'/>" +
        "</ResultSummary></TestRun>";

    private static void Parser(string directory)
    {
        TestReports Read(params string[] xml)
        {
            var folder = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString("N")));
            for (int i = 0; i < xml.Length; i++)
                File.WriteAllText(Path.Combine(folder.FullName, i + ".trx"), xml[i]);
            var result = new TestReports { exitCode = 0 };
            result.Read(folder.FullName, CancellationToken.None);
            return result;
        }

        var pass = Read(Trx(Passed + Skip, 2), Trx().Replace("/2010", "/2006"));
        Check(pass.Succeeded && pass.reports == 2 && pass.total == 3 && pass.passed == 2 &&
            pass.skipped == 1 && pass.failed == 0 && pass.other == 0, "multi-project results and real VSTest skipped counter");
        pass.exitCode = 1;
        Check(!pass.Succeeded, "nonzero exit wins over successful TRX");
        var mixed = Read(Trx(), Trx(Failed, 1, 1, 0, 1, "Failed"), Trx(Failed, 1, 1, 0, 1, "Failed", "B.dll"));
        Check(!mixed.Succeeded && mixed.failed == 2 && mixed.total == 3, "failure counters");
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
    }

    private static void ProcessChecks()
    {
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
            if (args.Length == 2) Integration(args[0], args[1]);
            else if (args.Length == 0)
            {
                var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "trx-fixture-" + Guid.NewGuid().ToString("N")));
                try { Parser(directory.FullName); ProcessChecks(); }
                finally { directory.Delete(true); }
            }
            else throw new ArgumentException("Use no arguments or <pass|fail|cancel> <fixture.sln>.");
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
