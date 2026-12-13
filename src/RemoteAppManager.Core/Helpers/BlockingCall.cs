namespace RemoteAppManager.Core.Helpers;

/// <summary>
/// Блокирующие RPC/WMI-вызовы на собственном потоке с ограничением по времени:
/// зависший сервер занимает один поток, а не поток пула.
/// </summary>
public static class BlockingCall
{
    public static Task<T> Start<T>(Func<T> work)
    {
        var task = Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // A call abandoned after a timeout must not surface later as an unobserved exception
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    public static async Task<T> RunAsync<T>(Func<T> work, TimeSpan timeout, CancellationToken ct) =>
        await Start(work).WaitAsync(timeout, ct).ConfigureAwait(false);
}
