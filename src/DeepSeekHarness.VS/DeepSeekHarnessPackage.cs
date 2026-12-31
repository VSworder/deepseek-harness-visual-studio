using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekHarness.Bridge;
using DeepSeekHarness.Setup;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System.ComponentModel.Design;
using Task = System.Threading.Tasks.Task;

namespace DeepSeekHarness.VS
{
    /// <summary>
    /// Visual Studio entry point. Starts the loopback bridge, publishes its lock file,
    /// installs the DeepSeek Harness hook beside it, and keeps a session terminal within
    /// reach.
    /// </summary>
    /// <remarks>
    /// Autoloads on solution load rather than shell start: the bridge advertises the
    /// solution folder as its workspace, so there is nothing useful to publish before one
    /// is open, and keeping devenv's startup path clear matters.
    /// </remarks>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuidString)]
    [ProvideAutoLoad(UIContextGuids80.SolutionExists, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    public sealed class DeepSeekHarnessPackage : AsyncPackage
    {
        public const string PackageGuidString = "8f2c1d94-7b3e-4a51-9d6f-2c4b8e0a1f37";

        /// <summary>Command set GUID; must match the VSCT symbols.</summary>
        public const string CommandSetGuidString = "5c1f4d20-9a83-4e77-b6d2-1f0e8a3c7b94";

        private const int CmdStartSession = 0x0100;
        private const int CmdStartSessionContext = 0x0101;
        private const int CmdStatus = 0x0102;
        private const int CmdOpenLog = 0x0103;
        private const int CmdRemove = 0x0104;
        private const int CmdStartTui = 0x0105;

        private static readonly string LogPath =
            Path.Combine(BridgeInstaller.RootDirectory, "vs-extension.log");

        private volatile BridgeServer _server;
        private CancellationTokenSource _solutionLifetime;
        private BridgeLock _lock;
        private IWorkspaceMatcher _matcher;
        private InstallResult _install;
        private JobQueue _jobs;
        private IVsSolution _solution;
        private uint _solutionEvents;
        private string _boundSolution;

        protected override async Task InitializeAsync(CancellationToken cancellationToken,
                                                     IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            // AsyncPackage.Initialize() is sealed, so commands are wired here instead.
            try
            {
                InitializeCommands();
            }
            catch (Exception ex)
            {
                Log("could not register commands: " + ex);
            }

            try
            {
                _solution = GetService(typeof(SVsSolution)) as IVsSolution
                    ?? throw new InvalidOperationException("The Visual Studio solution service is unavailable.");
                Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(
                    _solution.AdviseSolutionEvents(new SolutionEvents(this), out _solutionEvents));
                StartBridge();
            }
            catch (Exception ex)
            {
                // Never take devenv down: a broken bridge simply means no gating.
                Log("failed to start bridge: " + ex);
            }
        }

        private void StartBridge()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var identity = CurrentSolution(out var directory);
            if (_server != null && string.Equals(identity, _boundSolution, StringComparison.OrdinalIgnoreCase)) return;
            StopBridge();
            if (identity == null)
            {
                Log("waiting for an open solution or workspace");
                return;
            }
            Log("starting");

            // Drop lock files left behind by a crashed Visual Studio before publishing ours.
            BridgeLock.ReapStale(BridgeInstaller.HookDirectory);

            _matcher = new PathWorkspaceMatcher(new[] { directory });
            _boundSolution = identity;
            _jobs = new JobQueue(Log);

            _server = new BridgeServer(_matcher, Log);
            _server.PermissionHandler = OnPermissionRequestedAsync;
            var matcher = _matcher;
            var jobs = _jobs;
            _solutionLifetime = CancellationTokenSource.CreateLinkedTokenSource(DisposalToken);
            var lifetime = _solutionLifetime.Token;
            var diagnostics = new DiagnosticSnapshots();
            var previews = new ActionPreviews(lifetime);
            var pages = new SearchPages();
            _server.ToolProvider = () => BuildIdeTools(matcher, jobs, lifetime, diagnostics, previews, pages);
            var owner = _server;
            _server.ToolInvoker = (tool, arguments) => InvokeIdeTool(owner, tool, arguments);
            _server.Start();

            _lock = new BridgeLock
            {
                Port = _server.Port,
                AuthToken = _server.AuthToken,
                Pid = System.Diagnostics.Process.GetCurrentProcess().Id,
                WorkspaceFolders = new List<string>(_matcher.WorkspaceFolders)
            };
            _lock.WriteTo(BridgeInstaller.HookDirectory);
            Log("lock written: " + BridgeLock.PathFor(BridgeInstaller.HookDirectory, _server.Port));

            InstallBridge();
        }

        /// <summary>
        /// Prepares the per-instance launcher, plugin and additive patch.
        /// </summary>
        private void InstallBridge()
        {
            try
            {
                _install = ProfileWriter.Install(ReadEmbeddedPlugin(), ReadEmbeddedPluginManifest(),
                                                 _server.Port, _server.AuthToken);

                Log("gate plugin  : " + _install.PluginEntryPath);
                Log("bridge patch : " + _install.PatchPath);

                if (!_install.PluginInstalled)
                    Log("WARNING: generated plugin, patch or launcher is missing.");
                Log("DSH Web launcher: " + (_install.CanStartSession ? "available" : "unavailable") +
                    ", optional TUI: " + (_install.CanStartTuiSession ? "available" : "unavailable"));
            }
            catch (Exception ex)
            {
                Log("bridge install failed: " + ex);
            }
        }

        /// <summary>
        /// The Visual Studio state exposed to the agent. Built per request so tools reflect
        /// the solution that is open now.
        /// </summary>
        private IIdeTool[] BuildIdeTools(IWorkspaceMatcher matcher, JobQueue jobs, CancellationToken lifetime,
            DiagnosticSnapshots diagnostics, ActionPreviews previews, SearchPages pages)
        {
            return new IIdeTool[]
            {
                new EnvironmentTool(this, matcher),
                new SelectionTool(this),
                new OpenFilesTool(this),
                new DocumentTextTool(this, lifetime),
                new SourceOriginTool(this, lifetime),
                new NuGetTool(this, lifetime),
                new RelatedTestTool(this, lifetime),
                new CompilePreviewTool(this, lifetime),
                new SolutionInfoTool(this),
                new ProjectDependenciesTool(this, lifetime),
                new CppCompileContextTool(this),
                new CppIncludeTool(this, lifetime),
                new ErrorListTool(this, diagnostics),
                new SemanticTool(this, lifetime, SourceOperation.SymbolInfo),
                new SemanticTool(this, lifetime, SourceOperation.Implementations),
                new SemanticTool(this, lifetime, SourceOperation.CallHierarchy),
                new SemanticTool(this, lifetime, SourceOperation.CodeActions, previews),
                new PreviewTool(this, lifetime, previews),
                new SearchTool(this, lifetime, SourceOperation.Declarations, pages: pages),
                new SearchTool(this, lifetime, SourceOperation.References, pages: pages),
                new SearchTool(this, lifetime, SourceOperation.Outline),
                new NavigationTool(this, lifetime, position: false),
                new NavigationTool(this, lifetime, position: true),
                new OutputWindowTool(this),
                new TestQueryTool(this, jobs, failures: false),
                new TestQueryTool(this, jobs, failures: true),
                new StartJobTool(this, matcher, jobs, Log, test: false),
                new StartJobTool(this, matcher, jobs, Log, test: true),
                new JobStatusTool(jobs),
                new CancelJobTool(jobs)
            };
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _toolCalls =
            new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        /// <summary>
        /// Most tools read COM state on the UI thread. Search starts on the HTTP
        /// worker and requests the UI thread only to obtain a workspace snapshot.
        /// </summary>
        private string InvokeIdeTool(BridgeServer owner, IIdeTool tool, System.Collections.Generic.IReadOnlyDictionary<string, string> arguments)
        {
            var count = _toolCalls.AddOrUpdate(tool.Name, 1, (_, previous) => previous + 1);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (tool is JobStatusTool)
                {
                    // Polling and cancellation only see this bridge's captured queue.
                    // They must still work while the VS dispatcher is busy.
                    if (_server != owner) throw new InvalidOperationException("The job's solution closed.");
                    var result = tool.Invoke(arguments);
                    if (_server != owner) throw new InvalidOperationException("The job's solution closed.");
                    return result;
                }
                if (tool is SearchTool || tool is StartJobTool || tool is TestQueryTool || tool is CppIncludeTool ||
                    tool is DocumentTextTool || tool is SourceOriginTool || tool is NuGetTool ||
                    tool is RelatedTestTool || tool is CompilePreviewTool || tool is ProjectDependenciesTool)
                {
                    // These operations hop threads. Discard the result if the
                    // user changed solutions while they were in flight.
                    CheckCurrentBridge(owner);
                    var result = tool.Invoke(arguments);
                    CheckCurrentBridge(owner);
                    return result;
                }
                return JoinableTaskFactory.Run(async () =>
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    RequireCurrentBridge(owner);
                    var result = tool.Invoke(arguments);
                    RequireCurrentBridge(owner);
                    return result;
                });
            }
            finally
            {
                Log("mcp: " + tool.Name + " call " + count + " took " + timer.ElapsedMilliseconds + " ms");
            }
        }
        /// <summary>
        /// Reads the gate plugin embedded in this assembly, so the plugin version always
        /// travels with the extension that installed it.
        /// </summary>
        private static string ReadEmbeddedPlugin()
        {
            return ReadEmbeddedText("vs-gate-plugin.js",
                   "the gate plugin is missing from the VSIX; the diff gate cannot be armed");
        }

        /// <summary>
        /// Reads the plugin's manifest, or returns null to let the installer generate one.
        /// </summary>
        private static string ReadEmbeddedPluginManifest()
        {
            try
            {
                return ReadEmbeddedText("vs-gate-plugin.package.json", null);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>
        /// Reads a text resource by the suffix of its manifest name. The suffix is enough to
        /// identify these files and keeps the lookup working if the folder layout changes.
        /// </summary>
        private static string ReadEmbeddedText(string nameSuffix, string missingMessage)
        {
            var assembly = Assembly.GetExecutingAssembly();

            string name = null;
            foreach (var candidate in assembly.GetManifestResourceNames())
            {
                if (candidate.EndsWith(nameSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    name = candidate;
                    break;
                }
            }

            if (name == null)
            {
                if (missingMessage == null) throw new InvalidOperationException(nameSuffix + " not found");
                throw new InvalidOperationException(missingMessage);
            }

            using (var stream = assembly.GetManifestResourceStream(name))
            using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        // Only the plugin can identify duplicate listeners for one execution.
        // Model call IDs may recur across sessions. Each HTTP request requires
        // its own decision, with a single visible diff and prompt at a time.
        private readonly SemaphoreSlim _reviewSlot = new SemaphoreSlim(1, 1);

        private async Task<PermissionDecision> OnPermissionRequestedAsync(PermissionRequest request)
        {
            if (request.IsRecheck)
            {
                // A user's DSH approval can take time after they close the VS diff.
                // Check the original preimages without queueing another dialog.
                return await JoinableTaskFactory.RunAsync(async () =>
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync(request.Cancellation);
                    var conflict = await new VsDiffPresenter(this, Log).ValidateAsync(
                        request.Changes ?? new[] { request }, request.Cancellation);
                    return conflict == null ? PermissionDecision.Accepted() : PermissionDecision.Rejected(conflict);
                }).Task.ConfigureAwait(false);
            }
            await _reviewSlot.WaitAsync(request.Cancellation).ConfigureAwait(false);
            try
            {
                return await PresentAndWaitAsync(request).ConfigureAwait(false);
            }
            finally
            {
                _reviewSlot.Release();
            }
        }

        private Task<PermissionDecision> PresentAndWaitAsync(PermissionRequest request)
        {
            // The HTTP handler runs on a thread-pool thread and may stay alive for hours,
            // but the diff must be presented on the UI thread. Bridge the two with a
            // completion source rather than blocking either one.
            var completion = new TaskCompletionSource<PermissionDecision>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync(request.Cancellation);
                    var presenter = new VsDiffPresenter(this, Log);
                    var outcome = await presenter.PresentAsync(request.Changes ?? new[] { request }, request.Cancellation);
                    request.Cancellation.ThrowIfCancellationRequested();

                    switch (outcome.Verdict)
                    {
                        case DiffVerdict.Accept:
                            Log("accepted: " + request.FilePath);
                            completion.TrySetResult(PermissionDecision.Accepted());
                            break;

                        case DiffVerdict.Reject:
                            Log("rejected: " + request.FilePath);
                            completion.TrySetResult(PermissionDecision.Rejected(outcome.Reason));
                            break;

                        default:
                            // Could not show a diff: decline rather than block. DSH then runs
                            // its own permission flow, which is the safe direction.
                            Log("could not present diff for " + request.FilePath + ": " + outcome.Error);
                            completion.TrySetResult(PermissionDecision.DeclineToGate(outcome.Error));
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    completion.TrySetResult(PermissionDecision.Rejected("Review cancelled."));
                }
                catch (Exception ex)
                {
                    Log("diff presentation failed: " + ex);
                    completion.TrySetResult(PermissionDecision.DeclineToGate("diff presentation failed"));
                }
            });

            return completion.Task;
        }

        /// <summary>
        /// Launch DSH with the current VS instance selected explicitly.
        /// </summary>
        internal async Task LaunchSessionAsync(bool tui = false)
        {
            try
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                if (_server == null || _install == null || !File.Exists(BridgeInstaller.StartScriptPath) ||
                    !File.Exists(BridgeInstaller.PluginEntryPath) || !File.Exists(BridgeInstaller.HookPatchPath))
                {
                    ShowGateUnavailable("The bridge or its generated files are missing. Restart Visual Studio.");
                    return;
                }
                BridgeInstaller.VerifyLaunch(ReadEmbeddedPlugin(), ReadEmbeddedPluginManifest(),
                    _server.Port, _server.AuthToken);
                if (tui ? !_install.CanStartTuiSession : !_install.CanStartSession)
                {
                    ShowGateUnavailable(tui
                        ? "Optional dsh-tui launcher unavailable. Use Start session for DSH Web."
                        : "DSH Web requires dsh.cmd on PATH. Restart Visual Studio after installing DSH.");
                    return;
                }

                var identity = CurrentSolution(out var directory);
                if (identity == null || !string.Equals(identity, _boundSolution, StringComparison.OrdinalIgnoreCase))
                {
                    ShowGateUnavailable("The active solution does not match the bridge. Reopen it in a new Visual Studio instance.");
                    return;
                }
                await new VsTerminalLauncher(this, Log).LaunchAsync(directory, tui, CancellationToken.None);
            }
            catch (Exception ex)
            {
                ShowGateUnavailable(ex.GetBaseException().Message);
            }
        }

        /// <summary>
        /// Routes the menu and context-menu commands declared in DeepSeekHarness.vsct.
        /// </summary>
        private void InitializeCommands()
        {
            var menuCommandService = GetService(typeof(System.ComponentModel.Design.IMenuCommandService))
                as System.ComponentModel.Design.IMenuCommandService;
            if (menuCommandService == null)
            {
                // The menu entries come from the VSCT and stay visible either way, so without
                // this line the user clicks a command that does nothing and the log - the one
                // artifact a bug report carries - says nothing about why.
                Log("IMenuCommandService unavailable; no commands were registered");
                return;
            }

            var commandSet = new Guid(CommandSetGuidString);

            menuCommandService.AddCommand(new MenuCommand(
                (_, __) => _ = LaunchSessionAsync(),
                new CommandID(commandSet, CmdStartSession)));

            menuCommandService.AddCommand(new MenuCommand(
                (_, __) => _ = LaunchSessionAsync(),
                new CommandID(commandSet, CmdStartSessionContext)));

            menuCommandService.AddCommand(new MenuCommand(
                (_, __) => _ = LaunchSessionAsync(true),
                new CommandID(commandSet, CmdStartTui)));

            menuCommandService.AddCommand(new MenuCommand(
                (_, __) => ShowStatus(),
                new CommandID(commandSet, CmdStatus)));

            menuCommandService.AddCommand(new MenuCommand(
                (_, __) => OpenLog(),
                new CommandID(commandSet, CmdOpenLog)));

            menuCommandService.AddCommand(new MenuCommand(
                (_, __) => RemoveEverything(),
                new CommandID(commandSet, CmdRemove)));
        }

        /// <summary>
        /// Deletes everything this extension installed outside the VSIX.
        /// </summary>
        /// <remarks>
        /// VSIX uninstall cannot run extension code, so the hook script, its DeepSeek Harness
        /// configuration, the launcher and the log all survive it - and the hook script is
        /// executed by DeepSeek Harness with the user's own rights. Confirming first, because
        /// this is the one irreversible thing the extension does.
        /// </remarks>
        private void RemoveEverything()
        {
            try
            {
                var root = BridgeInstaller.RootDirectory;
                if (!System.IO.Directory.Exists(root))
                {
                    VsShellUtilities.ShowMessageBox(this,
                        "Nothing to remove. The extension's folder does not exist:\n\n" + root,
                        "DeepSeek Harness", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
                    return;
                }

                var answer = VsShellUtilities.ShowMessageBox(this,
                    "Delete the files this extension installed?\n\n" + root +
                    "\n\nStop related DSH sessions and close other Visual Studio instances first. " +
                    "Running sessions can retain the loaded plugin.\n\n" +
                    "This stops the bridge and removes shared runtime files. " +
                    "Logging can recreate the folder and log. Cleanup is optional for uninstalling.",
                    "DeepSeek Harness", OLEMSGICON.OLEMSGICON_WARNING,
                    OLEMSGBUTTON.OLEMSGBUTTON_YESNO, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND);

                if (answer != 6) // IDYES
                {
                    Log("remove everything: cancelled by the user");
                    return;
                }

                // The bridge is writing a lock file into this tree, so stop it first.
                Unsubscribe();
                StopBridge();

                System.IO.Directory.Delete(root, true);
                Log("removed " + root);
                VsShellUtilities.ShowMessageBox(this,
                    "Removed runtime files from\n\n" + root +
                    "\n\nThe folder and log may have been recreated." +
                    "\n\nUninstall the extension itself from Extensions > Manage Extensions when you want it gone.",
                    "DeepSeek Harness", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
            catch (Exception ex)
            {
                Log("remove everything failed: " + ex);
                VsShellUtilities.ShowMessageBox(this,
                    "Could not remove the folder:\n\n" + ex.Message + "\n\nSee the log for details.",
                    "DeepSeek Harness", OLEMSGICON.OLEMSGICON_CRITICAL, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        }

        /// <summary>
        /// Reports whether the gate is armed. The report is written to the log first, so a
        /// bug report carries it even if the user only reads the dialog.
        /// </summary>
        private void ShowStatus()
        {
            try
            {
                var reporter = new StatusReporter(Log);
                var report = reporter.BuildReport(_server?.Port, _install, _toolCalls);
                reporter.LogReport(report);
                StatusWindow.Show(report);
            }
            catch (Exception ex)
            {
                Log("status report failed: " + ex);
            }
        }

        /// <summary>Opens the extension log in the editor.</summary>
        private void OpenLog()
        {
            try
            {
                if (!File.Exists(LogPath))
                {
                    Log("log opened before anything was written");
                    Log("this line exists so the file has something in it");
                }

                VsShellUtilities.OpenDocument(this, LogPath);
            }
            catch (Exception ex)
            {
                Log("could not open the log: " + ex);
            }
        }
        private void ShowGateUnavailable(string reason)
        {
            Log("REFUSING TO START: " + reason);

            try
            {
                VsShellUtilities.ShowMessageBox(
                    this,
                    "DeepSeek Harness could not start a session.\n\n" + reason + "\n\n" +
                    "Log: " + LogPath,
                    "DeepSeek Harness",
                    OLEMSGICON.OLEMSGICON_WARNING,
                    OLEMSGBUTTON.OLEMSGBUTTON_OK,
                    OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
            catch (Exception ex)
            {
                Log("could not show the readiness message box: " + ex.Message);
            }
        }
        private string CurrentSolution(out string directory)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            directory = null;
            if (_solution == null ||
                _solution.GetSolutionInfo(out var folder, out var file, out _) < 0 ||
                string.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder)) return null;
            directory = Path.GetFullPath(folder);
            return string.IsNullOrWhiteSpace(file) ? directory :
                Path.GetFullPath(Path.Combine(directory, file));
        }

        private void RequireCurrentBridge(BridgeServer owner)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_server != owner || _boundSolution == null ||
                !string.Equals(_boundSolution, CurrentSolution(out _), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The active solution changed. Reconnect from the intended solution.");
        }

        private void CheckCurrentBridge(BridgeServer owner)
        {
            JoinableTaskFactory.Run(async () =>
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
                RequireCurrentBridge(owner);
            });
        }

        private void StopBridge()
        {
            var server = _server;
            _server = null;
            _boundSolution = null;
            _install = null;
            var lifetime = _solutionLifetime;
            _solutionLifetime = null;
            try { lifetime?.Cancel(); } catch (Exception ex) { Log(ex.Message); }
            finally { lifetime?.Dispose(); }
            try { server?.Dispose(); } catch (Exception ex) { Log(ex.Message); }
            try { _jobs?.Dispose(); } catch (Exception ex) { Log(ex.Message); }
            try { _lock?.Delete(BridgeInstaller.HookDirectory); } catch (Exception ex) { Log(ex.Message); }
            _lock = null;
            if (server != null)
                try { File.Delete(BridgeInstaller.StartScriptPath); } catch (Exception ex) { Log(ex.Message); }
        }

        private void Unsubscribe()
        {
            if (_solutionEvents == 0) return;
            try { _solution.UnadviseSolutionEvents(_solutionEvents); }
            catch (Exception ex) { Log("solution events: " + ex.Message); }
            _solutionEvents = 0;
        }

        // Revoke credentials at close, even for a second .sln in the same
        // directory. A new solution must get a fresh bridge and job history.
        private sealed class SolutionEvents : IVsSolutionEvents
        {
            private readonly DeepSeekHarnessPackage _package;
            public SolutionEvents(DeepSeekHarnessPackage package) { _package = package; }
            public int OnBeforeCloseSolution(object reserved)
            {
                _package.StopBridge();
                return 0;
            }
            public int OnAfterOpenSolution(object reserved, int newSolution)
            {
                try { _package.StartBridge(); }
                catch (Exception ex)
                {
                    _package.StopBridge();
                    Log("failed to bind solution: " + ex.Message);
                }
                return 0;
            }
            public int OnAfterCloseSolution(object reserved) => 0;
            public int OnAfterOpenProject(IVsHierarchy hierarchy, int added) => 0;
            public int OnQueryCloseProject(IVsHierarchy hierarchy, int removed, ref int cancel) => 0;
            public int OnBeforeCloseProject(IVsHierarchy hierarchy, int removed) => 0;
            public int OnAfterLoadProject(IVsHierarchy stub, IVsHierarchy hierarchy) => 0;
            public int OnQueryUnloadProject(IVsHierarchy hierarchy, ref int cancel) => 0;
            public int OnBeforeUnloadProject(IVsHierarchy hierarchy, IVsHierarchy stub) => 0;
            public int OnQueryCloseSolution(object reserved, ref int cancel) => 0;
        }

        /// <summary>
        /// Appends to the active instance's runtime log, including review failures.
        /// </summary>
        internal static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(BridgeInstaller.RootDirectory);
                var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine;

                // Keep the log from growing without bound across sessions.
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1024 * 1024)
                    File.Delete(LogPath);

                File.AppendAllText(LogPath, line, new System.Text.UTF8Encoding(false));
            }
            catch { /* logging must never throw */ }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Unsubscribe();
                StopBridge();
                Log("bridge stopped");
            }

            base.Dispose(disposing);
        }
    }
}
