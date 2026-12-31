// Compile with IdeReports.cs, DiagnosticSnapshots.cs and System.Web.Extensions.dll.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class DiagnosticSnapshotsTests
{
    private const string Solution = @"S:\src\Sample\Sample.sln";
    private const string File = @"S:\src\Sample\App\Program.cs";
    private static int _checks;

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("Failed: " + name);
        _checks++;
    }

    private static void Reject(Action call, string name)
    {
        try { call(); }
        catch (ArgumentException) { Check(true, name); return; }
        throw new Exception("Accepted: " + name);
    }

    private static Diagnostic Row(int line = 7) => new Diagnostic
    {
        file = File, line = line, column = 2, code = "CS1002", severity = "error",
        message = "Missing \";\"\n\u4e2d\u6587", project = "App"
    };

    private static Json Read(DiagnosticSnapshots history, IEnumerable<Diagnostic> rows,
                             string since = null, string file = null, string solution = Solution, string filter = "all")
    {
        var args = new Dictionary<string, string>();
        if (since != null) args.Add("since", since);
        if (file != null) args.Add("file", file);
        var report = IdeReports.ReadErrors(solution, args, rows);
        return (Json)new JavaScriptSerializer().DeserializeObject(history.Report(report, args, new { filter }));
    }

    private static string Id(Json result) => (string)result["snapshotId"];
    private static Json Delta(Json result) => (Json)result["delta"];
    private static Json[] Rows(Json result, string key) => ((object[])result[key]).Cast<Json>().ToArray();

    private static void Difference()
    {
        var history = new DiagnosticSnapshots();
        var original = Row();
        var baseline = Read(history, new[] { original, original, Row(10), Row(11) });
        Check(Guid.TryParseExact(Id(baseline), "N", out _) && Delta(baseline) == null &&
              Rows(baseline, "diagnostics").Length == 4, "first call returns a complete baseline");

        original.message = "mutated";
        var same = Row();
        same.file = @"app/./PROGRAM.cs";
        var result = Read(history, new[] { Row(10), same, Row(15), Row(15) }, Id(baseline));
        var delta = Delta(result);
        Check((string)delta["status"] == "compared" && (string)delta["since"] == Id(baseline) &&
              Id(result) != Id(baseline) && result["diagnostics"] == null, "chained ID, no repeated view");
        Check((int)delta["unchanged"] == 2 && Rows(delta, "added").Select(r => (int)r["line"]).SequenceEqual(new[] { 15, 15 }),
              "reordering, path normalization, duplicate additions");
        var gone = Rows(delta, "resolved");
        Check(gone.Select(r => (int)r["line"]).SequenceEqual(new[] { 7, 11 }) &&
              (string)gone[0]["message"] == same.message, "duplicate removal, display order, immutable baseline");
        Check(((object[])result["warnings"]).Length > 0, "visible rows are not proof of a fix");
        var empty = Read(history, new Diagnostic[0], Id(result));
        Check(Rows(Delta(empty), "resolved").Length == 4 && Rows(Delta(empty), "added").Length == 0,
              "next comparison uses the entire previous view");
        Check(Rows(Delta(Read(history, new[] { Row() }, Id(empty))), "added").Length == 1, "empty baseline");

        var single = Id(Read(history, new[] { Row() }));
        foreach (var change in new Action<Diagnostic>[]
        {
            d => d.file = "Other.cs", d => d.line++, d => d.column = null, d => d.severity = "warning",
            d => d.code = "CS1000", d => d.message += "!", d => d.project = "Other"
        })
        {
            var changed = Row();
            change(changed);
            var pair = Delta(Read(history, new[] { changed }, single));
            Check(Rows(pair, "resolved").Length == 1 && Rows(pair, "added").Length == 1 &&
                  (int)pair["unchanged"] == 0, "each field participates in identity");
        }
    }

    private static void Scope()
    {
        var history = new DiagnosticSnapshots();
        var rows = new[] { Row() };
        var fileId = Id(Read(history, rows, file: "app/PROGRAM.cs"));
        Check((int)Delta(Read(history, rows, fileId, File))["unchanged"] == 1, "equivalent file scopes");
        Reject(() => Read(history, rows, fileId, "Other.cs"), "different file");
        Reject(() => Read(history, rows, fileId), "file to solution");
        Reject(() => Read(history, rows, fileId, File, @"S:\src\Sample\Other.sln"), "another solution in the same folder");
        Reject(() => Read(new DiagnosticSnapshots(), rows, fileId, File), "same solution reopened");
        Reject(() => Read(history, rows, ""), "empty since");

        var allId = Id(Read(history, rows));
        Reject(() => Read(history, rows, allId, File), "solution to file");
        var changed = Read(history, new Diagnostic[0], allId, filter: "warnings");
        Check((string)Delta(changed)["status"] == "unavailable" && !Delta(changed).ContainsKey("resolved") &&
              Rows(changed, "diagnostics").Length == 0 && Id(changed) != null, "changed filters invalidate only the comparison");
        Check((string)Delta(Read(history, rows, Id(changed), filter: "warnings"))["status"] == "compared",
              "filter change gives a fresh baseline");

        history = new DiagnosticSnapshots();
        var first = Id(Read(history, rows));
        for (int i = 1; i < DiagnosticSnapshots.Capacity; ++i) Read(history, rows);
        Check((int)Delta(Read(history, rows, first))["unchanged"] == 1, "oldest ID valid at capacity");
        Reject(() => Read(history, rows, first), "oldest ID evicted after capacity");
    }

    private static void Incomplete()
    {
        var history = new DiagnosticSnapshots();
        var baseline = Id(Read(history, new[] { Row(300) }));
        var full = Enumerable.Range(1, IdeReports.MaxDiagnostics).Select(i => Row(i));
        Check(Id(Read(history, full)) != null, "exactly 200 rows can be compared");
        var overflow = full.Concat(new[] { Row(300) });
        var result = Read(history, overflow, baseline);
        Check(Id(result) == null && (bool)result["truncated"] && Rows(result, "diagnostics").Length == IdeReports.MaxDiagnostics &&
              (string)Delta(result)["status"] == "unavailable" && !Delta(result).ContainsKey("resolved"),
              "an entry beyond the current limit cannot be marked resolved");
        Check(Id(Read(history, overflow)) == null, "truncated baseline is never cached");
        var bad = Row();
        bad.file = @"\not-qualified.cs";
        var huge = Row();
        huge.message = new string('x', DiagnosticSnapshots.MaxTextChars + 1);
        foreach (var invalid in new[] { new Diagnostic(), bad, huge })
        {
            var incomplete = Read(history, new[] { invalid }, baseline);
            Check(Id(incomplete) == null && (string)Delta(incomplete)["status"] == "unavailable" &&
                  !Delta(incomplete).ContainsKey("resolved") && ((object[])incomplete["warnings"]).Length > 0,
                  "incomplete or oversized rows cannot establish a comparison");
        }
        var scoped = Id(Read(history, new[] { Row() }, file: File));
        var skipped = Read(history, new[] { bad }, scoped, File);
        Check(Id(skipped) == null && !Delta(skipped).ContainsKey("resolved"), "invalid path skipped under file scope");
        var missingPath = Row();
        missingPath.file = null;
        skipped = Read(history, new[] { missingPath }, scoped, File);
        Check(Id(skipped) == null && !Delta(skipped).ContainsKey("resolved"), "position without a file is ambiguous");
        skipped = Read(history, new[] { new Diagnostic() }, scoped, File);
        Check(Id(skipped) == null && !Delta(skipped).ContainsKey("resolved"), "blank provider row in file scope");
        var project = new Diagnostic { project = "App", severity = "error", message = "Project could not load." };
        Check((int)Delta(Read(history, new[] { project, Row() }, scoped, File))["unchanged"] == 1,
              "project-level diagnostics do not invalidate a file view");
        Check((int)Delta(Read(history, new[] { Row(300) }, baseline))["unchanged"] == 1, "incomplete reads preserve the baseline");
    }

    private static int Main()
    {
        try
        {
            Difference();
            Scope();
            Incomplete();
            Console.WriteLine(_checks + " diagnostic snapshot checks passed.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
