using System;
using System.Collections.Generic;
using System.Threading;
using DeepSeekHarness.Bridge;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DeepSeekHarness.VS
{
    /// <summary>
    /// The Accept / Reject prompt shown next to the diff.
    /// </summary>
    /// <remarks>
    /// Deliberately modeless: the user must be able to scroll and compare in the diff
    /// window while this is open, and a modal dialog would block the diff's own UI.
    /// The window is built in code rather than XAML so the build does not depend on the
    /// WPF markup compiler picking up loose .xaml items.
    ///
    /// Closing the dialog by any means other than the buttons counts as a rejection, so a
    /// dismissed prompt can never be mistaken for consent.
    /// </remarks>
    internal sealed class DecisionDialog : Window
    {
        private readonly TaskCompletionSource<DiffOutcome> _completion =
            new TaskCompletionSource<DiffOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TextBox _reason;
        private bool _answered;

        private DecisionDialog(IReadOnlyList<PermissionRequest> changes, Action<int> open)
        {
            var filePath = changes[0].FilePath;
            bool batch = changes.Count > 1;
            Title = "DeepSeek Harness — review change";
            Width = 520;
            SizeToContent = SizeToContent.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
            Topmost = true;

            var panel = new StackPanel { Margin = new Thickness(16) };

            panel.Children.Add(new TextBlock
            {
                Text = batch ? $"Review all {changes.Count} files before accepting this patch" :
                    (changes[0].Operation + " " + filePath).TrimStart(),
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = batch ? null : filePath
            });

            panel.Children.Add(new TextBlock
            {
                Text = (batch ? "Select each file to compare it. The decision covers the entire patch. " : "") +
                       "Accept continues DSH permission checks. Reject blocks the change.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 12),
                Foreground = Brushes.DimGray
            });

            var accept = new Button { Content = batch ? "Accept all" : "Accept", MinWidth = 90, IsEnabled = !batch };
            if (batch)
            {
                var list = new ListBox { MaxHeight = 190, Margin = new Thickness(0, 0, 0, 12) };
                foreach (var change in changes) list.Items.Add(change.Operation + "   " + change.FilePath);
                var seen = new HashSet<int> { 0 };
                list.SelectedIndex = 0;
                list.SelectionChanged += (_, __) =>
                {
                    int index = list.SelectedIndex;
                    if (index < 0 || _answered) return;
                    try { open(index); }
                    catch (Exception ex)
                    {
                        Answer(DiffOutcome.Reject("Unable to review the complete patch: " + ex.Message));
                        return;
                    }
                    seen.Add(index);
                    accept.IsEnabled = seen.Count == changes.Count;
                };
                panel.Children.Add(list);
            }
            panel.Children.Add(new TextBlock { Text = "Reason (optional, sent to the model on Reject):" });

            _reason = new TextBox
            {
                Margin = new Thickness(0, 4, 0, 14),
                MinHeight = 48,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            panel.Children.Add(_reason);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            var reject = new Button { Content = "Reject", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
            reject.Click += (_, __) => Answer(DiffOutcome.Reject(_reason.Text));

            accept.Click += (_, __) => Answer(DiffOutcome.Accept());

            buttons.Children.Add(reject);
            buttons.Children.Add(accept);
            panel.Children.Add(buttons);

            Content = panel;

            // Escape / title-bar close is a rejection, never silent consent.
            Closing += (_, __) => { if (!_answered) Complete(DiffOutcome.Reject(_reason.Text)); };
            Loaded += (_, __) => _reason.Focus();
        }

        /// <summary>Shows the prompt and resolves once the user answers or dismisses it.</summary>
        public static async Task<DiffOutcome> ShowAsync(IReadOnlyList<PermissionRequest> changes, Action<int> open,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var dialog = new DecisionDialog(changes, open);

            // No owner: Visual Studio's main window may not be a WPF window, and an
            // unowned window still surfaces correctly in the taskbar.
            dialog.Show();
            dialog.Activate();

            using (token.Register(() => dialog.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!dialog._answered) dialog.Answer(DiffOutcome.Reject("Review cancelled."));
            }))))
                return await dialog._completion.Task;
        }

        private void Answer(DiffOutcome outcome)
        {
            Complete(outcome);
            Close();
        }

        private void Complete(DiffOutcome outcome)
        {
            if (_answered) return;
            _answered = true;
            _completion.TrySetResult(outcome);
        }
    }
}
