using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;

namespace OrcaPowerManager.OpenBot;

internal sealed record RecoverySchedule(DateTimeOffset StartBoundary, TimeSpan Interval, DateTimeOffset? EndBoundary)
{
    public bool Matches(DateTimeOffset previousPoll, DateTimeOffset now, TimeSpan earlyMargin, TimeSpan lateTolerance)
    {
        var latest = now + earlyMargin;
        if (latest < StartBoundary)
            return false;

        DateTimeOffset occurrence;
        if (Interval <= TimeSpan.Zero)
        {
            occurrence = StartBoundary;
        }
        else
        {
            long steps = (latest - StartBoundary).Ticks / Interval.Ticks;
            occurrence = StartBoundary.AddTicks(steps * Interval.Ticks);
        }

        if (EndBoundary is DateTimeOffset end && occurrence > end)
            return false;

        return occurrence > previousPoll && occurrence <= latest && now - occurrence <= lateTolerance;
    }
}

internal static class WakeTasks
{
    internal const string Startup = "OpenBotPowerManagerStartup";
    internal const string Wake = "OpenBotPowerManagerWake";
    internal const string Marker = "OpenBot power manager v1";
    private const int Update = 4;
    private const int InteractiveToken = 3;

    public static RecoverySchedule? Apply(DateTimeOffset[] times)
    {
        dynamic folder = RootFolder();
        dynamic task = folder.GetTask(Wake);
        if (!(bool)task.Enabled)
            throw new InvalidOperationException("Tarefa de despertar desabilitada.");

        string original = task.Xml;
        var recovery = ParseRecoverySchedule(original);
        string? replacement = UpdatedXml(original, times);
        if (replacement != null)
            folder.RegisterTask(Wake, replacement, Update, null, null, InteractiveToken, null);
        return recovery;
    }

    internal static RecoverySchedule? ParseRecoverySchedule(string xml)
    {
        try
        {
            var document = XDocument.Parse(xml);
            VerifyMarker(document);
            XNamespace ns = document.Root!.Name.Namespace;
            var trigger = document.Root.Element(ns + "Triggers")?.Elements().FirstOrDefault(t =>
                (string?)t.Attribute("id") == "OpenBotRecovery" &&
                (t.Name == ns + "TimeTrigger" || t.Name == ns + "CalendarTrigger"));
            if (trigger == null)
                return null;

            string? enabledText = trigger.Element(ns + "Enabled")?.Value.Trim();
            if (string.Equals(enabledText, "false", StringComparison.OrdinalIgnoreCase))
                return null;

            string? startText = trigger.Element(ns + "StartBoundary")?.Value.Trim();
            if (string.IsNullOrWhiteSpace(startText) ||
                !DateTimeOffset.TryParse(startText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal | DateTimeStyles.RoundtripKind, out var start))
                return null;
            start = start.ToUniversalTime();

            DateTimeOffset? endBoundary = null;
            string? endText = trigger.Element(ns + "EndBoundary")?.Value.Trim();
            if (!string.IsNullOrWhiteSpace(endText) &&
                DateTimeOffset.TryParse(endText, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal | DateTimeStyles.RoundtripKind, out var parsedEnd))
                endBoundary = parsedEnd.ToUniversalTime();

            TimeSpan interval = TimeSpan.Zero;
            if (trigger.Name == ns + "TimeTrigger")
            {
                var repetition = trigger.Element(ns + "Repetition");
                string? intervalText = repetition?.Element(ns + "Interval")?.Value.Trim();
                if (!string.IsNullOrWhiteSpace(intervalText))
                {
                    var parsedInterval = XmlConvert.ToTimeSpan(intervalText);
                    if (parsedInterval > TimeSpan.Zero)
                        interval = parsedInterval;
                }

                string? durationText = repetition?.Element(ns + "Duration")?.Value.Trim();
                if (!string.IsNullOrWhiteSpace(durationText))
                {
                    var parsedDuration = XmlConvert.ToTimeSpan(durationText);
                    if (parsedDuration > TimeSpan.Zero)
                    {
                        var repetitionEnd = start + parsedDuration;
                        endBoundary = endBoundary is DateTimeOffset existing && existing < repetitionEnd
                            ? existing
                            : repetitionEnd;
                    }
                }
            }
            else if (trigger.Name == ns + "CalendarTrigger")
            {
                var byDay = trigger.Element(ns + "ScheduleByDay");
                if (byDay != null)
                {
                    string? daysText = byDay.Element(ns + "DaysInterval")?.Value.Trim();
                    int days = string.IsNullOrWhiteSpace(daysText) ? 1
                        : int.TryParse(daysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedDays) && parsedDays >= 1
                            ? parsedDays
                            : 0;
                    if (days >= 1)
                        interval = TimeSpan.FromDays(days);
                }
            }

            return new RecoverySchedule(start, interval, endBoundary);
        }
        catch
        {
            return null;
        }
    }

    public static void StartMonitor()
    {
        dynamic folder = RootFolder();
        dynamic task = folder.GetTask(Startup);
        var xml = XDocument.Parse((string)task.Xml);
        VerifyMarker(xml);
        task.Run(null);
    }

    internal static string? UpdatedXml(string original, DateTimeOffset[] times)
    {
        var document = XDocument.Parse(original);
        VerifyMarker(document);
        XNamespace ns = document.Root!.Name.Namespace;
        var triggers = document.Root.Element(ns + "Triggers")
            ?? throw new InvalidOperationException("Gatilhos ausentes.");
        if (!triggers.Elements().Any(t =>
                (string?)t.Attribute("id") == "OpenBotRecovery" &&
                (t.Name == ns + "TimeTrigger" || t.Name == ns + "CalendarTrigger")))
            throw new InvalidOperationException("Gatilho de recuperacao ausente.");

        var planned = triggers.Elements(ns + "TimeTrigger")
            .Where(t => ((string?)t.Attribute("id"))?.StartsWith("OpenBotDue", StringComparison.Ordinal) == true)
            .ToArray();
        var boundaries = times.Select(t => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            .Distinct(StringComparer.Ordinal).OrderBy(value => value, StringComparer.Ordinal).ToArray();
        if (planned.Select(t => (string?)t.Element(ns + "StartBoundary")).SequenceEqual(boundaries))
            return null;

        foreach (var trigger in planned)
            trigger.Remove();

        for (int i = 0; i < boundaries.Length; i++)
        {
            triggers.Add(new XElement(ns + "TimeTrigger",
                new XAttribute("id", $"OpenBotDue{i + 1}"),
                new XElement(ns + "StartBoundary", boundaries[i]),
                new XElement(ns + "Enabled", true)));
        }
        return document.ToString(SaveOptions.DisableFormatting);
    }

    private static void VerifyMarker(XDocument document)
    {
        var root = document.Root ?? throw new InvalidOperationException("XML de tarefa vazio.");
        XNamespace ns = root.Name.Namespace;
        if ((string?)root.Element(ns + "RegistrationInfo")?.Element(ns + "Description") != Marker)
            throw new InvalidOperationException("Tarefa nao instalada pelo gerenciador OpenBot.");
    }

    private static object RootFolder()
    {
        var serviceType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(serviceType)!;
        try
        {
            service.Connect();
            return service.GetFolder(@"\");
        }
        finally
        {
            Marshal.ReleaseComObject(service);
        }
    }
}
