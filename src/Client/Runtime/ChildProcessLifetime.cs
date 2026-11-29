using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Classroom.Client;

public sealed class ChildProcessLifetime : IDisposable
{
    private readonly SafeFileHandle handle;

    public ChildProcessLifetime(Process process)
    {
        handle = CreateJobObject(0, null);
        var limits = new ExtendedLimits { Basic = new() { Flags = 0x2000 } }; // Kill on job close.
        if (!handle.IsInvalid && SetInformationJobObject(handle, 9, ref limits,
            (uint)Marshal.SizeOf<ExtendedLimits>()) && AssignProcessToJobObject(handle, process.Handle)) return;
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        handle.Dispose();
        throw error;
    }

    public void Dispose() => handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTime, PerJobUserTime;
        public uint Flags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ProcessLimit;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong Reads, Writes, Others, ReadBytes, WrittenBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);
}
