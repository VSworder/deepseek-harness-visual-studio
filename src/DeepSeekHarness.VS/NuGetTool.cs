using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace DeepSeekHarness.VS
{
    internal sealed class NuGetTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        private readonly CancellationToken _lifetime;

        internal NuGetTool(IServiceProvider services, CancellationToken lifetime)
        {
            _services = services;
            _lifetime = lifetime;
        }

        public string Name => "get_nuget_dependencies";
        public string Description =>
            "Inspect a loaded .NET project's last NuGet restore before changing packages. Lists direct and transitive " +
            "packages, version constraints and conflicts per target. Never restores or contacts feeds. Check warnings and truncated.";
        public string InputSchemaJson =>
            "{\"type\":\"object\",\"additionalProperties\":false,\"required\":[\"project\"],\"properties\":{" +
            "\"project\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":512,\"description\":\"Loaded project name or uniqueName from get_solution_info.\"}," +
            "\"target\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":256,\"description\":\"Optional exact framework or framework/RID key from availableTargets.\"}}}";

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            if (!arguments.TryGetValue("project", out var project) || arguments.Keys.Any(k => k != "project" && k != "target")
                || arguments.Any(p => string.IsNullOrWhiteSpace(p.Value) || p.Value.Any(char.IsControl) ||
                    p.Value.Length > (p.Key == "project" ? 512 : 256)))
                throw new ArgumentException("Use a loaded project name or uniqueName and optional target.");
            arguments.TryGetValue("target", out var target);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                try { return ThreadHelper.JoinableTaskFactory.Run(() => ReadAsync(project, target, timeout.Token)); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                {
                    throw new InvalidOperationException(_lifetime.IsCancellationRequested
                        ? "The solution closed during NuGet analysis." : "NuGet dependency analysis timed out.");
                }
            }
        }

        private (string solution, string project, string path) Resolve(string requested)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string solution = SolutionInfoTool.RequireSolution(_services, out var vs);
            var warnings = new HashSet<string>();
            var matches = ProjectScope.Loaded(vs, warnings).Where(p => p.Matches(requested)).Take(2).ToArray();
            if (matches.Length != 1 || (warnings.Count != 0 &&
                !string.Equals(matches[0].UniqueName, requested, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Select one loaded .NET project by its uniqueName from get_solution_info.");
            string path = matches[0].Project.FullName;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ||
                !new[] { ".csproj", ".vbproj", ".fsproj" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Select a saved .csproj, .vbproj or .fsproj using PackageReference.");
            return (solution, matches[0].UniqueName, path);
        }

        private async Task<string> ReadAsync(string project, string target, CancellationToken token)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var owner = Resolve(project);
            await TaskScheduler.Default;
            var assets = Path.Combine(Path.GetDirectoryName(owner.path), "obj", "project.assets.json");
            string json;
            try { json = LocalProjectFile.Read(owner.solution, assets, NuGetReport.MaxBytes, token); }
            catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            {
                throw new InvalidOperationException("No obj/project.assets.json found. Restore the project first. Custom intermediate directories are unsupported.");
            }

            var result = NuGetReport.Read(json, owner.solution, owner.project, owner.path, target,
                AppDomain.CurrentDomain.BaseDirectory, token);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            if (Resolve(project) != owner) throw new InvalidOperationException("The selected project changed. Retry NuGet analysis.");
            return result;
        }
    }
}
