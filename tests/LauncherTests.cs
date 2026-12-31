// Run from the repository root. Compile with BridgeInstaller.cs and DshLocator.cs
// using the Visual Studio Roslyn csc. No installed DSH, running VS, or network.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using DeepSeekHarness.Setup;

internal static class LauncherTests
{
    private const int Port = 48601;
    private const string Token = "test-only-bridge-token";
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    private static int _passed;

    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception("FAILED " + label);
        Console.WriteLine("PASS " + label);
        ++_passed;
    }

    private static void RejectBridge(int port, string token)
    {
        try { BridgeInstaller.BuildStartScript(port, token, null, null, "unused"); }
        catch (InvalidOperationException)
        {
            Check(true, "invalid bridge " + port + (token == null ? " null token" : token == " " ? " blank token" : ""));
            return;
        }
        throw new Exception("Launcher accepted invalid bridge parameters.");
    }

    // cmd /u writes built-in command output in UTF-16. Capture each actual
    // argument separately so a path accidentally split at a space fails.
    private static void WriteStub(string path)
    {
        var lines = new List<string> { "@echo off", "set \"capture_cmd=%~f0\"" };
        for (int i = 1; i <= 9; i++) lines.Add("set \"capture_" + i + "=%~" + i + "\"");
        lines.Add("set capture_ > observed.txt");
        lines.Add("set DSH_VS_ >> observed.txt");
        lines.Add("exit /b %stub_exit%");
        File.WriteAllLines(path, lines, Utf8);
    }

    private static void Run(string cwd, string dsh, string tui, string patch, string mode,
                            int? exit, string expectedCommand, string error = null)
    {
        string observed = Path.Combine(cwd, "observed.txt");
        File.Delete(observed);
        File.WriteAllText(Path.Combine(cwd, "launch.cmd"),
            BridgeInstaller.BuildStartScript(Port, Token, dsh, tui, patch), Utf8);
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var start = new ProcessStartInfo(command, "/d /s /u /v:on /c launch.cmd " + mode)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.Unicode,
            StandardErrorEncoding = Encoding.Unicode
        };
        var env = start.EnvironmentVariables;
        env.Clear();
        env["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        env["ComSpec"] = command;
        env["PATH"] = Environment.SystemDirectory;
        env["TEMP"] = env["TMP"] = env["DSH_HOME"] = cwd;
        env["DSH_VS_BRIDGE_PORT"] = env["DSH_VS_BRIDGE_TOKEN"] = env["DSH_VS_PATCH"] = "stale";
        env["expand"] = "should-not-expand";
        env["stub_exit"] = (exit ?? 0).ToString();
        string name = mode.Length == 0 ? "default Web" : mode;
        using (var child = Process.Start(start))
        {
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            if (!child.WaitForExit(10000))
            {
                child.Kill();
                throw new TimeoutException("cmd.exe launcher did not exit.");
            }
            string output = stdout.Result + stderr.Result;
            if (exit.HasValue ? child.ExitCode != exit.Value : child.ExitCode == 0)
                throw new Exception("Unexpected exit " + child.ExitCode + " for mode '" + mode + "': " + output);
            if (expectedCommand == null)
            {
                // A launcher deleted after setup yields a localized cmd.exe error.
                var reported = error == null ? !string.IsNullOrWhiteSpace(stderr.Result) : output.Contains(error);
                Check(!File.Exists(observed) && reported, name + " reports " + (error ?? "deleted command"));
                return;
            }
        }

        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in File.ReadAllLines(observed, Encoding.Unicode))
        {
            int split = line.IndexOf('=');
            values.Add(line.Substring(0, split), line.Substring(split + 1));
        }
        bool web = expectedCommand == dsh;
        var args = web
            ? new[] { "--profile", "web", "--patch", patch, "--host", "127.0.0.1", "--port", "0" }
            : new[] { "--patch", patch };
        string label = name + (tui == null ? " without TUI" : "") + " exit " + exit;
        Check(values["capture_cmd"] == expectedCommand && values.Count == args.Length + 4, label + " command and arity");
        for (int i = 0; i < args.Length; i++)
            if (values["capture_" + (i + 1)] != args[i]) throw new Exception(label + " unexpected argument " + (i + 1));
        Check(values["DSH_VS_BRIDGE_TOKEN"] == Token && values["DSH_VS_BRIDGE_PORT"] == Port.ToString() &&
              values["DSH_VS_PATCH"] == patch, label + " arguments and bridge environment");
    }

    private static void CheckGateIsolation(string root)
    {
        var hooks = Path.Combine(root, "vs-bridge");
        var gate = BridgeInstaller.GateDirectory(hooks);
        var old = Path.Combine(root, "dsh-plugin");
        Directory.CreateDirectory(old);
        try
        {
            var source = "export const name = 'gate';";
            BridgeInstaller.InstallGate(gate, source, null);
            // Simulate opening a previous VSIX after the current one.
            File.WriteAllText(Path.Combine(old, "index.js"), "legacy");
            File.WriteAllText(Path.Combine(hooks, "dsh-patch.yml"), "legacy mount");
            BridgeInstaller.VerifyGate(gate, source, null);
            Check(BridgeInstaller.NewLauncherPath() != BridgeInstaller.NewLauncherPath(),
                "each solution gets a unique terminal launcher");
            Check(File.ReadAllText(Path.Combine(gate, "dsh-patch.yml")).Contains(
                DshLocator.ToFileUrl(Path.Combine(gate, "index.js")).Replace("'", "''")), "pinned mount survives legacy overwrite");
            foreach (var filename in new[] { "index.js", "package.json", "dsh-patch.yml" })
            {
                File.WriteAllText(Path.Combine(gate, filename), "wrong version");
                bool rejected = false;
                try { BridgeInstaller.VerifyGate(gate, source, null); }
                catch (InvalidOperationException) { rejected = true; }
                Check(rejected, "reject replaced " + filename);
                BridgeInstaller.InstallGate(gate, source, null);
            }
        }
        finally
        {
            foreach (var filename in new[] { "index.js", "package.json", "dsh-patch.yml" })
                File.Delete(Path.Combine(gate, filename));
            File.Delete(Path.Combine(old, "index.js"));
            File.Delete(Path.Combine(hooks, "dsh-patch.yml"));
            Directory.Delete(gate);
            Directory.Delete(Path.GetDirectoryName(gate));
            Directory.Delete(hooks);
            Directory.Delete(old);
        }
    }

    private static int Main()
    {
        string root = Path.GetFullPath("artifacts");
        string dir = Path.Combine(root, "launcher-" + Guid.NewGuid().ToString("N"));
        string cwd = Path.Combine(dir, "Dev's Move & Jump (\u4e2d\u6587) %expand% !expand!");
        string dsh = Path.Combine(cwd, "dsh.cmd");
        string tui = Path.Combine(cwd, "dsh-tui.cmd");
        string patch = Path.Combine(cwd, "a patch.yml");
        Directory.CreateDirectory(cwd);
        try
        {
            WriteStub(dsh);
            WriteStub(tui);
            File.WriteAllText(patch, "[]\r\n", Utf8);
            Run(cwd, dsh, null, patch, "", 0, dsh);
            Run(cwd, dsh, tui, patch, "", 0, dsh);
            Run(cwd, dsh, tui, patch, "web", 37, dsh);
            Run(cwd, dsh, tui, patch, "tui", 0, tui);
            Run(cwd, null, tui, patch, "TUI", 41, tui);
            Run(cwd, null, tui, patch, "", 1, null, "dsh was not found");
            Run(cwd, dsh, null, patch, "tui", 1, null, "dsh-tui was not found");
            string deleted = Path.Combine(cwd, "removed.cmd");
            Run(cwd, deleted, tui, patch, "web", null, null);
            Run(cwd, dsh, deleted, patch, "tui", null, null);
            File.Delete(patch);
            Run(cwd, dsh, tui, patch, "web", 1, null, "Missing bridge patch");
            Run(cwd, dsh, tui, patch, "tui", 1, null, "Missing bridge patch");
            RejectBridge(-1, Token);
            RejectBridge(0, Token);
            RejectBridge(65536, Token);
            RejectBridge(Port, null);
            RejectBridge(Port, " ");
            CheckGateIsolation(cwd);
            Console.WriteLine(_passed + " launcher checks passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            foreach (var file in new[] { dsh, tui, patch, Path.Combine(cwd, "observed.txt"), Path.Combine(cwd, "launch.cmd") })
                File.Delete(file);
            Directory.Delete(cwd);
            Directory.Delete(dir);
        }
    }
}
