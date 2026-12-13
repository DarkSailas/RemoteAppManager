using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Web.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class CollectionsController : ControllerBase
{
    private static readonly Assembly WebAssembly = typeof(CollectionsController).Assembly;
    private static readonly string WebVersion = "v" + WebAssembly.GetName().Version!.ToString(3);
    private static readonly string? BuildDate = WebAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(attribute => attribute.Key == "BuildDate")?.Value;

    private readonly IRdsBrokerService _brokerService;
    private readonly RdsBrokerConfig _brokerConfig;
    private readonly IConfiguration _configuration;
    private readonly IAuditLogService _auditLog;
    private readonly ILogger<CollectionsController> _logger;

    public CollectionsController(
        IRdsBrokerService brokerService,
        IOptions<RdsBrokerConfig> brokerConfig,
        IConfiguration configuration,
        IAuditLogService auditLog,
        ILogger<CollectionsController> logger)
    {
        _brokerService = brokerService;
        _brokerConfig = brokerConfig.Value;
        _configuration = configuration;
        _auditLog = auditLog;
        _logger = logger;
    }

    [HttpGet("environment")]
    public ActionResult<object> GetEnvironment()
    {
        return Ok(new
        {
            discoveryMode = _brokerConfig.DiscoveryMode.ToString(),
            brokerHost = _brokerConfig.BrokerHost,
            brokerFqdn = _brokerConfig.BrokerFqdn,
            haBrokerFqdn = _brokerConfig.HaBrokerFqdn,
            domain = _brokerConfig.Domain,
            displayTarget = _brokerConfig.GetDisplayTarget(),
            remoteMonitoringEnabled = _brokerConfig.EnableRemoteMonitoring,
            manualRefreshOnly = _brokerConfig.ManualRefreshOnly,
            processPollingEnabled = _brokerConfig.EnableProcessPolling,
            hostMetricsPollingEnabled = _brokerConfig.EnableHostMetricsPolling,
            standaloneHosts = _brokerConfig.StandaloneHosts,
            standaloneHostsCount = _brokerConfig.StandaloneHosts.Count,
            ui = new
            {
                title = _configuration["Ui:Title"],
                version = WebVersion,
                buildDate = BuildDate,
                developerTg = _configuration["Ui:DeveloperTg"],
                developerTgUrl = _configuration["Ui:DeveloperTgUrl"],
                refreshIntervalSeconds = Math.Max(0, _configuration.GetValue("Ui:RefreshIntervalSeconds", 0))
            }
        });
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<RdsCollectionDto>>> GetAllCollections([FromQuery] bool refresh = false, CancellationToken ct = default)
    {
        var collections = await _brokerService.GetCollectionsAsync(refresh, ct);
        return Ok(collections);
    }

    [HttpGet("apps")]
    public async Task<ActionResult<IReadOnlyList<RemoteAppDto>>> GetAllApps([FromQuery] string? q = null, [FromQuery] string? collection = null, CancellationToken ct = default)
    {
        var apps = await _brokerService.GetRemoteAppsAsync(collection, ct);
        if (string.IsNullOrWhiteSpace(q))
        {
            return Ok(apps);
        }

        var term = q.Trim();
        var filtered = apps.Where(a =>
            (a.DisplayName != null && a.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
            (a.Alias != null && a.Alias.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(a.ReqdCmdLine) && a.ReqdCmdLine.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(a.ApplicationPath) && a.ApplicationPath.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(a.VirtualPath) && a.VirtualPath.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
            (a.AllowedGroups != null && a.AllowedGroups.Any(g => g.Contains(term, StringComparison.OrdinalIgnoreCase))) ||
            (!string.IsNullOrEmpty(a.PoolAlias) && a.PoolAlias.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrEmpty(a.PoolDisplayName) && a.PoolDisplayName.Contains(term, StringComparison.OrdinalIgnoreCase))
        ).ToList();

        return Ok(filtered);
    }

    [HttpGet("apps/search")]
    public Task<ActionResult<IReadOnlyList<RemoteAppDto>>> SearchApps([FromQuery] string? q, [FromQuery] string? collection = null, CancellationToken ct = default)
    {
        return GetAllApps(q, collection, ct);
    }

    [HttpGet("{alias}")]
    public async Task<ActionResult<RdsCollectionDto>> GetCollectionByAlias(string alias, CancellationToken ct = default)
    {
        var collections = await _brokerService.GetCollectionsAsync(false, ct);
        var item = collections.FirstOrDefault(c => c.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase));
        if (item == null)
        {
            return NotFound(new { message = $"Коллекция '{alias}' не найдена" });
        }
        return Ok(item);
    }

    [HttpGet("{alias}/apps")]
    public async Task<ActionResult<IReadOnlyList<RemoteAppDto>>> GetApps(string alias, CancellationToken ct = default)
    {
        var apps = await _brokerService.GetRemoteAppsAsync(alias, ct);
        return Ok(apps);
    }

    [HttpGet("{alias}/hosts")]
    public async Task<ActionResult<IReadOnlyList<SessionHostDto>>> GetHosts(string alias, CancellationToken ct = default)
    {
        var hosts = await _brokerService.GetSessionHostsAsync(alias, ct);
        return Ok(hosts);
    }

    [HttpPost("refresh")]
    public async Task<IActionResult> ForceRefresh([FromQuery] bool waitForSessions = true, CancellationToken ct = default)
    {
        if (!_brokerConfig.EnableRemoteMonitoring)
        {
            return Ok(new
            {
                message = "Удалённый мониторинг отключён. Показан сохранённый снимок; серверы не опрашивались.",
                structureRunning = false,
                remoteMonitoringEnabled = false,
                lastRefreshUtc = _brokerService.LastRefreshUtc,
                status = _brokerService.GetStatus()
            });
        }
        // The structure is read in the background (the export on the broker may take a minute); the sessions are re-read now
        bool structureRunning = _brokerService.RequestStructureRefresh();
        if (waitForSessions)
            await _brokerService.RefreshSessionsAsync(ct);
        else
            _brokerService.RequestSessionsRefresh();
        var status = _brokerService.GetStatus();

        var actor = User?.Identity?.Name ?? "system";
        await _auditLog.LogActionAsync(
            action: "Refresh",
            target: $"Ферма RDS ({_brokerConfig.GetDisplayTarget()})",
            actor: actor,
            success: true,
            message: "Ручная актуализация сеансов и структуры фермы RDS",
            details: [
                $"ManualRefreshOnly: {_brokerConfig.ManualRefreshOnly}",
                $"HostsTotal: {status.HostsTotal}",
                $"StructureSource: {status.StructureSource}"
            ],
            ct: ct);

        return Ok(new
        {
            message = "Запрос на обновление принят",
            structureRunning,
            remoteMonitoringEnabled = true,
            lastRefreshUtc = _brokerService.LastRefreshUtc,
            status
        });
    }
}
