using System;
using System.Collections.Generic;
using System.Threading;
using DeepSeekHarness.Bridge;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell.Interop;

namespace DeepSeekHarness.VS
{
    /// <summary>
    /// Presents the proposed change in Visual Studio's own comparison window and collects
    /// the verdict from a small modeless dialog.
    /// </summary>
    /// <remarks>
    /// The comparison window is opened through <see cref="IVsDifferenceService"/> with two
    /// file monikers, which is what makes this the *native* diff (same viewer, same
    /// navigation, same keyboard shortcuts the user already knows). The verdict cannot come
    /// from the diff viewer itself — it returns an <see cref="IVsWindowFrame"/>, not a
    /// result — so a companion dialog carries the Accept/Reject buttons.
    /// </remarks>
    internal sealed class VsDiffPresenter : IDiffPresenter
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly Action<string> _log;

        public VsDiffPresenter(IServiceProvider serviceProvider, Action<string> log)
        {
            _serviceProvider = serviceProvider;
            _log = log ?? (_ => { });
        }

        public Task<DiffOutcome> PresentAsync(string filePath, string currentContents, string newContents) =>
            PresentAsync(new[] { new PermissionRequest { FilePath = filePath, CurrentContents = currentContents,
                NewContents = newContents } }, CancellationToken.None);

        // Revalidate the entire batch before showing the first diff and again after
        // confirmation. The DSH executor owns the final sandbox and version checks.
        private string CheckBuffers(IReadOnlyList<PermissionRequest> changes)
        {
            Microsoft.VisualStudio.Shell.ThreadHelper.ThrowIfNotOnUIThread();
            var table = _serviceProvider.GetService(typeof(SVsRunningDocumentTable)) as IVsRunningDocumentTable4;
            if (table == null) return "Cannot verify the editor buffers. Review blocked.";
            foreach (var change in changes)
            {
                if (!table.IsMonikerValid(change.FilePath)) continue;
                var cookie = table.GetDocumentCookie(change.FilePath);
                if (cookie == 0 || (table.GetDocumentFlags(cookie) & (uint)_VSRDTFLAGS4.RDT_PendingInitialization) != 0)
                    return "The document is still opening. Retry after it loads: " + change.FilePath;
                if (table.IsDocumentDirty(cookie))
                    return "Unsaved changes in Visual Studio: " + change.FilePath + ". Save or revert them and retry.";
            }
            return null;
        }

        internal async Task<string> ValidateAsync(IReadOnlyList<PermissionRequest> changes, CancellationToken token)
        {
            try
            {
                var conflict = await Task.Run(() => ReviewSnapshots.Validate(changes, token), token);
                token.ThrowIfCancellationRequested();
                return conflict ?? CheckBuffers(changes);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log("review: cannot verify target: " + ex.Message);
                return "Cannot verify the disk and editor state. Review blocked.";
            }
        }

        public async Task<DiffOutcome> PresentAsync(IReadOnlyList<PermissionRequest> changes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var conflict = await ValidateAsync(changes, token);
            if (conflict != null) return DiffOutcome.Reject(conflict);
            var service = _serviceProvider.GetService(typeof(SVsDifferenceService)) as IVsDifferenceService;
            if (service == null) return DiffOutcome.CouldNotPresent("IVsDifferenceService is unavailable");

            // Only one comparison frame at a time, even for a large patch.
            ProposedFile left = null, right = null;
            IVsWindowFrame frame = null;
            void CloseFrame()
            {
                try { frame?.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave); }
                catch (Exception ex) { _log("CloseFrame failed: " + ex.Message); }
                frame = null;
                left?.Dispose();
                right?.Dispose();
                left = right = null;
            }
            void Open(int index)
            {
                token.ThrowIfCancellationRequested();
                CloseFrame();
                var change = changes[index];
                left = new ProposedFile(change.FilePath, change.CurrentContents);
                right = new ProposedFile(change.FilePath, change.NewContents);
                var caption = System.IO.Path.GetFileName(change.FilePath) + " — DeepSeek Harness proposed change";
                frame = service.OpenComparisonWindow2(left.Path, right.Path, caption, change.FilePath,
                    change.Operation == "create" ? "New file" : "Current (on disk)",
                    change.Operation == "delete" ? "Delete file" : "Proposed (DeepSeek Harness)", null, null, 0);
                if (frame == null) throw new InvalidOperationException("No comparison window.");
                Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(frame.Show());
            }
            try
            {
                Open(0);
                var decision = await DecisionDialog.ShowAsync(changes, Open, token);
                if (decision.Verdict != DiffVerdict.Accept) return decision;
                conflict = await ValidateAsync(changes, token);
                return conflict == null ? decision : DiffOutcome.Reject(conflict);
            }
            finally { CloseFrame(); }
        }
    }
}
