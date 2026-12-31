using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    internal static class SuggestedActions
    {
        // Roslyn checks for exactly these four collectors, in this order, on
        // both VS 17.14 and 18. Other editor extensions may register extra
        // priorities in the global registry that Roslyn does not support.
        private static readonly string[] RoslynPriorities =
            { "Highest Priority", "Default Priority", "Low Priority", "Lowest Priority" };

        private const int ProviderLimit = 24;
        private const int PriorityLimit = 16;

        // The entire query shares one scan budget. Charge each item before
        // reading provider properties, even for blank titles, duplicates or
        // a provider that fails partway through its enumeration.
        private sealed class ScanBudget
        {
            private int _remaining = SearchReports.Limit;
            internal bool Exhausted => Volatile.Read(ref _remaining) <= 0;
            internal bool TryTake() => Interlocked.Decrement(ref _remaining) >= 0;
        }

        private sealed class ProviderResult
        {
            internal readonly List<(string Title, string Category, bool Children, bool Preview, CodeAction Action)> Entries =
                new List<(string, string, bool, bool, CodeAction)>();
            internal bool Truncated;
        }

        private sealed class Collector : ISuggestedActionSetCollector
        {
            internal Collector(string priority) { Priority = priority; }
            public string Priority { get; }
            internal readonly List<SuggestedActionSet> Sets = new List<SuggestedActionSet>();
            internal bool Truncated;
            public void Add(SuggestedActionSet set)
            {
                lock (Sets)
                {
                    if (Sets.Count >= SearchReports.Limit) Truncated = true;
                    else Sets.Add(set);
                }
            }
            public void Complete() { }
        }

        // Capture only immutable editor inputs. Providers can do work both in
        // the initial call and lazily during enumeration or title retrieval.
        private static async Task<ProviderResult> CollectAsync(ISuggestedActionsSource source,
            ISuggestedActionCategorySet request, SnapshotSpan span, string[] priorities, ScanBudget scans,
            CancellationToken token, Solution context)
        {
            var result = new ProviderResult();
            IEnumerable<SuggestedActionSet> sets;
            if (source is IAsyncSuggestedActionsSource asyncSource)
            {
                bool roslyn = source.GetType().Assembly.GetName().Name
                    .StartsWith("Microsoft.CodeAnalysis.", StringComparison.Ordinal);
                var collectors = (roslyn ? RoslynPriorities : priorities).Select(p => new Collector(p)).ToArray();
                var sinks = ImmutableArray.CreateRange<ISuggestedActionSetCollector>(collectors);
                // The VS 17.14 Roslyn provider requires the main thread at
                // entry. Only initiate the async request there. Even a
                // synchronously completed task must be inspected off the UI.
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                var pending = asyncSource.GetSuggestedActionsAsync(request, span, sinks, token);
                await TaskScheduler.Default;
                await pending.ConfigureAwait(false);
                sets = collectors.SelectMany(c => c.Sets);
                result.Truncated = collectors.Any(c => c.Truncated);
            }
            else sets = source.GetSuggestedActions(request, span, token);

            int groups = 0;
            foreach (var set in sets ?? Enumerable.Empty<SuggestedActionSet>())
            {
                token.ThrowIfCancellationRequested();
                foreach (var action in set.Actions)
                using (action)
                {
                    token.ThrowIfCancellationRequested();
                    if (!scans.TryTake()) { result.Truncated = true; return result; }
                    // Never invoke, fetch UI previews or expand nested menus.
                    var title = action.DisplayText;
                    if (!string.IsNullOrWhiteSpace(title))
                        result.Entries.Add((title, set.CategoryName, action.HasActionSets, action.HasPreview,
                            ActionPreviews.Extract(action, context)));
                    if (scans.Exhausted)
                    {
                        result.Truncated = true;
                        return result;
                    }
                }
                if (++groups >= SearchReports.Limit) { result.Truncated = true; break; }
            }
            return result;
        }

        internal static async Task<string> ReadAsync(IServiceProvider services, string solution, string file,
            string project, SearchQuery query, CancellationToken token, Func<bool> currentContext,
            Solution context = null, ActionPreviews previews = null)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var component = services.GetService(typeof(SComponentModel)) as IComponentModel;
            var broker = component?.GetService<ILightBulbBroker>();
            var categories = component?.GetService<ISuggestedActionCategoryRegistryService>();
            var priorities = component?.GetService<ISuggestedActionPriorityRegistryService>();
            var factory = component?.GetService<IVsEditorAdaptersFactoryService>();
            var manager = services.GetService(typeof(SVsTextManager)) as IVsTextManager;
            if (broker == null || categories == null || priorities == null || factory == null || manager == null)
                throw new InvalidOperationException("Visual Studio's editor suggestion services are unavailable.");

            // Never open a document or move the caret during a read-only query.
            var key = VSConstants.VsTextBufferUserDataGuid.VsBufferMoniker_guid;
            if (manager.GetActiveView(0, null, out var active) != VSConstants.S_OK || active == null ||
                active.GetBuffer(out var lines) != VSConstants.S_OK || !(lines is IVsUserData data) ||
                data.GetData(ref key, out var moniker) != VSConstants.S_OK ||
                !string.Equals(file, moniker as string, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The file must be active for code actions. Open it or use navigate_to first.");
            var view = factory.GetWpfTextView(active);
            var buffer = factory.GetDocumentBuffer(lines);
            if (view == null || view.IsClosed || buffer == null || view.TextBuffer != buffer)
                throw new InvalidOperationException("Code actions require a non-projected Visual Studio text editor.");
            var snapshot = buffer.CurrentSnapshot;
            if (query.Line > snapshot.LineCount) throw new ArgumentException("line is outside the active document.");
            var line = snapshot.GetLineFromLineNumber(query.Line - 1);
            int offset = query.Column - 1;
            if (offset > line.Length || (offset < line.Length && char.IsLowSurrogate(snapshot[line.Start.Position + offset])))
                throw new ArgumentException("column must be a UTF-16 boundary on the requested line.");
            var span = new SnapshotSpan(line.Start + offset, 0);
            var request = categories.AllCodeFixesAndRefactorings;
            var order = priorities.Priorities.Take(PriorityLimit + 1).ToArray();
            var sources = broker.GetSuggestedActionsSources(view, buffer).Take(ProviderLimit + 1).ToArray();
            if (!currentContext()) throw new InvalidOperationException("The active editor project changed. Retry the query.");
            var warnings = new SortedSet<string>(StringComparer.Ordinal);
            var entries = new List<(string Title, string Category, bool Children, bool Preview, CodeAction Action)>();
            var seen = new Dictionary<(string, string), int>();
            int queried = 0;
            bool truncated = sources.Length > ProviderLimit || order.Length > PriorityLimit;
            if (truncated) warnings.Add("The editor provider or priority limit was reached.");
            var priorityNames = order.Take(PriorityLimit).ToArray();
            var timer = Stopwatch.StartNew();
            var scans = new ScanBudget();
            foreach (var source in sources.Take(ProviderLimit))
            {
                token.ThrowIfCancellationRequested();
                var budget = TimeSpan.FromSeconds(20) - timer.Elapsed;
                if (budget <= TimeSpan.Zero || scans.Exhausted)
                {
                    truncated = true;
                    warnings.Add("The suggestion time or scan limit was reached.");
                    break;
                }
                try
                {
                    var result = await SuggestionWorker.RunAsync(source,
                        ct => CollectAsync(source, request, span, priorityNames, scans, ct, context),
                        budget < TimeSpan.FromSeconds(6) ? budget : TimeSpan.FromSeconds(6), token)
                        .ConfigureAwait(false);
                    queried++;
                    truncated |= result.Truncated;
                    foreach (var row in result.Entries)
                    {
                        var identity = (row.Category, row.Title);
                        if (seen.TryGetValue(identity, out int existing))
                        {
                            if (entries[existing].Action == null && row.Action != null) entries[existing] = row;
                            continue;
                        }
                        seen.Add(identity, entries.Count);
                        entries.Add(row);
                    }
                    if (result.Truncated)
                    {
                        warnings.Add("The suggestion scan limit was reached.");
                        break;
                    }
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    truncated = true;
                    warnings.Add("Suggestion provider " + source.GetType().Name + " failed: " + ex.GetBaseException().Message);
                }
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (view.IsClosed || snapshot != buffer.CurrentSnapshot ||
                manager.GetActiveView(0, null, out var current) != VSConstants.S_OK || current == null ||
                factory.GetWpfTextView(current) != view ||
                !string.Equals(solution, SolutionInfoTool.RequireSolution(services, out _), StringComparison.OrdinalIgnoreCase) ||
                !currentContext())
                throw new InvalidOperationException("The editor, project or solution changed while computing actions. Retry the query.");
            if (queried == 0) throw new InvalidOperationException("No editor suggestion provider completed. " + string.Join(" ", warnings));
            if (entries.Count == 0) warnings.Add("No suggestions returned. Some providers require the caret here or completed analysis.");
            int previewsFound = 0;
            var actions = entries.Select(row => new { title = row.Title, category = row.Category,
                hasChildren = row.Children, hasPreview = row.Preview,
                actionId = row.Action != null && ++previewsFound <= 64 ? previews?.Remember(context, row.Action) : null }).ToArray();
            if (previewsFound > 64) warnings.Add("Only the first 64 supported actions have preview IDs.");
            return new JavaScriptSerializer().Serialize(new
            {
                solution, file, project, line = query.Line, column = query.Column,
                actions, providers = queried, warnings, truncated
            });
        }
    }
}
