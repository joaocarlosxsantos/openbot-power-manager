using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OrcaPowerManager.OpenBot;

// No command lines or process metadata from OpenBot's database are needed.
internal sealed class ChildActivity
{
    private readonly Dictionary<uint, Sample> _previous = new();
    private readonly Func<Dictionary<uint, (uint Parent, string Name)>> _readTree;
    private readonly Func<uint, uint> _sessionOf;
    private readonly Func<uint, Counters?> _readCounters;
    private readonly uint _ownPid;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public ChildActivity()
        : this(ReadTree, SessionOf, ReadCounters, (uint)Environment.ProcessId)
    {
    }

    internal ChildActivity(
        Func<Dictionary<uint, (uint Parent, string Name)>> readTree,
        Func<uint, uint> sessionOf,
        Func<uint, Counters?> readCounters,
        uint ownPid)
    {
        _readTree = readTree;
        _sessionOf = sessionOf;
        _readCounters = readCounters;
        _ownPid = ownPid;
    }

    public bool HasWork(DateTimeOffset now)
    {
        var processes = _readTree();
        var ownSession = _sessionOf(_ownPid);
        var pending = new Queue<(uint Pid, Counters? Counters)>(processes.Where(row =>
                row.Value.Name.Equals("OpenBot.exe", StringComparison.OrdinalIgnoreCase) &&
                _sessionOf(row.Key) == ownSession)
            .Select(row => (row.Key, (Counters?)null)));
        var children = processes.ToLookup(row => row.Value.Parent, row => row.Key);
        var visited = new HashSet<uint>();
        var current = new Dictionary<uint, Sample>();
        while (pending.TryDequeue(out var item))
        {
            uint pid = item.Pid;
            // Dry-run may be launched by OpenBot itself. Exclude this probe and its descendants.
            if (pid == _ownPid || !visited.Add(pid))
                continue;

            bool isOpenBot = processes[pid].Name.Equals("OpenBot.exe", StringComparison.OrdinalIgnoreCase);
            var directChildren = children[pid];
            if (isOpenBot && !directChildren.Any())
                continue; // Electron itself generates I/O continuously even when idle.

            var counters = item.Counters ?? _readCounters(pid);
            if (counters is null)
            {
                // A process may exit between the snapshot and sampling. A live unreadable process is uncertain.
                if (_readTree().ContainsKey(pid))
                    throw new Win32Exception(5);
                continue;
            }

            foreach (uint child in directChildren)
            {
                if (child == _ownPid || visited.Contains(child))
                    continue;

                var childCounters = _readCounters(child);
                if (childCounters is null)
                {
                    // A child may exit between the snapshot and sampling. A live unreadable child is uncertain.
                    if (_readTree().ContainsKey(child))
                        throw new Win32Exception(5);
                    continue;
                }

                // Ignore parent-child link if child predates parent (reused PID).
                if (childCounters.Created < counters.Created)
                    continue;

                pending.Enqueue((child, childCounters));
            }

            if (isOpenBot)
                continue; // Electron itself generates I/O continuously even when idle.

            _previous.TryGetValue(pid, out var previous);
            var lastActive = previous is null || previous.Counters != counters ? now : previous.LastActive;
            current.Add(pid, new Sample(counters, lastActive));
        }

        _previous.Clear();
        foreach (var pair in current)
            _previous.Add(pair.Key, pair.Value);

        return current.Values.Any(sample => now - sample.LastActive < Lease);
    }

    private static uint SessionOf(uint pid)
    {
        if (!ProcessIdToSessionId(pid, out uint session))
            return uint.MaxValue;
        return session;
    }

    private static Dictionary<uint, (uint Parent, string Name)> ReadTree()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid)
            throw new Win32Exception();

        var result = new Dictionary<uint, (uint, string)>();
        var row = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32First(snapshot, ref row))
            throw new Win32Exception();
        do
        {
            result.Add(row.ProcessId, (row.ParentId, row.Executable));
        } while (Process32Next(snapshot, ref row));

        const int noMoreFiles = 18;
        int error = Marshal.GetLastWin32Error();
        if (error != noMoreFiles)
            throw new Win32Exception(error);
        return result;
    }

    private static Counters? ReadCounters(uint pid)
    {
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid || !GetProcessTimes(process, out long created, out _, out long kernel, out long user) ||
            !GetProcessIoCounters(process, out var io))
            return null;
        return new Counters(created, kernel + user, io.ReadBytes, io.WriteBytes, io.OtherBytes);
    }

    internal sealed record Counters(long Created, long Cpu, ulong Read, ulong Written, ulong Other);
    private sealed record Sample(Counters Counters, DateTimeOffset LastActive);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        private uint _usage;
        public uint ProcessId;
        private IntPtr _defaultHeap;
        private uint _module;
        private uint _threads;
        public uint ParentId;
        private int _priority;
        private uint _flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Executable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        private ulong _readOperations;
        private ulong _writeOperations;
        private ulong _otherOperations;
        public ulong ReadBytes;
        public ulong WriteBytes;
        public ulong OtherBytes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, out IoCounters counters);
}
