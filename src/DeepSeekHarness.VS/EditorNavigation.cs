using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.TextManager.Interop;

namespace DeepSeekHarness.VS
{
    internal static class EditorNavigation
    {
        public static async Task<string> OpenAsync(IServiceProvider services, Workspace workspace,
            Document document, SearchQuery query, CancellationToken token)
        {
            var path = document.FilePath;
            if (!File.Exists(path))
                throw new ArgumentException("This source document is not available on disk.");
            bool move = query.Line > 0;
            int line = query.Line - 1, column = query.Column - 1;
            if (move)
            {
                var text = await document.GetTextAsync(token).ConfigureAwait(false);
                if (line >= text.Lines.Count) throw new ArgumentException("line is outside the current document.");
                var span = text.Lines[line].Span;
                if (column > span.Length || (column < span.Length && char.IsLowSurrogate(text[span.Start + column])))
                    throw new ArgumentException("column is outside the line or inside a UTF-16 surrogate pair.");
            }

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var current = workspace.CurrentSolution.GetDocument(document.Id);
            if (current == null || current.FilePath != path ||
                !string.Equals(SolutionInfoTool.RequireSolution(services, out _), document.Project.Solution.FilePath,
                               StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The document or solution changed. Refresh the location and retry.");
            token.ThrowIfCancellationRequested();
            return Open(services, path, document.Project.Solution.FilePath, document.Project.Name, query);
        }

        internal static string Open(IServiceProvider services, string path, string solution, string project, SearchQuery query)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            bool move = query.Line > 0;
            int line = query.Line - 1, column = query.Column - 1;
            // Only use the workspace's path and a text view. Never invoke a shell,
            // a custom designer or a user-provided editor command.
            VsShellUtilities.OpenDocument(services, path, VSConstants.LOGVIEWID_TextView,
                out _, out _, out _, out IVsTextView view);
            if (view == null) throw new InvalidOperationException("Visual Studio did not open a text view.");
            if (move)
            {
                ErrorHandler.ThrowOnFailure(view.GetBuffer(out var buffer));
                ErrorHandler.ThrowOnFailure(buffer.GetLengthOfLine(line, out var length));
                if (column > length) throw new InvalidOperationException("The document changed before navigation.");
                ErrorHandler.ThrowOnFailure(view.SetSelection(line, column, line, column));
                ErrorHandler.ThrowOnFailure(view.SetCaretPos(line, column));
                ErrorHandler.ThrowOnFailure(view.CenterLines(line, 1));
            }
            ErrorHandler.ThrowOnFailure(view.GetCaretPos(out var actualLine, out var actualColumn));
            if (move && (actualLine != line || actualColumn != column))
                throw new InvalidOperationException("The editor did not reach the requested position.");
            return new JavaScriptSerializer().Serialize(new
            {
                solution, file = path, project,
                line = actualLine + 1, column = actualColumn + 1
            });
        }
    }
}
