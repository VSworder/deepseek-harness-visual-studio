using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DeepSeekHarness.VS
{
    // Only stable values cross the modeless approval. Resolve the actual
    // IVsHierarchy again, and fail closed if the visible build scope changed.
    internal sealed class ProjectBuild
    {
        internal sealed class Entry
        {
            internal readonly Guid Id;
            internal readonly string UniqueName, File, Configuration;

            internal Entry(Guid id, string uniqueName, string file, string configuration)
            {
                if (id == Guid.Empty || !Visible(uniqueName) || !Visible(file) || !Visible(configuration) ||
                    !Path.IsPathRooted(file) || Path.GetFullPath(file) != file)
                    throw new InvalidOperationException("Cannot identify a saved project and its active configuration.");
                Id = id;
                UniqueName = uniqueName;
                File = file;
                Configuration = configuration;
            }

            internal bool Matches(Entry other) => Id == other.Id && UniqueName == other.UniqueName &&
                File == other.File && Configuration == other.Configuration;

            internal string Label => File + " (" + UniqueName + ", " + Configuration + ")";
        }

        internal readonly Entry Target;
        internal readonly Entry[] Dependencies;

        private ProjectBuild(Entry target, IEnumerable<Entry> dependencies)
        {
            Target = target;
            Dependencies = dependencies.OrderBy(e => e.UniqueName, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        internal static string Parse(IReadOnlyDictionary<string, string> args)
        {
            if (args.Keys.Any(key => key != "project" && key != "timeoutSeconds"))
                throw new ArgumentException("build_solution accepts only project and timeoutSeconds.");
            if (!args.TryGetValue("project", out var name)) return null;
            if (!Visible(name) || name.Length > 512)
                throw new ArgumentException("Use a loaded project name or uniqueName from get_solution_info.");
            return name;
        }

        private static bool Visible(string value) => !string.IsNullOrWhiteSpace(value) &&
            !value.Any(c => char.IsControl(c) || c == '\u2028' || c == '\u2029' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format);

        // VS may supply direct or transitive edges. Walk to a fixed point,
        // allowing diamonds and duplicate edges without approving a partial set.
        internal static ProjectBuild Capture<T>(T project, Func<T, Entry> describe, Func<T, IEnumerable<T>> required)
        {
            var target = describe(project);
            var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase) { [target.UniqueName] = target };
            var queue = new Queue<T>();
            queue.Enqueue(project);
            int remaining = 2000;
            while (queue.Count != 0)
            {
                foreach (var dependency in required(queue.Dequeue()))
                {
                    if (--remaining < 0)
                        throw new InvalidOperationException("Cannot verify more than 2000 build dependency edges.");
                    var item = describe(dependency);
                    if (entries.TryGetValue(item.UniqueName, out var known))
                    {
                        if (!known.Matches(item))
                            throw new InvalidOperationException("A build dependency changed. Request a new approval.");
                        continue;
                    }
                    if (entries.Count >= IdeReports.MaxProjects)
                        throw new InvalidOperationException("Cannot verify more than 200 projects for one build.");
                    entries.Add(item.UniqueName, item);
                    queue.Enqueue(dependency);
                }
            }
            entries.Remove(target.UniqueName);
            return new ProjectBuild(target, entries.Values);
        }

        internal void Verify(ProjectBuild current)
        {
            if (current == null || !Target.Matches(current.Target) ||
                Dependencies.Length != current.Dependencies.Length ||
                Dependencies.Where((item, i) => !item.Matches(current.Dependencies[i])).Any())
                throw new InvalidOperationException("The project, configuration or build dependencies changed. Request a new approval.");
        }

        internal string Prompt => "Project: " + Target.Label + "\n" +
            (Dependencies.Length == 0 ? "No dependencies reported by VS." :
                "VS build dependencies may also run:\n" + string.Join("\n", Dependencies.Select(e => e.Label)));
    }
}
