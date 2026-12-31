using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DeepSeekHarness.VS;
using DeepSeekHarness.Bridge;

internal static class SourceLinesTests
{
    private static int count;
    private static void Check(bool ok, string name) { if (!ok) throw new Exception(name); count++; }
    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is ArgumentException || e is InvalidDataException || e is FormatException || e is InvalidOperationException)
        { count++; return; }
        throw new Exception("Expected rejection.");
    }
    public static void Main()
    {
        var sample = "first\r\nsecond\nthird\rfourth\r\n";
        var row = SourceLines.Read(sample, 2, 1, 65536);
        Check(row.startLine == 1 && row.endLine == 3 && row.totalLines == 5 && !row.truncated, "mixed endings");
        Check(row.text == "first\r\nsecond\nthird\r", "preserve original");
        Check(SourceLines.Read(sample, 5, 0, 16).text == "", "final newline");
        Check(SourceLines.Read(sample, 1, 0, 6).text == "first", "do not split CRLF");
        Check(SourceLines.Read("a🧭b", 1, 0, 2).text == "a", "do not split surrogate pair");
        const string unicode = "A\u0085B\u2028C\u2029D\r\n🧭\n";
        row = SourceLines.Read(unicode, 3, 1, 1024);
        Check(row.totalLines == 6 && row.offset == 2 && row.text == "B\u2028C\u2029D\r\n", "Unicode line window");
        Check(SourceLines.Read(unicode, 5, 0, 1024).text == "🧭\n", "Unicode line offsets match editor");
        Check(SourceLines.Read("\u0085\u2028\u2029", 4, 0, 1024).offset == 3, "empty lines after NEL, LS and PS");
        row = SourceLines.Read(sample, 2, 3, 7);
        Check(row.startLine == 2 && row.endLine == 2 && row.text == "second\n" && row.truncated, "center");
        Reject(() => SourceLines.Read(sample, 6, 0, 6));
        const string schema = "{\"properties\":{\"files\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}},\"edits\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"file\":{\"type\":\"string\"},\"offset\":{\"type\":\"integer\"}}}}}}";
        Check(JsonRpc.ReadArguments("{\"files\":[\"a\"],\"edits\":[{\"file\":\"a\",\"offset\":2}]}", schema)["files"] == "[\"a\"]", "preserve raw arrays");
        foreach (var json in new[] { "{\"files\":\"[]\"}", "{\"files\":[1]}", "{\"files\":[\"a\", ]}",
            "{\"edits\":[true]}", "{\"edits\":[{\"file\":\"a\",\"file\":\"b\"}]}",
            "{\"edits\":[{\"file\":false}]}", "{\"edits\":[{\"offset\":\"0\"}]}", "{\"edits\":[{\"extra\":1}]}" })
            Reject(() => JsonRpc.ReadArguments(json, schema));
        var directory = Path.GetDirectoryName(typeof(SourceLinesTests).Assembly.Location);
        var solution = Path.Combine(directory, "Fake.sln");
        var file = Path.Combine(directory, "Lines.cs");
        File.WriteAllText(file, sample, Encoding.Unicode);
        Check(LocalProjectFile.Read(solution, file, 1024, CancellationToken.None) == sample, "BOM and CRLF");
        Reject(() => LocalProjectFile.Read(solution, file, 2, CancellationToken.None));
        Reject(() => LocalProjectFile.Read(solution, Path.Combine(directory, @"..\outside.cs"), 1024, CancellationToken.None));
        File.WriteAllText(file, "\0bad");
        Reject(() => LocalProjectFile.Read(solution, file, 1024, CancellationToken.None));
        foreach (var encoding in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true),
            Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true) })
        {
            var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(unicode)).ToArray();
            File.WriteAllBytes(file, bytes);
            Check(LocalProjectFile.Read(solution, file, bytes.Length, CancellationToken.None) == unicode,
                "exact " + encoding.WebName + " text");
            File.WriteAllBytes(file, encoding.GetPreamble());
            Check(LocalProjectFile.Read(solution, file, 1024, CancellationToken.None) == "", "empty " + encoding.WebName);
        }
        foreach (var invalid in new byte[][]
        {
            new byte[] { 0x41, 0xc2 },                                  // truncated UTF-8 without BOM
            new byte[] { 0xef, 0xbb, 0xbf, 0xc0, 0xaf },                 // overlong UTF-8 with BOM
            new byte[] { 0xef, 0xbb, 0xbf, 0xe2, 0x82 },                 // incomplete UTF-8 after BOM
            new byte[] { 0xff, 0xfe, 0x41 },                            // odd UTF-16 LE length
            new byte[] { 0xff, 0xfe, 0, 0xd8 },                         // unmatched high surrogate
            new byte[] { 0xfe, 0xff, 0xdc, 0 },                         // unmatched low surrogate
            new byte[] { 0xff, 0xfe, 0, 0, 0, 0, 0x11, 0 },             // beyond Unicode range
            new byte[] { 0, 0, 0xfe, 0xff, 0, 0, 0xd8, 0 },             // UTF-32 surrogate
            new byte[] { 0, 0, 0xfe, 0xff, 0, 0, 0x41 }                 // incomplete UTF-32
        })
        {
            File.WriteAllBytes(file, invalid);
            try { LocalProjectFile.Read(solution, file, 1024, CancellationToken.None); }
            catch (InvalidDataException e) when (e.InnerException is DecoderFallbackException) { count++; continue; }
            throw new Exception("Expected strict decoder rejection for " + BitConverter.ToString(invalid));
        }
        Console.WriteLine($"Source lines and array inputs: {count} checks passed.");
    }
}
