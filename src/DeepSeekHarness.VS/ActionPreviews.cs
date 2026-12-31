using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;

namespace DeepSeekHarness.VS
{
    // The public editor preview is a UI object. Only use the Roslyn action
    // behind a known VS wrapper. Never call ISuggestedAction.Invoke, build
    // preview UI or execute a CodeActionOperation.
    internal sealed class ActionPreviews
    {
        private sealed class Entry
        {
            internal Solution Solution;
            internal CodeAction Action;
            internal DateTime Expires;
        }

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();
        private Timer _sweep;
        private bool _closed;

        internal ActionPreviews(CancellationToken lifetime)
        {
            lifetime.Register(() =>
            {
                lock (_entries)
                {
                    _closed = true;
                    _entries.Clear();
                    _sweep?.Dispose();
                    _sweep = null;
                }
            });
        }

        private void Expire(object state)
        {
            lock (_entries)
            {
                var now = DateTime.UtcNow;
                foreach (var pair in _entries.Where(p => p.Value.Expires <= now).ToArray())
                    _entries.Remove(pair.Key);
                if (_entries.Count == 0)
                {
                    _sweep?.Dispose();
                    _sweep = null;
                }
            }
        }

        private static bool BuiltIn(Type type)
        {
            if (type == null) return false;
            var assembly = type.Assembly.GetName();
            switch (assembly.Name)
            {
                case "Microsoft.CodeAnalysis.Features":
                case "Microsoft.CodeAnalysis.CSharp.Features":
                case "Microsoft.CodeAnalysis.VisualBasic.Features":
                case "Microsoft.CodeAnalysis.EditorFeatures":
                case "Microsoft.CodeAnalysis.EditorFeatures.Wpf":
                case "Microsoft.CodeAnalysis.CSharp.EditorFeatures":
                case "Microsoft.CodeAnalysis.VisualBasic.EditorFeatures":
                case "Microsoft.CodeAnalysis.Workspaces":
                    return (assembly.GetPublicKeyToken() ?? Array.Empty<byte>())
                        .SequenceEqual(typeof(CodeAction).Assembly.GetName().GetPublicKeyToken());
                default: return false;
            }
        }

        // VS 17.14 exposes the action as a field on SuggestedAction. VS 18.13
        // uses an auto-property on EditorSuggestedAction. Read data only.
        internal static CodeAction Extract(object wrapper, Solution expected)
        {
            if (expected == null || wrapper == null) return null;
            var type = wrapper.GetType();
            if (!BuiltIn(type) || (type.Name != "CodeFixSuggestedAction" &&
                type.Name != "CodeRefactoringSuggestedAction" && type.Name != "EditorSuggestedActionWithNestedFlavors" &&
                type.Name != "EditorSuggestedAction")) return null;
            while (type != null && type.Name != "SuggestedAction" && type.Name != "EditorSuggestedAction")
                type = type.BaseType;
            if (!BuiltIn(type)) return null;
            object Field(string name) => type.GetField(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)?.GetValue(wrapper);
            if (!ReferenceEquals(Field("OriginalSolution"), expected) || !BuiltIn(Field("Provider")?.GetType()))
                return null;
            var action = Field(type.Name == "EditorSuggestedAction" ? "<CodeAction>k__BackingField" : "CodeAction") as CodeAction;
            if (action == null || !BuiltIn(action.GetType()) || action is CodeActionWithOptions ||
                !action.NestedActions.IsDefaultOrEmpty) return null;
            return action;
        }

        internal string Remember(Solution solution, CodeAction action)
        {
            if (action == null) return null;
            lock (_entries)
            {
                if (_closed) return null;
                if (_entries.Count >= 64) _entries.Remove(_entries.OrderBy(e => e.Value.Expires).First().Key);
                var key = Guid.NewGuid().ToString("N");
                _entries[key] = new Entry { Solution = solution, Action = action, Expires = DateTime.UtcNow.AddMinutes(2) };
                if (_sweep == null) _sweep = new Timer(Expire, null, 30000, 30000);
                return key;
            }
        }

        internal async Task<string> PreviewAsync(Solution current, string key, CancellationToken token)
        {
            Entry entry;
            lock (_entries)
            {
                if (key == null || !_entries.TryGetValue(key, out entry) ||
                    !ReferenceEquals(current, entry.Solution) || entry.Expires <= DateTime.UtcNow)
                    throw new ArgumentException("Unknown or expired actionId, or the solution changed. Run get_code_actions again.");
            }
            return await SuggestionWorker.RunAsync(entry.Action, async ct =>
            {
                var operations = await entry.Action.GetPreviewOperationsAsync(ct).ConfigureAwait(false);
                if (operations.Length != 1 || !(operations[0] is ApplyChangesOperation change))
                    throw new InvalidOperationException("This suggestion has no standalone text preview. Inspect it in Visual Studio.");
                return await ChangePreview.RenderAsync(current, change.ChangedSolution,
                    "codeAction", entry.Action.Title, ct).ConfigureAwait(false);
            }, TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        }
    }
}
