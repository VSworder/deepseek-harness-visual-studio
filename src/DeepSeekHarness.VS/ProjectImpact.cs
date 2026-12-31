using System;
using System.Collections.Generic;
using System.Linq;

namespace DeepSeekHarness.VS
{
    // Build dependencies can include explicit solution ordering. They are
    // evidence for choosing what to verify, not a prediction of compiler output.
    internal sealed class ProjectImpact
    {
        internal sealed class Node
        {
            public string name, uniqueName;
            public SortedSet<string> dependencies = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            public SortedSet<string> dependents = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            internal Node(string name, string uniqueName) { this.name = name; this.uniqueName = uniqueName; }
        }

        internal sealed class Step
        {
            public string uniqueName, via;
            public int depth;
        }

        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private readonly SortedDictionary<string, Node> _nodes = new SortedDictionary<string, Node>(Names);

        internal IEnumerable<Node> Projects => _nodes.Values;
        internal int Count => _nodes.Count;
        internal void Add(string name, string key) => _nodes.Add(key, new Node(name, key));
        internal bool Contains(string key) => key != null && _nodes.ContainsKey(key);

        internal bool Connect(string source, string required)
        {
            if (!Contains(source) || !Contains(required)) return false;
            var from = _nodes[source];
            var to = _nodes[required];
            from.dependencies.Add(to.uniqueName);
            to.dependents.Add(from.uniqueName);
            return true;
        }

        internal IEnumerable<object> AffectedEdges(Step[] steps)
        {
            var keys = new HashSet<string>(steps.Select(s => s.uniqueName), Names);
            return steps.SelectMany(s => _nodes[s.uniqueName].dependencies.Where(keys.Contains)
                .Select(dependency => new { project = s.uniqueName, dependency }));
        }

        // Seed *all* owners before walking the graph. A shared document may
        // belong to both ends of an edge. Each project retains one shortest
        // explanation, even for diamonds and cycles, in linear output space.
        internal Step[] Trace(IEnumerable<string> roots)
        {
            var steps = new List<Step>();
            var visited = new HashSet<string>(Names);
            foreach (var key in roots.Select(k => _nodes[k].uniqueName).OrderBy(k => k, Names))
                if (visited.Add(key)) steps.Add(new Step { uniqueName = key });
            if (steps.Count == 0) throw new ArgumentException("No project could be identified for impact analysis.");
            for (int i = 0; i < steps.Count; i++)
            {
                var current = steps[i];
                foreach (var key in _nodes[current.uniqueName].dependents)
                    if (visited.Add(key))
                        steps.Add(new Step { uniqueName = key, via = current.uniqueName, depth = current.depth + 1 });
            }
            return steps.ToArray();
        }
    }
}
