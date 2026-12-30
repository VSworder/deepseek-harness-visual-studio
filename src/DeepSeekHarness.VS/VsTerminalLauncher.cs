using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeepSeekHarness.Setup;
using Microsoft.VisualStudio.Terminal;

namespace DeepSeekHarness.VS
{
    // Compile against the 17.14 contracts. VS 18 redirects those references to
    // its own assemblies. No VS 18-only type can appear in a method signature.
    internal sealed class VsTerminalLauncher
    {
        private readonly IServiceProvider _services;
        private readonly Action<string> _log;

        public VsTerminalLauncher(IServiceProvider services, Action<string> log)
        {
            _services = services;
            _log = log;
        }

        public async Task LaunchAsync(string workingDirectory, bool tui, CancellationToken cancellationToken)
        {
            var script = BridgeInstaller.StartScriptPath;
            if (!File.Exists(script)) throw new FileNotFoundException("Session launcher missing.", script);
            var cmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            var args = DshLocator.BuildSessionArguments(tui);
            var assembly = typeof(ITerminalService).Assembly;
            if (assembly.GetName().Version.Major == 17)
            {
                // VS 17 lacks the window options needed to select the correct
                // profile. Keep the Web server console available for Ctrl+C.
                _log("VS 2022: opening a separate terminal for DSH " + (tui ? "TUI" : "Web"));
                using (var process = Process.Start(new ProcessStartInfo(cmd, args)
                {
                    WorkingDirectory = workingDirectory,
                    UseShellExecute = true
                }))
                {
                    if (process == null) throw new InvalidOperationException("The terminal did not start.");
                }
                return;
            }

            await OpenTabAsync(assembly, cmd, args, workingDirectory, tui, cancellationToken);
        }

        private async Task OpenTabAsync(Assembly assembly, string command, string args,
            string directory, bool tui, CancellationToken cancellationToken)
        {
            Type Contract(string name) => assembly.GetType("Microsoft.VisualStudio.Terminal." + name, true);
            var factory = _services.GetService(Contract("SVsTerminalService"));
            if (factory == null) throw new InvalidOperationException("Visual Studio terminal service unavailable.");
            var create = Contract("IVsTerminalService").GetMethod("CreateTerminalService", Type.EmptyTypes)
                ?? throw new MissingMethodException("IVsTerminalService.CreateTerminalService");
            var terminal = (ITerminalService)create.Invoke(factory, null);
            var mode = tui ? "TUI" : "Web";
            var name = "DeepSeek Harness " + mode;
            var profile = new ProfileConfig(displayName: name, location: command, arguments: args, isDefault: false)
            {
                Id = "DeepSeekHarness.VS." + mode + "." + Guid.NewGuid().ToString("N")
            };

            // CreateTerminalAsync can appear to work while starting the default
            // shell. The window API honours an explicitly registered profile.
            var optionsType = Contract("TerminalWindowOptions");
            var options = Activator.CreateInstance(optionsType);
            void Set(string key, object value)
            {
                var property = optionsType.GetProperty(key) ?? throw new MissingMemberException(optionsType.Name, key);
                property.SetValue(options, value);
            }
            Set("Name", name);
            Set("Profile", profile);
            Set("WorkingDirectory", directory);
            Set("Focus", true);
            Set("AllowUserInput", true);
            Set("AutoResize", true);
            var open = typeof(ITerminalService).GetMethod("CreateTerminalWindowAsync",
                new[] { typeof(CancellationToken), optionsType })
                ?? throw new MissingMethodException("ITerminalService.CreateTerminalWindowAsync");

            terminal.AddCachedProfile(profile);
            try
            {
                var registered = false;
                foreach (var item in await terminal.GetProfilesAsync(cancellationToken))
                    if (item.Id == profile.Id) registered = true;
                if (!registered) throw new InvalidOperationException("Terminal profile registration failed.");
                var request = open.Invoke(terminal, new object[] { cancellationToken, options });
                var id = await (Task<Guid>)request;
                _log("opened terminal " + id + " for " + name + ". Check the session for gate activation.");
            }
            catch
            {
                RemoveProfile(terminal, profile);
                throw;
            }

            // Profile resolution continues briefly after opening the tab.
            _ = WithdrawLaterAsync(terminal, profile);
        }

        private async Task WithdrawLaterAsync(ITerminalService terminal, ProfileConfig profile)
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            RemoveProfile(terminal, profile);
        }

        private void RemoveProfile(ITerminalService terminal, ProfileConfig profile)
        {
            try { terminal.RemoveCachedProfile(profile); }
            catch (Exception ex) { _log("could not withdraw the cached profile: " + ex.Message); }
        }
    }
}
