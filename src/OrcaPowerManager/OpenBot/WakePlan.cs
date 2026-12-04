using System;
using System.Linq;

namespace OrcaPowerManager.OpenBot;

internal sealed class WakePlan(TimeSpan lead)
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(4);
    private DateTimeOffset _holdUntil = DateTimeOffset.MinValue;

    public DateTimeOffset[] FutureWakes(OpenBotState state, DateTimeOffset now) =>
        state.DueTimes
            .Where(due => due - lead > now)
            .Select(due => DateTimeOffset.FromUnixTimeSeconds((due - lead).ToUnixTimeSeconds()))
            .Where(wake => wake > now)
            .Distinct()
            .Order()
            .Take(46) // Leave room for the recovery trigger (Windows allows 48 triggers).
            .ToArray();

    public bool NeedsPower(OpenBotState state, DateTimeOffset now)
    {
        foreach (var due in state.DueTimes)
        {
            if (due - lead <= now && due + Grace > _holdUntil && due + Grace > now)
                _holdUntil = due + Grace;
        }
        // OpenBot may advance the trigger before the new delivery is visible.
        return state.Active || now < _holdUntil;
    }
}
