// Compile with ProjectBuild.cs, BuildReports.cs, IdeReports.cs and System.Web.Extensions.dll.
// The graph and build callbacks here are synthetic. No running VS or disk access.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Entry = DeepSeekHarness.VS.ProjectBuild.Entry;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class ProjectBuildTests
{
    private static int _checks;

    private static void Check(bool value, string label)
    {
        if (!value) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { _checks++; return; }
        throw new Exception("Accepted: " + label);
    }

    private static void Arguments()
    {
        var request = new Dictionary<string, string>();
        Check(ProjectBuild.Parse(request) == null, "default solution build");
        request["timeoutSeconds"] = "600";
        Check(ProjectBuild.Parse(request) == null, "unscoped timeout");
        foreach (var name in new[] { "Core", @"src\My App\App.csproj", "库", new string('a', 512) })
        {
            request["project"] = name;
            Check(ProjectBuild.Parse(request) == name, "exact selector preserved");
        }
        foreach (var name in new[] { null, "", " ", "\t", "A\nB", "A\0B", "A\u202EB", "A\u2028B", new string('a', 513) })
        {
            request["project"] = name;
            Reject<ArgumentException>(() => ProjectBuild.Parse(request), "bad selector");
        }
        request["project"] = "Core";
        request["runner"] = "test_explorer";
        Reject<ArgumentException>(() => ProjectBuild.Parse(request), "unknown build option");
    }

    private static Entry Item(string name, string configuration = "Debug|x64") =>
        new Entry(Guid.NewGuid(), name + ".csproj", @"S:\Src\" + name + ".csproj", configuration);

    private static ProjectBuild Graph(Entry root, params Entry[] children) =>
        ProjectBuild.Capture(root, item => item, item => item == root ? children : Array.Empty<Entry>());

    private static void Approval()
    {
        Entry app = Item("App"), core = Item("Core"), leaf = Item("Leaf"), ui = Item("UI");
        var edges = new Dictionary<Entry, Entry[]>
        {
            [app] = new[] { ui, core }, [core] = new[] { leaf }, [ui] = new[] { leaf }, [leaf] = new[] { app }
        };
        var approval = ProjectBuild.Capture(app, item => item, item => edges[item]);
        Check(approval.Target == app, "target preserved");
        Check(approval.Dependencies.SequenceEqual(new[] { core, leaf, ui }), "transitive, deduplicated, cycle-safe");
        Check(approval.Prompt.Contains(app.File) && approval.Prompt.Contains(app.Configuration) &&
              approval.Prompt.Contains(leaf.File) && approval.Prompt.Contains(core.UniqueName), "approval scope");
        Check(Graph(app).Prompt.Contains("No dependencies"), "known empty set");
        approval.Verify(Graph(app, ui, leaf, core));
        Check(true, "dependency order is immaterial");
        Reject<InvalidOperationException>(() => approval.Verify(null), "missing target after approval");
        Reject<InvalidOperationException>(() => approval.Verify(Graph(app, core, ui)), "removed dependency");
        Reject<InvalidOperationException>(() => approval.Verify(Graph(app, core, ui, leaf, Item("New"))), "added dependency");
        Reject<InvalidOperationException>(() => approval.Verify(Graph(app, core, ui, Item("Leaf"))), "dependency GUID changed");
        Reject<InvalidOperationException>(() => Graph(app, core, Item("Core")), "ambiguous dependency identity");
        foreach (var changed in new[] {
            Item("App"), new Entry(app.Id, "Other", app.File, app.Configuration),
            new Entry(app.Id, app.UniqueName, @"S:\Moved.csproj", app.Configuration),
            new Entry(app.Id, app.UniqueName, app.File, "Debug|Win32")
        })
            Reject<InvalidOperationException>(() => approval.Verify(Graph(changed, ui, core, leaf)), "mutated target");
        Reject<InvalidOperationException>(() => new Entry(Guid.Empty, app.UniqueName, app.File, app.Configuration), "empty ID");
        Reject<InvalidOperationException>(() => new Entry(app.Id, "", app.File, app.Configuration), "missing unique name");
        Reject<InvalidOperationException>(() => new Entry(app.Id, app.UniqueName, "src", app.Configuration), "relative path");
        Reject<InvalidOperationException>(() => new Entry(app.Id, app.UniqueName, app.File, "Debug\r|x64"), "invalid label");
        Reject<InvalidOperationException>(() => Graph(app, Enumerable.Range(1, 200).Select(i => Item("P" + i)).ToArray()), "too many projects");
        Reject<InvalidOperationException>(() => Graph(app, Enumerable.Repeat(core, 2001).ToArray()), "too many edges");
    }

    private static void Outcomes()
    {
        Entry app = Item("App"), core = Item("Core", "Debug|Any CPU");
        var scope = Graph(app, core);
        var json = new JavaScriptSerializer();
        Json Result(BuildObservation run) => (Json)json.DeserializeObject(json.Serialize(run.Report(
            @"S:\Test.sln", "Debug|Any CPU", false, null, null)));
        BuildObservation Start()
        {
            var run = new BuildObservation(scope);
            run.Start(0);
            run.Begin(11);
            run.Accepted(11);
            return run;
        }

        var current = Start();
        current.ObserveProject(core, null, false);
        current.ObserveProject(core, true, false);
        current.ObserveProject(app, null, false);
        current.ObserveProject(app, true, false);
        current.Done(true, true, false);
        var report = Result(current);
        Check((string)report["project"] == "App.csproj" && (string)report["projectPath"] == app.File, "target name and path");
        Check((string)report["configuration"] == "Debug|Any CPU" && (string)report["projectConfiguration"] == "Debug|x64", "mapped configuration");
        Check(((object[])report["dependencies"]).Single().Equals("Core.csproj"), "dependency list");
        Check((bool)report["projectObserved"] && (bool)report["succeeded"] && ((object[])report["warnings"]).Length == 0, "completed project");
        var observed = ((object[])report["observedProjects"]).Cast<Json>().ToArray();
        Check(observed.Length == 2 && (string)observed[0]["project"] == core.UniqueName &&
            (string)observed[0]["configuration"] == core.Configuration &&
            (string)observed[1]["configuration"] == app.Configuration, "one row per project and configuration");
        Check(observed.All(o => (bool)o["completed"] && (bool)o["inScope"] && (bool)o["succeeded"]), "scope and completion evidence");
        current = Start();
        current.Done(true, false, false);
        current.ObserveProject(app, true, false);
        report = Result(current);
        Check(!(bool)report["projectObserved"] && !(bool)report["succeeded"] && !current.BuildFailed &&
            ((object[])report["warnings"]).Any(w => w.ToString().Contains("up to date")), "up-to-date or skipped, no late event");
        current = Start();
        current.ObserveProject(app, false, true);
        current.Done(true, false, false);
        Check(!current.Succeeded && current.Cancelled, "cancelled project never reported as successful");
        current = Start();
        current.ObserveProject(app, null, false);
        current.ObserveProject(core, true, false);
        current.Done(true, true, false);
        Check(!current.Succeeded && !current.ProjectObserved, "dependency alone cannot confirm target");
        current = Start();
        current.ObserveProject(new Entry(app.Id, app.UniqueName, app.File, "Release|x64"), true, false);
        current.Done(true, true, false);
        Check(!current.Succeeded && !current.ProjectObserved, "wrong target configuration");
        foreach (var extra in new[] {
            Item("Unrelated"), Item("App"), new Entry(core.Id, core.UniqueName, core.File, "Release|x64"),
            new Entry(core.Id, core.UniqueName, @"S:\Other.csproj", core.Configuration)
        })
        {
            current = Start();
            current.ObserveProject(extra, null, false);
            current.ObserveProject(app, true, false);
            current.Done(true, true, false);
            report = Result(current);
            var first = (Json)((object[])report["observedProjects"])[0];
            Check(!current.Succeeded && current.ProjectObserved && !((bool)first["inScope"]) &&
                !(bool)first["completed"] && ((object[])report["warnings"]).Length > 0, "unexpected Begin invalidates success");
        }
        current = Start();
        current.ObserveProject(app, true, false);
        current.ObserveProject(core, false, false);
        current.Done(true, true, false);
        Check(!current.Succeeded && current.BuildFailed, "failed dependency overrides VS summary");
        current = Start();
        current.Unverified("Configuration unavailable");
        current.ObserveProject(app, true, false);
        current.Done(true, true, false);
        Check(!current.Succeeded && current.Warnings.Contains("Configuration unavailable"), "missing identity invalidates success");
        current = Start();
        current.ObserveProject(app, true, false);
        current.Done(true, true, false);
        Check(current.Succeeded, "up-to-date dependencies need no events");
    }

    private static void Main()
    {
        Arguments();
        Approval();
        Outcomes();
        Console.WriteLine("Project builds: " + _checks + " checks passed.");
    }
}
