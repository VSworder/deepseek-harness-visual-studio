// Compile with EditorReports.cs and System.Web.Extensions.dll. No IDE or files required.
using System;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class EditorReportsTests
{
    private const string File = @"S:\Sample\Main.cs";
    private static readonly string[] None = Array.Empty<string>();
    private static int _checks;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static Json Parse(string text) => (Json)new JavaScriptSerializer().DeserializeObject(text);

    private static void Paths()
    {
        var env = Parse(EditorReports.Environment(@"S:\Sample\App.sln", @"S:\Sample\", 23,
            new[] { @"S:\Sample", null, "", @"s:\sample", @"S:\Shared" }, None));
        Check((string)env["ide"] == "Visual Studio" && (int)env["pid"] == 23, "bridge instance");
        Check((string)env["solution"] == @"S:\Sample\App.sln" && (string)env["folder"] == @"S:\Sample\",
            "current solution and folder");
        Check(((object[])env["workspaceFolders"]).SequenceEqual(new[] { @"S:\Sample", @"S:\Shared" }) &&
            !(bool)env["truncated"], "workspace paths remain separate and unique");
        var warning = new[] { "unavailable" };
        env = Parse(EditorReports.Environment(null, "", 23, None, warning));
        Check(env["solution"] == null && env["folder"] == null && (int)env["pid"] == 23 &&
            ((object[])env["warnings"]).SequenceEqual(warning), "solution service failure still identifies process");

        var paths = Enumerable.Range(0, 200).Select(i => @"S:\Sample\" + i + ".cs").ToArray();
        env = Parse(EditorReports.Environment(null, null, 1, paths.Concat(new[] { File }), None));
        Check((bool)env["truncated"] && ((object[])env["workspaceFolders"]).Length == 200, "workspace limit");
        var open = Parse(EditorReports.OpenFiles(null, None, None));
        Check(open["activeFile"] == null && ((object[])open["files"]).Length == 0 &&
            !(bool)open["truncated"], "no documents");
        open = Parse(EditorReports.OpenFiles(File, new[] { "Untitled", File.ToLowerInvariant(), null, " " }, None));
        var files = ((object[])open["files"]).Cast<Json>().ToArray();
        Check((string)open["activeFile"] == File && files.Length == 2, "active file and duplicate moniker");
        Check((string)files[0]["file"] == File && (bool)files[0]["active"] && !(bool)files[1]["active"],
            "active marker and order");
        open = Parse(EditorReports.OpenFiles(File, None, warning));
        Check(((object[])open["files"]).Length == 1 && ((object[])open["warnings"]).Length == 1,
            "preserve active path when enumeration fails");
        open = Parse(EditorReports.OpenFiles(null, paths.Concat(paths), None));
        Check(!(bool)open["truncated"] && ((object[])open["files"]).Length == 200, "deduplicate before cap");
        open = Parse(EditorReports.OpenFiles(File, paths, None));
        files = ((object[])open["files"]).Cast<Json>().ToArray();
        Check((bool)open["truncated"] && files.Length == 200 && (string)files[0]["file"] == File,
            "active file survives truncation");
    }

    private static void Selections()
    {
        var missing = Parse(EditorReports.Selection(null, null, null, new[] { "No active text editor." }));
        Check((string)missing["kind"] == "unavailable" && missing["file"] == null && missing["text"] == null &&
              missing["line"] == null && missing["column"] == null && ((object[])missing["warnings"]).Length == 1,
              "no active text view");
        var caret = new EditorSpan(3, 2, 3, 2);
        var empty = Parse(EditorReports.Selection("", caret, "", None));
        Check((string)empty["kind"] == "caret" && empty["file"] == null && (string)empty["text"] == "",
            "unsaved buffer and empty line");
        Check((int)empty["line"] == 4 && (int)empty["column"] == 3 && empty["endLine"] == null &&
            empty["endColumn"] == null, "one-based caret");
        var partial = Parse(EditorReports.Selection(File, caret, null, new[] { "Cannot read buffer" }));
        Check((int)partial["line"] == 4 && partial["text"] == null && ((object[])partial["warnings"]).Length == 1,
            "failed read differs from empty line");
        const string source = "\"unsaved\"\r\n\t\U0001F604";
        var selected = Parse(EditorReports.Selection(File, new EditorSpan(7, 3, 6, 0), source, None));
        Check((string)selected["kind"] == "selection" && (string)selected["file"] == File &&
              (string)selected["text"] == source, "unsaved text, escaping and line endings");
        Check((int)selected["line"] == 7 && (int)selected["column"] == 1 && (int)selected["endLine"] == 8 &&
              (int)selected["endColumn"] == 4, "backwards multiline range normalized with exclusive end");
        var reverse = new EditorSpan(1, 9, 1, 4);
        Check(reverse.Column == 4 && reverse.EndColumn == 9 && !reverse.IsCaret, "backwards same line");
        foreach (int bad in new[] { -1, int.MaxValue })
        {
            try { new EditorSpan(0, 0, 1, bad); }
            catch (ArgumentException) { _checks++; continue; }
            throw new Exception("Accepted an invalid coordinate.");
        }

        foreach (var range in new[] { caret, new EditorSpan(0, 0, 2, 0) })
        {
            Json Sample(string text, bool clipped = false) =>
                Parse(EditorReports.Selection(File, range, text, None, clipped));
            string prefix = new string('x', 7999);
            var exact = Sample(prefix + "!");
            Check((int)exact["maxChars"] == 8000 && !(bool)exact["truncated"], "exact limit");
            var longer = Sample(prefix + "ab");
            Check((bool)longer["truncated"] && (string)longer["text"] == prefix + "a", "bounded prefix");
            Check((string)Sample(prefix + "\U0001F604")["text"] == prefix, "no split surrogate pair");
            Check((string)Sample(prefix + "\r\n")["text"] == prefix, "no split CRLF");
            var emoji = Sample(new string('x', 7998) + "\U0001F604!");
            Check(((string)emoji["text"]).EndsWith("\U0001F604", StringComparison.Ordinal), "preserve complete emoji");
            var edges = Sample("\uDE04ok\uD83D");
            Check((string)edges["text"] == "ok" && (bool)edges["truncated"], "partial selection edges");
            Check((bool)Sample("short", true)["truncated"], "preserve upstream truncation");
        }
    }

    private static int Main()
    {
        try
        {
            Paths();
            Selections();
            Console.WriteLine(_checks + " editor report checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
