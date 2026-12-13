using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Web.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class SessionsController : ControllerBase
{
    private readonly IRdsBrokerService _brokerService;

    public SessionsController(IRdsBrokerService brokerService)
    {
        _brokerService = brokerService;
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<RdsSessionDto>>> GetSessions(
        [FromQuery] string? user,
        [FromQuery] string? collection,
        [FromQuery] string? host,
        CancellationToken ct = default)
    {
        var sessions = await _brokerService.GetSessionsAsync(user, collection, host, ct);
        return Ok(sessions);
    }

    [HttpGet("errors")]
    public ActionResult<IReadOnlyList<ErrorJournalEntry>> GetErrors() => Ok(_brokerService.GetErrors());

    [HttpGet("dashboard")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public ActionResult<object> GetDashboard()
    {
        var snapshot = _brokerService.GetDashboardSnapshot();
        return Ok(new
        {
            snapshot.Collections,
            snapshot.Sessions,
            summary = BuildSummary(snapshot.Collections, snapshot.Sessions, snapshot.Status)
        });
    }

    [HttpGet("summary")]
    public async Task<ActionResult<object>> GetSummary(CancellationToken ct = default)
    {
        var collections = await _brokerService.GetCollectionsAsync(false, ct);
        var sessions = await _brokerService.GetSessionsAsync(ct: ct);

        return Ok(BuildSummary(collections, sessions, _brokerService.GetStatus()));
    }

    private static object BuildSummary(
        IReadOnlyList<RdsCollectionDto> collections, IReadOnlyList<RdsSessionDto> sessions, RdsDataStatus status)
    {
        int totalSessions = sessions.Count;
        int activeSessions = sessions.Count(s => s.State == 0);
        int disconnectedSessions = sessions.Count(s => s.State == 4 || s.State == 1);
        int totalApps = collections.Sum(c => c.Apps.Count);
        var hosts = collections.SelectMany(collection => collection.Hosts)
            .GroupBy(host => string.IsNullOrWhiteSpace(host.Fqdn) ? host.Name : host.Fqdn,
                StringComparer.OrdinalIgnoreCase)
            .ToList();
        int totalHosts = hosts.Count;
        int onlineHosts = hosts.Count(group => group.Any(host => host.IsOnline));

        return new
        {
            totalSessions,
            activeSessions,
            disconnectedSessions,
            totalCollections = collections.Count,
            totalApps,
            totalHosts,
            onlineHosts,
            lastRefreshUtc = status.SessionsUtc,
            status
        };
    }
}
