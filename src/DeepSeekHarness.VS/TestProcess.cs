using Microsoft.Win32.SafeHandles;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeekHarness.VS
{
    // .NET Framework lacks Process.Kill(entireProcessTree: true). On Windows 10+
    // attach the child to a private job at creation, before it can spawn test hosts.
    internal static class TestProcess
    {
        internal const int OutputLimit = 16000;

        internal static StringBuilder Command(string dotnet, TestReports report, string directory)
        {
            var selection = report.selection;
            string path = selection.Target(report.solution);
            var command = new StringBuilder($"\"{dotnet}\" test \"{path}\" --no-restore -nr:false " +
                $"-m:1 -p:UseSharedCompilation=false --logger trx --results-directory \"{directory}\"");
            if (selection.methods.Length > 0)
            {
                var clauses = selection.Names.Select(name => "FullyQualifiedName=" + name);
                command.Append(" --filter \"").Append(string.Join("|", clauses)).Append('"');
            }
            return command;
        }

        public static async Task RunAsync(TestReports report, string directory, CancellationToken token)
        {
            var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
            if (!Path.IsPathRooted(dotnet) || !File.Exists(dotnet))
                throw new FileNotFoundException("The system dotnet.exe is missing.", dotnet);
            var command = Command(dotnet, report, directory);
            using var job = CreateJobObject(IntPtr.Zero, null);
            if (job.IsInvalid) throw new Win32Exception();
            var limits = new ExtendedLimits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()))
                throw new Win32Exception();

            using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            var info = Start(dotnet, command, Path.GetDirectoryName(report.solution), job, input, output, token);
            using var thread = new SafeFileHandle(info.Thread, true);
            using var process = new SafeFileHandle(info.Process, true);
            input.Dispose();
            output.DisposeLocalCopyOfClientHandle();
            using (token.Register(job.Dispose))
            {
                // Drain both streams during the run, including huge lines, and close
                // the job before waiting for its descendants' pipe handles to close.
                var drain = DrainAsync(output, report);
                int exit = await Task.Run(() =>
                {
                    if (WaitForSingleObject(process, -1) != 0 || !GetExitCodeProcess(process, out var code))
                        throw new Win32Exception();
                    return code;
                }).ConfigureAwait(false);
                job.Dispose();
                await drain.ConfigureAwait(false);
                if (!token.IsCancellationRequested) report.exitCode = exit;
            }
        }

        internal static async Task DrainAsync(Stream stream, TestReports report)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, true);
            var tail = new StringBuilder(OutputLimit);
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                tail.Append(buffer, 0, count);
                if (tail.Length > OutputLimit)
                {
                    tail.Remove(0, tail.Length - OutputLimit);
                    report.outputTruncated = true;
                }
            }
            if (tail.Length > 0 && char.IsLowSurrogate(tail[0])) tail.Remove(0, 1);
            report.output = tail.ToString();
        }

        internal static string EnvironmentBlock()
        {
            var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
            {
                var key = (string)pair.Key;
                if (!key.StartsWith("DSH_", StringComparison.OrdinalIgnoreCase) &&
                    !key.StartsWith("DEEPSEEK_", StringComparison.OrdinalIgnoreCase))
                    values[key] = (string)pair.Value;
            }
            values["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            values["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "1";
            values["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0";
            values["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
            values["DOTNET_CLI_FORCE_UTF8_ENCODING"] = "1";
            return string.Join("\0", values.Select(p => p.Key + "=" + p.Value)) + "\0\0";
        }

        private static ProcessInfo Start(string dotnet, StringBuilder command, string cwd, SafeFileHandle job,
            AnonymousPipeServerStream input, AnonymousPipeServerStream output, CancellationToken token)
        {
            var start = new Startup
            {
                Size = Marshal.SizeOf<Startup>(), Flags = 0x100, // STARTF_USESTDHANDLES
                Input = input.ClientSafePipeHandle.DangerousGetHandle(),
                Output = output.ClientSafePipeHandle.DangerousGetHandle()
            };
            start.Error = start.Output;
            // Restrict inheritance to these two pipe handles. Attribute values must
            // remain at stable addresses until DeleteProcThreadAttributeList.
            var handles = new[] { start.Input, start.Output, job.DangerousGetHandle() };
            var bytes = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref bytes);
            start.Attributes = Marshal.AllocHGlobal(bytes);
            var pin = GCHandle.Alloc(handles, GCHandleType.Pinned);
            bool initialized = false;
            try
            {
                initialized = InitializeProcThreadAttributeList(start.Attributes, 2, 0, ref bytes);
                var first = pin.AddrOfPinnedObject();
                int size = IntPtr.Size;
                const int HandleList = 0x20002, JobList = 0x2000D;
                if (!initialized ||
                    !UpdateProcThreadAttribute(start.Attributes, 0, (IntPtr)HandleList, first, (IntPtr)(size * 2), IntPtr.Zero, IntPtr.Zero) ||
                    !UpdateProcThreadAttribute(start.Attributes, 0, (IntPtr)JobList, first + 2 * size, (IntPtr)size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception();

                const int NoWindow = 0x08000000, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000;
                var environment = EnvironmentBlock();
                token.ThrowIfCancellationRequested();
                if (!CreateProcess(dotnet, command, IntPtr.Zero, IntPtr.Zero, true,
                    NoWindow | UnicodeEnvironment | ExtendedStartup, environment, cwd, ref start, out var info))
                    throw new Win32Exception();
                return info;
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(start.Attributes);
                pin.Free();
                Marshal.FreeHGlobal(start.Attributes);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Startup
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public int X, Y, Width, Height, CountX, CountY, Fill, Flags;
            public short Show, ReservedSize;
            public IntPtr Reserved2, Input, Output, Error, Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public long ProcessTime, JobTime;
            public int Flags;
            public IntPtr MinWorkingSet, MaxWorkingSet;
            public int ActiveProcesses;
            public IntPtr Affinity;
            public int Priority, Scheduling;
            public long Reads, Writes, Other, ReadBytes, WrittenBytes, OtherBytes;
            public IntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateJobObject(IntPtr security, string name);
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int type, ref ExtendedLimits limits, int size);
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr key, IntPtr value,
            IntPtr size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(string file, StringBuilder command, IntPtr processSecurity,
            IntPtr threadSecurity, bool inherit, int flags, string environment, string cwd, ref Startup start, out ProcessInfo info);
        [DllImport("kernel32", SetLastError = true)]
        private static extern int WaitForSingleObject(SafeFileHandle handle, int milliseconds);
        [DllImport("kernel32", SetLastError = true)]
        private static extern bool GetExitCodeProcess(SafeFileHandle handle, out int code);
    }
}
