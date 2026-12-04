using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace OrcaPowerManager.Services;

public class TaskSchedulerService : ITaskSchedulerService
{
    private static readonly Regex SafeTaskNameRegex = new(@"^[a-zA-Z0-9_-]{1,128}$", RegexOptions.Compiled);

    private static string ValidateTaskName(string taskName)
    {
        if (string.IsNullOrWhiteSpace(taskName) || !SafeTaskNameRegex.IsMatch(taskName))
        {
            throw new ArgumentException("Nome de tarefa inválido.", nameof(taskName));
        }

        return taskName;
    }
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunPowerShellCommandAsync(string script)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync();

        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    public async Task<bool> ScheduleWakeTaskAsync(DateTimeOffset wakeTime, string taskName = "OrcaPowerManagerWake")
    {
        taskName = ValidateTaskName(taskName);
        // Converte para horário local da máquina
        var localTime = wakeTime.ToLocalTime();
        string timeStr = localTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

        // Obter caminho do executável atual para disparar com --wake-check
        string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "OrcaPowerManager.exe");

        // Script PowerShell com WakeToRun
        string script = $@"
$action = New-ScheduledTaskAction -Execute '{exePath.Replace("'", "''")}' -Argument '--wake-check'
$trigger = New-ScheduledTaskTrigger -Once -At ([DateTime]::Parse('{timeStr}'))
$settings = New-ScheduledTaskSettingsSet -WakeToRun -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName '{taskName}' -Action $action -Trigger $trigger -Settings $settings -Force
";
        var result = await RunPowerShellCommandAsync(script.Trim().Replace("\r\n", "; "));
        return result.ExitCode == 0;
    }

    public async Task<bool> RemoveWakeTaskAsync(string taskName = "OrcaPowerManagerWake")
    {
        taskName = ValidateTaskName(taskName);
        string script = $"Unregister-ScheduledTask -TaskName '{taskName}' -Confirm:$false -ErrorAction SilentlyContinue";
        var result = await RunPowerShellCommandAsync(script);
        return result.ExitCode == 0;
    }

    public async Task<bool> HasWakeTaskAsync(string taskName = "OrcaPowerManagerWake")
    {
        taskName = ValidateTaskName(taskName);
        string script = $"if (Get-ScheduledTask -TaskName '{taskName}' -ErrorAction SilentlyContinue) {{ exit 0 }} else {{ exit 1 }}";
        var result = await RunPowerShellCommandAsync(script);
        return result.ExitCode == 0;
    }
}
