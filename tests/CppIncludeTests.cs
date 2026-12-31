// Pure C++ include graph tests. Compile with CppIncludes.cs only.
using System;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class CppIncludeTests
{
    private static int _checks;

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
        _checks++;
    }

    private static CppIncludes Graph() => new CppIncludes
    {
        Solution = @"S:\Example.sln", File = @"S:\Lib.h", Project = "App",
        UniqueName = "App.vcxproj", Configuration = "Debug", Platform = "x64", Truncated = false
    };

    private static Json Read(CppIncludes index) => (Json)new JavaScriptSerializer().DeserializeObject(index.Render());
    private static Json[] Rows(Json result, string key) => ((object[])result[key]).Cast<Json>().ToArray();
    private static bool Warns(Json result, string text) =>
        ((object[])result["warnings"]).Cast<string>().Any(w => w.Contains(text));

    private static void Fails(Action read, string reason)
    {
        try { read(); }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains(reason), reason);
            return;
        }
        throw new Exception("Expected " + reason);
    }

    public static void Main()
    {
        var graph = Graph();
        Fails(() => graph.Render(), "absent");
        graph.AddFile(1, @"S:\lib.h");
        graph.AddFile(2, @"S:\A.h");
        graph.AddFile(3, @"S:\B.h");
        graph.AddFile(4, @"S:\Main.cpp");
        graph.AddFile(5, @"S:\Other\Lib.h");
        var result = Read(graph);
        Check((string)result["configuration"] == "Debug" && (string)result["platform"] == "x64", "active configuration");
        Check((string)result["uniqueName"] == "App.vcxproj" && (string)result["file"] == @"S:\Lib.h", "identity");
        Check((int)result["scannedFiles"] == 5 && (int)result["scannedDirectives"] == 0, "empty scan");
        Check(Rows(result, "affectedFiles").Length == 0, "no reverse paths");
        Fails(() => graph.Add(99, 1, false, "Lib.h", false, 1), "outside");

        // A cycle and a diamond. Two directives to the same header retain both positions.
        graph.Add(3, 1, false, "Lib.h", false, 7);
        graph.Add(2, 1, false, "Lib.h", false, 4);
        graph.Add(2, 1, false, "Lib.h", false, 1);
        graph.Add(4, 3, false, "B.h", false, 2);
        graph.Add(4, 2, false, "A.h", false, 1);
        graph.Add(1, 2, false, "A.h", false, 2);
        graph.Add(5, 5, false, "Lib.h", false, 3);
        result = Read(graph);
        var reverse = Rows(result, "includedBy");
        Check(reverse.Length == 3, "same basename and unrelated self-cycle excluded");
        Check(reverse.Select(r => (int)r["line"]).SequenceEqual(new[] { 1, 4, 7 }), "parent ordering");
        var affected = Rows(result, "affectedFiles");
        Check(affected.Select(r => (string)r["file"]).SequenceEqual(new[] { @"S:\A.h", @"S:\B.h", @"S:\Main.cpp" }),
            "cycle excluded and diamond deduplicated");
        Check(affected.Select(r => (int)r["depth"]).SequenceEqual(new[] { 1, 1, 2 }), "shortest distances");
        Check((string)affected[2]["via"] == @"S:\A.h", "deterministic path");
        Check(!(bool)result["truncated"] && (int)result["scannedDirectives"] == 7, "complete graph");

        graph.DirtyFiles.Add(@"S:\Main.cpp");
        graph.Add(1, 999, false, "vector", true, 1);
        graph.Add(1, 1, true, "MISSING", false, 8);
        result = Read(graph);
        var includes = Rows(result, "includes");
        Check(includes.Length == 3 && (bool)includes[0]["system"], "directives sorted by line");
        Check(includes[0]["file"] == null && (string)includes[0]["resolution"] == "outsideScan", "unscanned target");
        Check((string)includes[1]["file"] == @"S:\A.h" && (string)includes[1]["resolution"] == "project", "project target");
        Check(includes[2]["file"] == null && (string)includes[2]["resolution"] == "unresolved", "unresolved ID ignored");
        Check((int)result["unresolved"] == 1 && (int)result["outsideScan"] == 1, "missing counts");
        Check(Warns(result, "unsaved") && Warns(result, "resolve") && Warns(result, "outside"), "incomplete scope visible");
        Check(Rows(result, "includedBy").Length == 3, "unresolved edge not traversed");
        Check(((object[])result["dirtyFiles"]).Length == 1, "dirty file warning scope");

        graph = Graph();
        graph.AddFile(1, graph.File);
        for (int i = 0; i <= CppIncludes.Limit; i++)
        {
            graph.AddFile(i + 2, "Source" + i + ".cpp");
            graph.Add(i + 2, 1, false, "Lib.h", false, 1);
            graph.Add(1, 0, true, "Missing.h", false, i + 1);
        }
        result = Read(graph);
        Check((bool)result["truncated"] && Warns(result, "Partial"), "truncation warning");
        foreach (var key in new[] { "includedBy", "includes", "affectedFiles" })
            Check(Rows(result, key).Length == CppIncludes.Limit, "cap " + key);

        graph = Graph();
        graph.AddFile(1, graph.File);
        graph.Add(1, 1, false, new string('x', 513), false, 0);
        result = Read(graph);
        var row = Rows(result, "includes").Single();
        Check(row["spelling"] == null && (bool)result["truncated"], "huge spelling omitted");
        Check(row["line"] == null && Rows(result, "affectedFiles").Length == 0, "unknown position and self-reference");
        Console.WriteLine("C++ include graph: " + _checks + " checks passed.");
    }
}
