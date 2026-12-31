using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DeepSeekHarness.VS
{
    // Caller must first establish project membership or derive a fixed asset
    // path from an identified project. Never use this as an arbitrary file API.
    internal static class LocalProjectFile
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);

        internal static string Read(string solutionFile, string path, int maxBytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(path);
            var root = Path.GetDirectoryName(Path.GetFullPath(solutionFile)).TrimEnd('\\') + "\\";
            if (root.StartsWith(@"\\", StringComparison.Ordinal) || full.IndexOf(':', 2) >= 0 ||
                !full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(Path.GetPathRoot(full)).DriveType != DriveType.Fixed)
                throw new InvalidOperationException("Only local files under the current solution directory can be read.");
            for (string part = full; part != null; part = Path.GetDirectoryName(part))
            {
                token.ThrowIfCancellationRequested();
                if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Cannot read through a reparse point.");
            }

            using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var target = new StringBuilder(32768);
                uint length = GetFinalPathNameByHandle(stream.SafeFileHandle, target, (uint)target.Capacity, 0);
                if (length == 0 || length >= target.Capacity ||
                    !string.Equals(target.ToString(), @"\\?\" + full, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The opened file did not resolve to its verified path.");
                long size = stream.Length;
                if (size > maxBytes)
                    throw new InvalidOperationException($"This file exceeds the read limit of {maxBytes} bytes.");
                var bytes = new byte[(int)size];
                for (int offset = 0; offset < bytes.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    var count = stream.Read(bytes, offset, Math.Min(bytes.Length - offset, 8192));
                    if (count == 0) throw new InvalidDataException("File size changed during the read.");
                    offset += count;
                }
                if (stream.ReadByte() != -1) throw new InvalidDataException("File size changed during the read.");
                token.ThrowIfCancellationRequested();
                var text = Decode(bytes);
                token.ThrowIfCancellationRequested();
                if (text.IndexOf('\0') >= 0) throw new InvalidDataException("Binary input is unsupported.");
                return text;
            }
        }

        // StreamReader's BOM auto-detection can replace a strict UTF-8 decoder
        // with one that silently substitutes invalid input. Decode the complete
        // bounded buffer so a partial final character also fails the request.
        private static string Decode(byte[] bytes)
        {
            bool Starts(params byte[] mark)
            {
                if (bytes.Length < mark.Length) return false;
                for (int i = 0; i < mark.Length; i++) if (bytes[i] != mark[i]) return false;
                return true;
            }
            Encoding encoding;
            int skip;
            if (Starts(0xff, 0xfe, 0, 0)) { encoding = new UTF32Encoding(false, false, true); skip = 4; }
            else if (Starts(0, 0, 0xfe, 0xff)) { encoding = new UTF32Encoding(true, false, true); skip = 4; }
            else if (Starts(0xff, 0xfe)) { encoding = new UnicodeEncoding(false, false, true); skip = 2; }
            else if (Starts(0xfe, 0xff)) { encoding = new UnicodeEncoding(true, false, true); skip = 2; }
            else { encoding = new UTF8Encoding(false, true); skip = Starts(0xef, 0xbb, 0xbf) ? 3 : 0; }
            try { return encoding.GetString(bytes, skip, bytes.Length - skip); }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("Invalid or incomplete " + encoding.WebName + " text.", ex);
            }
        }
    }
}
