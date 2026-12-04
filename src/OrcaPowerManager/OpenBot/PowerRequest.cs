using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OrcaPowerManager.OpenBot;

internal sealed class PowerRequest : IDisposable
{
    private const int SystemRequired = 1;
    private readonly SafeFileHandle _handle;
    private bool _held;

    public PowerRequest()
    {
        var context = new ReasonContext { Flags = 1, Reason = "OpenBot work or wake planning" };
        _handle = PowerCreateRequest(ref context);
        if (_handle.IsInvalid)
        {
            _handle.Dispose();
            throw new Win32Exception();
        }
    }

    public void Set(bool hold)
    {
        if (_held == hold)
            return;
        bool ok = hold ? PowerSetRequest(_handle, SystemRequired) : PowerClearRequest(_handle, SystemRequired);
        if (!ok)
            throw new Win32Exception();
        _held = hold;
    }

    public void Dispose() => _handle.Dispose();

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
