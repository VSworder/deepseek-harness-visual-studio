// Compile with src/DeepSeekHarness.VS/SearchReports.cs and System.Web.Extensions.dll.
// These tests use synthetic paths and data only. No running IDE or workspace is needed.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Json = System.Collections.Generic.Dictionary<string, object>;
using Args = System.Collections.Generic.Dictionary<string, string>;

internal static class SearchReportsTests
{
    private const string Solution = @"S:\src\Sample\Sample.sln";
    private const string Document = @"S:\src\Sample\App\Main.cs";
    private static int _checks;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static void Reject(Action action, string field)
    {
        try { action(); }
        catch (ArgumentException error)
        {
            Check(error.Message.Contains(field), "error identifies " + field + ": " + error.Message);
            return;
        }
        throw new Exception("Accepted invalid argument: " + field);
    }

    private static Json Parse(string text) => (Json)new JavaScriptSerializer().DeserializeObject(text);

    private static Args Location(string file = "App/Main.cs") =>
        new Args { ["file"] = file, ["line"] = "1", ["column"] = "8" };

    private static void CheckSchema(bool references)
    {
        var schema = Parse(SearchQuery.Schema(references));
        var fields = (Json)schema["properties"];
        var required = references ? new[] { "file", "line", "column" } : new[] { "name" };
        Check((string)schema["type"] == "object" && !(bool)schema["additionalProperties"], "closed schema");
        Check(((object[])schema["required"]).SequenceEqual(required), "required fields");
        Check(fields.Count == required.Length + (references ? 1 : 2) && fields.ContainsKey("project"), "optional project");
        if (!references)
            Check((string)((Json)fields["language"])["default"] == "managed", "default language");
        foreach (var field in required.Concat(new[] { "project" }))
        {
            var item = (Json)fields[field];
            if (field == "line" || field == "column")
                Check((string)item["type"] == "integer" && (int)item["minimum"] == 1 &&
                      (int)item["maximum"] == int.MaxValue, "1-based " + field);
            else
                Check((string)item["type"] == "string" && (int)item["minLength"] == 1, "non-empty " + field);
        }
    }

    private static void CheckQueries()
    {
        var find = SearchQuery.Parse(false, new Args { ["name"] = "\u5904\u7406", ["project"] = "App UI" });
        Check(find.Name == "\u5904\u7406" && find.Project == "App UI" && find.File == null, "exact name and project");
        Check(SearchQuery.Parse(false, new Args { ["name"] = "Foo" }).Project == null, "no project filter");
        Check(!find.Cpp && SearchQuery.Parse(false, new Args { ["name"] = "Add", ["language"] = "cpp" }).Cpp, "native opt in");
        Check(SearchQuery.Parse(true, Location("src/Types.HPP")).Cpp, "native extension");
        Reject(() => SearchQuery.Parse(false, new Args { ["name"] = "Add", ["language"] = "all" }), "language");
        var unexpected = Location();
        unexpected["language"] = "cpp";
        Reject(() => SearchQuery.Parse(true, unexpected), "language");
        Reject(() => SearchQuery.Parse(false, null), "name");
        Reject(() => SearchQuery.Parse(false, new Args()), "name");
        Reject(() => SearchQuery.Parse(false, new Args { ["name"] = "Foo", ["file"] = "X.cs" }), "file");
        foreach (var name in new[] { null, "", " ", "A.B", "A B", "Run()", "Run*", "R?n", "List<T>", "x\n" })
            Reject(() => SearchQuery.Parse(false, new Args { ["name"] = name }), "name");

        var location = Location("App/../App/./Main.cs");
        location["project"] = "App UI";
        var query = SearchQuery.Parse(true, location);
        Check(query.Name == null && query.Project == "App UI" && query.Line == 1 && query.Column == 8,
              "reference anchor and project");
        Check(query.ResolveFile(Solution) == Document, "solution-relative file");
        Check(SearchQuery.Parse(true, Location("../Shared/File.cs")).ResolveFile(Solution)
              == @"S:\src\Shared\File.cs", "linked file outside solution directory");
        Check(SearchQuery.Parse(true, Location(@"X:\Tools\Foo.vb")).ResolveFile(Solution)
              == @"X:\Tools\Foo.vb", "external absolute path");
        Check(SearchQuery.Parse(true, Location(@"\\server\share\dir\..\Foo.cs")).ResolveFile(Solution)
              == @"\\server\share\Foo.cs", "UNC path");
        Reject(() => query.ResolveFile("relative.sln"), "solution");
        Reject(() => SearchQuery.Parse(true, new Args { ["name"] = "Run" }), "name");
        foreach (var field in new[] { "file", "line", "column" })
        {
            var missing = Location();
            missing.Remove(field);
            Reject(() => SearchQuery.Parse(true, missing), field);
        }
        foreach (var value in new[] { null, "", " ", "-1", "0", "1.5", "2e1", "+1", "2147483648", "3\0" })
        {
            var args = Location();
            args["line"] = value;
            Reject(() => SearchQuery.Parse(true, args), "line");
            args = Location();
            args["column"] = value;
            Reject(() => SearchQuery.Parse(true, args), "column");
        }
        foreach (var path in new[] { "", " ", "S:File.cs", @"\File.cs", "/File.cs", @"\\server", @"\\server\share",
                                     @"\\.\pipe\test", "A:dir/File.cs", "file.cs:stream", "dir/", "..", "*.cs", "a\0b" })
            Reject(() => SearchQuery.Parse(true, Location(path)).ResolveFile(Solution), "file");
        foreach (var project in new[] { null, "  ", "App\nUI" })
        {
            var args = Location();
            args["project"] = project;
            Reject(() => SearchQuery.Parse(true, args), "project");
            Reject(() => SearchQuery.Parse(false, new Args { ["name"] = "Run", ["project"] = project }), "project");
        }
    }

    private static SearchHit Hit(int line, string project = "A", string signature = "Run(int)",
                                 int column = 5, string file = Document) => new SearchHit
    {
        project = project, signature = signature, language = "C#", kind = "Method",
        line = line, column = column, file = file
    };

    private static void CheckReports(bool references)
    {
        var field = references ? "references" : "symbols";
        var root = Hit(3, signature: "M(\"\u4e2d\u6587\")");
        var hits = new[] { Hit(10), Hit(2, "B"), Hit(2), Hit(2, signature: "Run(string)"),
                           Hit(2, column: 7), Hit(2), Hit(2, file: "s:/src/sample/App/main.cs") };
        var warnings = new[] { "second", null, "first", "second", " " };
        string Render(IEnumerable<SearchHit> rows, bool partial = false) =>
            SearchReports.Render(references, Solution, root, rows, warnings, partial);
        var first = Render(hits);
        Check(first == SearchReports.Render(references, Solution, root, hits.Reverse(), warnings.Reverse(), false),
              "stable ordering for " + field);
        var report = Parse(first);
        Check((string)report["solution"] == Solution && report.ContainsKey("symbol") == references &&
              !report.ContainsKey(references ? "symbols" : "references"), "response shape for " + field);
        if (references) Check((string)((Json)report["symbol"])["signature"] == root.signature, "target symbol JSON");
        var matches = ((object[])report[field]).Cast<Json>().ToArray();
        Check(matches.Length == 5 && !(bool)report["truncated"], "duplicate locations coalesced");
        Check((string)matches[0]["signature"] == "Run(int)" && (string)matches[1]["signature"] == "Run(string)",
              "overload identity");
        Check((int)matches[2]["column"] == 7 && (int)matches[3]["line"] == 10 &&
              (string)matches[4]["project"] == "B", "numeric locations and linked projects");
        Check((string)matches[0]["file"] == Document && (string)matches[0]["language"] == "C#" &&
              (string)matches[0]["kind"] == "Method", "hit metadata");
        Check(((object[])report["warnings"]).SequenceEqual(new[] { "first", "second" }), "unique warnings");

        var empty = Parse(SearchReports.Render(references, Solution, root, Array.Empty<SearchHit>(), null, true));
        Check(((object[])empty[field]).Length == 0 && ((object[])empty["warnings"]).Length == 0 &&
              (bool)empty["truncated"], "preserve upstream truncation");
        var full = Enumerable.Range(1, 200).Select(i => Hit(i)).ToArray();
        var atLimit = Parse(Render(full.Concat(full)));
        Check(((object[])atLimit[field]).Length == 200 && !(bool)atLimit["truncated"], "deduplicate before limit");
        var overLimit = Parse(Render(new[] { Hit(201) }.Concat(full.Reverse())));
        var capped = (object[])overLimit[field];
        Check(SearchReports.Limit == 200 && capped.Length == 200 && (bool)overLimit["truncated"] &&
              (int)((Json)capped[199])["line"] == 200, "sort before truncating " + field);
    }

    private static void CheckPages(bool references)
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var pages = new SearchPages(() => now);
        var args = references ? Location() : new Args { ["name"] = "Run" };
        SearchQuery Query(Args fields) => SearchQuery.Parse(references, fields, pages: pages);
        var props = (Json)Parse(SearchQuery.Schema(references, paged: true))["properties"];
        Check((int)((Json)props["pageSize"])["maximum"] == 200 && props.ContainsKey("cursor"), "paging schema");
        foreach (string size in new[] { "-1", "0", "201", "1.5", "2147483648" })
            Reject(() => Query(new Args(args) { ["pageSize"] = size }), "pageSize");
        Reject(() => SearchQuery.Parse(references, new Args(args) { ["pageSize"] = "2" }), "pageSize");
        Reject(() => Query(new Args(args) { ["cursor"] = "123" }), "cursor");
        var root = Hit(9);
        var hits = Enumerable.Range(1, 403).Select(i => Hit(i)).ToArray();
        var field = references ? "references" : "symbols";
        Json Render(IEnumerable<SearchHit> locations, bool partial = false) => Parse(SearchReports.Render(
            references, Solution, root, locations, new[] { "note" }, partial, Query(args)));
        var first = Render(hits.Reverse().Concat(hits));
        Check((bool)first["truncated"] && !(bool)first["incomplete"] && (int)first["snapshotCount"] == 403,
            "page boundary differs from source truncation");
        var cursor = (string)first["nextCursor"];
        var resume = new Args(args) { ["cursor"] = cursor };
        Reject(() => pages.Next(Query(new Args(resume) { ["pageSize"] = "3" })), "cursor");
        Reject(() => pages.Next(Query(new Args(resume) { ["project"] = "App" })), "cursor");
        Reject(() => pages.Next(Query(new Args(resume) { [references ? "column" : "name"] = references ? "7" : "Go" })), "cursor");
        var other = references ? new Args { ["name"] = "Run" } : Location();
        other["cursor"] = cursor;
        Reject(() => pages.Next(SearchQuery.Parse(!references, other, pages: pages)), "cursor");
        Reject(() => new SearchPages().Next(Query(resume)), "cursor");
        hits[200].line = 999;
        root.line = 777;
        var text = pages.Next(Query(resume));
        Check(text == pages.Next(Query(resume)), "stable retry");
        var second = Parse(text);
        Check((int)second["offset"] == 200 && (string)first["capturedAtUtc"] == (string)second["capturedAtUtc"],
            "same snapshot");
        if (references) Check((int)((Json)second["symbol"])["line"] == 9, "copied anchor");
        var last = Parse(pages.Next(Query(new Args(args) { ["cursor"] = (string)second["nextCursor"] })));
        Check(!(bool)last["truncated"] && last["nextCursor"] == null && (int)last["offset"] == 400, "last page");
        var lines = new[] { first, second, last }.SelectMany(page => (object[])page[field]).Cast<Json>().Select(row => (int)row["line"]);
        Check(lines.SequenceEqual(Enumerable.Range(1, 403)), "snapshot detached, deduplicated and sorted across pages");
        now = now.AddMinutes(2);
        Reject(() => pages.Next(Query(resume)), "cursor");
        cursor = (string)Render(hits)["nextCursor"];
        for (int i = 0; i < SearchPages.Capacity; i++) Render(hits);
        Reject(() => pages.Next(Query(new Args(args) { ["cursor"] = cursor })), "cursor");
        var many = Render(Enumerable.Range(1, SearchPages.MaxRows + 1).Select(i => Hit(i)));
        Check((bool)many["incomplete"] && (int)many["snapshotCount"] == SearchPages.MaxRows, "collection limit");
        args["pageSize"] = "1";
        var partial = Render(new[] { Hit(1), Hit(2) }, true);
        var rest = Parse(pages.Next(Query(new Args(args) { ["cursor"] = (string)partial["nextCursor"] })));
        Check((bool)rest["truncated"] && (bool)rest["incomplete"] && rest["nextCursor"] == null, "upstream truncation on final page");
        var longText = new string('x', 16384);
        var huge = Render(Enumerable.Range(1, 80).Select(i => Hit(i, signature: longText)));
        Check((bool)huge["incomplete"] && (int)huge["snapshotCount"] < 64, "retained text budget");
    }

    private static int Main()
    {
        try
        {
            CheckSchema(false);
            CheckSchema(true);
            var fileSchema = Parse(SearchQuery.Schema(true, fileOnly: true));
            Check(((object[])fileSchema["required"]).SequenceEqual(new[] { "file" }), "document requires file");
            Check(((Json)fileSchema["properties"]).Count == 2, "file and project only");
            var docQuery = SearchQuery.Parse(true, new Args { ["file"] = "App/Main.cs", ["project"] = "App" }, true);
            Check(docQuery.ResolveFile(Solution) == Document && docQuery.Project == "App", "document relative path");
            Reject(() => SearchQuery.Parse(true, Location(), true), "line");
            Reject(() => SearchQuery.Parse(true, new Args(), true), "file");
            CheckQueries();
            CheckReports(false);
            CheckReports(true);
            CheckPages(false);
            CheckPages(true);
            Console.WriteLine(_checks + " search report checks passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
