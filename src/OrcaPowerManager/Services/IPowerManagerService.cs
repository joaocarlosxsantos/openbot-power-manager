using System;
using System.Threading;
using System.Threading.Tasks;
using OrcaPowerManager.Models;

namespace OrcaPowerManager.Services;

public interface IPowerManagerService
{
    Task<AutomationItem?> GetNextScheduledAutomationAsync();
    Task<bool> PlanNextWakeAsync(TimeSpan preWakeLeadTime);
    Task<bool> RunWakeCycleAsync(TimeSpan maxWaitWindow, TimeSpan checkInterval, CancellationToken cancellationToken);
    Task<bool> WaitAndHibernateAsync(TimeSpan userIdleThreshold, TimeSpan checkInterval, CancellationToken cancellationToken);
    void ExecuteHibernate();
}
