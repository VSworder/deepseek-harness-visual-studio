using System;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;

internal static class ProjectImpactTests
{
    private static int _checks;
    private static void Check(bool value, string label)
    {
        if (!value) throw new Exception(label);
        _checks++;
    }

    public static void Main()
    {
        var graph = new ProjectImpact();
        foreach (var key in new[] { "App", "Lib", "Z/Tests", "B/Tests", "UI", "Unused" })
            graph.Add(key.Split('/').Last(), key);
        Check(graph.Count == 6 && !graph.Contains(null), "unique keys and no null");
        Check(!graph.Connect("App", "Tests") && !graph.Connect(null, "App"), "no guesses from project names");
        Check(graph.Connect("App", "LIB") && graph.Connect("app", "Lib"), "case-insensitive IDs");
        Check(graph.Connect("Z/Tests", "App") && graph.Connect("B/Tests", "App"), "same display name");
        graph.Connect("UI", "Z/Tests");
        graph.Connect("UI", "B/Tests");
        graph.Connect("Lib", "UI");
        graph.Connect("Lib", "Lib");
        Check(graph.Projects.Single(p => p.uniqueName == "App").dependencies.Single() == "Lib", "duplicate edge");
        var steps = graph.Trace(new[] { "lib" });
        Check(steps.Select(p => p.uniqueName).SequenceEqual(new[] { "Lib", "App", "B/Tests", "Z/Tests", "UI" }),
            "stable breadth first, no cycle or unrelated project");
        Check(steps.Select(p => p.depth).SequenceEqual(new[] { 0, 1, 2, 2, 3 }), "distances");
        Check(steps[0].via == null && steps[4].via == "B/Tests", "one shortest explanation");
        var linked = graph.Trace(new[] { "Z/Tests", "Lib", "lib", "App" });
        Check(linked.Take(3).All(p => p.depth == 0 && p.via == null), "owners cannot shadow each other");
        Check(linked.Length == 5 && linked.Last().depth == 1 && linked.Last().via == "Z/Tests", "shorter path from linked owner");
        Check(graph.AffectedEdges(linked).Count() == 7, "batch keeps both branches and cycles");
        Check(!graph.AffectedEdges(graph.Trace(new[] { "Unused" })).Any(), "no unrelated edges");
        Check(graph.Trace(new[] { "Unused" }).Single().uniqueName == "Unused", "isolated file owner");
        Check(new JavaScriptSerializer().Serialize(linked).Contains("\"via\":\"Z/Tests\""), "serialized evidence");
        bool rejected = false;
        try { graph.Trace(Array.Empty<string>()); } catch (ArgumentException) { rejected = true; }
        Check(rejected, "missing ownership must fail");
        Console.WriteLine("Project impact: " + _checks + " checks passed.");
    }
}
