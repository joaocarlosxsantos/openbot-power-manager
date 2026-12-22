using System;
using System.Runtime.InteropServices;

namespace OrcaPowerManager.Interop;

internal static class PowrProf
{
    private const int SystemExecutionState = 16;
    internal const uint EsDisplayRequired = 0x00000002;

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(
        int informationLevel,
        IntPtr inputBuffer,
        uint inputBufferLength,
        out uint outputBuffer,
        uint outputBufferLength);

    public static (bool Ok, uint State, int Status) QuerySystemExecutionState()
    {
        int status = CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, out uint state, sizeof(uint));
        return (status == 0, state, status);
    }
}
