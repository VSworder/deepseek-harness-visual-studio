using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using DeepSeekHarness.Bridge;

namespace DeepSeekHarness.VS
{
    internal static class ReviewSnapshots
    {
        internal static string Validate(IReadOnlyList<PermissionRequest> changes, CancellationToken token)
        {
            foreach (var change in changes)
            {
                token.ThrowIfCancellationRequested();
                var path = change.FilePath;
                if (!Path.IsPathRooted(path) || string.IsNullOrEmpty(Path.GetFileName(path)))
                    return "An absolute review path is required.";
                var exists = File.Exists(path);
                if (Directory.Exists(path) || (change.Operation == "create" && exists) ||
                    ((change.Operation == "delete" || change.Operation == "update") && !exists))
                    return "The target changed since the proposal. Retry: " + path;
                var disk = exists ? File.ReadAllText(path, new UTF8Encoding(false, true)) : string.Empty;
                if (change.CurrentContents == null) change.CurrentContents = disk;
                if (!string.Equals(disk, change.CurrentContents, StringComparison.Ordinal))
                    return "The file changed since the proposal. Read it again: " + path;
            }
            return null;
        }
    }
}
