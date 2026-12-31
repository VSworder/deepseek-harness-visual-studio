// Real Roslyn calls in an in-memory C# and VB workspace. No adapters or test execution.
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

internal static class RelatedTests
{
    private static int _checks;
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception(reason);
        _checks++;
    }

    private static void Main(string[] args)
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
        Run().GetAwaiter().GetResult();
        Console.WriteLine("Related tests: " + _checks + " checks passed.");
    }

    private static async Task Run()
    {
        using (var workspace = new AdhocWorkspace())
        {
            var cs = ProjectId.CreateNewId();
            var vb = ProjectId.CreateNewId();
            var code = DocumentId.CreateNewId(cs);
            var basic = DocumentId.CreateNewId(vb);
            var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
            var source = @"using System;
namespace Xunit { public class FactAttribute : Attribute {} public class TheoryAttribute : FactAttribute {} }
namespace NUnit.Framework { public class TestCaseAttribute : Attribute {} }
namespace Microsoft.VisualStudio.TestTools.UnitTesting { public class TestMethodAttribute : Attribute {} }
namespace Demo {
 public class FactAttribute : Attribute {}
 public class Logic {
    public static int Compute(int x) => x;
    public static string Compute(string x) => x;
    public static int Alone() => 1;
    public static void Busy() {}
 }
 public class Suite {
    int Helper() => Logic.Compute(5);
    int Loop() => Helper() + Loop();
    int Extra() => Loop();
    [Xunit.Fact] public void Direct() { Logic.Compute(1); Logic.Compute(2); }
    [Xunit.Theory] public void Indirect() { Helper(); }
    [Xunit.Fact] public void Third() { Loop(); }
    [Xunit.Fact] public void TooFar() { Extra(); }
    [Xunit.Fact] public void Wrong() { Logic.Compute(""s""); }
    [Fact] public void Fake() { Logic.Compute(5); }
    [Xunit.Fact] public void NonCall() { Func<int,int> m = Logic.Compute; var s = nameof(Logic.Compute); }
    [Xunit.Fact] public void Deferred() { Func<int> f = () => Logic.Compute(1); }
    [Xunit.Fact] public void Nested() { int Never() => Logic.Compute(4); }
 } }";
            source += "\npublic class Many {\n" + string.Concat(Enumerable.Range(0, 110).Select(n =>
                "[Xunit.Fact] public void T" + n + "() { Demo.Logic.Busy(); }\n")) + "}\n";
            var client = @"Public Class BasicTests
    <NUnit.Framework.TestCase>
    Public Sub FromVB()
        Dim n = Demo.Logic.compute(3)
    End Sub
    <Microsoft.VisualStudio.TestTools.UnitTesting.TestMethod>
    Public Sub Wrapper()
        FromVB()
    End Sub
End Class";
            var solution = workspace.CurrentSolution
                .AddProject(cs, "Library", "FixtureMarkers", LanguageNames.CSharp).AddMetadataReference(cs, core)
                .AddProject(vb, "Basic", "Basic", LanguageNames.VisualBasic).AddMetadataReference(vb, core)
                .AddProjectReference(vb, new ProjectReference(cs))
                .AddDocument(code, "Lib.cs", SourceText.From(source), filePath: @"S:\Fixture\Lib.cs")
                .AddDocument(basic, "Tests.vb", SourceText.From(client), filePath: @"S:\Fixture\Tests.vb");
            foreach (var id in new[] { cs, vb })
                solution = solution.WithProjectCompilationOptions(id, solution.GetProject(id).CompilationOptions
                    .WithOutputKind(OutputKind.DynamicallyLinkedLibrary));
            var doc = solution.GetDocument(code);
            Task<ISymbol> At(string token) => SymbolFinder.FindSymbolAtPositionAsync(doc, source.IndexOf(token, StringComparison.Ordinal));
            var method = await At("Compute(int");
            var report = await RelatedTestQuery.FindAsync(solution, method, default);
            var names = report.tests.Select(t => t.fullyQualifiedName).ToArray();
            Check(names.Length == 5, "direct, indirect, cyclic and VB: " + string.Join(",", names));
            Check(names.Distinct().Count() == names.Length, "duplicate direct calls");
            Check(!names.Any(n => n.EndsWith("Fake") || n.EndsWith("Deferred") || n.EndsWith("NonCall") || n.EndsWith("Nested")), "no unbound edges");
            Check(report.tests.Single(t => t.fullyQualifiedName == "Demo.Suite.Direct").depth == 1, "direct");
            Check(report.tests.Single(t => t.fullyQualifiedName == "Demo.Suite.Indirect").depth == 2, "second level");
            Check(report.tests.Single(t => t.fullyQualifiedName == "Demo.Suite.Third").depth == 3, "third level");
            Check(!names.Any(n => n.EndsWith("TooFar")), "depth cap");
            Check(report.tests.Single(t => t.fullyQualifiedName == "BasicTests.FromVB").framework == "NUnit", "NUnit");
            Check(report.tests.Single(t => t.fullyQualifiedName == "BasicTests.Wrapper").framework == "MSTest", "MSTest");
            var vbTests = report.tests.Where(t => t.language == LanguageNames.VisualBasic).ToArray();
            Check(vbTests.Length == 2 && vbTests.All(t => t.assembly == "FixtureMarkers" && !t.CanSuggest),
                "C# marker assemblies referenced as metadata by VB must not yield run filters");
            var wrapper = await SymbolFinder.FindSymbolAtPositionAsync(solution.GetDocument(basic),
                client.IndexOf("Wrapper()", StringComparison.Ordinal));
            var localMarker = await RelatedTestQuery.FindAsync(solution, wrapper, default);
            Check(!localMarker.tests.Single().CanSuggest && localMarker.warnings.Any(w => w.Contains("test marker")),
                "warn on cross-language markers even when there are no same-language source markers");
            Check(report.tests.Any(t => t.framework == "xUnit" && t.project == "Library" && !t.CanSuggest), "source marker caution");
            Check(!report.truncated && report.inspectedMethods < 25, "bounded cyclic graph");
            var json = new JavaScriptSerializer().Serialize(report);
            Check(json.Contains("\"callee\"") && json.Contains("\"column\"") && !json.Contains("ProjectPath"), "evidence shape");
            var other = await RelatedTestQuery.FindAsync(solution, await At("Compute(string"), default);
            Check(other.tests.Single().fullyQualifiedName == "Demo.Suite.Wrong", "overload isolation");
            var unused = await RelatedTestQuery.FindAsync(solution, await At("Alone()"), default);
            Check(unused.tests.Count == 0 && unused.warnings.Any(w => w.Contains("untested")), "absence warning");
            var many = await RelatedTestQuery.FindAsync(solution, await At("Busy()"), default);
            Check(many.truncated && many.tests.Count == 100, "result cap");
            var exact = await RelatedTestQuery.FindAsync(solution, await At("Indirect()"), default);
            Check(exact.tests.Single().depth == 0, "selected method is a test");
            try { await RelatedTestQuery.FindAsync(solution, method, new CancellationToken(true)); throw new Exception("not cancelled"); }
            catch (OperationCanceledException) { Check(true, "cancelled"); }
            try { await RelatedTestQuery.FindAsync(solution, await At("Logic {"), default); throw new Exception("not rejected"); }
            catch (ArgumentException) { Check(true, "method only"); }
        }
    }
}
