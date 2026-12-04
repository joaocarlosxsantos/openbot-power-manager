using System;
using System.Runtime.InteropServices;

namespace OrcaPowerManager.Interop;

public static class User32
{
    [StructLayout(LayoutKind.Sequential)]
    public struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    public static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public static TimeSpan GetIdleTime()
    {
        var lastInput = new LASTINPUTINFO();
        lastInput.cbSize = (uint)Marshal.SizeOf(lastInput);

        if (GetLastInputInfo(ref lastInput))
        {
            uint tickCount = (uint)Environment.TickCount;
            uint idleTicks = tickCount - lastInput.dwTime;
            return TimeSpan.FromMilliseconds(idleTicks);
        }

        return TimeSpan.Zero;
    }
}
