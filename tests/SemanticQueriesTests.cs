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
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class SemanticQueriesTests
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
        Console.WriteLine("Semantic queries: " + _checks + " checks passed.");
        return 0;
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static async Task<Json> Query(Document doc, string target, SourceOperation operation,
        CancellationToken token = default)
    {
        var text = await doc.GetTextAsync();
        var offset = text.ToString().IndexOf(target, StringComparison.Ordinal);
        var symbol = await SymbolFinder.FindSymbolAtPositionAsync(doc, offset);
        Check(symbol != null, "resolve " + target);
        var position = text.Lines.GetLinePosition(offset);
        var query = SearchQuery.Parse(true, new Dictionary<string, string>
        {
            ["file"] = doc.FilePath, ["line"] = (position.Line + 1).ToString(),
            ["column"] = (position.Character + 1).ToString()
        });
        var response = await SemanticQueries.RunAsync(operation, doc, symbol, query, token);
        var report = (Json)new JavaScriptSerializer().DeserializeObject(response);
        Check((string)report["solution"] == doc.Project.Solution.FilePath, "solution");
        var hit = (Json)report["symbol"];
        Check((int)hit["line"] == query.Line && (int)hit["column"] == query.Column, "query position");
        return report;
    }

    private static Json[] Rows(Json data, string key) => ((object[])data[key]).Cast<Json>().ToArray();

    private static async Task RunAsync()
    {
        using (var workspace = new AdhocWorkspace())
        {
            workspace.AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(),
                filePath: @"S:\Example\Sample.sln"));
            var cs = ProjectId.CreateNewId();
            var vb = ProjectId.CreateNewId();
            var src = DocumentId.CreateNewId(cs);
            var client = DocumentId.CreateNewId(vb);
            var lib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
            var solution = workspace.CurrentSolution
                .AddProject(cs, "CSharp", "CSharp", LanguageNames.CSharp).AddMetadataReference(cs, lib)
                .AddProject(vb, "Basic", "Basic", LanguageNames.VisualBasic).AddMetadataReference(vb, lib)
                .AddProjectReference(vb, new ProjectReference(cs))
                .AddDocument(src, "Example.cs", SourceText.From(@"#line 300 ""mapped.cs""
public interface IProbe { int Run(); }
public abstract class Parent : IProbe { public abstract int Run(); }
public class Child : Parent {
    /// <summary>Increment value.</summary>
    public int Add(int value) => value + 1;
    public string Add(string text) => text;
    public override int Run() => Add(5);
    public string Text() => Add(""ok"");
    public int Use() {
        int Local() => Add(7);
        System.Func<int> delayed = () => Add(8);
        return Run();
    }
    public System.Func<int, int> MethodGroup() => Add;
    public string MemberName() => nameof(Add);
    public Child Next() => this;
    public Child Walk() => this.Next().Next();
    public Child Make() => new Child();
    public Child Maybe(Child value) => value?.Next();
}"), filePath: @"S:\Example\Example.cs")
                .AddDocument(client, "Client.vb", SourceText.From(@"Public Class Reader
    Public Function Twice() As Integer
        Dim item As New Child()
        Return item.add(2)
    End Function
    Public Function Test() As Integer
        Return TWICE()
    End Function
    Public Function Recur() As Reader
        Return Me
    End Function
    Public Function Walk() As Reader
        Return Me.Recur().Recur()
    End Function
End Class"), filePath: @"S:\Example\Client.vb");
            foreach (var id in new[] { cs, vb })
                solution = solution.WithProjectCompilationOptions(id, solution.GetProject(id).CompilationOptions
                    .WithOutputKind(OutputKind.DynamicallyLinkedLibrary));
            var file = solution.GetDocument(src);
            var consumer = solution.GetDocument(client);
            var info = await Query(consumer, "add(2)", SourceOperation.SymbolInfo);
            var declaration = Rows(info, "definitions").Single();
            Check((int)declaration["line"] == 6 && (string)declaration["project"] == "CSharp",
                "VB call resolved across projects using physical source lines");
            Check(((string)info["documentation"]).Contains("Increment value"), "XML documentation");
            var types = Rows(await Query(file, "IProbe", SourceOperation.Implementations), "implementations");
            Check(types.Any(t => (int)t["line"] == 3), "interface implementation");
            var members = await Query(file, "Run(); }", SourceOperation.Implementations);
            Check(Rows(members, "implementations").Any(t => (int)t["line"] == 3), "interface member");
            var derived = await Query(file, "Parent :", SourceOperation.Implementations);
            Check((int)Rows(derived, "implementations").Single()["line"] == 4, "derived class");
            var method = await Query(file, "Add(int", SourceOperation.CallHierarchy);
            var lines = Rows(method, "callers").Select(r => (int)r["line"]).OrderBy(l => l);
            Check(string.Join(",", lines) == "4,8,11,12", "calls to the correct overload in C# and VB: " + string.Join(",", lines));
            var call = await Query(consumer, "Test()", SourceOperation.CallHierarchy);
            Check((int)Rows(call, "callees").Single()["line"] == 7, "VB outgoing call");
            call = await Query(file, "Use()", SourceOperation.CallHierarchy);
            Check((int)Rows(call, "callees").Single()["line"] == 13, "skip nested local and lambda bodies");
            call = await Query(file, "Run() =>", SourceOperation.CallHierarchy);
            Check((int)Rows(call, "callees").Single()["line"] == 8, "C# expression-bodied method");
            var walk = await Query(file, "Walk()", SourceOperation.CallHierarchy);
            var columns = Rows(walk, "callees").Select(hit => (int)hit["column"]).OrderBy(i => i);
            Check(columns.SequenceEqual(new[] { 33, 40 }) && !(bool)walk["truncated"], "distinct C# member tokens");
            walk = await Query(consumer, "Walk()", SourceOperation.CallHierarchy);
            columns = Rows(walk, "callees").Select(hit => (int)hit["column"]).OrderBy(i => i);
            Check(columns.SequenceEqual(new[] { 19, 27 }), "distinct VB member tokens");
            var make = await Query(file, "Make()", SourceOperation.CallHierarchy);
            Check((int)Rows(make, "callees").Single()["column"] == 32, "constructor type token");
            var maybe = await Query(file, "Maybe(", SourceOperation.CallHierarchy);
            Check((int)Rows(maybe, "callees").Single()["column"] == 47, "conditional member token");
            try
            {
                await Query(file, "Add(int", SourceOperation.Implementations);
                throw new Exception("Expected a non-virtual method to be rejected");
            }
            catch (ArgumentException) { Check(true, "non-virtual method rejected"); }
            try { await Query(file, "Add(int", SourceOperation.SymbolInfo, new CancellationToken(true)); }
            catch (OperationCanceledException) { Check(true, "cancelled"); return; }
            throw new Exception("Expected cancellation");
        }
    }
}
