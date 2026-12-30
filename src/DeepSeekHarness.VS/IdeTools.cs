using System;
using System.Collections.Generic;
using System.Diagnostics;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace DeepSeekHarness.VS
{
    internal sealed class EnvironmentTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly IWorkspaceMatcher _matcher;

        public EnvironmentTool(IServiceProvider services, IWorkspaceMatcher matcher)
        {
            _services = services;
            _matcher = matcher;
        }

        public string Name => "get_environment";
        public string Description =>
            "Verify the connected Visual Studio instance before editing. Returns JSON with ide, pid, " +
            "solution, folder, workspaceFolders, warnings and truncated. A missing solution is null.";
        public string InputSchemaJson => ToolSchema.None();

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var warnings = new List<string>();
            string solution = null, folder = null;
            try
            {
                var service = _services.GetService(typeof(SVsSolution)) as IVsSolution
                    ?? throw new InvalidOperationException("The Visual Studio solution service is unavailable.");
                ErrorHandler.ThrowOnFailure(service.GetSolutionInfo(out var directory, out var file, out _));
                solution = file;
                folder = directory;
            }
            catch (Exception ex) { warnings.Add("Cannot read the current solution. " + ex.Message); }

            using (var process = Process.GetCurrentProcess())
                return EditorReports.Environment(solution, folder, process.Id, _matcher.WorkspaceFolders, warnings);
        }
    }

    internal sealed class OpenFilesTool : IIdeTool
    {
        private readonly IServiceProvider _services;

        public OpenFilesTool(IServiceProvider services) { _services = services; }

        public string Name => "get_open_files";
        public string Description =>
            "List open Visual Studio documents as JSON. activeFile is first when known. Each files entry " +
            "has file and active. Check warnings and truncated. Returns up to 200 documents.";
        public string InputSchemaJson => ToolSchema.None();

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var warnings = new List<string>();
            string active = null;
            try
            {
                // Use the document frame. The selected hierarchy item may instead
                // be a project or folder selected in Solution Explorer.
                var monitor = _services.GetService(typeof(SVsShellMonitorSelection)) as IVsMonitorSelection
                    ?? throw new InvalidOperationException("Visual Studio selection monitoring is unavailable.");
                ErrorHandler.ThrowOnFailure(monitor.GetCurrentElementValue(
                    (uint)VSConstants.VSSELELEMID.SEID_DocumentFrame, out var current));
                if (current is IVsWindowFrame frame)
                {
                    ErrorHandler.ThrowOnFailure(frame.GetProperty((int)__VSFPROPID.VSFPROPID_pszMkDocument, out var path));
                    active = path as string;
                }
            }
            catch (Exception ex) { warnings.Add("Cannot identify the active document. " + ex.Message); }

            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { Collect(files, warnings); }
            catch (Exception ex) { warnings.Add("Cannot list all open documents. " + ex.Message); }
            return EditorReports.OpenFiles(active, files, warnings);
        }

        private void Collect(HashSet<string> files, List<string> warnings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var table = _services.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable
                ?? throw new InvalidOperationException("The running document table is unavailable.");
            if (!(table is IVsRunningDocumentTable4 documents))
                throw new InvalidOperationException("The document table does not expose document paths.");
            ErrorHandler.ThrowOnFailure(table.GetRunningDocumentsEnum(out var enumerator));
            if (enumerator == null) throw new InvalidOperationException("No document enumerator was returned.");

            var cookies = new uint[16];
            bool skipped = false;
            while (true)
            {
                // S_FALSE is a valid final batch, including the common case of <16 tabs.
                ErrorHandler.ThrowOnFailure(enumerator.Next((uint)cookies.Length, cookies, out var count));
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        var path = documents.GetDocumentMoniker(cookies[i]);
                        if (!string.IsNullOrWhiteSpace(path)) files.Add(path);
                    }
                    catch (Exception ex)
                    {
                        if (!skipped) warnings.Add("Could not read some document paths. " + ex.Message);
                        skipped = true;
                    }
                    if (files.Count > EditorReports.MaxPaths) return;
                }
                if (count < cookies.Length) return;
            }
        }
    }
}
