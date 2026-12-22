using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OrcaPowerManager.Services;

namespace OrcaPowerManager.OpenBot;

internal enum OrcaActivity { Idle, Working, Unknown }

internal sealed record IdleHooks(
    Func<CancellationToken, Task<(OrcaActivity Activity, string? Detail)>> QueryOrca,
    Func<TimeSpan> InputIdle,
    Func<bool> ProtectedRunning,
    Func<bool> Hibernate)
{
    public static IdleHooks Create()
    {
        var user = new UserActivityMonitor();
        return new IdleHooks(new OrcaProbe().QueryAsync, user.GetIdleDuration,
            () => IsProtectedRunning(user), ShutdownHibernate);
    }

    private static bool IsProtectedRunning(UserActivityMonitor user)
    {
        try { return user.IsGameOrProtectedProcessRunning(); }
        catch { return true; } // sem saber, nao hiberna nem derruba o monitor
    }

    // S4 sem desabilitar despertadores; shutdown.exe cuida do privilegio necessario.
    private static bool ShutdownHibernate()
    {
        using var process = Process.Start(new ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/h")
        { UseShellExecute = false, CreateNoWindow = true });
        return process != null && (!process.WaitForExit(30000) || process.ExitCode == 0);
    }
}

// Decide quando hibernar. Uma instancia por execucao do monitor.
internal sealed class IdleHibernation(IdleHooks hooks, DateTimeOffset start)
{
    private static readonly TimeSpan TimerWakeIdle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan UserIdle = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RoutineWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan TimerWakeTolerance = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan OrcaInterval = TimeSpan.FromMinutes(1);

    private DateTimeOffset _since = start; // retomada, fim de rotina ou fim de agente
    private DateTimeOffset? _timerWake;
    private bool _armed; // houve atividade ou despertar sem input depois: segurar o PC ate hibernar
    private DateTimeOffset _nextPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _nextAttempt = DateTimeOffset.MinValue;
    private OrcaActivity _orca = OrcaActivity.Unknown;
    private string? _detail;

    public DateTimeOffset[] Wakes { get; set; } = [];
    public string? Note { get; private set; }

    public void Resumed(DateTimeOffset previousPoll, DateTimeOffset now)
    {
        _timerWake = null;
        foreach (var wake in Wakes)
            if (wake > previousPoll && wake <= now && now - wake <= TimerWakeTolerance)
                _timerWake = wake;
        _armed = _timerWake != null;
        _since = now;
        _nextPoll = DateTimeOffset.MinValue;
    }

    // Devolve true enquanto o power request deve ser mantido por esta regra.
    public async Task<bool> Step(
        DateTimeOffset now,
        bool routineActive,
        bool routinePending,
        DateTimeOffset[] dueTimes,
        Func<Task<bool>> confirm,
        Func<bool> hibernate,
        CancellationToken token)
    {
        bool polled = now >= _nextPoll;
        if (polled)
            await PollOrca(now, token).ConfigureAwait(false);

        if (routineActive || _orca != OrcaActivity.Idle)
        {
            _since = now;
            _armed = true;
        }

        var lastInput = now - hooks.InputIdle();
        if (lastInput > _timerWake)
            _timerWake = null;
        if (lastInput > _since)
            _armed = false;

        bool protectedRunning = _armed && hooks.ProtectedRunning();
        bool hold = _orca != OrcaActivity.Idle || (_armed && !protectedRunning);
        Note = _orca == OrcaActivity.Unknown ? $"Orca: consulta falhou ({_detail})"
            : _orca == OrcaActivity.Working ? "Orca: agente trabalhando" : null;

        var idle = now - (lastInput > _since ? lastInput : _since);
        if (idle < (_timerWake != null ? TimerWakeIdle : UserIdle) || now < _nextAttempt)
            return hold;
        if (_orca != OrcaActivity.Idle || routineActive || routinePending || RoutineSoon(dueTimes, now))
            return hold;
        if (hooks.ProtectedRunning())
        {
            Note = "hibernacao bloqueada: jogo ou processo protegido em execucao";
            return hold;
        }

        // Releitura imediatamente antes de hibernar (sem repetir a consulta feita neste ciclo).
        if (!polled)
            await PollOrca(now, token).ConfigureAwait(false);
        if (_orca != OrcaActivity.Idle || hooks.InputIdle() < idle || hooks.ProtectedRunning() ||
            !await confirm().ConfigureAwait(false))
        {
            _nextAttempt = now + OrcaInterval;
            return true;
        }

        bool succeeded = hibernate();
        Note = succeeded ? null : "falha ao hibernar";
        _timerWake = null;
        _armed = false;
        _nextPoll = DateTimeOffset.MinValue;
        return false;
    }

    // O relogio recomeca na volta, mesmo que curta demais para ser detectada como retomada.
    public void Restart(DateTimeOffset now) => _since = now;

    public static bool RoutineSoon(DateTimeOffset[] dueTimes, DateTimeOffset now) =>
        dueTimes.Any(due => due > now && due <= now + RoutineWindow);

    private async Task PollOrca(DateTimeOffset now, CancellationToken token)
    {
        try
        {
            (_orca, _detail) = await hooks.QueryOrca(token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            (_orca, _detail) = (OrcaActivity.Unknown, Program.SafeError(error));
        }
        _nextPoll = now + OrcaInterval;
    }
}

// Somente leitura: `status` e `agent list --state working`. Nunca registra titulos ou mensagens.
internal sealed class OrcaProbe
{
    private static readonly string InstallDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "orca");
    private static readonly string CliPath = Path.Combine(InstallDirectory, "resources", "bin", "orca.exe");
    // Com o ciclo de 5 s, fica abaixo dos 10 s que o desinstalador espera pela confirmacao de parada.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    private readonly Func<string[], CancellationToken, Task<string>> _run;
    private readonly Func<bool> _cliExists;
    private readonly Func<bool> _notInstalled;

    public OrcaProbe(Func<string[], CancellationToken, Task<string>>? run = null,
        Func<bool>? cliExists = null, Func<bool>? notInstalled = null)
    {
        _run = run ?? RunCli;
        _cliExists = cliExists ?? (() => File.Exists(CliPath));
        _notInstalled = notInstalled ?? NotInstalled;
    }

    public async Task<(OrcaActivity Activity, string? Detail)> QueryAsync(CancellationToken token)
    {
        try
        {
            if (!_cliExists())
                return _notInstalled() ? (OrcaActivity.Idle, null) : (OrcaActivity.Unknown, "CLI ausente");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(Timeout);

            using (var status = Parse(await _run(["status", "--json"], timeout.Token).ConfigureAwait(false)))
            {
                var result = status.RootElement.GetProperty("result");
                var app = result.GetProperty("app");
                if (!app.GetProperty("running").GetBoolean())
                {
                    return app.TryGetProperty("restarting", out _)
                        ? (OrcaActivity.Unknown, "Orca reiniciando")
                        : (OrcaActivity.Idle, null);
                }
                if (!result.GetProperty("runtime").GetProperty("reachable").GetBoolean())
                    return (OrcaActivity.Unknown, "runtime inacessivel");
            }

            using var list = Parse(await _run(["agent", "list", "--state", "working", "--json"], timeout.Token)
                .ConfigureAwait(false));
            var agents = list.RootElement.GetProperty("result");
            if (agents.GetProperty("agents").GetArrayLength() > 0)
                return (OrcaActivity.Working, null);
            return agents.GetProperty("truncated").GetBoolean()
                ? (OrcaActivity.Unknown, "lista truncada")
                : (OrcaActivity.Idle, null);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            return (OrcaActivity.Unknown, Program.SafeError(error));
        }
    }

    private static JsonDocument Parse(string json)
    {
        var document = JsonDocument.Parse(json);
        if (document.RootElement.GetProperty("ok").GetBoolean())
            return document;
        document.Dispose();
        throw new InvalidDataException();
    }

    private static bool NotInstalled()
    {
        var processes = Process.GetProcessesByName("Orca");
        foreach (var process in processes)
            process.Dispose();
        return !Directory.Exists(InstallDirectory) && processes.Length == 0;
    }

    private static async Task<string> RunCli(string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(CliPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.SystemDirectory
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        // ORCA_* de um terminal poderia apontar a consulta para outro host.
        foreach (string name in start.Environment.Keys
                     .Where(key => key.StartsWith("ORCA_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);

        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return await output.ConfigureAwait(false);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); }
            catch { }
            throw;
        }
    }
}
