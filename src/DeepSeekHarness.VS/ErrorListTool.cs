using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Shell.TableControl;
using Microsoft.VisualStudio.Shell.TableManager;

namespace DeepSeekHarness.VS
{
    internal sealed class ErrorListTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly DiagnosticSnapshots _snapshots;

        // BuildRunner embeds a one-off report. Only the bridge supplies a
        // history, so build results never advertise unusable snapshot IDs.
        public ErrorListTool(IServiceProvider services, DiagnosticSnapshots snapshots = null)
        {
            _services = services;
            _snapshots = snapshots;
        }

        // One UI-thread listener per table, with no reference to any bridge,
        // solution or cached diagnostics. It goes away with the table itself.
        private static readonly ConditionalWeakTable<IWpfTableControl, FilterVersion> Versions =
            new ConditionalWeakTable<IWpfTableControl, FilterVersion>();

        private sealed class FilterVersion
        {
            public object Stamp = new object();
            public FilterVersion(IWpfTableControl table) => table.FiltersChanged += (_, __) => Stamp = new object();
        }

        public string Name => "get_errors";
        public string Description =>
            "Call before edits for a snapshotId, then pass it as since with the same file scope to get " +
            "added and resolved rows and an unchanged count. Reads up to 200 visible Visual Studio Error List " +
            "rows with 1-based positions. Check delta.status and warnings. A disappeared row does not prove " +
            "a fix. This tool never starts a build.";
        public string InputSchemaJson =>
            "{\"type\":\"object\",\"properties\":{\"file\":{\"type\":\"string\",\"minLength\":1," +
            "\"description\":\"Exact absolute or solution-relative file path.\"}," +
            "\"since\":{\"type\":\"string\",\"minLength\":1," +
            "\"description\":\"Recent get_errors snapshotId from this solution and file scope.\"}}," +
            "\"additionalProperties\":false}";

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (arguments != null)
                foreach (var key in arguments.Keys)
                    if (key != "file" && key != "since") throw new ArgumentException("Unknown get_errors argument: " + key);
            var path = SolutionInfoTool.RequireSolution(_services, out _);
            var list = _services.GetService(typeof(SVsErrorList)) as IErrorList
                ?? throw new InvalidOperationException("The Visual Studio Error List service is unavailable.");
            var table = list.TableControl;
            var entries = table?.Entries;
            if (entries == null)
                throw new InvalidOperationException("The Visual Studio Error List is unavailable. Open the Error List and retry.");
            if (_snapshots == null) return IdeReports.Errors(path, arguments, Read(entries));

            var version = Versions.GetValue(table, control => new FilterVersion(control));
            object Filters() => new
            {
                version.Stamp, list.AreErrorsShown, list.AreWarningsShown, list.AreMessagesShown,
                list.AreBuildErrorSourceEntriesShown, list.AreOtherErrorSourceEntriesShown
            };
            var filters = Filters();
            var view = IdeReports.ReadErrors(path, arguments, Read(entries));
            if (!Equals(filters, Filters()) || !ReferenceEquals(table, list.TableControl))
                throw new InvalidOperationException("The Error List filters changed during the read. Retry get_errors.");
            return _snapshots.Report(view, arguments, filters);
        }

        private static IEnumerable<Diagnostic> Read(IEnumerable<ITableEntryHandle> entries)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var entry in entries)
            {
                object Value(string key) => entry.TryGetValue(key, out var value) ? value : null;
                yield return new Diagnostic
                {
                    file = Value(StandardTableKeyNames.DocumentName) as string,
                    line = IdeReports.Position(Value(StandardTableKeyNames.Line)),
                    column = IdeReports.Position(Value(StandardTableKeyNames.Column)),
                    severity = IdeReports.Severity(Value(StandardTableKeyNames.ErrorSeverity)),
                    code = Value(StandardTableKeyNames.ErrorCode) as string,
                    message = Value(StandardTableKeyNames.Text) as string,
                    project = Value(StandardTableKeyNames.ProjectName) as string
                };
            }
        }
    }
}
