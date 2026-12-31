// Roslyn previews run against synthetic snapshots without opening Visual Studio.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class CompilePreviewTests
{
    private static readonly JavaScriptSerializer JsonReader = new JavaScriptSerializer();
    private static int _checks;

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
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        Console.WriteLine("Compile preview: " + _checks + " checks passed.");
        return 0;
    }

    private static void Check(bool value, string label)
    {
        if (!value) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static Json[] Rows(Json result, string key) => ((object[])result[key]).Cast<Json>().ToArray();

    private static async Task<Json> Run(Solution solution, params object[] edits) =>
        (Json)JsonReader.DeserializeObject(await CompilePreview.RunAsync(solution, JsonReader.Serialize(edits), default));

    private static async Task Reject(Solution solution, string reason, params object[] edits)
    {
        try { await Run(solution, edits); }
        catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException)
        {
            Check(ex.Message.IndexOf(reason, StringComparison.OrdinalIgnoreCase) >= 0, reason + " got " + ex.Message);
            return;
        }
        throw new Exception("Accepted invalid proposal, expected " + reason);
    }

    private static async Task RunAsync()
    {
        const string source = "// 🧭\r\npublic class Model { public int GetValue() => 5; }";
        const string consumer = "public class Consumer { public int Read() => new Model().GetValue(); }";
        const string basic = "Public Class Reader\r\n Public Function Read() As Integer\r\n  Return New Model().GetValue()\r\n End Function\r\nEnd Class";
        const string shared = "internal class Shared {}";
        const string root = @"S:\Preview\";
        using (var workspace = new AdhocWorkspace())
        {
            var library = ProjectId.CreateNewId();
            var app = ProjectId.CreateNewId();
            var vb = ProjectId.CreateNewId();
            var other = ProjectId.CreateNewId();
            var libraryFile = DocumentId.CreateNewId(library);
            var appFile = DocumentId.CreateNewId(app);
            var vbFile = DocumentId.CreateNewId(vb);
            var shared1 = DocumentId.CreateNewId(library);
            var shared2 = DocumentId.CreateNewId(app);
            var system = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
            var solution = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                filePath: root + "Sample.sln"))
                .AddProject(library, "Library", "Library", LanguageNames.CSharp)
                .AddProject(app, "App", "App", LanguageNames.CSharp)
                .AddProject(vb, "VB", "VB", LanguageNames.VisualBasic)
                .AddProject(other, "Other", "Other", LanguageNames.CSharp)
                .AddProjectReference(app, new ProjectReference(library))
                .AddProjectReference(vb, new ProjectReference(library))
                .AddDocument(libraryFile, "Model.cs", SourceText.From(source), filePath: root + "Model.cs")
                .AddDocument(appFile, "App.cs", SourceText.From(consumer), filePath: root + "App.cs")
                .AddDocument(vbFile, "Reader.vb", SourceText.From(basic), filePath: root + "Reader.vb")
                .AddDocument(shared1, "Shared.cs", SourceText.From(shared), filePath: root + "Shared.cs")
                .AddDocument(shared2, "Shared.cs", SourceText.From(shared), filePath: root + "Shared.cs");
            foreach (var id in solution.ProjectIds)
                solution = solution.AddMetadataReference(id, system)
                    .WithProjectCompilationOptions(id, solution.GetProject(id).CompilationOptions
                        .WithOutputKind(OutputKind.DynamicallyLinkedLibrary));
            var initial = workspace.CurrentSolution;
            var seeding = await solution.GetProject(library).GetCompilationAsync();
            var guarded = CompilePreview.WithFrozenInputs(seeding.WithOptions(seeding.Options
                .WithXmlReferenceResolver(new XmlFileResolver(root))
                .WithSourceReferenceResolver(new SourceFileResolver(System.Collections.Immutable.ImmutableArray<string>.Empty, root))
                .WithStrongNameProvider(new DesktopStrongNameProvider())));
            Check(guarded.Options.XmlReferenceResolver == null && guarded.Options.SourceReferenceResolver == null &&
                guarded.Options.MetadataReferenceResolver == null && guarded.Options.StrongNameProvider == null,
                "external resolution disabled for speculative text");
            Check(guarded.SyntaxTrees.SequenceEqual(seeding.SyntaxTrees) && guarded.References.SequenceEqual(seeding.References),
                "existing trees and references preserved");

            object Edit(string oldText, string newText, string file = "Model.cs") => new { file, oldText, newText };
            var rename = Edit("GetValue", "GetAmount");
            var report = await Run(solution, rename);
            var added = Rows(report, "added");
            Check((bool)report["complete"] && (bool)report["previewOnly"] && !(bool)report["truncated"], "preview complete");
            Check(Rows(report, "projects").Length == 3 && !Rows(report, "projects").Any(r => (string)r["project"] == "Other"),
                "only edited projects and their dependents");
            Check(added.Any(r => (string)r["code"] == "CS1061" && (string)r["file"] == root + "App.cs"), "C# consumer");
            Check(added.Any(r => (string)r["code"] == "BC30456" && (string)r["file"] == root + "Reader.vb"), "VB consumer");
            Check((int)((Json)report["after"])["errors"] == 2 && (int)((Json)report["before"])["errors"] == 0, "error counts");
            var hash = (string)Rows(report, "files")[0]["originalSha256"];
            Check(hash.Length == 64, "fingerprint");

            var fixedReport = await Run(solution, rename, Edit("GetValue", "GetAmount", root + "App.cs"),
                Edit("GetValue", "GetAmount", "Reader.vb"));
            Check((int)((Json)fixedReport["after"])["errors"] == 0 && (int)fixedReport["addedCount"] == 0,
                "consistent cross-language multi-file change");
            Check((int)fixedReport["editCount"] == 3 && Rows(fixedReport, "files").Length == 3, "three files");
            Check(ReferenceEquals(initial, workspace.CurrentSolution), "workspace untouched");
            Check((await solution.GetDocument(libraryFile).GetTextAsync()).ToString() == source, "base document untouched");

            var broken = solution.WithDocumentText(appFile, SourceText.From(consumer.Replace("GetValue", "GetMissing")));
            var repaired = await Run(broken, Edit("GetMissing", "GetValue", "App.cs"));
            Check((int)repaired["resolvedCount"] == 1 && (int)repaired["addedCount"] == 0, "resolved diagnostic");
            var moved = await Run(broken, Edit("public class", "// new line\r\npublic class", "App.cs"));
            Check((int)moved["unchanged"] >= 1 && (int)moved["addedCount"] == 0 && (int)moved["resolvedCount"] == 0,
                "moving existing issue alone does not create new diagnostic");
            var changed = await Run(broken, Edit("GetMissing", "GetMissinX", "App.cs"));
            Check((int)changed["addedCount"] == 1 && (int)changed["resolvedCount"] == 1, "message is part of diagnostic identity");
            var both = await Run(solution, Edit("class Shared", "class Shared : MissingType", "Shared.cs"));
            Check((int)Rows(both, "files")[0]["owners"] == 2, "all linked owners");
            Check(Rows(both, "added").Where(r => (string)r["file"] == root + "Shared.cs").Select(r => r["project"]).Distinct().Count() == 2,
                "linked owner compiler contexts");
            var insert = await Run(solution, new { file = "Model.cs", offset = 0, oldText = "", newText = "#warning probe\r\n", originalSha256 = hash });
            Check(Rows(insert, "added").Any(r => (string)r["code"] == "CS1030" && (int)r["line"] == 1), "insertion warning");
            var twice = await Run(solution, new { file = "Model.cs", offset = source.LastIndexOf("public", StringComparison.Ordinal),
                oldText = "public", newText = "private" }, Edit("5", "6"));
            Check((int)twice["editCount"] == 2 && (int)twice["addedCount"] >= 2, "offset disambiguates and adjacent edits supported");
            var many = await Run(solution, Edit("public class", string.Concat(Enumerable.Repeat("#warning many\r\n", 120)) + "public class", "App.cs"));
            Check((bool)many["truncated"] && (int)many["addedCount"] == 120 && Rows(many, "added").Length == 100, "bounded output");

            await Reject(solution, "1 to 128");
            await Reject(solution, "1 to 128", Enumerable.Repeat(rename, 129).ToArray());
            await Reject(solution, "65536", Edit("5", new string('a', 65536)));
            await Reject(solution, "existing", Edit("5", "6", "../Model.cs"));
            await Reject(solution, "existing", Edit("5", "6", "Native.cpp"));
            await Reject(solution, "loaded", Edit("5", "6", "Other.cs"));
            await Reject(solution, "match", Edit("MissingText", "6"));
            await Reject(solution, "ambiguous", Edit("public", "private"));
            await Reject(solution, "overlap", rename, Edit("Value", "Result"));
            await Reject(solution, "insertion", Edit("", "new text"));
            await Reject(solution, "offset", new { file = "Model.cs", offset = "0", oldText = "//", newText = "///" });
            await Reject(solution, "match", new { file = "Model.cs", offset = 2, oldText = "//", newText = "///" });
            await Reject(solution, "sha256", new { file = "Model.cs", originalSha256 = "wrong", oldText = "5", newText = "6" });
            await Reject(solution, "surrogate", new { file = "Model.cs", offset = 4, oldText = "", newText = "!", originalSha256 = hash });
            await Reject(solution, "CRLF", new { file = "Model.cs", offset = 6, oldText = "", newText = "!", originalSha256 = hash });
            await Reject(solution, "requires", new { file = "Model.cs", oldText = 5, newText = "6" });
            await Reject(solution, "only", new { file = "Model.cs", oldText = "5", newText = "6", run = true });
            await Reject(solution.WithDocumentText(shared2, SourceText.From("class Other {}")), "disagree",
                Edit("Shared", "NewClass", "Shared.cs"));
            try
            {
                await CompilePreview.RunAsync(solution, "[]", new CancellationToken(true));
                throw new Exception("cancellation ignored");
            }
            catch (OperationCanceledException) { Check(true, "cancelled"); }
        }
    }
}
