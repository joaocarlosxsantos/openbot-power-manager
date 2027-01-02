using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OrcaPowerManager.Interop;
using OrcaPowerManager.Services;

namespace OrcaPowerManager.OpenBot;

internal enum OrcaActivity { Idle, Working, Unknown }

internal enum DisplayState { Inactive, Required, Unknown }

internal sealed record IdleHooks(
    Func<CancellationToken, Task<(OrcaActivity Activity, string? Detail, DateTimeOffset? LastActivity)>> QueryOrca,
    Func<TimeSpan> InputIdle,
    Func<bool> ProtectedRunning,
    Func<(DisplayState State, string? Detail)> DisplayRequired,
    Func<bool> Hibernate)
{
    public static IdleHooks Create()
    {
        var user = new UserActivityMonitor();
        return new IdleHooks(new OrcaProbe().QueryAsync, user.GetIdleDuration,
            () => IsProtectedRunning(user.IsGameOrProtectedProcessRunning),
            () => CheckDisplayRequired(PowrProf.QuerySystemExecutionState),
            ShutdownHibernate);
    }

    internal static bool IsProtectedRunning(Func<bool> check)
    {
        try { return check(); }
        catch { return true; } // sem saber, nao hiberna nem derruba o monitor
    }

    internal static (DisplayState State, string? Detail) CheckDisplayRequired(
        Func<(bool Ok, uint State, int Status)> query)
    {
        try
        {
            var (ok, state, status) = query();
            if (!ok)
                return (DisplayState.Unknown, $"NTSTATUS 0x{unchecked((uint)status):X8}");
            return (state & PowrProf.EsDisplayRequired) != 0
                ? (DisplayState.Required, null)
                : (DisplayState.Inactive, null);
        }
        catch (Exception error)
        {
            return (DisplayState.Unknown, Program.SafeError(error));
        }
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
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RoutineWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ResumeInputGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OrcaInterval = TimeSpan.FromMinutes(1);

    private DateTimeOffset _since = start; // retomada, fim de rotina ou fim de agente
    private DateTimeOffset _resumeGraceUntil = DateTimeOffset.MinValue;
    private bool _armed; // houve atividade ou retomada sem input depois: segurar o PC ate hibernar
    private DateTimeOffset _nextPoll = DateTimeOffset.MinValue;
    private DateTimeOffset _nextAttempt = DateTimeOffset.MinValue;
    private OrcaActivity _orca = OrcaActivity.Unknown;
    private string? _detail;

    public string? Note { get; private set; }

    public void Resumed(DateTimeOffset now)
    {
        _armed = true;
        _since = now;
        _resumeGraceUntil = now + ResumeInputGrace;
        _nextPoll = DateTimeOffset.MinValue;
    }

    // Devolve true enquanto o power request deve ser mantido por esta regra.
    public async Task<bool> Step(
        DateTimeOffset now,
        bool routineActive,
        bool routinePending,
        DateTimeOffset[] dueTimes,
        Func<Task<bool>> confirm,
        Func<(bool Succeeded, bool Renewed)> hibernate,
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
        bool hasPostResumeInput = lastInput > _resumeGraceUntil;
        if (hasPostResumeInput && lastInput > _since)
            _armed = false;

        bool? protectedRunning = _armed ? hooks.ProtectedRunning() : null;
        var display = hooks.DisplayRequired();
        if (display.State == DisplayState.Required)
            _since = now;
        bool hold = _orca != OrcaActivity.Idle ||
            (_armed && protectedRunning != true && display.State != DisplayState.Required);
        Note = _orca == OrcaActivity.Unknown ? $"Orca: consulta falhou ({_detail})"
            : _orca == OrcaActivity.Working ? "Orca: agente trabalhando"
            : display.State == DisplayState.Required ? "tela mantida ligada por outro aplicativo"
            : display.State == DisplayState.Unknown ? $"estado da tela: consulta falhou ({display.Detail})"
            : null;

        var effectiveInput = hasPostResumeInput ? lastInput : DateTimeOffset.MinValue;
        var idle = now - (effectiveInput > _since ? effectiveInput : _since);
        if (idle < IdleLimit || now < _nextAttempt)
            return hold;
        if (_orca != OrcaActivity.Idle || routineActive || routinePending || RoutineSoon(dueTimes, now))
            return hold;

        protectedRunning ??= hooks.ProtectedRunning();
        if (protectedRunning.Value)
        {
            Note = "hibernacao bloqueada: jogo ou processo protegido em execucao";
            return hold;
        }

        if (display.State != DisplayState.Inactive)
        {
            Note = display.State == DisplayState.Required
                ? "hibernacao bloqueada: tela mantida ligada por outro aplicativo"
                : $"hibernacao bloqueada: falha ao consultar estado da tela ({display.Detail})";
            return hold;
        }

        // Releitura imediatamente antes de hibernar (sem repetir consultas ja feitas neste ciclo).
        if (!polled)
        {
            await PollOrca(now, token).ConfigureAwait(false);
            protectedRunning = hooks.ProtectedRunning();
            display = hooks.DisplayRequired();
        }
        if (now - _since < IdleLimit)
            return (_armed && !protectedRunning.Value && display.State != DisplayState.Required) || _orca != OrcaActivity.Idle;
        var recheckIdle = hooks.InputIdle();
        bool newInput = now - recheckIdle > _resumeGraceUntil && recheckIdle < idle;
        if (_orca != OrcaActivity.Idle || newInput || protectedRunning.Value ||
            display.State != DisplayState.Inactive || !await confirm().ConfigureAwait(false))
        {
            if (newInput)
                _armed = false;
            if (display.State == DisplayState.Required)
                _since = now;
            if (_orca == OrcaActivity.Unknown)
                Note = $"Orca: consulta falhou ({_detail})";
            else if (_orca == OrcaActivity.Working)
                Note = "Orca: agente trabalhando";
            else if (protectedRunning.Value)
                Note = "hibernacao bloqueada: jogo ou processo protegido em execucao";
            else if (display.State == DisplayState.Required)
                Note = "hibernacao bloqueada: tela mantida ligada por outro aplicativo";
            else if (display.State == DisplayState.Unknown)
                Note = $"hibernacao bloqueada: falha ao consultar estado da tela ({display.Detail})";
            _nextAttempt = now + OrcaInterval;
            if (newInput)
                return _orca != OrcaActivity.Idle;
            if (protectedRunning.Value || display.State == DisplayState.Required)
                return _orca != OrcaActivity.Idle;
            return display.State == DisplayState.Unknown ? hold : true;
        }

        var (succeeded, renewed) = hibernate();
        Note = succeeded ? null : "falha ao hibernar";
        _armed = false;
        _nextPoll = DateTimeOffset.MinValue;
        if (!succeeded)
            return false;
        return renewed ? true : hold;
    }

    // O relogio recomeca na volta, mesmo que curta demais para ser detectada como retomada.
    public void Restart(DateTimeOffset now) => _since = now;

    public static bool RoutineSoon(DateTimeOffset[] dueTimes, DateTimeOffset now) =>
        dueTimes.Any(due => due > now && due <= now + RoutineWindow);

    private async Task PollOrca(DateTimeOffset now, CancellationToken token)
    {
        DateTimeOffset? lastActivity = null;
        try
        {
            (_orca, _detail, lastActivity) = await hooks.QueryOrca(token).ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            (_orca, _detail) = (OrcaActivity.Unknown, Program.SafeError(error));
        }
        if (lastActivity is DateTimeOffset activity)
        {
            var clamped = activity > now ? now : activity;
            if (clamped > _since)
            {
                _since = clamped;
                _armed = true;
            }
        }
        _nextPoll = now + OrcaInterval;
    }
}

// Somente leitura: `status` e `agent list`. Nunca registra titulos ou mensagens.
internal sealed class OrcaProbe
{
    private static readonly string InstallDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "orca");
    private static readonly string CliPath = Path.Combine(InstallDirectory, "resources", "bin", "orca.exe");
    // Com o ciclo de 5 s, fica abaixo dos 10 s que o desinstalador espera pela confirmacao de parada.
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(4);

    private readonly Func<string[], CancellationToken, Task<(int ExitCode, string Output)>> _run;
    private readonly Func<bool> _cliExists;
    private readonly Func<bool> _notInstalled;
    private readonly TimeSpan _timeout;

    public OrcaProbe()
        : this(null)
    {
    }

    internal OrcaProbe(Func<string[], CancellationToken, Task<(int ExitCode, string Output)>>? run,
        Func<bool>? cliExists = null, Func<bool>? notInstalled = null, TimeSpan? timeout = null)
    {
        _run = run ?? RunCli;
        _cliExists = cliExists ?? (() => File.Exists(CliPath));
        _notInstalled = notInstalled ?? NotInstalled;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<(OrcaActivity Activity, string? Detail, DateTimeOffset? LastActivity)> QueryAsync(
        CancellationToken token)
    {
        try
        {
            if (!_cliExists())
                return _notInstalled()
                    ? (OrcaActivity.Idle, null, null)
                    : (OrcaActivity.Unknown, "CLI ausente", null);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(_timeout);

            var (statusExit, statusOutput) = await _run(["status", "--environment", "local", "--json"], timeout.Token)
                .ConfigureAwait(false);
            if (statusExit != 0)
                return (OrcaActivity.Unknown, $"CLI exit {statusExit}", null);

            using (var status = Parse(statusOutput))
            {
                var result = status.RootElement.GetProperty("result");
                var app = result.GetProperty("app");
                bool restarting = app.TryGetProperty("restarting", out var restartingProp) &&
                    restartingProp.ValueKind is not (JsonValueKind.False or JsonValueKind.Null);
                if (restarting)
                    return (OrcaActivity.Unknown, "Orca reiniciando", null);

                bool appRunning = app.GetProperty("running").GetBoolean();
                bool runtimeReachable = result.GetProperty("runtime").GetProperty("reachable").GetBoolean();
                if (!appRunning && !runtimeReachable)
                    return (OrcaActivity.Idle, null, null);
                if (!runtimeReachable)
                    return (OrcaActivity.Unknown, "runtime inacessivel", null);
            }

            var (listExit, listOutput) = await _run(
                    ["agent", "list", "--environment", "local", "--json"], timeout.Token)
                .ConfigureAwait(false);
            if (listExit != 0)
                return (OrcaActivity.Unknown, $"CLI exit {listExit}", null);

            using var list = Parse(listOutput);
            var agentsResult = list.RootElement.GetProperty("result");
            var (working, lastActivity) = ScanAgents(agentsResult, null);
            if (working)
                return (OrcaActivity.Working, null, lastActivity);
            if (!agentsResult.GetProperty("truncated").GetBoolean())
                return (OrcaActivity.Idle, null, lastActivity);

            // Lista completa truncada: confirma se ha agente trabalhando sem prender em Unknown permanente.
            var (workingExit, workingOutput) = await _run(
                    ["agent", "list", "--environment", "local", "--state", "working", "--json"], timeout.Token)
                .ConfigureAwait(false);
            if (workingExit != 0)
                return (OrcaActivity.Unknown, $"CLI exit {workingExit}", lastActivity);

            using var workingList = Parse(workingOutput);
            var workingResult = workingList.RootElement.GetProperty("result");
            var (hasWorking, combinedLastActivity) = ScanAgents(workingResult, lastActivity);
            if (hasWorking || workingResult.GetProperty("agents").GetArrayLength() > 0)
                return (OrcaActivity.Working, null, combinedLastActivity);
            return workingResult.GetProperty("truncated").GetBoolean()
                ? (OrcaActivity.Unknown, "lista truncada", combinedLastActivity)
                : (OrcaActivity.Idle, null, combinedLastActivity);
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            return (OrcaActivity.Unknown, Program.SafeError(error), null);
        }
    }

    private static (bool Working, DateTimeOffset? LastActivity) ScanAgents(
        JsonElement agentsResult, DateTimeOffset? currentMax)
    {
        bool working = false;
        DateTimeOffset? lastActivity = currentMax;
        foreach (var agent in agentsResult.GetProperty("agents").EnumerateArray())
        {
            if (agent.TryGetProperty("state", out var stateProp) &&
                stateProp.ValueKind == JsonValueKind.String &&
                string.Equals(stateProp.GetString(), "working", StringComparison.OrdinalIgnoreCase))
            {
                working = true;
            }
            if (agent.TryGetProperty("updatedAt", out var updatedProp) &&
                updatedProp.ValueKind == JsonValueKind.Number &&
                updatedProp.TryGetInt64(out var epochMs) &&
                epochMs > 0)
            {
                try
                {
                    var updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
                    if (lastActivity is null || updatedAt > lastActivity)
                        lastActivity = updatedAt;
                }
                catch (ArgumentOutOfRangeException)
                {
                }
            }
        }
        return (working, lastActivity);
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

    private static Task<(int ExitCode, string Output)> RunCli(string[] arguments, CancellationToken token) =>
        RunProcess(CliPath, arguments, token);

    internal static async Task<(int ExitCode, string Output)> RunProcess(
        string executablePath, string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(executablePath)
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
            return (process.ExitCode, await output.ConfigureAwait(false));
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); }
            catch { }
            throw;
        }
    }
}
