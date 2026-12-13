using System.Collections.Concurrent;
using System.Management;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Services;

/// <summary>
/// Снимок фермы из двух частей: структура (коллекции, приложения, серверы) читается с брокера
/// только по запросу — при входе в сервис и по кнопке; сеансы читаются напрямую с серверов RDSH через WTS API
/// при обращении к данным, если они старше CacheTtlSeconds. Своих таймеров у сервиса нет.
/// </summary>
public sealed partial class RdsBrokerService : IRdsBrokerService, IDisposable
{
    // Data older than this is not served as is: the request waits for a fresh read (bounded by RequestWaitLimit)
    private static readonly TimeSpan StaleWaitThreshold = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan RequestWaitLimit = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan HostSessionsTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HostSessionsCarryOver = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ForcedStructureMinInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Session1CQueryTimeout = TimeSpan.FromSeconds(6);

    private readonly ILogger<RdsBrokerService> _logger;
    private readonly RdsBrokerConfig _config;
    private readonly IActiveDirectoryAuthService _adService;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetime;

    private readonly object _gate = new();
    private Task _sessionsTask = Task.CompletedTask;
    private Task _sessionsReady = Task.CompletedTask;
    private Task _structureTask = Task.CompletedTask;
    private int _structureFailures;
    private DateTime _nextStructureAttemptUtc = DateTime.MinValue;
    private DateTime _lastStructureAttemptUtc = DateTime.MinValue;

    private long _lastFetchTicks;
    private volatile RdsSnapshot _cachedSnapshot = new();
    private volatile RdsSnapshot _structure = new();
    private volatile string? _structureError;
    private volatile bool _structureVerified;
    private bool _sessionsFromDisk;
    private volatile bool _databasesRefreshing;
    private volatile bool _invalidated;
    private int _hostsFailed;
    private readonly ErrorJournal _errors = new();

    private readonly string _diskCacheFilePath;
    private readonly ConcurrentDictionary<string, (List<WtsSessionInfo> Sessions, DateTime OkUtc)> _hostSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HostQueryRunner _hostQueries;
    private DateTime _lastSessionsAttemptUtc = DateTime.MinValue;
    private readonly ConcurrentDictionary<string, DateTime> _processAttempts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, (string DbName, DateTime UpdatedUtc)> _sessionProcessCache = new();

    public RdsBrokerService(
        IOptions<RdsBrokerConfig> config,
        IActiveDirectoryAuthService adService,
        ILogger<RdsBrokerService> logger)
        : this(config, adService, logger, Path.Combine(AppContext.BaseDirectory, "cache"))
    {
    }

    // Separate cache location lets regression tests exercise the real refresh entry points offline.
    internal RdsBrokerService(
        IOptions<RdsBrokerConfig> config,
        IActiveDirectoryAuthService adService,
        ILogger<RdsBrokerService> logger,
        string cacheDir)
    {
        _logger = logger;
        _config = config.Value;
        _hostQueries = new HostQueryRunner(_config.MaxConcurrentHostQueries,
            TimeSpan.FromSeconds(Math.Max(30, _config.HostFailureRetrySeconds)));
        _adService = adService;
        _lifetime = _lifetimeCts.Token;

        try { Directory.CreateDirectory(cacheDir); } catch { /* Ignore */ }
        _diskCacheFilePath = Path.Combine(cacheDir, "rds_snapshot_cache.json");

        LoadPersistentCacheFromDisk();
    }

    public void Dispose()
    {
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
    }

    // Read from request threads without locks, so the value is stored as atomic ticks
    private DateTime LastFetchUtc
    {
        get => new(Interlocked.Read(ref _lastFetchTicks), DateTimeKind.Utc);
        set => Interlocked.Exchange(ref _lastFetchTicks, value.Ticks);
    }

    public DateTime? LastRefreshUtc
    {
        get
        {
            long ticks = Interlocked.Read(ref _lastFetchTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    public RdsDashboardSnapshot GetDashboardSnapshot()
    {
        lock (_gate)
        {
            var snapshot = _cachedSnapshot;
            bool topologyChanged = _structureVerified && snapshot.StructureUtc != _structure.StructureUtc;
            bool due = !_config.ManualRefreshOnly &&
                (_invalidated || DateTime.UtcNow - LastFetchUtc >= TimeSpan.FromSeconds(Math.Max(5, _config.CacheTtlSeconds)));
            if (_config.EnableRemoteMonitoring && (LastRefreshUtc == null || topologyChanged || due))
                _ = StartOrJoinSessionsRefresh();

            return new RdsDashboardSnapshot(snapshot.Collections, snapshot.Sessions, GetStatusCore());
        }
    }

    public RdsDataStatus GetStatus()
    {
        lock (_gate) return GetStatusCore();
    }

    private RdsDataStatus GetStatusCore()
    {
        var structure = _structure;
        bool structureLoading = !_structureTask.IsCompleted || (!_structureVerified && !_sessionsReady.IsCompleted);
        return new RdsDataStatus(
            LastRefreshUtc,
            structure.StructureUtc,
            structure.StructureSource,
            _structureError,
            structure.Collections.SelectMany(c => c.Hosts).Select(HostAddress).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            Volatile.Read(ref _hostsFailed),
            // Still true while the sessions are being re-attributed to a structure that has just arrived
            structureLoading || !_sessionsTask.IsCompleted || _cachedSnapshot.StructureUtc != structure.StructureUtc,
            _errors.ActiveCount)
        {
            RemoteMonitoringEnabled = _config.EnableRemoteMonitoring,
            ManualRefreshOnly = _config.ManualRefreshOnly,
            StructureVerified = _structureVerified && _structureError == null,
            StructureLoading = structureLoading,
            SessionsRefreshing = !_sessionsReady.IsCompleted && _structureVerified,
            SessionsFromDisk = _sessionsFromDisk,
            DatabasesRefreshing = _databasesRefreshing
        };
    }

    public IReadOnlyList<ErrorJournalEntry> GetErrors() => _errors.Snapshot();

    private void LoadPersistentCacheFromDisk()
    {
        try
        {
            if (!File.Exists(_diskCacheFilePath)) return;

            var json = File.ReadAllText(_diskCacheFilePath);
            var loaded = JsonSerializer.Deserialize<RdsSnapshot>(json);
            if (loaded == null || loaded.Collections.Count == 0) return;

            _cachedSnapshot = loaded;
            _sessionsFromDisk = true;
            _structure = new RdsSnapshot
            {
                Collections = loaded.Collections,
                StructureUtc = loaded.StructureUtc,
                StructureSource = loaded.StructureSource
            };
            LastFetchUtc = File.GetLastWriteTimeUtc(_diskCacheFilePath);
            _logger.LogInformation("Persistent RDS cache loaded: {Pools} collections, {Sessions} sessions from {Time}",
                loaded.Collections.Count, loaded.Sessions.Count, LastFetchUtc);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load persistent RDS cache from disk");
        }
    }

    private async Task SavePersistentCacheToDiskAsync(RdsSnapshot snapshot, CancellationToken ct)
    {
        string tempPath = _diskCacheFilePath + ".tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(fs, snapshot, cancellationToken: ct).ConfigureAwait(false);
            }

            // Replace in one step so a crash mid-write never leaves a truncated cache file
            File.Move(tempPath, _diskCacheFilePath, overwrite: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save persistent RDS cache to disk");
        }
    }

    public Task InvalidateCacheAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // Keep the snapshot and its timestamp: readers still get the last known state
        // while the next read schedules a refresh regardless of the TTL
        _invalidated = true;
        return Task.CompletedTask;
    }

    public bool RequestStructureRefresh() => !StartOrJoinStructureRefresh(forced: true).IsCompleted;

    public bool TryRequestLoginRefresh(out string? reason)
    {
        reason = null;
        if (!_config.EnableRemoteMonitoring)
        {
            reason = "Удалённый мониторинг выключен в конфигурации";
            return false;
        }

        lock (_gate)
        {
            if (!Volatile.Read(ref _sessionsTask).IsCompleted || !Volatile.Read(ref _structureTask).IsCompleted)
            {
                reason = "Опрос фермы уже выполняется другой параллельной задачей";
                return false;
            }

            var threshold = TimeSpan.FromSeconds(Math.Max(30, _config.MinSessionRefreshSeconds));
            if (DateTime.UtcNow - _lastSessionsAttemptUtc < threshold)
            {
                reason = "Повторный опрос пока ограничен общим интервалом обновления";
                return false;
            }

            reason = "Запрошен свежий снимок при входе";
            _invalidated = true;
            _ = StartOrJoinStructureRefresh(forced: true);
            _ = StartOrJoinSessionsRefresh();
            return true;
        }
    }

    public async Task RefreshSessionsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_config.EnableRemoteMonitoring) return;
        await WaitBoundedAsync(QueueSessionsRefresh(), ct).ConfigureAwait(false);
    }

    public void RequestSessionsRefresh() => _ = QueueSessionsRefresh();

    private Task QueueSessionsRefresh()
    {
        if (!_config.EnableRemoteMonitoring) return Task.CompletedTask;
        _invalidated = true;
        return StartOrJoinSessionsRefresh();
    }

    public async Task<IReadOnlyList<RdsCollectionDto>> GetCollectionsAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var snapshot = await GetOrUpdateSnapshotAsync(forceRefresh, ct).ConfigureAwait(false);
        return snapshot.Collections;
    }

    public async Task<IReadOnlyList<RdsSessionDto>> GetSessionsAsync(
        string? filterUser = null,
        string? filterCollection = null,
        string? filterHost = null,
        CancellationToken ct = default)
    {
        var snapshot = await GetOrUpdateSnapshotAsync(false, ct).ConfigureAwait(false);
        var query = snapshot.Sessions.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(filterUser))
        {
            query = query.Where(s => s.UserName.Contains(filterUser, StringComparison.OrdinalIgnoreCase) ||
                                     s.FullUserName.Contains(filterUser, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filterCollection))
        {
            query = query.Where(s => s.PoolAlias.Equals(filterCollection, StringComparison.OrdinalIgnoreCase) ||
                                     s.PoolDisplayName.Contains(filterCollection, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(filterHost))
        {
            query = query.Where(s => s.HostFqdn.Contains(filterHost, StringComparison.OrdinalIgnoreCase) ||
                                     s.HostName.Contains(filterHost, StringComparison.OrdinalIgnoreCase));
        }

        return query.OrderBy(s => s.UserName).ToList();
    }

    public async Task<IReadOnlyList<RemoteAppDto>> GetRemoteAppsAsync(string? collectionAlias = null, CancellationToken ct = default)
    {
        var snapshot = await GetOrUpdateSnapshotAsync(false, ct).ConfigureAwait(false);
        var apps = snapshot.Collections.SelectMany(c => c.Apps).AsEnumerable();

        if (!string.IsNullOrWhiteSpace(collectionAlias))
        {
            apps = apps.Where(a => a.PoolAlias.Equals(collectionAlias, StringComparison.OrdinalIgnoreCase));
        }

        return apps.OrderBy(a => a.DisplayName).ToList();
    }

    public async Task<IReadOnlyList<SessionHostDto>> GetSessionHostsAsync(string? collectionAlias = null, CancellationToken ct = default)
    {
        var snapshot = await GetOrUpdateSnapshotAsync(false, ct).ConfigureAwait(false);
        var hosts = snapshot.Collections.SelectMany(c => c.Hosts).AsEnumerable();

        if (!string.IsNullOrWhiteSpace(collectionAlias))
        {
            hosts = hosts.Where(h => h.PoolAlias.Equals(collectionAlias, StringComparison.OrdinalIgnoreCase));
        }

        return hosts.OrderBy(h => h.Fqdn).ToList();
    }

    private async Task<RdsSnapshot> GetOrUpdateSnapshotAsync(bool forceRefresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_config.EnableRemoteMonitoring) return _cachedSnapshot;
        if (forceRefresh)
        {
            _ = StartOrJoinStructureRefresh(forced: true);
            _invalidated = true;
        }

        var snapshot = _cachedSnapshot;
        bool hasData = LastRefreshUtc != null;
        var age = DateTime.UtcNow - LastFetchUtc;

        if (!forceRefresh && hasData && !_invalidated && age.TotalSeconds < Math.Max(5, _config.CacheTtlSeconds))
        {
            return snapshot;
        }

        if (!forceRefresh && hasData && _config.ManualRefreshOnly)
        {
            return snapshot;
        }

        var refresh = StartOrJoinSessionsRefresh();

        // Recent data is served right away and refreshed behind the scenes; old data (e.g. after the page sat idle) is not
        if (!forceRefresh && hasData && age < StaleWaitThreshold)
        {
            return snapshot;
        }

        await WaitBoundedAsync(refresh, ct).ConfigureAwait(false);
        return _cachedSnapshot;
    }

    private async Task WaitBoundedAsync(Task refresh, CancellationToken ct)
    {
        try
        {
            await refresh.WaitAsync(RequestWaitLimit, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The refresh keeps running and publishes its result for the next request
            _logger.LogInformation("RDS refresh is still running after {Seconds}s; serving the last snapshot", RequestWaitLimit.TotalSeconds);
        }
    }

    private Task StartOrJoinSessionsRefresh()
    {
        lock (_gate)
        {
            if (!_config.EnableRemoteMonitoring) return Task.CompletedTask;
            if (!_sessionsTask.IsCompleted) return _sessionsReady;
            if (DateTime.UtcNow - _lastSessionsAttemptUtc < TimeSpan.FromSeconds(Math.Max(30, _config.MinSessionRefreshSeconds)))
                return _sessionsReady;
            _lastSessionsAttemptUtc = DateTime.UtcNow;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _sessionsReady = ready.Task;
            _sessionsTask = Task.Run(() => RunSessionsRefreshAsync(ready));
            return _sessionsReady;
        }
    }

    private async Task RunSessionsRefreshAsync(TaskCompletionSource ready)
    {
        try
        {
            // An invalidation/new structure requests a later pass, subject to the same minimum interval.
            // Never run a second immediate round of RPCs while handling repeated refresh clicks.
            _invalidated = false;
            var used = await RefreshSessionsCoreAsync(ready, _lifetime).ConfigureAwait(false);
            if (!ReferenceEquals(used, _structure)) _invalidated = true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "RDS sessions refresh failed");
        }
        finally
        {
            ready.TrySetResult();
        }
    }

    private Task StartOrJoinStructureRefresh(bool forced)
    {
        lock (_gate)
        {
            if (!_config.EnableRemoteMonitoring) return Task.CompletedTask;
            if (!_structureTask.IsCompleted) return _structureTask;

            var now = DateTime.UtcNow;
            var structure = _structure;
            bool scheduled = _config.StructureRefreshSeconds > 0 &&
                             (structure.StructureUtc == null || (now - structure.StructureUtc.Value).TotalSeconds >= _config.StructureRefreshSeconds);
            bool missing = !_structureVerified || structure.Collections.Count == 0;

            bool due = forced
                ? now - _lastStructureAttemptUtc >= ForcedStructureMinInterval && now >= _nextStructureAttemptUtc
                : (missing || scheduled) && now >= _nextStructureAttemptUtc;

            if (!due) return _structureTask;

            _lastStructureAttemptUtc = now;
            _structureTask = Task.Run(RunStructureRefreshAsync);
            return _structureTask;
        }
    }

    private async Task RunStructureRefreshAsync()
    {
        try
        {
            var (snapshot, source) = await FetchStructureAsync(_lifetime).ConfigureAwait(false);
            await ResolveAppGroupsAsync(snapshot, _lifetime).ConfigureAwait(false);

            bool empty = snapshot.Collections.Count == 0 || !snapshot.Collections.Any(c => c.Hosts.Count > 0);
            if (empty && _structure.Collections.Count > 0)
            {
                throw new InvalidOperationException("источник вернул пустой список коллекций или серверов, оставлена прошлая структура");
            }

            snapshot.StructureUtc = DateTime.UtcNow;
            snapshot.StructureSource = source;
            snapshot.Sessions = [];
            _errors.ResolveAllExcept(ErrorHints.AreaBroker, new HashSet<string>());
            if (snapshot.BrokerSessionsError.Length == 0)
                _errors.ResolveAllExcept(ErrorHints.AreaBrokerSessions, new HashSet<string>());
            else
                _errors.Report(ErrorHints.AreaBrokerSessions, StructureTarget(), snapshot.BrokerSessionsError);
            lock (_gate)
            {
                _structure = snapshot;
                _structureError = null;
                _structureVerified = true;
                _structureFailures = 0;
                _nextStructureAttemptUtc = DateTime.MinValue;
            }

            _logger.LogInformation("RDS structure refreshed from {Source}: {Pools} collections, {Hosts} hosts, {Apps} apps",
                source,
                snapshot.Collections.Count,
                snapshot.Collections.Sum(c => c.Hosts.Count),
                snapshot.Collections.Sum(c => c.Apps.Count));

            // Re-read sessions against the new host list
            _ = StartOrJoinSessionsRefresh();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TimeSpan delay;
            lock (_gate)
            {
                _structureFailures++;
                delay = TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, Math.Min(_structureFailures - 1, 6)), 600));
                _nextStructureAttemptUtc = DateTime.UtcNow + delay;
                _structureError = ex.Message;
            }

            _errors.Report(ErrorHints.AreaBroker, StructureTarget(), ex.Message);
            _logger.LogWarning(ex, "RDS structure refresh failed; automatic retry not earlier than in {Delay}", delay);
        }
    }

    private async Task<RdsSnapshot> RefreshSessionsCoreAsync(TaskCompletionSource ready, CancellationToken ct)
    {
        var structureTask = StartOrJoinStructureRefresh(forced: false);
        // A persisted cache is display-only until this process confirms the topology.
        if (!_structureVerified) await structureTask.WaitAsync(ct).ConfigureAwait(false);
        var structure = _structure;
        if (!_structureVerified)
            return structure;

        var hosts = structure.Collections
            .SelectMany(c => c.Hosts)
            .Select(HostAddress)
            .Where(InputValidation.IsValidHostName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var startedUtc = DateTime.UtcNow;
        var results = new ConcurrentDictionary<string, HostSessionsResult>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(hosts, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(_config.MaxConcurrentHostQueries, 1, 8), CancellationToken = ct }, async (host, token) =>
        {
            try
            {
                var list = await QueryHostSessionsAsync(host, token).ConfigureAwait(false);
                _hostSessions.AddOrUpdate(host, (list, startedUtc),
                    (_, previous) => previous.OkUtc > startedUtc ? previous : (list, startedUtc));
                results[host] = new HostSessionsResult(true, list);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_errors.TryReportHostQueryFailure(ErrorHints.AreaHost, host, ex, "сеансы не прочитаны: "))
                    _logger.LogWarning("Could not read sessions on host {Host}: {Error}", host, ErrorHints.Describe(ex));

                // A short outage must not hide users: keep the last good list for a few minutes
                bool recent = _hostSessions.TryGetValue(host, out var prev) && DateTime.UtcNow - prev.OkUtc <= HostSessionsCarryOver;
                results[host] = new HostSessionsResult(false, recent ? prev.Sessions : []);
            }
        }).ConfigureAwait(false);

        var known = new HashSet<string>(hosts, StringComparer.OrdinalIgnoreCase);
        foreach (var key in _hostSessions.Keys)
        {
            if (!known.Contains(key)) _hostSessions.TryRemove(key, out _);
        }

        var snapshot = ComposeSnapshot(structure, results, _config.Domain,
            useBrokerSessions: structure.StructureUtc is { } exported && DateTime.UtcNow - exported <= TimeSpan.FromMinutes(5));

        var readProcesses = _config.EnableProcessPolling && snapshot.Sessions.Count > 0;
        lock (_gate)
        {
            foreach (var host in hosts)
            {
                if (_hostSessions.TryGetValue(host, out var current) && current.OkUtc > startedUtc)
                    snapshot = ApplyHostSessions(snapshot, host, current.Sessions, _config.Domain);
            }
            var unavailable = UnavailableHosts(snapshot);
            Volatile.Write(ref _hostsFailed, unavailable.Count);
            _errors.ResolveAllExcept(ErrorHints.AreaHost, unavailable);
            if (hosts.Count > 0 && unavailable.Count == hosts.Count && snapshot.Sessions.Count == 0 && _cachedSnapshot.Sessions.Count > 0)
                return structure;

            if (readProcesses)
                snapshot.Sessions = RetainProcessMetadata(snapshot.Sessions, _cachedSnapshot.Sessions, DateTime.UtcNow);
            _databasesRefreshing = readProcesses;
            _cachedSnapshot = snapshot;
            _sessionsFromDisk = false;
            LastFetchUtc = DateTime.UtcNow;
        }
        if (readProcesses || _config.EnableHostMetricsPolling) ready.TrySetResult();

        try
        {
            if (readProcesses)
                await EnrichSessionsWithRunning1CProcessesAsync(snapshot.Sessions, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enrich sessions with running 1C processes");
        }
        finally
        {
            _databasesRefreshing = false;
        }

        try
        {
            if (_config.EnableHostMetricsPolling)
                await RefreshHostMetricsAsync(snapshot, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enrich hosts with uptime and disk usage");
        }

        lock (_gate)
        {
            snapshot = _cachedSnapshot;
            if (_config.EnableHostMetricsPolling)
            {
                snapshot = CopyWithSessions(snapshot, snapshot.Sessions);
                ApplyHostMetrics(snapshot, _hostMetricsCache, DateTime.UtcNow, HostMetricsRetention);
                _cachedSnapshot = snapshot;
            }
        }
        await SavePersistentCacheToDiskAsync(snapshot, ct).ConfigureAwait(false);

        _logger.LogDebug("RDS sessions refreshed: {Sessions} sessions on {Hosts} hosts ({Failed} unreachable)",
            snapshot.Sessions.Count, hosts.Count, _hostsFailed);

        return structure;
    }

    /// <summary>Живой список сеансов одного сервера; используется и для проверки перед действиями.</summary>
    public Task<List<WtsSessionInfo>> QueryHostSessionsAsync(string host, CancellationToken ct = default) =>
        RunHostQueryAsync($"wts:{host}", host, () => RemoteCredentials.Run(_config, () => WtsApi.EnumerateSessions(host)), HostSessionsTimeout, ct);

    public void PublishHostSessions(string host, List<WtsSessionInfo> sessions)
    {
        lock (_gate)
        {
            var addresses = _cachedSnapshot.Collections.SelectMany(c => c.Hosts)
                .Select(HostAddress).Distinct(StringComparer.OrdinalIgnoreCase);
            var matches = addresses.Where(address => address.Equals(host, StringComparison.OrdinalIgnoreCase) ||
                (!host.Contains('.') && address.Split('.')[0].Equals(host, StringComparison.OrdinalIgnoreCase))).ToArray();
            string address = matches.Length == 1 ? matches[0] : host;
            _hostSessions[address] = (sessions, DateTime.UtcNow);
            var snapshot = ApplyHostSessions(_cachedSnapshot, address, sessions, _config.Domain);
            if (ReferenceEquals(snapshot, _cachedSnapshot)) return;
            _cachedSnapshot = snapshot;
            Volatile.Write(ref _hostsFailed, UnavailableHosts(snapshot).Count);
            _errors.Resolve(ErrorHints.AreaHost, address);
        }
    }

    private static HashSet<string> UnavailableHosts(RdsSnapshot snapshot) =>
        snapshot.Collections.SelectMany(c => c.Hosts).Where(h => !h.IsOnline)
            .Select(HostAddress).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static RdsSnapshot ApplyHostSessions(RdsSnapshot snapshot, string host, List<WtsSessionInfo> sessions, string defaultDomain)
    {
        var previous = snapshot.Sessions.Where(s => s.HostFqdn.Equals(host, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(s => (s.Id, s.FullUserName), s => s);
        var updated = new List<RdsSessionDto>();
        var collections = new List<RdsCollectionDto>(snapshot.Collections.Count);
        bool assigned = false;
        foreach (var collection in snapshot.Collections)
        {
            var hosts = collection.Hosts.Select(entry =>
            {
                var address = HostAddress(entry);
                if (!address.Equals(host, StringComparison.OrdinalIgnoreCase)) return entry;
                bool first = !assigned;
                if (first)
                {
                    foreach (var session in sessions)
                    {
                        var dto = ToSessionDto(session, entry, address, collection, defaultDomain);
                        updated.Add(previous.TryGetValue((dto.Id, dto.FullUserName), out var prior)
                            ? dto with { InitialProgram = prior.InitialProgram, DatabaseName = prior.DatabaseName, DatabaseObservedUtc = prior.DatabaseObservedUtc, OneCProcessDetected = prior.OneCProcessDetected }
                            : dto);
                    }
                    assigned = true;
                }
                return entry with
                {
                    State = 3,
                    SessionSource = "wts",
                    ActiveSessionsCount = first ? updated.Count(s => s.State == WtsApi.StateActive) : 0,
                    DisconnectedSessionsCount = first ? updated.Count(s => s.State is WtsApi.StateDisconnected or 1) : 0
                };
            }).ToList();
            collections.Add(collection with
            {
                Hosts = hosts,
                ActiveSessionsCount = hosts.Sum(h => h.ActiveSessionsCount),
                DisconnectedSessionsCount = hosts.Sum(h => h.DisconnectedSessionsCount)
            });
        }

        return assigned ? new RdsSnapshot
        {
            Collections = collections,
            Sessions = snapshot.Sessions.Where(s => !s.HostFqdn.Equals(host, StringComparison.OrdinalIgnoreCase))
                .Concat(updated).OrderBy(s => s.UserName, StringComparer.OrdinalIgnoreCase).ToList(),
            StructureUtc = snapshot.StructureUtc,
            StructureSource = snapshot.StructureSource
        } : snapshot;
    }

    internal sealed record BrokerSession(string Host, string User, string Domain, int Id, string State);

    internal sealed record HostSessionsResult(bool Online, IReadOnlyList<WtsSessionInfo> Sessions);

    internal static RdsSnapshot ComposeSnapshot(
        RdsSnapshot structure,
        IReadOnlyDictionary<string, HostSessionsResult> results,
        string defaultDomain, bool useBrokerSessions = false)
    {
        var sessions = new List<RdsSessionDto>();
        var collections = new List<RdsCollectionDto>(structure.Collections.Count);
        var assignedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var col in structure.Collections)
        {
            var hosts = new List<SessionHostDto>(col.Hosts.Count);
            foreach (var host in col.Hosts)
            {
                string address = HostAddress(host);
                results.TryGetValue(address, out var result);

                // A host listed in two collections gets its sessions only once.
                string source = result?.Online == true ? "wts" : result?.Sessions.Count > 0 ? "cached" : "unread";
                var hostSessions = new List<RdsSessionDto>();
                if (assignedHosts.Add(address))
                {
                    if (result != null)
                        hostSessions.AddRange(result.Sessions.Select(s => ToSessionDto(s, host, address, col, defaultDomain) with { SessionSource = source }));

                    if (result?.Online != true && useBrokerSessions && structure.BrokerSessions is { } broker && broker.Contains(address))
                    {
                        source = "broker";
                        hostSessions = broker[address].Select(s => new RdsSessionDto
                        {
                            Id = StableGuid($"broker-session|{address}|{s.Id}|{s.Domain}|{s.User}"),
                            TargetId = host.Id,
                            HostFqdn = address,
                            PoolAlias = col.Alias,
                            PoolDisplayName = col.DisplayName,
                            UserName = s.User,
                            UserDomain = s.Domain,
                            SessionId = s.Id,
                            SessionSource = source,
                            State = s.State.ToUpperInvariant() switch
                            {
                                "STATE_ACTIVE" or "ACTIVE" => WtsApi.StateActive,
                                "STATE_DISCONNECTED" or "DISCONNECTED" => WtsApi.StateDisconnected,
                                _ => 255
                            }
                        }).ToList();
                    }
                }

                sessions.AddRange(hostSessions);
                hosts.Add(host with
                {
                    State = result?.Online == true ? (byte)3 : (byte)0,
                    SessionSource = source,
                    ActiveSessionsCount = hostSessions.Count(s => s.State == WtsApi.StateActive),
                    DisconnectedSessionsCount = hostSessions.Count(s => s.State is WtsApi.StateDisconnected or 1)
                });
            }

            collections.Add(col with
            {
                Hosts = hosts,
                ActiveSessionsCount = hosts.Sum(h => h.ActiveSessionsCount),
                DisconnectedSessionsCount = hosts.Sum(h => h.DisconnectedSessionsCount)
            });
        }

        return new RdsSnapshot
        {
            Collections = collections,
            Sessions = sessions.OrderBy(s => s.UserName, StringComparer.OrdinalIgnoreCase).ToList(),
            StructureUtc = structure.StructureUtc,
            StructureSource = structure.StructureSource
        };
    }

    private static RdsSessionDto ToSessionDto(WtsSessionInfo s, SessionHostDto host, string address, RdsCollectionDto col, string defaultDomain) => new()
    {
        Id = StableGuid($"session|{address}|{s.SessionId}|{s.LogonTimeUtc?.Ticks}"),
        TargetId = host.Id,
        SessionId = s.SessionId,
        UserName = s.UserName,
        UserDomain = string.IsNullOrEmpty(s.Domain) ? defaultDomain : s.Domain,
        HostFqdn = address,
        PoolAlias = col.Alias,
        PoolDisplayName = col.DisplayName,
        State = s.State,
        SessionSource = "wts",
        CreateTime = s.LogonTimeUtc?.ToLocalTime(),
        DisconnectTime = s.DisconnectTimeUtc?.ToLocalTime(),
        ClientName = s.ClientName,
        ClientIp = s.ClientIp
    };

    internal static Guid StableGuid(string key)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant()), hash);
        return new Guid(hash[..16]);
    }

    internal static int StableId(string key)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant()), hash);
        return BitConverter.ToInt32(hash) & 0x7FFFFFFF;
    }

    /// <summary>
    /// Limits actual blocking calls, including calls continuing after the caller timed out.
    /// </summary>
    private Task<T> RunHostQueryAsync<T>(string key, string host, Func<T> work, TimeSpan timeout, CancellationToken ct, bool isolateFailure = false, bool background = false) =>
        _hostQueries.RunAsync(key, host, work, timeout, ct, isolateFailure, background);

    private static Task<T> RunBlockingAsync<T>(Func<T> work, TimeSpan timeout, CancellationToken ct) =>
        BlockingCall.RunAsync(work, timeout, ct);

    private static Task<T> StartBlocking<T>(Func<T> work) => BlockingCall.Start(work);

    private async Task ResolveAppGroupsAsync(RdsSnapshot snapshot, CancellationToken ct)
    {
        // Groups come straight from the broker cmdlets; SDDL is only left by the direct database source
        var distinctSddls = snapshot.Collections
            .SelectMany(c => c.Apps)
            .Where(a => a.AllowedGroups.Count == 0 && !string.IsNullOrWhiteSpace(a.SecurityDescriptor))
            .Select(a => a.SecurityDescriptor)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (distinctSddls.Count == 0) return;

        var sddlMap = new ConcurrentDictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(distinctSddls, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (sddl, token) =>
        {
            try
            {
                sddlMap[sddl] = await _adService.ResolveSddlToGroupNamesAsync(sddl, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to resolve SDDL: {Sddl}", sddl);
                sddlMap[sddl] = [];
            }
        }).ConfigureAwait(false);

        foreach (var app in snapshot.Collections.SelectMany(c => c.Apps))
        {
            if (app.AllowedGroups.Count == 0 && !string.IsNullOrEmpty(app.SecurityDescriptor) && sddlMap.TryGetValue(app.SecurityDescriptor, out var groups))
            {
                app.AllowedGroups.AddRange(groups);
            }
        }
    }

    private async Task EnrichSessionsWithRunning1CProcessesAsync(List<RdsSessionDto> sessions, CancellationToken ct)
    {
        if (sessions.Count == 0) return;

        var sessionsByHost = sessions
            .Where(s => s.SessionSource == "wts" && s.SessionId > 0 && (s.State is WtsApi.StateActive or WtsApi.StateDisconnected))
            .GroupBy(s => s.HostFqdn, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, StringComparer.OrdinalIgnoreCase);

        PruneSessionProcessCache();
        await Parallel.ForEachAsync(sessionsByHost.Keys, new ParallelOptions
        {
            MaxDegreeOfParallelism = _hostQueries.BackgroundLimit,
            CancellationToken = ct
        }, async (host, token) =>
        {
            try
            {
                var now = DateTime.UtcNow;
                if (_processAttempts.TryGetValue(host, out var lastAttempt) &&
                    now - lastAttempt < TimeSpan.FromSeconds(Math.Max(60, _config.ProcessPollingTtlSeconds)))
                {
                    PublishProcessMetadata(sessionsByHost[host]);
                    return;
                }
                var processes = await RunHostQueryAsync($"1c:{host}", host, () => Query1CProcesses(host), Session1CQueryTimeout, token, isolateFailure: true, background: true).ConfigureAwait(false);
                _processAttempts[host] = now;
                _errors.Resolve(ErrorHints.AreaProcess, host);
                var bestBySession = processes
                    .Select(process =>
                    {
                        var database = Extract1CDatabaseOrV8i(process.CommandLine);
                        return (process.SessionId, Name: database.Length > 0 ? database : process.Name,
                            Rank: database.EndsWith(".v8i", StringComparison.OrdinalIgnoreCase) ? 2 : database.Length > 0 ? 1 : 0);
                    })
                    .GroupBy(process => process.SessionId)
                    .ToDictionary(group => group.Key, group => group.MaxBy(process => process.Rank).Name);
                foreach (var session in sessionsByHost[host])
                {
                    if (bestBySession.TryGetValue(session.SessionId, out var name) && name.Length > 0)
                    {
                        _sessionProcessCache[session.Id] = (name, DateTime.UtcNow);
                    }
                    else
                        _sessionProcessCache[session.Id] = ("", DateTime.UtcNow);
                }
                PublishProcessMetadata(sessionsByHost[host]);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (_errors.TryReportHostQueryFailure(ErrorHints.AreaProcess, host, ex))
                {
                    _processAttempts[host] = DateTime.UtcNow;
                    _logger.LogWarning("Could not query running 1C processes on RDSH host {Host}: {Error}", host, ErrorHints.Describe(ex));
                }
                PublishProcessMetadata(sessionsByHost[host]);
            }
        }).ConfigureAwait(false);
    }

    internal static List<RdsSessionDto> RetainProcessMetadata(
        IEnumerable<RdsSessionDto> current, IEnumerable<RdsSessionDto> previous, DateTime utcNow)
    {
        var known = previous
            .Where(s => s.CreateTime.HasValue && s.DatabaseName.Length > 0 &&
                s.DatabaseObservedUtc is { } observed && utcNow - observed <= TimeSpan.FromMinutes(10))
            .ToDictionary(s => (s.Id, s.FullUserName));

        return current.Select(s => s.CreateTime.HasValue && known.TryGetValue((s.Id, s.FullUserName), out var old)
            ? s with { InitialProgram = old.InitialProgram, DatabaseName = old.DatabaseName, DatabaseObservedUtc = old.DatabaseObservedUtc }
            : s).ToList();
    }

    private void PublishProcessMetadata(IEnumerable<RdsSessionDto> observed)
    {
        var updates = observed.Select(session => (Session: session, Metadata: _sessionProcessCache.GetValueOrDefault(session.Id)))
            .Where(entry => entry.Metadata.UpdatedUtc != default)
            .ToDictionary(entry => (entry.Session.Id, entry.Session.FullUserName), entry => entry.Metadata);

        if (updates.Count == 0) return;
        lock (_gate)
        {
            var current = _cachedSnapshot;
            var merged = current.Sessions.Select(session =>
            {
                if (!updates.TryGetValue((session.Id, session.FullUserName), out var update)) return session;
                bool hasDatabase = update.DbName.Length > 0 && !Is1CExecutable(update.DbName);
                return session with
                {
                    InitialProgram = update.DbName,
                    DatabaseName = hasDatabase ? update.DbName : "",
                    DatabaseObservedUtc = hasDatabase ? update.UpdatedUtc : null,
                    OneCProcessDetected = update.DbName.Length > 0
                };
            }).ToList();
            _cachedSnapshot = CopyWithSessions(current, merged);
        }
    }

    private static RdsSnapshot CopyWithSessions(RdsSnapshot snapshot, List<RdsSessionDto> sessions) => new()
    {
        Collections = snapshot.Collections,
        Sessions = sessions,
        StructureUtc = snapshot.StructureUtc,
        StructureSource = snapshot.StructureSource
    };

    private List<(int SessionId, string Name, string CommandLine)> Query1CProcesses(string host)
    {
        var scope = new ManagementScope($@"\\{host}\root\cimv2", CreateConnectionOptions(Session1CQueryTimeout));
        scope.Connect();

        var query = new SelectQuery("Win32_Process", "Name = '1cv8.exe' OR Name = '1cv8c.exe' OR Name = '1cv8s.exe' OR Name = '1cestart.exe'", ["SessionId", "Name", "CommandLine"]);
        var enumeration = new System.Management.EnumerationOptions { Timeout = Session1CQueryTimeout };
        using var searcher = new ManagementObjectSearcher(scope, query, enumeration);
        using var processes = searcher.Get();

        var result = new List<(int, string, string)>();
        foreach (ManagementBaseObject proc in processes)
        {
            using (proc)
            {
                int sid = (int)(uint)(proc["SessionId"] ?? 0u);
                if (sid <= 0) continue;
                result.Add((sid, proc["Name"]?.ToString() ?? "", proc["CommandLine"]?.ToString() ?? ""));
            }
        }

        return result;
    }

    private ConnectionOptions CreateConnectionOptions(TimeSpan timeout) => new()
    {
        Username = _config.QualifiedUsername,
        Password = _config.Password,
        Impersonation = ImpersonationLevel.Impersonate,
        Authentication = AuthenticationLevel.PacketPrivacy,
        Timeout = timeout
    };

    private static bool Is1CExecutable(string name) =>
        name.Equals("1cv8.exe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("1cv8c.exe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("1cv8s.exe", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("1cestart.exe", StringComparison.OrdinalIgnoreCase);

    private void PruneSessionProcessCache()
    {
        var threshold = DateTime.UtcNow.AddMinutes(-Math.Max(10, _config.ProcessPollingTtlSeconds / 60 + 1));
        foreach (var pair in _sessionProcessCache)
        {
            if (pair.Value.UpdatedUtc < threshold)
            {
                _sessionProcessCache.TryRemove(pair);
            }
        }
    }

    [GeneratedRegex(@"([a-zA-Z0-9_\-\.\u0400-\u04FF\s]+\.v8i)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex V8iFileRegex();

    [GeneratedRegex("""(?:^|\s)(?:"/(?<option>IBName|S|F|WS)\s*=?\s*(?<value>[^"]+)"|/(?<option>IBName|WS|S|F)\s*=?\s*(?:"(?<value>[^"]+)"|'(?<value>[^']+)'|(?<value>[^\s"']+)))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseOptionRegex();

    [GeneratedRegex("""\b(?<option>Ref|File|Ws)\s*=\s*(?:""(?<value>[^"]+)""|"(?<value>[^"]+)"|'(?<value>[^']+)'|(?<value>[^;"'\s]+))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionOptionRegex();

    private static string DatabasePathName(string value)
    {
        value = value.Trim().TrimEnd('\\', '/');
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            value = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/'));
        int separator = Math.Max(value.LastIndexOf('\\'), value.LastIndexOf('/'));
        return separator >= 0 ? value[(separator + 1)..].Trim() : "";
    }

    internal static string Extract1CDatabaseOrV8i(string cmdLine)
    {
        if (string.IsNullOrWhiteSpace(cmdLine)) return "";

        // 1. Check for *.v8i file
        var v8iMatch = V8iFileRegex().Match(cmdLine);
        if (v8iMatch.Success && !string.IsNullOrWhiteSpace(v8iMatch.Groups[1].Value))
        {
            string clean = v8iMatch.Groups[1].Value.Trim();
            int lastSlash = Math.Max(clean.LastIndexOf('\\'), clean.LastIndexOf('/'));
            if (lastSlash >= 0) clean = clean[(lastSlash + 1)..].Trim();
            int launcher = clean.LastIndexOf(".exe ", StringComparison.OrdinalIgnoreCase);
            return launcher >= 0 ? clean[(launcher + 5)..].Trim() : clean;
        }

        foreach (Match option in DatabaseOptionRegex().Matches(cmdLine))
        {
            string value = option.Groups["value"].Value.Trim();
            if (option.Groups["option"].Value.Equals("IBName", StringComparison.OrdinalIgnoreCase))
                return value;
            string name = DatabasePathName(value);
            if (name.Length > 0) return name;
        }

        foreach (Match option in ConnectionOptionRegex().Matches(cmdLine.Replace("\\\"", "\"", StringComparison.Ordinal)))
        {
            string value = option.Groups["value"].Value.Trim();
            if (option.Groups["option"].Value.Equals("Ref", StringComparison.OrdinalIgnoreCase))
                return value;
            string name = DatabasePathName(value);
            if (name.Length > 0) return name;
        }

        return "";
    }

    public sealed class RdsSnapshot
    {
        public List<RdsCollectionDto> Collections { get; set; } = [];
        public List<RdsSessionDto> Sessions { get; set; } = [];
        public DateTime? StructureUtc { get; set; }
        public string StructureSource { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore]
        internal ILookup<string, BrokerSession>? BrokerSessions { get; init; }
        [System.Text.Json.Serialization.JsonIgnore]
        internal string BrokerSessionsError { get; init; } = "";
    }
}
