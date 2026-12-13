namespace RemoteAppManager.Core.Models;

public record RdsCollectionDto
{
    public int Id { get; init; }
    public string Alias { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string Description { get; init; } = "";
    public byte Type { get; init; }
    public List<RemoteAppDto> Apps { get; init; } = [];
    public List<SessionHostDto> Hosts { get; init; } = [];
    public List<string> UserGroups { get; init; } = [];
    public int ActiveSessionsCount { get; init; }
    public int DisconnectedSessionsCount { get; init; }
    public int TotalSessionsCount => ActiveSessionsCount + DisconnectedSessionsCount;
}

public record RemoteAppDto
{
    public Guid Id { get; init; }
    public int PoolId { get; init; }
    public string PoolAlias { get; init; } = "";
    public string PoolDisplayName { get; init; } = "";
    public string Alias { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string ApplicationPath { get; init; } = "";
    public string VirtualPath { get; init; } = "";
    public string ReqdCmdLine { get; init; } = "";
    public bool IsVisibleInWebAccess { get; init; }
    public string Folder { get; init; } = "";
    public string SecurityDescriptor { get; init; } = "";
    public List<string> AllowedGroups { get; init; } = [];
}

public record SessionHostDto
{
    public Guid Id { get; init; }
    public int PoolId { get; init; }
    public string PoolAlias { get; init; } = "";
    public string Name { get; init; } = "";
    public string Fqdn { get; init; } = "";
    public string Netbios { get; init; } = "";
    public byte State { get; init; }
    public int ActiveSessionsCount { get; init; }
    public int DisconnectedSessionsCount { get; init; }
    public int TotalSessionsCount => ActiveSessionsCount + DisconnectedSessionsCount;
    public string SessionSource { get; init; } = "";
    public bool IsOnline => State == 3; // 3 = Available / Running
    public DateTime? LastBootUtc { get; init; }
    public List<HostDiskDto> Disks { get; init; } = [];
}

public record HostDiskDto
{
    public string Name { get; init; } = "";
    public long SizeBytes { get; init; }
    public long FreeBytes { get; init; }
    public long UsedBytes => Math.Clamp(SizeBytes - FreeBytes, 0, Math.Max(0, SizeBytes));
    public double UsedPercent => SizeBytes > 0 ? Math.Round(100.0 * UsedBytes / SizeBytes, 1) : 0;
}

public record RdsSessionDto
{
    public Guid Id { get; init; }
    public Guid TargetId { get; init; }
    public int SessionId { get; init; }
    public string UserName { get; init; } = "";
    public string UserDomain { get; init; } = "";
    public string FullUserName => string.IsNullOrEmpty(UserDomain) ? UserName : $"{UserDomain}\\{UserName}";
    public string HostFqdn { get; init; } = "";
    public string HostName => HostFqdn.Split('.')[0];
    public string PoolAlias { get; init; } = "";
    public string PoolDisplayName { get; init; } = "";
    public byte State { get; init; } // 0 = Active, 1 = Connected, 2 = ConnectQuery, 3 = Shadow, 4 = Disconnected, ...
    public string StateLabel => State == 0 ? "Активный" : (State == 4 || State == 1 ? "Отключен" : $"Код {State}");
    public bool IsActive => State == 0;
    public DateTime? CreateTime { get; init; }
    public DateTime? DisconnectTime { get; init; }
    public string InitialProgram { get; init; } = "";
    public string DatabaseName { get; init; } = "";
    public DateTime? DatabaseObservedUtc { get; init; }
    public bool? OneCProcessDetected { get; init; }
    public string SessionSource { get; init; } = "";
    public string ClientName { get; init; } = "";
    public string ClientIp { get; init; } = "";
}

public record UserProfileDto
{
    public string LocalPath { get; init; } = "";
    public string UserName { get; init; } = "";
    public string HostFqdn { get; init; } = "";
    public bool Loaded { get; init; }
    public DateTime? LastUseTime { get; init; }
    public long? EstimatedSizeBytes { get; init; }
}

public record UserActionRequest
{
    public string TargetHost { get; init; } = "";
    public string UserName { get; init; } = "";
    public int? SessionId { get; init; }
    public bool ForceLogoffFirst { get; init; } = true;
}

public record RestartHostRequest
{
    public string TargetHost { get; init; } = "";
    public string Password { get; init; } = "";
    public string? Reason { get; init; }
}

public record ActionResultDto
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public string Action { get; init; } = "";
    public string Target { get; init; } = "";
    public string Actor { get; init; } = "";
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
    public List<string> Details { get; init; } = [];
}

public record AuthUserDto
{
    public string Username { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public bool IsAdmin { get; init; }
    public List<string> Roles { get; init; } = [];
    public string Token { get; init; } = "";
}

public record LoginRequest
{
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
}

/// <summary>Свежесть данных: сеансы (с серверов) и структура фермы (с брокера) обновляются раздельно.</summary>
public sealed record RdsDashboardSnapshot(
    IReadOnlyList<RdsCollectionDto> Collections,
    IReadOnlyList<RdsSessionDto> Sessions,
    RdsDataStatus Status);

public sealed record RdsDataStatus(
    DateTime? SessionsUtc,
    DateTime? StructureUtc,
    string StructureSource,
    string? StructureError,
    int HostsTotal,
    int HostsFailed,
    bool StructureRefreshing,
    int ActiveErrors)
{
    /// <summary>False: мониторинг отдаёт сохранённый снимок без удалённых опросов.</summary>
    public bool RemoteMonitoringEnabled { get; init; } = true;
    public bool ManualRefreshOnly { get; init; } = true;
    public bool StructureVerified { get; init; }
    public bool StructureLoading { get; init; }
    public bool SessionsRefreshing { get; init; }
    public bool SessionsFromDisk { get; init; }
    public bool DatabasesRefreshing { get; init; }
}

/// <summary>Запись журнала ошибок: одна на источник и цель; ResolvedUtc — когда источник снова ответил.</summary>
public sealed record ErrorJournalEntry(
    string Area,
    string Target,
    string Message,
    string Hint,
    DateTime FirstUtc,
    DateTime LastUtc,
    int Count,
    DateTime? ResolvedUtc);
