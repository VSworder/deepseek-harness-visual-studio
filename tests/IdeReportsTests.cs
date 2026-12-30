// Compile with src/DeepSeekHarness.VS/IdeReports.cs and System.Web.Extensions.dll.
// The synthetic paths are only normalized in memory. No solution, disk or IDE is needed.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;

internal static class IdeReportsTests
{
    private const string Solution = @"S:\src\Sample\Sample.sln";
    private static int _checks;

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static Dictionary<string, object> Parse(string text) =>
        (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(text);

    private static int Main()
    {
        try { Run(); return 0; }
        catch (Exception error)
        {
            for (var e = error; e != null; e = e.InnerException)
                Console.Error.WriteLine(e.GetType().Name + ": " + e.Message);
            return 1;
        }
    }

    private static void Run()
    {
        Check(IdeReports.Frameworks("net48; net8.0;NET48;;").SequenceEqual(new[] { "net48", "net8.0" }),
              "multi-target projects, order and duplicates");
        Check(IdeReports.Frameworks(".NETFramework,Version=v4.8").Single() == ".NETFramework,Version=v4.8",
              "legacy project moniker");
        Check(IdeReports.Frameworks(null) == null && IdeReports.Frameworks(" ; ") == null,
              "unsupported target framework");
        Check(IdeReports.StartupProjects(null).Length == 0, "no startup projects");
        Check(IdeReports.StartupProjects("A").Single() == "A", "one startup project");
        var array = Array.CreateInstance(typeof(object), new[] { 2 }, new[] { 1 });
        array.SetValue(@"Folder\A.csproj", 1);
        array.SetValue("B.csproj", 2);
        var startup = IdeReports.StartupProjects(array);
        Check(startup.SequenceEqual(new[] { @"Folder\A.csproj", "B.csproj" }), "one-based startup array");
        var project = new ProjectInfo
        {
            name = "A", path = @"S:\src\Sample\Folder\A.csproj", uniqueName = startup[0],
            targetFrameworks = new[] { "net48" }, references = new[] { "System" }
        };
        var report = Parse(IdeReports.Solution(Solution, "Release", "Any CPU", startup,
            Enumerable.Repeat(project, IdeReports.MaxProjects + 1), new List<string> { "partial data" }));
        var projects = (object[])report["projects"];
        Check((string)report["solution"] == Solution && (string)report["configuration"] == "Release" &&
              (string)report["platform"] == "Any CPU", "solution and configuration");
        Check((bool)report["truncated"] && projects.Length == IdeReports.MaxProjects &&
              ((object[])report["warnings"]).Length == 1, "project limits and warnings");
        var first = (Dictionary<string, object>)projects[0];
        Check((string)first["uniqueName"] == startup[0] && (string)((object[])first["references"])[0] == "System",
              "project references and folder path");

        Check(IdeReports.Position(0) == 1 && IdeReports.Position(15) == 16, "one-based location");
        Check(IdeReports.Position(null) == null && IdeReports.Position(-1) == null &&
              IdeReports.Position(int.MaxValue) == null, "missing coordinates");
        Check(IdeReports.Severity("EC_ERROR") == "error" && IdeReports.Severity(1) == "warning" &&
              IdeReports.Severity("EC_MESSAGE") == "message" && IdeReports.Severity(null) == null,
              "Error List levels");
        var entry = new Diagnostic
        {
            file = @"S:\src\Sample\App\Demo.cs", line = 1, column = null, severity = "error",
            code = "CS1002", message = "Missing \";\"\n\u4e2d\u6587", project = "A"
        };
        var args = new Dictionary<string, string> { ["file"] = "app/./DEMO.cs" };
        report = Parse(IdeReports.Errors(Solution, args,
            new[] { new Diagnostic { file = @"Other\Demo.cs" }, new Diagnostic(), entry }));
        var rows = (object[])report["diagnostics"];
        Check(rows.Length == 1 && !(bool)report["truncated"], "exact normalized file filter");
        var diagnostic = (Dictionary<string, object>)rows[0];
        Check((string)diagnostic["message"] == entry.message && (string)diagnostic["code"] == entry.code &&
              diagnostic["column"] == null && (int)diagnostic["line"] == 1, "JSON escape and unavailable column");
        report = Parse(IdeReports.Errors(Solution, null, new Diagnostic[0]));
        Check(((object[])report["diagnostics"]).Length == 0 && !(bool)report["truncated"],
              "empty Error List");
        report = Parse(IdeReports.Errors(Solution, null, new[] { new Diagnostic() }));
        Check(((object[])report["warnings"]).Length == 1, "incomplete Error List row");
        args["file"] = entry.file;
        report = Parse(IdeReports.Errors(Solution, args,
            Enumerable.Repeat(new Diagnostic { file = "Other.cs" }, 210)
                .Concat(Enumerable.Repeat(entry, IdeReports.MaxDiagnostics + 1))));
        Check((bool)report["truncated"] && ((object[])report["diagnostics"]).Length == IdeReports.MaxDiagnostics,
              "limit applies after filtering");
        foreach (var badFilter in new[] { "", " ", "S:relative.cs", @"\relative.cs" })
        {
            args["file"] = badFilter;
            try { IdeReports.Errors(Solution, args, new Diagnostic[0]); }
            catch (ArgumentException) { Check(true, "invalid file"); continue; }
            throw new Exception("Accepted bad filter: " + badFilter);
        }
        Console.WriteLine(_checks + " IDE report checks passed.");
    }
}
