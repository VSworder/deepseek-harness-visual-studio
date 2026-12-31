using System;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;
using DeepSeekHarness.Bridge;
using DeepSeekHarness.VS;

static class ReviewSnapshotsTests
{
    static int checks;

    static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception("Failed: " + name);
        checks++;
    }

    static void Main()
    {
        string root = Path.GetTempPath();
        string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".txt");
        string added = path + ".new";
        string text = "cwd\r\n],\"filePath\"";
        var json = new JavaScriptSerializer();
        object Change(string op, string file, string before, string after) =>
            new { operation = op, filePath = file, currentContents = before, newContents = after };
        string Batch(params object[] changes) => json.Serialize(new { cwd = root, changes });
        void Invalid(string input, string name)
        {
            try { BridgeServer.ParsePermissionRequest(input); }
            catch (FormatException) { checks++; return; }
            throw new Exception("Malformed input accepted: " + name);
        }
        var update = Change("update", path, text, "after");
        var create = Change("create", added, "", text);
        var delete = Change("delete", path, text, "");
        var batch = BridgeServer.ParsePermissionRequest(Batch(update, create));
        Check(batch.Changes.Count == 2 && batch.Changes[0].CurrentContents == text, "batch contents");
        Invalid(Batch(), "empty batch");
        Invalid(Batch(update, delete), "repeated path");
        Invalid(Batch(Change("delete", path, text, "x")), "nonempty deletion");
        Invalid(Batch(Change("create", added, text, "x")), "nonempty create preimage");
        Invalid(Batch(Change("move", path, text, "x")), "unknown operation");
        Invalid(Batch(Change("update", "relative.txt", text, "x")), "relative path");
        Invalid(Batch(Change("update", path, null, "x")), "missing preimage");
        Invalid(Batch(new { changes = new[] { update } }), "nested batch");
        Invalid(Batch(update).Replace("]}", ",]}"), "trailing comma");
        string Validate(PermissionRequest req) => ReviewSnapshots.Validate(req.Changes, CancellationToken.None);
        Check(Validate(batch) != null, "update missing file");
        try
        {
            File.WriteAllText(path, text);
            Check(Validate(batch) == null, "matching batch");
            Check(Validate(BridgeServer.ParsePermissionRequest(Batch(delete, create))) == null, "move");
            File.WriteAllText(added, "");
            Check(Validate(batch) != null, "new target now exists");
            File.Delete(added);
            File.WriteAllText(path, text.Replace("\r\n", "\n"));
            Check(Validate(batch) != null, "newline changed since review");
            try
            {
                ReviewSnapshots.Validate(batch.Changes, new CancellationToken(true));
                throw new Exception("Expected cancellation");
            }
            catch (OperationCanceledException) { checks++; }
        }
        finally { File.Delete(path); File.Delete(added); }
        Console.WriteLine("Review snapshots: {0} checks passed.", checks);
    }
}
