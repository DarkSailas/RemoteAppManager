namespace RemoteAppManager.Core.Helpers;

/// <summary>
/// Ограничивает реально выполняющиеся блокирующие запросы. Таймаут/отмена ожидания
/// не освобождают слот: это происходит только после завершения исходного вызова.
/// </summary>
internal sealed class HostQueryRunner(int maxConcurrency, TimeSpan retryDelay, TimeProvider? timeProvider = null)
{
    internal static HostQueryRunner Administrative { get; } = new(2, TimeSpan.FromMinutes(1));

    private sealed record RunningQuery(string Host, string FailureKey, bool Background, long StartedAt, Task Task);

    private readonly object _gate = new();
    private readonly int _limit = Math.Clamp(maxConcurrency, 1, 8);
    private readonly TimeSpan _retryDelay = retryDelay < TimeSpan.Zero ? TimeSpan.Zero : retryDelay;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, RunningQuery> _running = new(StringComparer.OrdinalIgnoreCase);
    internal int BackgroundLimit => Math.Max(1, _limit - 1);
    private readonly Dictionary<string, DateTimeOffset> _retryAfter = new(StringComparer.OrdinalIgnoreCase);

    public async Task<T> RunAsync<T>(string key, string host, Func<T> work, TimeSpan timeout, CancellationToken ct, bool isolateFailure = false, bool background = false)
    {
        string hostFailureKey = background ? $"wmi:{host}" : host;
        string failureKey = isolateFailure ? key : hostFailureKey;
        ct.ThrowIfCancellationRequested();
        Task<T> task;
        lock (_gate)
        {
            // A completion continuation may be waiting for this lock: reclaim its slot here too.
            foreach (var entry in _running.Where(p => p.Value.Task.IsCompleted).ToArray())
                Complete(entry.Key, entry.Value.FailureKey, entry.Value.Task);

            if (_running.TryGetValue(key, out var existing))
            {
                task = (Task<T>)existing.Task;
            }
            else
            {
                var now = _clock.GetUtcNow();
                var retryAt = _retryAfter.GetValueOrDefault(hostFailureKey);
                var operationRetryAt = _retryAfter.GetValueOrDefault(failureKey);
                if (operationRetryAt > retryAt) retryAt = operationRetryAt;
                if (retryAt > now)
                    throw new HostQueryCooldownException(host, retryAt);
                var sameHost = _running.FirstOrDefault(entry => entry.Value.Background == background &&
                    StringComparer.OrdinalIgnoreCase.Equals(entry.Value.Host, host));
                if (sameHost.Value is not null)
                    throw new HostQuerySkippedException("Предыдущий запрос к серверу ещё выполняется", DescribeRunning([sameHost]));

                if (_running.Count >= _limit)
                    throw new HostQuerySkippedException("Лимит выполняющихся запросов исчерпан", DescribeRunning(_running));

                if (background && _running.Count(entry => entry.Value.Background) >= BackgroundLimit)
                    throw new HostQuerySkippedException("Лимит выполняющихся запросов исчерпан",
                        DescribeRunning(_running.Where(entry => entry.Value.Background)));

                ct.ThrowIfCancellationRequested();
                var startedAt = _clock.GetTimestamp();
                task = BlockingCall.Start(work);
                _running.Add(key, new RunningQuery(host, failureKey, background, startedAt, task));
                _ = task.ContinueWith(t =>
                {
                    lock (_gate) Complete(key, failureKey, t);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        try
        {
            return await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            lock (_gate) _retryAfter[failureKey] = _clock.GetUtcNow() + _retryDelay;
            throw;
        }
    }

    private string DescribeRunning(IEnumerable<KeyValuePair<string, RunningQuery>> queries)
    {
        var now = _clock.GetTimestamp();
        return string.Join(", ", queries.Select(query =>
            $"{(query.Key.EndsWith($":{query.Value.Host}", StringComparison.OrdinalIgnoreCase) ? query.Key : query.Value.Host)} " +
            $"({_clock.GetElapsedTime(query.Value.StartedAt, now).TotalSeconds:F1} с)"));
    }

    // Called only under _gate; both a caller and the completion continuation may reach here.
    private void Complete(string key, string failureKey, Task task)
    {
        if (!_running.TryGetValue(key, out var current) || !ReferenceEquals(current.Task, task)) return;
        _running.Remove(key);
        if (task.IsFaulted)
        {
            _ = task.Exception;
            _retryAfter[failureKey] = _clock.GetUtcNow() + _retryDelay;
        }
        foreach (var expired in _retryAfter.Where(p => p.Value <= _clock.GetUtcNow()).Select(p => p.Key).ToArray())
            _retryAfter.Remove(expired);
    }
}

internal sealed class HostQuerySkippedException(string reason, string running)
    : InvalidOperationException($"{reason}; новый запрос не запущен. Выполняются: {running}");

internal sealed class HostQueryCooldownException(string host, DateTimeOffset retryAt)
    : InvalidOperationException($"Опрос {host} приостановлен после ошибки/таймаута до {retryAt:O}");
