using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace OrcaPowerManager.OpenBot;

internal static class WakeTasks
{
    internal const string Startup = "OpenBotPowerManagerStartup";
    internal const string Wake = "OpenBotPowerManagerWake";
    internal const string Marker = "OpenBot power manager v1";
    private const int Update = 4;
    private const int InteractiveToken = 3;

    public static void Apply(DateTimeOffset[] times)
    {
        dynamic folder = RootFolder();
        dynamic task = folder.GetTask(Wake);
        if (!(bool)task.Enabled)
            throw new InvalidOperationException("Tarefa de despertar desabilitada.");

        string original = task.Xml;
        string? replacement = UpdatedXml(original, times);
        if (replacement != null)
            folder.RegisterTask(Wake, replacement, Update, null, null, InteractiveToken, null);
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
