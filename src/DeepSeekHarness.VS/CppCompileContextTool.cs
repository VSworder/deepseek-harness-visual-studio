using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using DeepSeekHarness.Bridge;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using VC = Microsoft.VisualStudio.VCProjectEngine;

namespace DeepSeekHarness.VS
{
    internal sealed class CppCompileContextTool : IIdeTool
    {
        private readonly IServiceProvider _services;
        public CppCompileContextTool(IServiceProvider services) { _services = services; }

        public string Name => "get_cpp_compile_context";
        public string Description =>
            "Inspect Visual C++ configuration for a source file before diagnosing include paths, macros or language standard. " +
            "Uses evaluated CL properties for the active .vcxproj configuration. Headers report project defaults. " +
            "Non-numeric macro values are hidden. Check scope, warnings and truncated.";
        public string InputSchemaJson => SearchQuery.Schema(true, fileOnly: true);

        public string Invoke(IReadOnlyDictionary<string, string> arguments)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var query = SearchQuery.Parse(true, arguments, fileOnly: true);
            if (!query.Cpp) throw new ArgumentException("Specify a C or C++ file in a loaded .vcxproj.");
            // The managed interop assembly also ships with VS SDK-only installations.
            // Check for the project system itself, not its interop metadata.
            if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "VC", "vcpackages", "VCProject.dll")))
                throw new InvalidOperationException("The C++ project system is unavailable. Install the Desktop development with C++ workload in this Visual Studio instance.");

            string solution = SolutionInfoTool.RequireSolution(_services, out var vsSolution);
            string file = query.ResolveFile(solution);
            var warnings = new HashSet<string>();
            var owner = ProjectScope.Owner(vsSolution, file, query.Project, true, warnings, out var item);
            try { return Read(solution, owner, item, file, warnings); }
            catch (COMException ex)
            {
                throw new InvalidOperationException($"Cannot read the active C++ configuration (0x{ex.ErrorCode:x8}). Check project load and the C++ workload.", ex);
            }
        }

        // VC interop types are embedded. No project file gets re-evaluated by
        // launching a second MSBuild, and no targets or commands are run.
        private static string Read(string solution, ProjectScope owner, uint item, string file, ISet<string> warnings)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var project = owner.Project.Object as VC.VCProject
                ?? throw new InvalidOperationException("C++ project automation is unavailable. Check the C++ workload.");
            var active = owner.Project.ConfigurationManager.ActiveConfiguration
                ?? throw new InvalidOperationException("The C++ project has no active configuration.");
            string configuration = active.ConfigurationName, platform = active.PlatformName;
            var configurations = (VC.IVCCollection)project.Configurations;
            var config = configurations.Item(configuration + "|" + platform) as VC.VCConfiguration
                ?? throw new InvalidOperationException("The active Visual C++ configuration is unavailable.");

            ErrorHandler.ThrowOnFailure(owner.Hierarchy.GetProperty(item, (int)__VSHPROPID.VSHPROPID_ExtObject, out var ext));
            var source = (ext as EnvDTE.ProjectItem)?.Object as VC.VCFile ?? ext as VC.VCFile;
            if (source == null || !string.Equals(source.FullPath, file, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Could not resolve the C++ file in this project.");
            VC.IVCRulePropertyStorage rule;
            bool? excludedFromBuild = null;
            string scope;
            if (string.Equals(source.ItemType, "ClInclude", StringComparison.OrdinalIgnoreCase))
            {
                scope = "project";
                warnings.Add("Headers use project defaults. Query the including source file for translation-unit overrides.");
                rule = config.Rules.Item("CL") as VC.IVCRulePropertyStorage;
            }
            else
            {
                scope = "file";
                var settings = source.GetFileConfigurationForProjectConfiguration(config)
                    ?? throw new InvalidOperationException("No file configuration for this C++ source.");
                excludedFromBuild = settings.ExcludedFromBuild;
                if (excludedFromBuild == true) warnings.Add("This file is excluded from the active build.");
                if (!(settings.Tool is VC.VCCLCompilerTool compiler))
                    throw new InvalidOperationException("This file does not use the Visual C++ CL compiler in the active configuration.");
                rule = compiler as VC.IVCRulePropertyStorage;
            }
            if (rule == null) throw new InvalidOperationException("The active C++ configuration does not expose CL properties.");

            // Only read a fixed set of build properties. Do not return arbitrary
            // environment values, response files or raw AdditionalOptions.
            string Property(string key)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try { return rule.GetEvaluatedPropertyValue(key); }
                catch (COMException ex)
                {
                    warnings.Add($"CL.{key} unavailable (0x{ex.ErrorCode:x8}).");
                    return null;
                }
            }
            var report = new CompileSettings(warnings);
            string languageStandard = Property("LanguageStandard");
            string languageStandardC = Property("LanguageStandard_C");
            if (string.IsNullOrEmpty(languageStandard) && string.IsNullOrEmpty(languageStandardC))
                warnings.Add("No explicit language standard reported by CL. Check the compiler defaults.");
            if (!string.IsNullOrWhiteSpace(Property("AdditionalOptions")))
                warnings.Add("Additional compiler options are present and may override these properties. Their contents are omitted.");
            var preprocessorDefinitions = report.List(Property("PreprocessorDefinitions"), definitions: true);
            var undefines = report.List(Property("UndefinePreprocessorDefinitions"), definitions: true);
            var additionalIncludeDirectories = report.List(Property("AdditionalIncludeDirectories"));
            var includePath = report.List(config.GetEvaluatedPropertyValue("IncludePath"));
            var forcedIncludeFiles = report.List(Property("ForcedIncludeFiles"));
            return new JavaScriptSerializer().Serialize(new
            {
                solution, project = owner.Name, uniqueName = owner.UniqueName, file,
                scope, configuration, platform, platformToolset = config.GetEvaluatedPropertyValue("PlatformToolset"),
                excludedFromBuild, languageStandard, languageStandardC, compileAs = Property("CompileAs"),
                preprocessorDefinitions, undefines, additionalIncludeDirectories, includePath,
                ignoreStandardIncludePath = Property("IgnoreStandardIncludePath"), forcedIncludeFiles,
                warnings, truncated = report.Truncated
            });
        }

        private sealed class CompileSettings
        {
            private readonly ISet<string> _warnings;
            private int _remaining = 65536;
            internal bool Truncated { get; private set; }
            internal CompileSettings(ISet<string> warnings) { _warnings = warnings; }

            // Preserve search order and repeated entries. Quoted semicolons
            // may occur inside a definition, so don't split them into new rows.
            internal List<string> List(string value, bool definitions = false)
            {
                if (value == null) return null;
                var result = new List<string>();
                bool quoted = false;
                int start = 0;
                for (int i = 0; i <= value.Length; i++)
                {
                    if (i < value.Length && value[i] == '"') quoted = !quoted;
                    if (i < value.Length && (quoted || value[i] != ';')) continue;
                    string entry = value.Substring(start, i - start).Trim();
                    start = i + 1;
                    if (entry.Length == 0) continue;
                    if (definitions) entry = Definition(entry);
                    if (entry.Length > _remaining || result.Count >= 256)
                    {
                        _warnings.Add("Compiler property lists capped at 256 items each and 65536 characters combined.");
                        Truncated = true;
                        break;
                    }
                    if (entry.Contains("$(") || entry.Contains("%("))
                        _warnings.Add("An evaluated CL property contains an unresolved expression.");
                    result.Add(entry);
                    _remaining -= entry.Length;
                }
                return result;
            }

            private string Definition(string entry)
            {
                int split = entry.IndexOf('=');
                if (split < 0) return entry;
                var value = entry.Substring(split + 1).Trim();
                if (value.Length > 0 && value.Length <= 8 && IsNumber(value)) return entry;
                _warnings.Add("Non-numeric and long macro values are redacted.");
                return entry.Substring(0, split + 1) + "<redacted>";
            }

            private static bool IsNumber(string value)
            {
                foreach (var ch in value) if (ch < '0' || ch > '9') return false;
                return true;
            }
        }
    }
}
