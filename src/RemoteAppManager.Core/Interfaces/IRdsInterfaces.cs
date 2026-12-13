using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Interfaces;

public interface IRdsBrokerService
{
    Task<IReadOnlyList<RdsCollectionDto>> GetCollectionsAsync(bool forceRefresh = false, CancellationToken ct = default);
    Task<IReadOnlyList<RdsSessionDto>> GetSessionsAsync(string? filterUser = null, string? filterCollection = null, string? filterHost = null, CancellationToken ct = default);
    Task<IReadOnlyList<RemoteAppDto>> GetRemoteAppsAsync(string? collectionAlias = null, CancellationToken ct = default);
    Task<IReadOnlyList<SessionHostDto>> GetSessionHostsAsync(string? collectionAlias = null, CancellationToken ct = default);
    Task InvalidateCacheAsync(CancellationToken ct = default);
    DateTime? LastRefreshUtc { get; }

    /// <summary>Свежесть сеансов и структуры фермы, последняя ошибка чтения с брокера.</summary>
    RdsDataStatus GetStatus();
    RdsDashboardSnapshot GetDashboardSnapshot();
    void RequestSessionsRefresh();

    /// <summary>Журнал ошибок источников данных: открытые сверху, решённые хранятся сутки.</summary>
    IReadOnlyList<ErrorJournalEntry> GetErrors();

    /// <summary>Запускает чтение структуры с брокера не чаще раза в 30 с; true — чтение идёт.</summary>
    bool RequestStructureRefresh();

    /// <summary>Запускает обновление при входе с учётом общего интервала и уже выполняющихся запросов.</summary>
    bool TryRequestLoginRefresh(out string? reason);

    /// <summary>Перечитывает сеансы с серверов и ждёт результат (не дольше 25 с).</summary>
    Task RefreshSessionsAsync(CancellationToken ct = default);

    void PublishHostSessions(string host, List<WtsSessionInfo> sessions);

    /// <summary>Сеансы одного сервера напрямую через WTS API, без кэша.</summary>
    Task<List<WtsSessionInfo>> QueryHostSessionsAsync(string host, CancellationToken ct = default);
}

public interface ISessionManagerService
{
    Task<ActionResultDto> LogoffSessionAsync(string host, int sessionId, string? userName, string actor, CancellationToken ct = default);
    Task<ActionResultDto> DeleteUserProfileAsync(string host, string userName, bool forceLogoffFirst, string actor, CancellationToken ct = default);
    Task<IReadOnlyList<UserProfileDto>> GetUserProfilesAsync(string host, CancellationToken ct = default);
    Task<ActionResultDto> RestartHostAsync(string host, string actor, string? reason = null, CancellationToken ct = default);
}

public interface IOneSCacheCleanerService
{
    Task<ActionResultDto> Clear1CCacheAsync(string host, string userName, string actor, CancellationToken ct = default);
}

public interface IActiveDirectoryAuthService
{
    Task<AuthUserDto?> AuthenticateAsync(string username, string password, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ResolveSddlToGroupNamesAsync(string sddl, CancellationToken ct = default);
}

public interface IAuditLogService
{
    Task LogActionAsync(string action, string target, string actor, bool success, string message, IEnumerable<string>? details = null, CancellationToken ct = default);
    Task<IReadOnlyList<ActionResultDto>> GetRecentLogsAsync(int count = 100, CancellationToken ct = default);
}
