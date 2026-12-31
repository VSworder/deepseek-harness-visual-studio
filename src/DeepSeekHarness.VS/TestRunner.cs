using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeekHarness.VS
{
    internal static class TestRunner
    {
        public static async Task<JobResult> RunAsync(string solution, Action<string> progress, CancellationToken token,
            TestSelection selection = null)
        {
            if (!File.Exists(solution) || !Path.IsPathRooted(solution) ||
                (!solution.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) &&
                 !solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Tests require a saved .sln or .slnx file.");

            var report = new TestReports { solution = Path.GetFullPath(solution), selection = selection ?? new TestSelection() };
            if (!File.Exists(report.selection.Target(report.solution)))
                throw new InvalidOperationException("The selected test target no longer exists.");
            var directory = Path.Combine(Path.GetTempPath(), "dsh-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                token.ThrowIfCancellationRequested();
                progress("Running dotnet test --no-restore.");
                await TestProcess.RunAsync(report, directory, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                progress("Reading test results.");
                try { report.Read(directory, token); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    report.warnings.Add("Cannot read the results directory. " + ex.Message);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Keep the output tail, never count a cancelled run's partial TRX as a success.
            }
            finally
            {
                try { Directory.Delete(directory, true); }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    report.warnings.Add("Could not remove temporary test results at " + directory + ". " + ex.Message);
                }
            }
            return new JobResult(!token.IsCancellationRequested && report.Succeeded, report, token.IsCancellationRequested);
        }
    }
}
