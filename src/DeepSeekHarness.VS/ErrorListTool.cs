using System;
using System.Collections.Generic;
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

        public ErrorListTool(IServiceProvider services) { _services = services; }

        public string Name => "get_errors";
        public string Description =>
            "Call to diagnose errors or check edits before starting a build. Returns up to 200 current Visual " +
            "Studio Error List entries as JSON, with 1-based locations and null for missing fields. Honors IDE " +
            "filters. An empty list does not prove the build passed. This tool never starts a build.";
        public string InputSchemaJson =>
            "{\"type\":\"object\",\"properties\":{\"file\":{\"type\":\"string\",\"minLength\":1," +
            "\"description\":\"Exact absolute or solution-relative file path.\"}},\"additionalProperties\":false}";

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var path = SolutionInfoTool.RequireSolution(_services, out _);
            var list = _services.GetService(typeof(SVsErrorList)) as IErrorList;
            var entries = list?.TableControl?.Entries;
            if (entries == null)
                throw new InvalidOperationException("The Visual Studio Error List is unavailable. Open the Error List and retry.");
            return IdeReports.Errors(path, arguments, Read(entries));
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
