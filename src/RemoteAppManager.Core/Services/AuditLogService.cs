using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Services;

public sealed class AuditLogService : IAuditLogService
{
    private readonly ILogger<AuditLogService> _logger;
    private readonly AuditLogConfig _config;
    private readonly string _fullLogPath;
    private readonly SemaphoreSlim _fileLock = new(1, 1);

    public AuditLogService(IOptions<AuditLogConfig> config, ILogger<AuditLogService> logger)
    {
        _logger = logger;
        _config = config.Value;
        _fullLogPath = Path.IsPathRooted(_config.LogFilePath)
            ? _config.LogFilePath
            : Path.Combine(AppContext.BaseDirectory, _config.LogFilePath);

        string? dir = Path.GetDirectoryName(_fullLogPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    public async Task LogActionAsync(
        string action,
        string target,
        string actor,
        bool success,
        string message,
        IEnumerable<string>? details = null,
        CancellationToken ct = default)
    {
        var entry = new ActionResultDto
        {
            Action = action,
            Target = target,
            Actor = string.IsNullOrWhiteSpace(actor) ? "Anonymous" : actor,
            Success = success,
            Message = message,
            Timestamp = DateTime.UtcNow,
            Details = details?.ToList() ?? []
        };

        string jsonLine = JsonSerializer.Serialize(entry) + Environment.NewLine;

        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(_fullLogPath, jsonLine, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write audit log entry to {Path}", _fullLogPath);
        }
        finally
        {
            _fileLock.Release();
        }

        if (success)
        {
            _logger.LogInformation("[AUDIT] {Action} on {Target} by {Actor}: {Message}", action, target, actor, message);
        }
        else
        {
            _logger.LogWarning("[AUDIT FAILED] {Action} on {Target} by {Actor}: {Message}", action, target, actor, message);
        }
    }

    public async Task<IReadOnlyList<ActionResultDto>> GetRecentLogsAsync(int count = 100, CancellationToken ct = default)
    {
        if (!File.Exists(_fullLogPath))
        {
            return [];
        }

        var results = new List<ActionResultDto>();
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var lines = await File.ReadAllLinesAsync(_fullLogPath, ct).ConfigureAwait(false);
            for (int i = lines.Length - 1; i >= 0 && results.Count < count; i--)
            {
                string line = lines[i].Trim();
                if (string.IsNullOrEmpty(line)) continue;

                try
                {
                    var item = JsonSerializer.Deserialize<ActionResultDto>(line);
                    if (item != null)
                    {
                        results.Add(item);
                    }
                }
                catch
                {
                    // Skip corrupt line
                }
            }
        }
        finally
        {
            _fileLock.Release();
        }

        return results;
    }
}
