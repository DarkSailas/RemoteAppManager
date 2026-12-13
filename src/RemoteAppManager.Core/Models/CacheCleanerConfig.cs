namespace RemoteAppManager.Core.Models;

public sealed class CacheCleanerConfig
{
    public List<string> RelativePaths { get; set; } =
    [
        @"AppData\Local\1C\1cv8",
        @"AppData\Local\1C\1Cv82",
        @"AppData\Roaming\1C\1cv8",
        @"AppData\Roaming\1C\1Cv82"
    ];

    public string GuidPattern { get; set; } = @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$";
    public bool DeleteTemporaryV8Files { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 60;
}

public sealed class AuditLogConfig
{
    public string LogFilePath { get; set; } = "logs/audit.jsonl";
    public int RetentionDays { get; set; } = 60;
}
