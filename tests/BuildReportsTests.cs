// Compile with ProjectBuild.cs, BuildReports.cs, IdeReports.cs and System.Web.Extensions.dll.
// All events are synthetic. This harness never starts a Visual Studio build.
using System;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class BuildReportsTests
{
    private static int _checks;

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static Json Read(object value)
    {
        var json = new JavaScriptSerializer();
        return (Json)json.DeserializeObject(json.Serialize(value));
    }

    private static BuildObservation Started(int? before, int? id)
    {
        var run = new BuildObservation();
        run.Start(before);
        run.Begin(id);
        run.Accepted(id);
        return run;
    }

    private static void Ownership()
    {
        var run = new BuildObservation();
        run.Begin(1);
        Check(run.Lost && !run.CanCancel(1), "external build before Start");
        run = new BuildObservation();
        run.Start(10);
        run.Begin(11);
        Check(!run.CanCancel(11), "no global cancellation before Start returns success");
        run.Accepted(11);
        Check(run.Pending && run.CanCancel(11), "fresh build id and matching begin");
        Check(!run.CanCancel(10) && !run.CanCancel(null) && !run.CanCancel(12), "different or missing id");
        run.Done(true, false, false);
        Check(run.Completed && run.Succeeded && !run.Modified, "up-to-date build succeeds");
        Check(!run.CanCancel(11), "late cancellation after completion");
        run.Begin(12);
        run.Done(false, true, true);
        Check(run.Succeeded && !run.Cancelled, "subsequent unrelated build cannot change result");

        run = Started(0, -123);
        Check(run.CanCancel(-123) && !run.CanCancel(123), "VS can supply a negative build ID");
        run = Started(5, 6);
        run.Begin(7);
        run.Done(true, true, false);
        Check(run.Lost && !run.Completed && !run.CanCancel(6) && !run.CanCancel(7), "unexpected second begin");
        run = Started(2, 2);
        Check(!run.CanCancel(2), "reused build id");
        run = Started(null, 2);
        Check(!run.CanCancel(2), "unknown previous id");
        run = Started(1, 0);
        Check(!run.CanCancel(0), "no active id");
        run = Started(null, null);
        Check(!run.CanCancel(null), "no optional id service");
        run.Done(true, true, false);
        Check(run.Succeeded, "synchronous begin and done still work without id service");
        run = new BuildObservation();
        run.Start(100);
        run.Accepted(101);
        Check(!run.CanCancel(101), "no cancellation before delayed Begin");
        run.Begin(101);
        Check(run.CanCancel(101), "delayed Begin identifies the same operation");
        run = new BuildObservation();
        run.Start(100);
        run.Accepted(101);
        run.Begin(102);
        Check(run.Lost && !run.CanCancel(102), "delayed Begin with unrelated id");
        run = new BuildObservation();
        run.Start(100);
        run.Accepted(100);
        Check(run.Lost, "missing Begin without fresh id");
        run = new BuildObservation();
        run.Start(100);
        run.Begin(101);
        run.Accepted(102);
        Check(run.Lost, "id changed between Begin and Start returning");
        run = new BuildObservation();
        run.Start(100);
        run.Done(true, true, false);
        Check(run.Lost && !run.Succeeded, "ignore orphan Done");
        run = new BuildObservation();
        run.Start(100);
        run.Begin(101);
        run.Done(true, true, false);
        run.Accepted(0);
        Check(run.Completed && run.Succeeded && run.Modified, "synchronous completion");
    }

    private static void Results()
    {
        const string solution = @"S:\Sample.sln";
        const string config = "Debug|Any CPU";
        var run = Started(40, 41);
        run.CancelSent = true;
        Check(!run.CanCancel(41), "do not send duplicate requests");
        var result = Read(run.Report(solution, config, true, null, null));
        Check((bool)result["mayStillBeRunning"] && !(bool)result["completed"], "timeout is not completion");
        Check((bool)result["cancellationRequested"] && (bool)result["cancellationSent"], "cancel sent");
        Check(!(bool)result["cancelled"] && result["succeeded"] == null, "pending cancellation unconfirmed");
        Check(((object[])result["warnings"]).Length > 0, "unconfirmed outcome warning");
        run = Started(1, 2);
        run.CancelObserved = true;
        Check(!run.CanCancel(2) && run.Pending, "IDE initiated cancel, await Done");
        run.Done(true, false, true);
        Check(run.Completed && run.Cancelled && !run.Succeeded, "cancellation wins over success");
        run = Started(1, 2);
        run.FailedCount = 1;
        run.FailedProjects.Add("Sample");
        run.Done(true, true, false);
        Check(!run.Succeeded && !run.Cancelled, "failed project never reported as successful");
        result = Read(run.Report(solution, config, false, new { source = "Error List" }, BuildReports.Output("")));
        Check((string)result["solution"] == solution && (string)result["configuration"] == config, "requested target");
        Check(((object[])result["failedProjects"]).Single().Equals("Sample"), "failed project");
        Check((string)((Json)result["errorList"])["source"] == "Error List", "snapshot remains separate");
        Check(((object[])result["warnings"]).Length > 0, "snapshot limitations");
        Check(!((bool)result["mayStillBeRunning"]) && (bool)result["completed"], "definitive failure");
    }

    private static void Diagnostics()
    {
        var text = @"1>------ Build started: Project: Core, Configuration: Debug Any CPU ------
2>------ 已启动生成: 项目: 中文项目, 配置: Release x64 ------
1>S:\My (sample)\Foo.cs(42,3,42,9): error CS1002: ; expected
2>S:\应用\App.cpp(18): 错误 C2143: 缺少“;”
2>LINK : fatal error LNK1104: cannot open file
1>S:\Sample.csproj : error MSB1001: Unknown switch
1>Foo.cs(1,1): warning CS0219: ignored
1>Foo.cs(7,0): error CS0103: name: missing
3>Bar.vb(999999999999,1): error BC30002: Type not defined
error NU1101: Missing package
Build FAILED. 7 errors";
        var result = Read(BuildReports.Output(text));
        var rows = ((object[])result["diagnostics"]).Cast<Json>().ToArray();
        Check(rows.Length == 7, "no warnings or summaries");
        Check((string)rows[0]["project"] == "Core" && (string)rows[1]["project"] == "中文项目", "interleaved projects");
        Check((string)rows[0]["file"] == @"S:\My (sample)\Foo.cs", "spaces and parentheses in paths");
        Check((int)rows[0]["line"] == 42 && (int)rows[0]["column"] == 3, "start of error span");
        Check((string)rows[0]["code"] == "CS1002" && (string)rows[0]["severity"] == "error", "code and severity");
        Check((int)rows[1]["line"] == 18 && rows[1]["column"] == null, "absent column");
        Check(rows[2]["file"] == null && (string)rows[2]["code"] == "LNK1104", "linker is not a filename");
        Check((string)rows[3]["file"] == @"S:\Sample.csproj" && rows[3]["line"] == null, "project errors");
        Check(rows[4]["column"] == null && (string)rows[4]["message"] == "name: missing", "invalid column and message colon");
        Check(rows[5]["line"] == null && rows[5]["project"] == null, "overflow and unknown project");
        Check(rows[6]["file"] == null && (string)rows[6]["code"] == "NU1101", "location-free diagnostic");
        Check(!(bool)result["truncated"] && ((string)result["source"]).Contains("tail"), "source and limit");
        result = Read(BuildReports.Output(string.Concat(Enumerable.Repeat("error MSB1234: fail\n", 201))));
        Check((bool)result["truncated"] && ((object[])result["diagnostics"]).Length == 200, "bounded output");
    }

    private static int Main()
    {
        const string earlier = "1>Old.cs(1,3): error CS0001: previous\r\n";
        const string current = "2>Now.cs(5,2): warning CS4321: this job\r\n2>New.vb(6): 错误 BC1111: 错误\n";
        var scoped = Read(BuildReports.ForJob(earlier, earlier + current));
        var findings = ((object[])scoped["diagnostics"]).Cast<Json>().ToArray();
        Check((string)scoped["status"] == "appended" && findings.Length == 2, "append boundary");
        Check((string)findings[0]["severity"] == "warning" && (string)findings[1]["code"] == "BC1111", "localized error and warning");
        scoped = Read(BuildReports.ForJob(earlier, "reset\n" + earlier + current));
        Check((string)scoped["status"] == "replaced" && ((object[])scoped["diagnostics"]).Length == 2, "omit stale rows on replacement");
        Check(((object[])Read(BuildReports.ForJob(null, current))["diagnostics"]).Length == 0, "unknown baseline");
        Check(((object[])Read(BuildReports.ForJob(earlier, earlier))["diagnostics"]).Length == 0, "unchanged pane");
        Check((string)Read(BuildReports.ForJob(earlier, new string('x', 32769) + current))["status"] == "unverified", "unknown overlap");
        Ownership();
        Results();
        Diagnostics();
        Console.WriteLine("Build reports: " + _checks + " checks passed.");
        return 0;
    }
}
