// Exercise Roslyn's C# and VB services without launching Visual Studio.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.Text;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class ChangePreviewTests
{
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
        catch (Exception ex)
        {
            for (var error = ex; error != null; error = error.InnerException)
                Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            return 1;
        }
        Console.WriteLine("Text previews: " + _checks + " checks passed.");
        return 0;
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static async Task Reject(Func<Task<string>> work, string reason)
    {
        try { await work(); }
        catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException)
        {
            Check(ex.Message.IndexOf(reason, StringComparison.OrdinalIgnoreCase) >= 0, ex.Message);
            return;
        }
        throw new Exception("Should have rejected " + reason);
    }

    private static async Task RunAsync()
    {
        using (var workspace = new AdhocWorkspace())
        using (var life = new CancellationTokenSource())
        {
            var project = ProjectId.CreateNewId();
            var id = DocumentId.CreateNewId(project);
            var original = SourceText.From("// 🧭\r\nclass Sample {}\r\n");
            var next = original.WithChanges(new TextChange(new TextSpan(13, 6), "Next"));
            var start = workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                filePath: @"S:\Preview\Preview.sln"))
                .AddProject(project, "Model", "Model", LanguageNames.CSharp)
                .AddDocument(id, "Model.cs", original, filePath: @"S:\Preview\Model.cs");
            var end = start.WithDocumentText(id, next);
            try
            {
                ChangePreview.CheckPath(@"S:\Preview\", @"S:\Preview\link\Model.cs",
                    p => p.EndsWith("link") ? FileAttributes.ReparsePoint : FileAttributes.Normal);
                throw new Exception("accepted linked directory");
            }
            catch (InvalidOperationException error) { Check(error.Message.Contains("link"), "linked directory refused"); }
            Task<string> Render(Solution changed) => ChangePreview.RenderAsync(start, changed, "rename", "fixture", default);
            var json = new JavaScriptSerializer();
            var report = (Json)json.DeserializeObject(await Render(end));
            var file = (Json)((object[])report["files"]).Single();
            var edit = (Json)((object[])file["edits"]).Single();
            Check((bool)report["previewOnly"] && !(bool)report["truncated"], "complete preview");
            Check((int)report["fileCount"] == 1 && (int)report["editCount"] == 1, "counts");
            Check((int)edit["offset"] == 13 && (int)edit["line"] == 2 && (int)edit["column"] == 7, "UTF-16 position");
            Check((string)edit["oldText"] == "Sample" && (string)edit["newText"] == "Next", "replacement");
            Check(((string)file["originalSha256"]).Length == 64, "fingerprint");
            await Reject(() => Render(start), "No source");
            await Reject(() => Render(end.WithDocumentName(id, "Next.cs")), "existing");
            await Reject(() => Render(end.RemoveDocument(id)), "existing");
            await Reject(() => Render(end.AddDocument(DocumentId.CreateNewId(project), "X.cs", "class X {}")), "existing");
            await Reject(() => Render(end.WithProjectAssemblyName(project, "NotText")), "existing");
            await Reject(() => Render(end.WithProjectOutputFilePath(project, @"S:\Preview\different.dll")), "existing");
            await Reject(() => Render(start.WithDocumentText(id, SourceText.From(new string('a', 65537)))), "65536");
            var cache = new ActionPreviews(life.Token);
            var fix = CodeAction.Create("Fix", ct => Task.FromResult(end.GetDocument(id)), "test");
            var key = cache.Remember(start, fix);
            var action = (Json)json.DeserializeObject(await cache.PreviewAsync(start, key, default));
            Check((string)action["kind"] == "codeAction" && (int)action["editCount"] > 0, "preview operation");
            Check((await start.GetDocument(id).GetTextAsync()).ContentEquals(original), "immutable source");
            Check(!workspace.CurrentSolution.Projects.Any(), "no workspace change");
            await Reject(() => cache.PreviewAsync(end, key, default), "expired");
            await Reject(() => cache.PreviewAsync(start, "unknown", default), "expired");
            for (int i = 0; i < 64; i++) cache.Remember(start, fix);
            await Reject(() => cache.PreviewAsync(start, key, default), "expired");
            var last = cache.Remember(start, fix);
            life.Cancel();
            await Reject(() => cache.PreviewAsync(start, last, default), "expired");
            Check(cache.Remember(start, fix) == null, "closed workspace");
        }
    }
}
