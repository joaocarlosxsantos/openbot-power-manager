using System;
using System.Threading.Tasks;

namespace OrcaPowerManager.Services;

public interface ITaskSchedulerService
{
    Task<bool> ScheduleWakeTaskAsync(DateTimeOffset wakeTime, string taskName = "OrcaPowerManagerWake");
    Task<bool> RemoveWakeTaskAsync(string taskName = "OrcaPowerManagerWake");
    Task<bool> HasWakeTaskAsync(string taskName = "OrcaPowerManagerWake");
}
