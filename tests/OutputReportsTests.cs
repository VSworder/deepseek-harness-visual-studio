// Compile with src/DeepSeekHarness.VS/OutputReports.cs and System.Web.Extensions.dll.
// Synthetic output samples only. No Visual Studio instance or COM services required.
using System;
using System.Linq;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using Args = System.Collections.Generic.Dictionary<string, string>;
using Json = System.Collections.Generic.Dictionary<string, object>;

internal static class OutputReportsTests
{
    private static int _checks;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("Failed: " + label);
        _checks++;
    }

    private static void Reject<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T error)
        {
            Check(error.Message.Contains(label), "error identifies " + label);
            return;
        }
        throw new Exception("Expected error for " + label);
    }

    private static Json Parse(string text) => (Json)new JavaScriptSerializer().DeserializeObject(text);

    private static void CheckArguments()
    {
        var schema = Parse(OutputQuery.Schema());
        var properties = (Json)schema["properties"];
        var source = (Json)properties["source"];
        var size = (Json)properties["maxChars"];
        Check((string)schema["type"] == "object" && !(bool)schema["additionalProperties"] &&
              properties.Count == 2 && !schema.ContainsKey("required"), "two optional arguments");
        Check((string)source["type"] == "string" && (string)source["default"] == "build" &&
              ((object[])source["enum"]).SequenceEqual(new[] { "build", "test" }), "pane allowlist");
        Check((string)size["type"] == "integer" && (int)size["minimum"] == 1 &&
              (int)size["maximum"] == 32768 && (int)size["default"] == 8192, "UTF-16 limits");
        Check(OutputQuery.Parse(null).Source == "build" && OutputQuery.Parse(new Args()).MaxChars == 8192,
              "default query");
        var query = OutputQuery.Parse(new Args { ["source"] = "test", ["maxChars"] = "32768" });
        Check(query.Source == "test" && query.MaxChars == 32768, "maximum size");
        Check(OutputQuery.Parse(new Args { ["maxChars"] = "1" }).MaxChars == 1, "minimum size");
        foreach (var value in new[] { null, "", " ", "Build", "test ", "debug", "active", "\u751f\u6210" })
            Reject<ArgumentException>(() => OutputQuery.Parse(new Args { ["source"] = value }), "source");
        foreach (var value in new[] { null, "", " ", "-1", "0", "1.2", "+2", "1e2", "2\0", "32769", "2147483648" })
            Reject<ArgumentException>(() => OutputQuery.Parse(new Args { ["maxChars"] = value }), "maxChars");
        Reject<ArgumentException>(() => OutputQuery.Parse(new Args { ["pane"] = "build" }), "pane");
        Reject<ArgumentException>(() => new OutputQuery(null, 10), "source");
        Reject<ArgumentException>(() => new OutputQuery("build", -1), "maxChars");
    }

    private static void CheckReports()
    {
        var query = new OutputQuery("test", 4);
        Check(query.StartOffset(1) == 1 && query.StartOffset(5) == 1, "short and empty panes");
        Check(query.StartOffset(7) == 2 && query.StartOffset(int.MaxValue) == int.MaxValue - 5,
              "bounded document read with one extra position");
        Reject<InvalidOperationException>(() => query.StartOffset(0), "position");
        Reject<InvalidOperationException>(() => OutputReports.Tail(query, null), "test");
        Check(OutputReports.Tail(query, "") == "", "empty pane is readable");
        void Report(string sample, string status, string expected, bool truncated)
        {
            var report = Parse(OutputReports.Render(query, sample));
            Check((string)report["source"] == "test" && (int)report["maxChars"] == 4 &&
                  (string)report["status"] == status && (string)report["text"] == expected &&
                  (bool)report["truncated"] == truncated, "report " + status + " " + expected);
            if (sample != null) Check(OutputReports.Tail(query, sample) == expected, "shared tail");
        }
        Report(null, "missing", "", false);
        var unavailable = Parse(OutputReports.Render(query, null, "E_FAIL"));
        Check((string)unavailable["status"] == "unavailable" && (string)unavailable["warning"] == "E_FAIL",
              "a pane without an accessible buffer is not empty");
        Report("", "empty", "", false);
        Report("  ", "ok", "  ", false);
        Report("\"\n\\\u6d4b", "ok", "\"\n\\\u6d4b", false);
        Report("abcde", "ok", "bcde", true);
        Report("12\r\n34", "ok", "\r\n34", true);
        Report("\r\nabc", "ok", "abc", true);
        Report("x\U0001f603ab", "ok", "\U0001f603ab", true);
        Report("\U0001f603abc", "ok", "abc", true);
        Report(new string('X', 32768) + "last", "ok", "last", true);
        var tiny = Parse(OutputReports.Render(new OutputQuery("build", 1), "\U0001f603"));
        Check((string)tiny["source"] == "build" && (string)tiny["status"] == "ok" &&
              (string)tiny["text"] == "" && (bool)tiny["truncated"], "cannot fit a surrogate pair");
    }

    private static int Main()
    {
        try
        {
            CheckArguments();
            CheckReports();
            Console.WriteLine(_checks + " output report checks passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
