using System;

namespace OrcaPowerManager.Services;

public interface IUserActivityMonitor
{
    TimeSpan GetIdleDuration();
    bool IsUserIdle(TimeSpan threshold);
    bool IsGameOrProtectedProcessRunning();
}
