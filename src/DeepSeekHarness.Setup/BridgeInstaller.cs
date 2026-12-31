using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DeepSeekHarness.Setup
{
    /// <summary>
    /// Lays out everything the extension needs on disk under
    /// <c>%LOCALAPPDATA%\DeepSeekHarness\</c>.
    /// </summary>
    /// <remarks>
    /// Two problems shape this layout, both found by testing DeepSeek Harness against a
    /// repository that happened to be called <c>Move&amp;Jump</c>:
    ///
    /// 1. DSH runs command hooks through Git Bash on Windows, and <c>&amp;</c> in a path is a
    ///    command separator. A hook installed inside the user's repository would silently
    ///    never run. Installing under the user profile avoids every such character, and it
    ///    also means the extension can refresh the hook on update without touching the
    ///    user's project.
    /// 2. DSH Web and the optional TUI accept the same per-session patch. Neither
    ///    requires the extension to write to the user's DSH profile.
    /// </remarks>
    public static class BridgeInstaller
    {
        /// <summary>Root for everything this extension writes outside its own install folder.</summary>
        public static string RootDirectory { get; } = GetRuntimeRoot();

        private static string GetRuntimeRoot()
        {
            // An experimental VS instance must never overwrite the daily
            // extension's plugin, launcher or lock, even with both hosts open.
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var args = Environment.GetCommandLineArgs();
            for (int i = 1; i + 1 < args.Length; ++i)
            {
                if (!args[i].Equals("/RootSuffix", StringComparison.OrdinalIgnoreCase)) continue;
                var suffix = args[i + 1];
                if (string.IsNullOrEmpty(suffix) || !suffix.All(char.IsLetterOrDigit))
                    throw new InvalidOperationException("Invalid experimental Visual Studio suffix.");
                return Path.Combine(local, "DeepSeekHarness." + suffix);
            }
            return Path.Combine(local, "DeepSeekHarness");
        }

        /// <summary>Where the launch script, the patch and the plugin live.</summary>
        public static string HookDirectory => Path.Combine(RootDirectory, "vs-bridge");

        /// <summary>
        /// The DeepSeek Harness plugin this extension mounts, written outside the dsh
        /// installation so it travels with the extension instead of the user's profile.
        /// </summary>
        /// <remarks>
        /// An earlier version borrowed <c>@deepseek-ai/dsh-hooks-claude-code</c> and spoke
        /// Claude Code's hook contract to it through a PowerShell script. That package will
        /// not load from outside the dsh installation, and the failure is silent, so the gate
        /// was simply absent while MCP kept working - the exact shape of a bug that costs a
        /// day. Owning the plugin removes the borrowed loader, the format translation, and
        /// the silent failure together.
        /// </remarks>
        // Keep the mount and both module files out of the shared paths used
        // by older VSIX builds. A second VS process can start at any time.
        private const string GateVersion = "0.6.0";
        public static string PluginDirectory => GateDirectory(HookDirectory);
        internal static string GateDirectory(string hooks) => Path.Combine(hooks, "gates", GateVersion);

        /// <summary>Manifest of the installed plugin.</summary>
        public static string PluginManifestPath => Path.Combine(PluginDirectory, "package.json");

        /// <summary>Module the patch names. Package directories cannot be imported, only files.</summary>
        public static string PluginEntryPath => Path.Combine(PluginDirectory, "index.js");

        /// <summary>
        /// Patch file handed to DSH with <c>--patch</c>. It mounts the hook bridge onto the
        /// profile the user already runs.
        /// </summary>
        public static string HookPatchPath => Path.Combine(PluginDirectory, "dsh-patch.yml");

        // Terminal profile resolution can finish after another solution opens
        // in the same process. An old profile must never pick up the new token.
        public static string StartScriptPath { get; private set; } = NewLauncherPath();
        internal static string NewLauncherPath() => Path.Combine(HookDirectory,
            "start-" + System.Diagnostics.Process.GetCurrentProcess().Id + "-" + Guid.NewGuid().ToString("N") + ".cmd");

        /// <summary>Writes the plugin, patch and per-instance launcher.</summary>
        /// <param name="pluginSource">Contents of the gate plugin's module, embedded in the VSIX.</param>
        /// <param name="pluginManifest">Contents of the plugin's <c>package.json</c>.</param>
        /// <param name="bridgePort">Port the bridge is listening on, or 0 when unknown.</param>
        /// <param name="bridgeToken">Token the bridge requires, or null when unknown.</param>
        public static void Install(string pluginSource, string pluginManifest, int bridgePort = 0, string bridgeToken = null)
        {
            if (string.IsNullOrWhiteSpace(pluginSource))
                throw new ArgumentException("plugin source is required", nameof(pluginSource));

            Directory.CreateDirectory(HookDirectory);
            Directory.CreateDirectory(PluginDirectory);

            // No BOM. Node reads the module as UTF-8 by definition, and a BOM would become
            // part of the first token.
            InstallGate(PluginDirectory, pluginSource, pluginManifest);
            var script = NewLauncherPath();
            Publish(script, BuildStartScript(bridgePort, bridgeToken));
            StartScriptPath = script;

            // Remove what the previous design installed. Leaving a PowerShell hook behind
            // would keep a file the harness could still be told to execute, and the user has
            // no reason to know it is there.
            RemoveIfPresent(Path.Combine(HookDirectory, "vs-permission-hook.ps1"));
            RemoveIfPresent(Path.Combine(HookDirectory, "settings.json"));
        }

        internal static void InstallGate(string directory, string source, string manifest)
        {
            Directory.CreateDirectory(directory);
            var entry = Path.Combine(directory, "index.js");
            Publish(entry, source);
            Publish(Path.Combine(directory, "package.json"), EffectiveManifest(manifest));
            Publish(Path.Combine(directory, "dsh-patch.yml"), BuildPatchFor(entry));
        }

        private static string EffectiveManifest(string manifest) =>
            string.IsNullOrWhiteSpace(manifest) ? BuildPluginManifest() : manifest;

        private static bool Matches(string path, string expected) =>
            File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(Utf8NoBom.GetBytes(expected));

        // Never truncate a module currently being loaded by the other IDE.
        private static void Publish(string path, string text)
        {
            if (Matches(path, text)) return;
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staging, text, Utf8NoBom);
                if (File.Exists(path)) File.Replace(staging, path, null);
                else File.Move(staging, path);
            }
            catch (IOException) when (Matches(path, text)) { /* Concurrent identical install. */ }
            finally { File.Delete(staging); }
        }

        public static void VerifyLaunch(string source, string manifest, int port, string token)
        {
            VerifyGate(PluginDirectory, source, manifest);
            if (!Matches(StartScriptPath, BuildStartScript(port, token)))
                throw new InvalidOperationException("The VS launcher changed. Restart this Visual Studio instance.");
        }

        internal static void VerifyGate(string directory, string source, string manifest)
        {
            var entry = Path.Combine(directory, "index.js");
            if (!Matches(entry, source) ||
                !Matches(Path.Combine(directory, "package.json"), EffectiveManifest(manifest)) ||
                !Matches(Path.Combine(directory, "dsh-patch.yml"), BuildPatchFor(entry)))
                throw new InvalidOperationException("The VS gate or mount changed. Restart this Visual Studio instance.");
        }

        private static void RemoveIfPresent(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>The plugin manifest, written when the VSIX did not carry one.</summary>
        internal static string BuildPluginManifest()
        {
            return "{\n" +
                   "  \"name\": \"@deepseek-harness-vs/dsh-plugin-vs-gate\",\n" +
                   "  \"version\": \"" + GateVersion + "\",\n" +
                   "  \"private\": true,\n" +
                   "  \"type\": \"module\",\n" +
                   "  \"main\": \"index.js\",\n" +
                   "  \"license\": \"MIT\"\n" +
                   "}\n";
        }

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        internal static string BuildStartScript(int bridgePort, string bridgeToken)
        {
            return BuildStartScript(bridgePort, bridgeToken, DshLocator.FindDshCommand(),
                                    DshLocator.FindTuiCommand(), HookPatchPath);
        }

        // Web is supplied by dsh itself. Both entry points use the same patch
        // and pass the active bridge explicitly, even with multiple VS windows.
        internal static string BuildStartScript(int port, string token, string dsh, string tui, string patch)
        {
            if (port < 1 || port > 65535 || string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Cannot launch a session without an active bridge.");

            string Escape(string path) => path.Replace("%", "%%");
            var lines = new List<string>
            {
                "@echo off",
                "setlocal DisableDelayedExpansion",
                "chcp 65001 >nul",
                "title DeepSeek Harness",
                "set \"DSH_VS_PATCH=" + Escape(patch) + "\"",
                "set \"DSH_VS_BRIDGE_PORT=" + port + "\"",
                "set \"DSH_VS_BRIDGE_TOKEN=" + token + "\"",
                "if not exist \"%DSH_VS_PATCH%\" goto missing",
                "if /i \"%~1\"==\"tui\" goto tui",
                "echo Starting DeepSeek Harness Web. Keep this terminal open. Press Ctrl+C to stop.",
                dsh == null ? "echo ERROR: dsh was not found. & exit /b 1"
                            : "\"" + Escape(dsh) + "\" --profile web --patch \"%DSH_VS_PATCH%\" --host 127.0.0.1 --port 0",
                "exit /b %errorlevel%",
                ":tui",
                tui == null ? "echo ERROR: dsh-tui was not found. & exit /b 1"
                            : "\"" + Escape(tui) + "\" --patch \"%DSH_VS_PATCH%\"",
                "exit /b %errorlevel%",
                ":missing",
                "echo ERROR: Missing bridge patch. Restart Visual Studio.",
                "exit /b 1"
            };
            return string.Join("\r\n", lines.ToArray()) + "\r\n";
        }

        internal static string BuildPatch(int bridgePort = 0, string bridgeToken = null)
            => BuildPatchFor(PluginEntryPath);

        private static string BuildPatchFor(string entry)
        {
            // The plugin itself mounts the MCP client. Never write an empty
            // patch that makes a session look ready without loading the gate.
            var gate = BuildPluginSection(entry);
            if (gate == null) throw new InvalidOperationException("Cannot mount the VS gate plugin.");
            return Header() + "\n" + gate;
        }

        private static string Header()
        {
            return "# Generated by DeepSeek Harness for Visual Studio. Do not edit by hand:\n" +
                   "# the extension rewrites this file on every Visual Studio start.\n" +
                   "# Passed to DSH with --patch when the extension starts a session.\n";
        }

        /// <summary>
        /// Escapes a value for a YAML single-quoted scalar. Paths reach this with the account
        /// name inside them, so one apostrophe in %LOCALAPPDATA% would otherwise end the
        /// scalar early and make the whole overlay unparseable - which DSH treats as fatal.
        /// </summary>
        private static string YamlSingleQuoted(string value)
        {
            return (value ?? string.Empty).Replace("'", "''");
        }

        /// <summary>
        /// The plugin mount, or null when the plugin has not been written yet.
        /// </summary>
        /// <remarks>
        /// The URL names the module FILE. A URL naming the package directory cannot be
        /// imported - Node answers ERR_UNSUPPORTED_DIR_IMPORT, because only bare specifiers
        /// get package resolution - and the harness reports that as "entry did not activate"
        /// and carries on. The gate was absent for exactly that reason while the MCP entry in
        /// the same patch kept working.
        /// </remarks>
        private static string BuildPluginSection(string entry)
        {
            if (!File.Exists(entry)) return null;

            var url = DshLocator.ToFileUrl(entry);
            if (string.IsNullOrEmpty(url)) return null;

            // No approval override here, deliberately. An earlier version forced
            // `- id: approval / policy: never` on the assumption that a patched session has no
            // interactive answerer. The terminal UI composes its own, so the override disabled
            // a protection the user had turned on: elevation requests were denied with no
            // prompt. This plugin returns a decision from the waterfall instead, so it never
            // needs the approval channel and leaves that policy alone.
            return "- insert:\n" +
                   "    - id: vs-gate\n" +
                   "      name: '" + YamlSingleQuoted(url) + "'\n";
        }
    }
}
