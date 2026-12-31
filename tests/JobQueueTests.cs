using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using DeepSeekHarness.VS;
using DeepSeekHarness.Bridge;

internal static class JobQueueTests
{
    static int checks, runs;
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static Dictionary<string, object> Parse(string text) => Json.Deserialize<Dictionary<string, object>>(text);
    static void Check(bool pass, string name)
    {
        if (!pass) throw new Exception(name);
        checks++;
    }
    static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { checks++; return; }
        throw new Exception("Expected " + typeof(T));
    }
    static Task<bool> Yes(CancellationToken token) => Task.FromResult(true);
    static Task<JobResult> Success(Action<string> report, CancellationToken token)
    {
        Interlocked.Increment(ref runs);
        return Task.FromResult(new JobResult(true, new { count = 4 }));
    }
    static string Id(string text) => (string)Parse(text)["jobId"];
    static Dictionary<string, object> Wait(JobQueue queue, string id, string state, int seconds = 6)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            var row = Parse(queue.Inspect(id, false));
            if ((string)row["state"] == state) { checks++; return row; }
            Thread.Sleep(10);
        }
        throw new Exception("Expected " + state + ", got " + queue.Inspect(id, false));
    }

    sealed class Read : IIdeTool
    {
        public string Name => "read";
        public string Description => Name;
        public string InputSchemaJson => ToolSchema.None();
        public string Invoke(IReadOnlyDictionary<string, string> args) => "ok";
    }
    sealed class Start : IIdeAction
    {
        public string Name => "start";
        public string Description => Name;
        public string InputSchemaJson => ToolSchema.None();
        public string Invoke(IReadOnlyDictionary<string, string> args) => "ok";
    }

    static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch (Exception ex)
        {
            Console.Error.WriteLine("After " + checks + " checks: " + ex.GetType().Name + " " + ex.Message);
            return 1;
        }
    }

    static void Run(string[] args)
    {
        var endpoint = new McpEndpoint(() => new IIdeTool[] { new Read(), new Start() }, null);
        var list = endpoint.Handle(@"{""id"":1,""method"":""tools/list""}").Body;
        var tools = (System.Collections.IList)((Dictionary<string, object>)Parse(list)["result"])["tools"];
        Check(tools.Count == 2, "catalog");
        for (int i = 0; i < tools.Count; i++)
        {
            var tool = (Dictionary<string, object>)tools[i];
            Check((bool)((Dictionary<string, object>)tool["annotations"])["readOnlyHint"] == (i == 0), "readOnlyHint");
            Check((string)((Dictionary<string, object>)tool["_meta"])["deepseek-harness-vs/kind"] ==
                (i == 0 ? "read" : "action"), "kind");
        }
        int calls = 0;
        endpoint.ToolInvoker = (tool, parameters) => (++calls).ToString();
        var notification = endpoint.Handle(@"{""method"":""tools/call"",""params"":{""name"":""start""}}");
        Check(notification.Status == 202 && calls == 0, "No job from a notification");
        foreach (var id in new[] { "null", "false", "{}", "[]" })
        {
            var invalid = endpoint.Handle("{\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"start\"}}");
            Check(invalid.Body.Contains("-32600") && calls == 0, "Invalid id " + id);
        }
        var queue = new JobQueue(_ => { });
        Throws<ArgumentException>(() => queue.Start("x", 0, Yes, Success));
        Throws<ArgumentException>(() => queue.Start("x", 3601, Yes, Success));
        Throws<ArgumentException>(() => queue.Inspect("unknown", true));
        Throws<ArgumentException>(() => queue.CompletedTestResult("unknown"));
        var run = Id(queue.Start("run_tests", 5, Yes, (p, t) => Task.FromResult(new JobResult(false, "failure report"))));
        Wait(queue, run, "failed");
        Check((string)queue.CompletedTestResult(run) == "failure report", "failed job has a readable report");
        var build = Id(queue.Start("build_solution", 5, Yes, (p, t) => Task.FromResult(new JobResult(true, "build report"))));
        Wait(queue, build, "succeeded");
        Throws<ArgumentException>(() => queue.CompletedTestResult(build));
        var denied = Id(queue.Start("run_tests", 5, t => Task.FromResult(false), Success));
        Wait(queue, denied, "rejected");
        Throws<InvalidOperationException>(() => queue.CompletedTestResult(denied));

        var reject = Id(queue.Start("test", 5, t => Task.FromResult(false), Success));
        Wait(queue, reject, "rejected");
        var pending = Id(queue.Start("run_tests", 5, async t => { await Task.Delay(-1, t); return true; }, Success));
        Wait(queue, pending, "awaiting_approval");
        Throws<InvalidOperationException>(() => queue.CompletedTestResult(pending));
        Throws<InvalidOperationException>(() => queue.Start("test", 5, Yes, Success));
        queue.Inspect(pending, true);
        Wait(queue, pending, "cancelled");
        Throws<InvalidOperationException>(() => queue.CompletedTestResult(pending));
        var expired = Id(queue.Start("test", 1, async t => { await Task.Delay(-1, t); return true; }, Success));
        Wait(queue, expired, "timed_out");
        Check(runs == 0, "Unapproved tasks never run");

        var started = new ManualResetEventSlim();
        var slow = Id(queue.Start("test", 5, Yes, async (report, t) =>
        {
            report("one");
            started.Set();
            await Task.Delay(-1, t);
            return null;
        }));
        Check(started.Wait(3000), "background worker");
        Check((string)Wait(queue, slow, "running")["progress"] == "one", "progress");
        queue.Inspect(slow, true);
        Wait(queue, slow, "cancelled");
        var late = Id(queue.Start("run_tests", 1, Yes, async (report, t) =>
        {
            try { await Task.Delay(-1, t); }
            catch (OperationCanceledException) { }
            return new JobResult(true, new { cleaned = true });
        }));
        var result = Wait(queue, late, "timed_out");
        Check((bool)((Dictionary<string, object>)result["result"])["cleaned"], "Stop wins over late success");
        Throws<InvalidOperationException>(() => queue.CompletedTestResult(late));
        var failure = Id(queue.Start("test", 5, Yes, (report, t) => throw new Exception("diagnostic")));
        Check((string)Wait(queue, failure, "failed")["error"] == "diagnostic", "Failure recorded");
        var userStop = Id(queue.Start("test", 5, Yes, (report, t) =>
            Task.FromResult(new JobResult(false, null, true))));
        Wait(queue, userStop, "cancelled");
        var first = Id(queue.Start("test", 5, Yes, Success));
        Wait(queue, first, "succeeded");
        Check((string)Parse(queue.Inspect(first, true))["state"] == "succeeded", "completed state preserved");
        for (int i = 0; i < 16; i++)
            Wait(queue, Id(queue.Start("test", 5, Yes, Success)), "succeeded");
        Throws<ArgumentException>(() => queue.Inspect(first, false));
        Throws<ArgumentException>(() => queue.CompletedTestResult(run));

        if (Array.IndexOf(args, "--minute") >= 0)
        {
            int polls = 0;
            string id = Id(queue.Start("test", 80, Yes, async (report, t) =>
            {
                await Task.Delay(60000, t);
                return new JobResult(true, new { finished = true });
            }));
            while ((string)Parse(queue.Inspect(id, false))["state"] != "succeeded")
            {
                if (++polls > 700) throw new Exception("Job did not finish");
                Thread.Sleep(100);
            }
            Check(polls > 300, "Polls must not wait for execution");
            Console.WriteLine("60 second job: " + polls + " polls");
        }

        string end = Id(queue.Start("test", 5, Yes, async (report, t) =>
        {
            await Task.Delay(-1, t);
            return null;
        }));
        queue.Dispose();
        Wait(queue, end, "cancelled");
        Throws<ObjectDisposedException>(() => queue.Start("test", 5, Yes, Success));
        Console.WriteLine(checks + " job checks passed.");
    }
}
