using System;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

namespace DeepSeekHarness.VS
{
    // An edge must refer to a file ID in the selected project. Never reconstruct
    // paths by joining an include spelling to the tree or by matching basenames.
    internal sealed class CppIncludes
    {
        internal const int Limit = 200;
        internal const int MaxEdges = 4096;
        internal const int MaxFiles = 512;
        internal readonly HashSet<string> Warnings = new HashSet<string>();
        internal string Solution, Project, UniqueName, Configuration, Platform, File;
        internal bool Truncated;
        internal readonly List<string> DirtyFiles = new List<string>();
        private readonly Dictionary<long, string> _files = new Dictionary<long, string>();
        private readonly Dictionary<long, HashSet<long>> _parents = new Dictionary<long, HashSet<long>>();
        private readonly List<Directive> _includes = new List<Directive>();
        private readonly List<Directive> _includedBy = new List<Directive>();
        private long _root;
        private int _unresolved, _outside, _count;

        internal void AddFile(long id, string name)
        {
            if (string.Equals(name, File, StringComparison.OrdinalIgnoreCase)) _root = id;
            _files.Add(id, name);
        }

        internal void Add(long from, long to, bool unresolved, string spelling, bool system, int line)
        {
            if (!_files.TryGetValue(from, out var source))
                throw new InvalidOperationException("The C++ index returned an includer outside the requested project files.");
            _count++;
            string target = null;
            if (unresolved) _unresolved++;
            else if (!_files.TryGetValue(to, out target)) _outside++;
            else
            {
                if (!_parents.TryGetValue(to, out var parents))
                    _parents.Add(to, parents = new HashSet<long>());
                parents.Add(from);
            }
            if (from != _root && (target == null || to != _root)) return;
            if (spelling?.Length > 512)
            {
                spelling = null;
                Truncated = true;
                Warnings.Add("Long include spellings were omitted.");
            }
            var row = new Directive
            {
                file = from == _root ? target : source, line = line > 0 ? (int?)line : null,
                spelling = spelling, system = system,
                resolution = unresolved ? "unresolved" : target == null ? "outsideScan" : "project"
            };
            if (from == _root) _includes.Add(row);
            if (target != null && to == _root) _includedBy.Add(row);
        }

        private sealed class Directive
        {
            public string file, spelling, resolution;
            public bool system;
            public int? line;
        }

        // One shortest reverse path per file, including direct parents. Keep
        // different directives but count a diamond or include cycle only once.
        private List<object> Impact()
        {
            var files = new List<object>();
            var queue = new Queue<(long id, int depth)>();
            var seen = new HashSet<long> { _root };
            queue.Enqueue((_root, 0));
            while (queue.Count != 0)
            {
                var (id, distance) = queue.Dequeue();
                if (!_parents.TryGetValue(id, out var parents)) continue;
                foreach (var parent in parents.OrderBy(n => _files[n], StringComparer.OrdinalIgnoreCase))
                {
                    if (!seen.Add(parent)) continue;
                    if (files.Count == Limit) { Truncated = true; return files; }
                    files.Add(new { file = _files[parent], depth = distance + 1, via = _files[id] });
                    queue.Enqueue((parent, distance + 1));
                }
            }
            return files;
        }

        internal string Render()
        {
            if (!_files.ContainsKey(_root))
                throw new InvalidOperationException("The requested file is absent from the C++ index. Retry after indexing.");
            var affectedFiles = Impact();
            if (_includes.Count > Limit || _includedBy.Count > Limit || DirtyFiles.Count > Limit) Truncated = true;
            if (Truncated) Warnings.Add("Partial results. Limits are 512 project items, 4096 directives and 200 rows per list.");
            if (_unresolved > 0) Warnings.Add("The native index could not resolve some includes. Check macros and include paths.");
            if (_outside > 0) Warnings.Add("Some includes target files outside the scanned set. Indirect paths through them are omitted.");
            if (DirtyFiles.Count > 0) Warnings.Add("Open files have unsaved changes. Their current buffer contents may differ from the index.");
            Warnings.Add("Visual C++ browsing index snapshot. Conditional includes, macros, forced includes and edits may differ from a build.");
            return new JavaScriptSerializer().Serialize(new
            {
                solution = Solution, project = Project, uniqueName = UniqueName, file = File,
                configuration = Configuration, platform = Platform, source = "Visual C++ browsing index",
                scannedFiles = _files.Count, scannedDirectives = _count, unresolved = _unresolved, outsideScan = _outside,
                includes = _includes.OrderBy(r => r.line).ThenBy(r => r.spelling, StringComparer.Ordinal).Take(Limit),
                includedBy = _includedBy.OrderBy(r => r.file, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.line).Take(Limit),
                affectedFiles, dirtyFiles = DirtyFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(Limit),
                warnings = Warnings.OrderBy(s => s, StringComparer.Ordinal), truncated = Truncated
            });
        }
    }
}
