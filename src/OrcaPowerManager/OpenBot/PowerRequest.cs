using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OrcaPowerManager.OpenBot;

internal sealed class PowerRequest : IDisposable
{
    private const int SystemRequired = 1;
    private readonly Func<SafeFileHandle> _create;
    private readonly Func<SafeFileHandle, int, bool> _set;
    private readonly Func<SafeFileHandle, int, bool> _clear;
    private SafeFileHandle _handle;
    private bool _held;

    public PowerRequest()
        : this(CreateNativeRequest, PowerSetRequest, PowerClearRequest)
    {
    }

    internal PowerRequest(Func<SafeFileHandle> create, Func<SafeFileHandle, int, bool> set,
        Func<SafeFileHandle, int, bool> clear)
    {
        _create = create;
        _set = set;
        _clear = clear;
        _handle = CreateHandle();
    }

    public void Set(bool hold)
    {
        if (_held == hold)
            return;
        bool ok = hold ? _set(_handle, SystemRequired) : _clear(_handle, SystemRequired);
        if (!ok)
            throw new Win32Exception();
        _held = hold;
    }

    public void Renew()
    {
        var next = CreateHandle();
        try
        {
            if (!_set(next, SystemRequired))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            next.Dispose();
            throw;
        }
        var previous = _handle;
        _handle = next;
        _held = true;
        previous.Dispose();
    }

    public void Dispose() => _handle.Dispose();

    private SafeFileHandle CreateHandle()
    {
        var handle = _create();
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }
        return handle;
    }

    private static SafeFileHandle CreateNativeRequest()
    {
        var context = new ReasonContext { Flags = 1, Reason = "OpenBot work or wake planning" };
        return PowerCreateRequest(ref context);
    }

    // The simple string shares the native union with the larger detailed reason.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string Reason;
        private uint _reasonIdAndCountLow;
        private uint _reasonCountHigh;
        private IntPtr _reasonStrings;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle handle, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle handle, int type);
}
