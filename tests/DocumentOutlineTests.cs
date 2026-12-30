// Compile with DocumentOutline.cs, System.Web.Extensions and the VS Roslyn
// assemblies. Pass the VS install root. No IDE or on-disk solution is required.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class DocumentOutlineTests
{
    private static int _checks;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static int Main(string[] args)
    {
        var ide = Path.Combine(args.Single(), @"Common7\IDE");
        AppDomain.CurrentDomain.AssemblyResolve += (sender, request) =>
        {
            var name = new AssemblyName(request.Name).Name + ".dll";
            foreach (var folder in new[] { @"CommonExtensions\Microsoft\VBCSharp\LanguageServices",
                                           "PublicAssemblies", "PrivateAssemblies" })
            {
                var path = Path.Combine(ide, folder, name);
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            return null;
        };
        try { RunAsync().GetAwaiter().GetResult(); }
        catch (Exception ex)
        {
            for (var error = ex; error != null; error = error.InnerException)
                Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            return 1;
        }
        Console.WriteLine("Document outline: " + _checks + " checks passed.");
        return 0;
    }

    private static async Task<Json[]> Outline(Document doc, bool truncated = false, bool warning = false)
    {
        var json = await DocumentOutline.RenderAsync(doc, CancellationToken.None);
        var report = (Json)new JavaScriptSerializer().DeserializeObject(json);
        Check((string)report["solution"] == doc.Project.Solution.FilePath &&
              (string)report["file"] == doc.FilePath, "solution and physical file");
        Check((string)report["project"] == doc.Project.Name &&
              (string)report["language"] == doc.Project.Language, "project and language");
        Check((bool)report["truncated"] == truncated, "truncation flag");
        Check((((object[])report["warnings"]).Length != 0) == warning, "warnings");
        var rows = ((object[])report["symbols"]).Cast<Json>().ToArray();
        var text = await doc.GetTextAsync();
        int previous = -1;
        bool ordered = true;
        foreach (var hit in rows)
        {
            int offset = text.Lines[(int)hit["line"] - 1].Start + (int)hit["column"] - 1;
            ordered &= previous < offset;
            previous = offset;
            if (rows.Length > 20) continue;
            var symbol = await SymbolFinder.FindSymbolAtPositionAsync(doc, offset);
            Check(symbol?.Name == (string)hit["name"] && symbol.Kind.ToString() == (string)hit["kind"],
                  "position resolves to " + hit["signature"]);
        }
        Check(ordered, "physical source order without duplicates");
        return rows;
    }

    private static async Task RunAsync()
    {
        using (var workspace = new AdhocWorkspace())
        {
            workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                filePath: @"S:\Example\Sample.sln"));
            var cs = ProjectId.CreateNewId();
            var vb = ProjectId.CreateNewId();
            var lib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
            var solution = workspace.CurrentSolution
                .AddProject(cs, "CSharp", "CSharp", LanguageNames.CSharp).AddMetadataReference(cs, lib)
                .AddProject(vb, "Basic", "Basic", LanguageNames.VisualBasic).AddMetadataReference(vb, lib)
                .AddDocument(DocumentId.CreateNewId(cs), "Other.cs", SourceText.From(
                    "partial class Outer { public int OtherFile; }"), filePath: @"S:\Example\Other.cs");
            Document Sample(ProjectId id, string name, string source)
            {
                var doc = DocumentId.CreateNewId(id);
                return solution.AddDocument(doc, name, SourceText.From(source),
                    filePath: @"S:\Example\" + name).GetDocument(doc);
            }

            var file = Sample(cs, "Main.cs", @"#line 900 ""mapped.cs""
/*😄*/ partial class Outer {
    int x, y;
    public int Count { get; set; }
    public event System.Action Changed;
    void Work(int arg) { void Local() {} int local = 0; }
    void Work(string arg) { }
    class Inner { public enum Color { Red, Blue } }
}
partial class Outer { public int Z; }");
            var rows = await Outline(file);
            Check(string.Join(",", rows.Select(x => x["name"])) ==
                  "Outer,x,y,Count,Changed,Work,Work,Inner,Color,Red,Blue,Outer,Z",
                  "members, nested types and both partial declarations in this file only");
            Check((int)rows[0]["line"] == 2 && (int)rows[0]["column"] == 22, "UTF-16 and unmapped positions");
            Check((string)rows[8]["container"] == "Outer.Inner", "containing type");
            Check((string)rows[5]["signature"] != (string)rows[6]["signature"], "overloads");

            rows = await Outline(Sample(cs, "TopLevel.cs", @"var shape = new { Hidden = 0 };
void Local() { }
record Point(int X, int Y);
partial class Hooks {
    partial void Hook();
    partial void Hook() { }
    public int Value { get { return 0; } set { } }
}"));
            Check(string.Join(",", rows.Select(x => x["name"])) == "Point,Hooks,Hook,Hook,Value",
                  "partial methods without top-level locals, record synthesis or accessors");

            rows = await Outline(Sample(vb, "Main.vb", @"Public Class Box
    Private left, right As Integer
    Public Sub New()
    End Sub
    Public Property Count As Integer
    Public Sub Work(value As Integer)
        Dim local As Integer
    End Sub
    Public Class Nested
    End Class
End Class"));
            Check(string.Join(",", rows.Select(x => x["name"])) == "Box,left,right,.ctor,Count,Work,Nested",
                  "VB block and statement pairs, explicit constructor and locals");
            Check((await Outline(Sample(cs, "Empty.cs", "// comments only"))).Length == 0, "empty document");
            await Outline(Sample(cs, "Broken.cs", "class Unfinished {"), warning: true);
            string Many(int n) => string.Concat(Enumerable.Range(0, n).Select(i => "class T" + i + "{}\n"));
            Check((await Outline(Sample(cs, "Full.cs", Many(200)))).Length == 200, "exactly at limit");
            rows = await Outline(Sample(cs, "Long.cs", Many(201)), truncated: true);
            Check(rows.Length == 200 && (string)rows.Last()["name"] == "T199", "truncate in source order");
            try { await DocumentOutline.RenderAsync(file, new CancellationToken(true)); }
            catch (OperationCanceledException) { Check(true, "cancelled"); return; }
            throw new Exception("Expected cancellation.");
        }
    }
}
