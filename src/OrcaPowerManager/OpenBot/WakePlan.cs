using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace OrcaPowerManager.OpenBot;

internal sealed class WakePlan
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(4);
    private readonly TimeSpan _lead;
    private readonly string? _graceStatePath;
    private DateTimeOffset _holdUntil = DateTimeOffset.MinValue;
    private bool _stateUnknown;
    private bool _persistenceWriteFailed;

    public WakePlan(TimeSpan lead, string? graceStatePath = null)
    {
        _lead = lead;
        _graceStatePath = graceStatePath;
        if (string.IsNullOrWhiteSpace(graceStatePath)) return;
        try
        {
            if (!File.Exists(graceStatePath)) return;
            var value = File.ReadAllText(graceStatePath).Trim();
            if (!DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _holdUntil))
                _stateUnknown = true;
        }
        catch { _stateUnknown = true; }
    }

    public DateTimeOffset[] FutureWakes(OpenBotState state, DateTimeOffset now) => state.DueTimes
        .Where(t => !IsWakeDueOrPast(t, now))
        .Select(t => TruncateToSecond(t.ToUniversalTime().Subtract(_lead)))
        .Distinct().OrderBy(t => t).Take(46).ToArray();

    public bool GraceStateUnknown => _stateUnknown;

    private bool IsWakeDueOrPast(DateTimeOffset dueTime, DateTimeOffset now) =>
        dueTime <= now.Add(_lead) || TruncateToSecond(dueTime.ToUniversalTime().Subtract(_lead)) <= now;

    private static DateTimeOffset TruncateToSecond(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, TimeSpan.Zero);

    public bool NeedsPower(OpenBotState state, DateTimeOffset now)
    {
        if (_stateUnknown)
        {
            if (_persistenceWriteFailed && PersistHold()) _stateUnknown = false;
            return true;
        }
        var due = state.DueTimes.Where(t => IsWakeDueOrPast(t, now)).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        if (due != DateTimeOffset.MinValue && due.Add(Grace) > _holdUntil)
        {
            _holdUntil = due.Add(Grace);
            PersistHold();
        }
        return state.Active || state.Error != null || now < _holdUntil;
    }

    public void ExtendGrace(DateTimeOffset until)
    {
        if (until > _holdUntil) { _holdUntil = until; PersistHold(); }
    }

    private bool PersistHold()
    {
        if (_graceStatePath == null) return true;
        if (_stateUnknown && !_persistenceWriteFailed) return false;
        string? directory = Path.GetDirectoryName(_graceStatePath);
        string temp = _graceStatePath + ".tmp";
        try
        {
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(temp, _holdUntil.ToString("O", CultureInfo.InvariantCulture));
            File.Move(temp, _graceStatePath, true);
            if (_persistenceWriteFailed) _stateUnknown = false;
            _persistenceWriteFailed = false;
            return true;
        }
        catch
        {
            _stateUnknown = true;
            _persistenceWriteFailed = true;
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            return false;
        }
    }
}
