using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OrcaPowerManager.Interop;
using OrcaPowerManager.Models;

namespace OrcaPowerManager.Services;

public class PowerManagerService : IPowerManagerService
{
    private readonly IOrcaCliClient _orcaClient;
    private readonly ITaskSchedulerService _schedulerService;
    private readonly IUserActivityMonitor _activityMonitor;

    public PowerManagerService(
        IOrcaCliClient orcaClient,
        ITaskSchedulerService schedulerService,
        IUserActivityMonitor activityMonitor)
    {
        _orcaClient = orcaClient;
        _schedulerService = schedulerService;
        _activityMonitor = activityMonitor;
    }

    public async Task<AutomationItem?> GetNextScheduledAutomationAsync()
    {
        var automations = await _orcaClient.GetAutomationsAsync();
        var now = DateTimeOffset.UtcNow;

        return automations
            .Where(a => a.Enabled && a.NextRunAt.HasValue && a.NextRunAt.Value > now)
            .OrderBy(a => a.NextRunAt!.Value)
            .FirstOrDefault();
    }

    public async Task<bool> PlanNextWakeAsync(TimeSpan preWakeLeadTime)
    {
        var nextAuto = await GetNextScheduledAutomationAsync();
        if (nextAuto == null || !nextAuto.NextRunAt.HasValue)
        {
            Logger.Log("[INFO] Nenhuma automação futura habilitada encontrada no Orca.");
            return false;
        }

        var wakeTime = nextAuto.NextRunAt.Value.Subtract(preWakeLeadTime);
        var now = DateTimeOffset.UtcNow;

        if (wakeTime <= now)
        {
            Logger.Log($"[AVISO] O horário de despertar ({wakeTime.ToLocalTime():HH:mm:ss}) já passou ou é iminente.");
            return false;
        }

        Logger.Log($"[INFO] Próxima automação: '{nextAuto.Name}' prevista para {nextAuto.NextRunAt.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}.");
        Logger.Log($"[INFO] Agendando despertar para: {wakeTime.ToLocalTime():yyyy-MM-dd HH:mm:ss} (-{preWakeLeadTime.TotalMinutes} min de margem).");

        return await _schedulerService.ScheduleWakeTaskAsync(wakeTime);
    }

    public async Task EnsureOverdueAutomationsTriggeredAsync()
    {
        try
        {
            var automations = await _orcaClient.GetAutomationsAsync();
            var now = DateTimeOffset.UtcNow;
            var overdue = automations
                .Where(a => a.Enabled &&
                            a.NextRunAt.HasValue &&
                            (now - a.NextRunAt.Value) >= TimeSpan.FromMinutes(2) &&
                            (now - a.NextRunAt.Value) < TimeSpan.FromHours(2))
                .ToList();

            if (!overdue.Any()) return;

            var recentRuns = await _orcaClient.GetRecentRunsAsync(10);

            foreach (var auto in overdue)
            {
                bool hasRecentRun = recentRuns.Any(r => string.Equals(r.AutomationId, auto.Id, StringComparison.Ordinal));
                if (!hasRecentRun)
                {
                    Logger.Log($"[RECUPERAÇÃO] Disparando automação atrasada: '{auto.Name}'...");
                    await _orcaClient.RunAutomationAsync(auto.Id);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Log($"[ERRO RECUPERAÇÃO] {ex.Message}");
        }
    }

    public async Task<bool> RunWakeCycleAsync(TimeSpan maxWaitWindow, TimeSpan checkInterval, CancellationToken cancellationToken)
    {
        Logger.Log($"[WAKE-CYCLE] Ciclo de despertar iniciado (janela máxima: {maxWaitWindow.TotalMinutes:F0} min).");
        var deadline = DateTimeOffset.UtcNow + maxWaitWindow;

        try
        {
            Kernel32.PreventSleep();
            await _orcaClient.EnsureOrcaOpenAsync();

            while (!cancellationToken.IsCancellationRequested)
            {
                await EnsureOverdueAutomationsTriggeredAsync();

                bool hasActiveWork = await _orcaClient.HasActiveAgentsOrWorkersAsync();
                var nextAuto = await GetNextScheduledAutomationAsync();
                bool hasImminentAutomation = nextAuto?.NextRunAt is DateTimeOffset nextRunAt &&
                                             (nextRunAt - DateTimeOffset.UtcNow) <= TimeSpan.FromMinutes(5);

                if (!hasActiveWork && !hasImminentAutomation)
                {
                    break;
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    Logger.Log("[WAKE-CYCLE] Janela máxima de espera atingida. Encerrando ciclo.");
                    break;
                }

                await Task.Delay(checkInterval, cancellationToken);
            }

            await PlanNextWakeAsync(TimeSpan.FromMinutes(3));
            Logger.Log("[WAKE-CYCLE] Ciclo concluído. Encerrando processo para gerenciamento nativo do Windows.");
            return true;
        }
        catch (OperationCanceledException)
        {
            Logger.Log("[WAKE-CYCLE] Operação cancelada.");
            return false;
        }
        finally
        {
            Kernel32.AllowSleep();
        }
    }

    public async Task<bool> WaitAndHibernateAsync(TimeSpan userIdleThreshold, TimeSpan checkInterval, CancellationToken cancellationToken)
    {
        Logger.Log($"[WATCHDOG INICIADO] Sentinela contínua ativa. Ociosidade exigida: {userIdleThreshold.TotalMinutes} min.");

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // 1. Garantir que automações atrasadas sejam disparadas
                await EnsureOverdueAutomationsTriggeredAsync();

                // 2. Checar se o usuário está usando ativamente o computador (mouse/teclado)
                var idleTime = _activityMonitor.GetIdleDuration();
                if (idleTime < userIdleThreshold)
                {
                    Logger.Log($"[USUÁRIO ATIVO] Usuário em atividade (ocioso há {idleTime.TotalMinutes:F1} min / exigido para hibernar: {userIdleThreshold.TotalMinutes} min).");
                    await Task.Delay(checkInterval, cancellationToken);
                    continue;
                }

                // 3. Checar se há jogos ou processos protegidos rodando
                if (_activityMonitor.IsGameOrProtectedProcessRunning())
                {
                    Logger.Log("[BLOQUEIO] Jogo ou processo protegido em execução (ex: Valorant/Vanguard). Hibernação adiada.");
                    await Task.Delay(checkInterval, cancellationToken);
                    continue;
                }

                // 4. Checar se há automações ou workers do Orca em execução
                bool hasActiveOrcaWork = await _orcaClient.HasActiveAgentsOrWorkersAsync();
                if (hasActiveOrcaWork)
                {
                    Kernel32.PreventSleep();
                    Logger.Log("[OCUPADO] Automação do Orca em andamento. Mantendo PC acordado...");
                    await Task.Delay(checkInterval, cancellationToken);
                    continue;
                }

                Kernel32.AllowSleep();

                // 5. Verificar a próxima automação futura
                var nextAuto = await GetNextScheduledAutomationAsync();
                if (nextAuto != null && nextAuto.NextRunAt.HasValue)
                {
                    var timeUntilNext = nextAuto.NextRunAt.Value - DateTimeOffset.UtcNow;
                    // Se faltar menos de 5 minutos para a próxima automação, não vale a pena hibernar
                    if (timeUntilNext <= TimeSpan.FromMinutes(5))
                    {
                        Logger.Log($"[AGUARDANDO AUTOMAÇÃO] Próxima tarefa '{nextAuto.Name}' roda em {timeUntilNext.TotalMinutes:F1} min. Mantendo acordado.");
                        await Task.Delay(checkInterval, cancellationToken);
                        continue;
                    }
                }

                return false;
            }
        }
        catch (OperationCanceledException)
        {
            Logger.Log("[WATCHDOG PARADO] Operação cancelada.");
            return false;
        }
        finally
        {
            Kernel32.AllowSleep();
        }

        return false;
    }

    public void ExecuteHibernate()
    {
        throw new NotSupportedException("Use --monitor para liberar o gerenciamento de energia ao Windows.");
    }
}
