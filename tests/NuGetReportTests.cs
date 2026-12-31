using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class NuGetReportTests
{
    private const string Project = @"S:\Fixture\App\App.csproj";
    private static int _checks;
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception(reason);
        _checks++;
    }
    private static Json[] Rows(Json row, string key) => ((object[])row[key]).Cast<Json>().ToArray();
    private static void Main(string[] args)
    {
        string ide = Path.Combine(args.Single(), @"Common7\IDE");
        var serializer = new JavaScriptSerializer();
        var targets = new Json
        {
            ["net9.0"] = new Json
            {
                ["Top/1.0.1"] = new { type = "package", dependencies = new Json { ["leaf"] = "[1.0.0, 2.0.0)" } },
                ["Leaf/2.0.0"] = new { type = "package" },
                ["Sibling/1.0.0"] = new { type = "project", dependencies = new Json { ["Leaf"] = "1.0.0" } }
            },
            ["net9.0/win-x64"] = new Json
            {
                ["Top/1.0.2"] = new { type = "package", dependencies = new Json { ["Leaf"] = "1.0.0" } },
                ["Leaf/1.1.0"] = new { type = "package" }
            }
        };
        string Fixture(string owner = Project) => serializer.Serialize(new
        {
            version = 3, targets, project = new
            {
                restore = new { projectPath = owner, projectStyle = "PackageReference", sources = new { secret = "private_probe" } },
                frameworks = new Json
                {
                    ["net9.0"] = new { dependencies = new { top = new { target = "Package", version = "[1.0.0, )" } } }
                }
            },
            logs = new[] { new { code = "NU1608", level = "Warning", message = "private_probe" } }
        });
        Json Read(string data, string target = null, string host = null)
        {
            var value = NuGetReport.Read(data, @"S:\Fixture\Example.sln", "App", Project, target, host ?? ide, default);
            Check(!value.Contains("private_probe"), "suppress messages and feeds");
            return (Json)serializer.DeserializeObject(value);
        }
        void Reject(string data, string target = null)
        {
            try { Read(data, target); throw new Exception("Expected error"); }
            catch (InvalidOperationException ex) { Check(!ex.Message.Contains("private_probe"), "invalid data"); }
        }

        var report = Read(Fixture());
        Check(!(bool)report["truncated"], "complete fixture");
        Check(Rows(report, "targets").Length == 2, "target separation");
        var first = Rows(report, "targets").First();
        var packages = Rows(first, "packages");
        Check(packages.Length == 2 && packages.Any(p => (string)p["id"] == "Top" && (bool)p["direct"]), "case-insensitive direct");
        Check(packages.Any(p => (string)p["id"] == "Leaf" && !(bool)p["direct"]), "transitive");
        Check(Rows(first, "constraints").Length == 2, "package and project parents");
        var conflict = Rows(report, "conflicts").Single();
        Check((string)conflict["by"] == "Top" && (string)conflict["id"] == "leaf" &&
            (string)conflict["target"] == "net9.0", "NuGet version range comparison");
        Check((bool)Rows(report, "restoreIssues").Single()["versionConflict"], "restore warning");
        var rid = Read(Fixture(), "net9.0/win-x64");
        Check(Rows(rid, "conflicts").Length == 0 && Rows(rid, "targets").Length == 1, "RID subset");
        var fallback = Read(Fixture(), null, Path.Combine(ide, "MissingService"));
        Check(((object[])fallback["warnings"]).Any(w => ((string)w).Contains("unavailable")), "missing NuGet explicit warning");
        Reject(Fixture(@"S:\Different.csproj"));
        Reject(Fixture(), "missing");
        Reject("[]");
        Reject("{");
        Reject("{\"__type\":\"private_probe\"}");
        Reject(Fixture().Replace("net9.0/win-x64", "https://private_probe"));
        var missing = Read(Fixture().Replace("Leaf/2.0.0", "Other/2.0.0"));
        Check(((object[])missing["warnings"]).Any(w => ((string)w).Contains("edges lack")), "missing edge warning");
        var net = targets["net9.0"];
        targets.Clear();
        targets[".NETCoreApp,Version=v9.0"] = net;
        Check(Rows(Read(Fixture()), "conflicts").Length == 1, "legacy long framework name");
        targets["net9.0"] = Enumerable.Range(0, 550).ToDictionary(i => "Sample" + i + "/1.0.0", i => new { type = "package" });
        var many = Read(Fixture(), "net9.0");
        Check((bool)many["truncated"] && Rows(Rows(many, "targets").Single(), "packages").Length == 500, "bounded rows");
        try
        {
            NuGetReport.Read(Fixture(), "", "", "", null, ide, new CancellationToken(true));
            throw new Exception("Expected cancellation");
        }
        catch (OperationCanceledException) { Check(true, "cancelled"); }
        Console.WriteLine("NuGet report: " + _checks + " checks passed.");
    }
}
