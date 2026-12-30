using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DeepSeekHarness.VS
{
    // Enforce at the operation itself, even for direct MCP clients or older
    // DSH gate plugins. Never treat discovery or a valid token as consent.
    internal static class ActionApproval
    {
        public static async Task<bool> ShowAsync(bool tests, bool explorer, string solution, string configuration,
            int seconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialog = new Window
            {
                Title = "DeepSeek Harness — " + (tests ? "run_tests" : "build_solution"),
                Width = 540, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };
            var panel = new StackPanel { Margin = new Thickness(20) };
            var heading = new TextBlock
            {
                Text = explorer ? "Run all tests in Visual Studio Test Explorer using " + configuration + "?"
                    : tests ? "Run dotnet test --no-restore on this solution?" : "Build in Visual Studio using " + configuration + "?",
                FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
            };
            panel.Children.Add(heading);
            panel.Children.Add(new TextBlock
            {
                Text = solution, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 12)
            });
            panel.Children.Add(new TextBlock
            {
                Text = "This can execute project code and write files with your account's permissions. " +
                       "Only allow it for trusted projects. Output is returned to the requesting client.\n\n" +
                       (explorer ? "Cancelling or timing out stops the wait. Tests may continue in VS.\n\n" : "") +
                       "Timeout including this prompt: " + seconds + " seconds.",
                TextWrapping = TextWrapping.Wrap
            });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            var reject = new Button { Content = "Reject", IsDefault = true, Padding = new Thickness(15, 5, 15, 5) };
            var allow = new Button { Content = "Allow once", Padding = reject.Padding, Margin = new Thickness(10, 0, 0, 0) };
            buttons.Children.Add(reject);
            buttons.Children.Add(allow);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            bool accepted = false;
            reject.Click += (_, __) => dialog.Close();
            allow.Click += (_, __) => { accepted = true; dialog.Close(); };
            dialog.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
            dialog.Closed += (_, __) => completion.TrySetResult(accepted && !token.IsCancellationRequested);
            dialog.Loaded += (_, __) => reject.Focus();
            using (token.Register(() => dialog.Dispatcher.BeginInvoke(new System.Action(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            }))))
            {
                dialog.Show();
                return await completion.Task;
            }
        }
    }
}
