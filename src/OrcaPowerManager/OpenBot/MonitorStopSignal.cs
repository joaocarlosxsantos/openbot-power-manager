using System;
using System.Threading;
using System.Threading.Tasks;

namespace OrcaPowerManager.OpenBot;

internal sealed class MonitorStopSignal : IDisposable
{
    internal const string RequestName = "Local\\OrcaPowerManagerOpenBotStop";
    internal const string AcknowledgedName = "Local\\OrcaPowerManagerOpenBotStopped";
    internal const string ResumeName = "Local\\OrcaPowerManagerOpenBotResume";
    internal const string ResumedName = "Local\\OrcaPowerManagerOpenBotResumed";
    internal const string CompleteName = "Local\\OrcaPowerManagerOpenBotComplete";
    internal const string ShutdownCompleteName = "Local\\OrcaPowerManagerOpenBotShutdownComplete";

    private readonly EventWaitHandle _request;
    private readonly EventWaitHandle _acknowledged;
    private readonly EventWaitHandle _resume;
    private readonly EventWaitHandle _resumed;
    private readonly EventWaitHandle _complete;
    private readonly EventWaitHandle _shutdownComplete;
    private int _stopPending;

    public MonitorStopSignal(string requestName = RequestName, string acknowledgedName = AcknowledgedName,
        string resumeName = ResumeName, string resumedName = ResumedName, string completeName = CompleteName,
        string shutdownCompleteName = ShutdownCompleteName)
    {
        _request = new EventWaitHandle(false, EventResetMode.AutoReset, requestName);
        _acknowledged = new EventWaitHandle(false, EventResetMode.ManualReset, acknowledgedName);
        _resume = new EventWaitHandle(false, EventResetMode.AutoReset, resumeName);
        _resumed = new EventWaitHandle(false, EventResetMode.ManualReset, resumedName);
        _complete = new EventWaitHandle(false, EventResetMode.AutoReset, completeName);
        _shutdownComplete = new EventWaitHandle(false, EventResetMode.ManualReset, shutdownCompleteName);
        _acknowledged.Reset();
        _resumed.Reset();
        _shutdownComplete.Reset();
    }

    public bool IsRequested => Interlocked.Exchange(ref _stopPending, 0) == 1 || _request.WaitOne(0);

    public async Task WaitForStopAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _stopPending) == 1)
            return;
        if (_request.WaitOne(0))
        {
            Volatile.Write(ref _stopPending, 1);
            return;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(
            _request,
            (_, timedOut) =>
            {
                if (!timedOut)
                    Volatile.Write(ref _stopPending, 1);
                tcs.TrySetResult();
            },
            null,
            timeout,
            executeOnlyOnce: true);

        try
        {
            using var cancel = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            registration.Unregister(null);
        }
    }

    public void AcknowledgeStopRequest() => _acknowledged.Set();

    public bool WaitForCompleteOrResume()
    {
        return WaitHandle.WaitAny([_resume, _complete]) == 1;
    }

    public void AcknowledgeResume() => _resumed.Set();
    public void AcknowledgeShutdownComplete() => _shutdownComplete.Set();

    public static bool RequestStop(string requestName, string acknowledgedName, TimeSpan timeout)
    {
        EventWaitHandle request;
        try { request = EventWaitHandle.OpenExisting(requestName); }
        catch (WaitHandleCannotBeOpenedException) { return false; }
        using (request)
        using (var acknowledged = EventWaitHandle.OpenExisting(acknowledgedName))
        {
            request.Set();
            return acknowledged.WaitOne(timeout);
        }
    }

    public void Dispose()
    {
        _request.Dispose();
        _acknowledged.Dispose();
        _resume.Dispose();
        _resumed.Dispose();
        _complete.Dispose();
        _shutdownComplete.Dispose();
    }
}
