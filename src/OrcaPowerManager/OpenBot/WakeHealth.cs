using System;
using System.Linq;

namespace OrcaPowerManager.OpenBot;

internal sealed class WakeHealth
{
    private DateTimeOffset _nextCheck = DateTimeOffset.MinValue;
    private DateTimeOffset[] _applied = [];
    public string? Error { get; private set; }

    public bool ShouldCheck(DateTimeOffset[] wakes, DateTimeOffset now) =>
        now >= _nextCheck || (Error == null && !_applied.SequenceEqual(wakes));

    public void Check(DateTimeOffset[] wakes, DateTimeOffset now, Action<DateTimeOffset[]> apply)
    {
        try
        {
            apply(wakes);
            _applied = wakes;
            Error = null;
            _nextCheck = now.AddMinutes(1);
        }
        catch (Exception error)
        {
            Error = Program.SafeError(error);
            _nextCheck = now.AddSeconds(15);
        }
    }
}
