// Exercise the installed Roslyn services on a detached, in-memory solution.
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekHarness.VS;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

internal static class RenamePreviewTests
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
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        Console.WriteLine("Rename preview: " + _checks + " checks passed.");
        return 0;
    }

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static async Task Reject(Document doc, int position, string name, string reason)
    {
        try { await RenamePreview.ComputeAsync(doc, position, name, default); }
        catch (ArgumentException error)
        {
            Check(error.Message.IndexOf(reason, StringComparison.OrdinalIgnoreCase) >= 0,
                "expected " + reason + " for " + name + ", got " + error.Message);
            return;
        }
        throw new Exception("Unexpectedly allowed rename to " + name + " at " + position);
    }

    private static async Task RunAsync()
    {
        const string source = @"public partial class Calculator {
    public int Add(int value) => value + 1;
    public string Add(string text) => text;
    public int Taken(int value) => value;
    public string Show() => Add(""Add""); // Add
    public int Call() => /* 😀 */ Add(42);
    public Calculator Copy() => new Calculator();
    public int Size() => Show().Length;
    public int Local(int left) { int right = 2; return left + right; }
    public void Ambiguous() { Add(default); }
    public void Broken() { Missing(); }
    public int Escaped(int @class) => @class;
}";
        const string partial = @"public partial class Calculator {
    public int Different(int value) => Add(value);
}
public class Unrelated {
    public int Add(int value) => value;
    public int Call() => Add(42);
}";
        const string client = @"Public Class Reader
    Public Function ReadValue() As Integer
        Dim item As New Calculator()
        Return item.add(1)
    End Function
    Public Function Another() As Integer
        Return READVALUE()
    End Function
End Class";
        using (var workspace = new AdhocWorkspace())
        {
            var cs = ProjectId.CreateNewId();
            var vb = ProjectId.CreateNewId();
            var calc = DocumentId.CreateNewId(cs);
            var extra = DocumentId.CreateNewId(cs);
            var reader = DocumentId.CreateNewId(vb);
            var lib = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
            var original = workspace.CurrentSolution;
            var solution = original
                .AddProject(cs, "CSharp", "CSharp", LanguageNames.CSharp).AddMetadataReference(cs, lib)
                .AddProject(vb, "Basic", "Basic", LanguageNames.VisualBasic).AddMetadataReference(vb, lib)
                .AddProjectReference(vb, new ProjectReference(cs))
                .AddDocument(calc, "Calculator.cs", SourceText.From(source), filePath: @"S:\Sample\Calculator.cs")
                .AddDocument(extra, "More.cs", SourceText.From(partial), filePath: @"S:\Sample\More.cs")
                .AddDocument(reader, "Reader.vb", SourceText.From(client), filePath: @"S:\Sample\Reader.vb");
            foreach (var id in new[] { cs, vb })
                solution = solution.WithProjectCompilationOptions(id, solution.GetProject(id).CompilationOptions
                    .WithOutputKind(OutputKind.DynamicallyLinkedLibrary));
            var file = solution.GetDocument(calc);
            var consumer = solution.GetDocument(reader);
            int Cs(string match) => source.IndexOf(match, StringComparison.Ordinal);
            int Vb(string match) => client.IndexOf(match, StringComparison.Ordinal);
            async Task<string> Read(Solution snapshot, DocumentId id) =>
                (await snapshot.GetDocument(id).GetTextAsync()).ToString();

            var result = await RenamePreview.ComputeAsync(file, Cs("Add(42)") + 1, "Sum", default);
            var text = await Read(result, calc);
            Check(text.Contains("Sum(int value)") && text.Contains("Sum(42)"), "C# declaration and UTF-16 reference");
            Check(text.Contains("Add(string text)") && text.Contains("Add(\"Add\"); // Add"),
                "other overload, string and comment are untouched");
            Check((await Read(result, extra)) == partial.Replace("Add(value)", "Sum(value)"),
                "partial class reference changes, unrelated declaration and call stay untouched");
            Check((await Read(result, reader)).Contains("item.Sum(1)"), "cross-language reference");
            result = await RenamePreview.ComputeAsync(consumer, Vb("add(1)"), "Class", default);
            Check((await Read(result, calc)).Contains("Class(int value)"), "VB call resolves C# declaration and naming rules");
            result = await RenamePreview.ComputeAsync(consumer, Vb("ReadValue()"), "读取", default);
            Check((await Read(result, reader)) == client.Replace("ReadValue", "读取").Replace("READVALUE", "读取"),
                "VB declaration and case-insensitive reference");
            result = await RenamePreview.ComputeAsync(file, Cs("Calculator();"), "Counter", default);
            Check((await Read(result, calc)).Contains("new Counter()") && result.GetDocument(calc).Name == "Calculator.cs",
                "constructor maps to type without renaming file");
            result = await RenamePreview.ComputeAsync(file, Cs("left +"), "first", default);
            Check((await Read(result, calc)).Contains("return first + right"), "parameter reference");
            result = await RenamePreview.ComputeAsync(file, Cs("@class)"), "number", default);
            Check((await Read(result, calc)).Contains("Escaped(int number) => number"), "escaped source identifier");

            foreach (var name in new[] { "", null, " ", "123", "class", "a.b", "@while", "a\u200Bb", "a\nb" })
                await Reject(file, Cs("Add(int"), name, "identifier");
            await Reject(consumer, Vb("ReadValue()"), "cLaSs", "identifier");
            await Reject(consumer, Vb("ReadValue()"), "_", "identifier");
            await Reject(file, Cs("Add(int"), "Add", "identical");
            await Reject(file, Cs("Length;"), "Count", "source");
            await Reject(file, Cs("Add(default)"), "Sum", "unambiguous");
            await Reject(file, Cs("Add(42)") + 3, "Sum", "identifier");
            await Reject(file, Cs("// Add") + 3, "Sum", "identifier");
            await Reject(file, Cs("\"Add\"") + 1, "Sum", "identifier");
            await Reject(file, -1, "Sum", "outside");
            await Reject(file, source.Length, "Sum", "outside");
            await Reject(file, Cs("Add(int"), "Taken", "conflict");
            await Reject(file, Cs("Taken(int"), "Different", "conflict");
            await Reject(file, Cs("left +"), "right", "conflict");
            await Reject(consumer, Vb("ReadValue()"), "another", "conflict");
            try
            {
                await RenamePreview.ComputeAsync(file, Cs("Add(int"), "Sum", new CancellationToken(true));
                throw new Exception("Expected cancellation");
            }
            catch (OperationCanceledException) { Check(true, "cancellation"); }
            Check(workspace.CurrentSolution == original && await Read(solution, calc) == source && await Read(solution, extra) == partial &&
                await Read(solution, reader) == client, "workspace and input snapshot unchanged");
        }
    }
}
