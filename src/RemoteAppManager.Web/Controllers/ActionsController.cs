using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Web.Controllers;

[Authorize]
[ApiController]
[Route("api/[controller]")]
public sealed class ActionsController : ControllerBase
{
    private const int MaxAuditRecords = 500;
    private const int MaxConcurrentActions = 2;
    private static readonly HashSet<string> ActiveHosts = new(StringComparer.OrdinalIgnoreCase);

    private readonly ISessionManagerService _sessionManager;
    private readonly IOneSCacheCleanerService _cacheCleaner;
    private readonly IAuditLogService _auditLog;
    private readonly IRdsBrokerService _brokerService;
    private readonly IActiveDirectoryAuthService _authService;
    private readonly RdsBrokerConfig _brokerConfig;

    public ActionsController(
        ISessionManagerService sessionManager,
        IOneSCacheCleanerService cacheCleaner,
        IAuditLogService auditLog,
        IRdsBrokerService brokerService,
        IActiveDirectoryAuthService authService,
        IOptions<RdsBrokerConfig> brokerConfig)
    {
        _sessionManager = sessionManager;
        _cacheCleaner = cacheCleaner;
        _auditLog = auditLog;
        _brokerService = brokerService;
        _authService = authService;
        _brokerConfig = brokerConfig.Value;
    }

    [HttpPost("logoff")]
    public async Task<ActionResult<ActionResultDto>> Logoff([FromBody] UserActionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.TargetHost) || request.SessionId == null)
        {
            return BadRequest(new { message = "Необходимо указать целевой хост и ID сеанса" });
        }

        if (request.SessionId.Value < 0 || (!string.IsNullOrEmpty(request.UserName) && !InputValidation.IsValidUserName(request.UserName)))
        {
            return BadRequest(new { message = "Некорректный ID сеанса или имя пользователя" });
        }

        if (await ValidateTargetHostAsync(request.TargetHost, ct) is { } hostError)
        {
            return hostError;
        }

        string actor = User.Identity?.Name ?? "Admin";
        return await RunHostActionAsync(request.TargetHost,
            () => _sessionManager.LogoffSessionAsync(request.TargetHost, request.SessionId.Value, request.UserName, actor), ct);
    }

    [HttpPost("delete-profile")]
    public async Task<ActionResult<ActionResultDto>> DeleteProfile([FromBody] UserActionRequest request, CancellationToken ct)
    {
        if (await ValidateHostAndUserAsync(request, ct) is { } error)
        {
            return error;
        }

        string actor = User.Identity?.Name ?? "Admin";
        return await RunHostActionAsync(request.TargetHost,
            () => _sessionManager.DeleteUserProfileAsync(request.TargetHost, request.UserName, request.ForceLogoffFirst, actor), ct);
    }

    [HttpPost("clear-cache")]
    public async Task<ActionResult<ActionResultDto>> ClearCache([FromBody] UserActionRequest request, CancellationToken ct)
    {
        if (await ValidateHostAndUserAsync(request, ct) is { } error)
        {
            return error;
        }

        string actor = User.Identity?.Name ?? "Admin";
        return await RunHostActionAsync(request.TargetHost,
            () => _cacheCleaner.Clear1CCacheAsync(request.TargetHost, request.UserName, actor), ct, refreshHost: true);
    }

    [HttpPost("restart-host")]
    public async Task<ActionResult<ActionResultDto>> RestartHost([FromBody] RestartHostRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.TargetHost))
        {
            return BadRequest(new { message = "Необходимо указать целевой сервер для перезагрузки" });
        }

        if (string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest(new { message = "Необходимо ввести пароль учетной записи для подтверждения" });
        }

        if (await ValidateTargetHostAsync(request.TargetHost, ct) is { } hostError)
        {
            return hostError;
        }

        string actor = User.Identity?.Name ?? "Admin";

        // Admin authentication with provided password
        var user = await _authService.AuthenticateAsync(actor, request.Password, ct);
        if (user == null || !user.IsAdmin)
        {
            await _auditLog.LogActionAsync("RestartHost", request.TargetHost, actor, false, "Неверный пароль учетной записи администратора при попытке рестарта сервера", ct: ct);
            return Unauthorized(new { message = "Неверный пароль администратора. Перезагрузка отменена." });
        }

        return await RunHostActionAsync(request.TargetHost,
            () => _sessionManager.RestartHostAsync(request.TargetHost, actor, request.Reason), ct, refreshHost: true, settleSeconds: 5);
    }

    [HttpGet("profiles")]
    public async Task<ActionResult<IReadOnlyList<UserProfileDto>>> GetProfiles([FromQuery] string host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return BadRequest(new { message = "Укажите имя хоста" });
        }

        if (await ValidateTargetHostAsync(host, ct) is { } hostError)
        {
            return hostError;
        }

        var list = await _sessionManager.GetUserProfilesAsync(host, ct);
        return Ok(list);
    }

    [HttpGet("audit")]
    public async Task<ActionResult<IReadOnlyList<ActionResultDto>>> GetAuditLogs([FromQuery] int count = 50, CancellationToken ct = default)
    {
        var logs = await _auditLog.GetRecentLogsAsync(Math.Clamp(count, 1, MaxAuditRecords), ct);
        return Ok(logs);
    }

    private async Task<ActionResult<ActionResultDto>> RunHostActionAsync(
        string host, Func<Task<ActionResultDto>> action, CancellationToken ct, bool refreshHost = false, int settleSeconds = 0)
    {
        ct.ThrowIfCancellationRequested();
        // Short and fully-qualified names of the same farm host share one action slot.
        string key = host.Split('.')[0];
        lock (ActiveHosts)
        {
            if (ActiveHosts.Count >= MaxConcurrentActions || !ActiveHosts.Add(key))
                return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "Сервер занят или достигнут лимит операций. Повторите позже." });
        }

        try
        {
            // An accepted action completes and updates the shared snapshot even if the browser disconnects.
            var result = await action();
            if (refreshHost && result.Success)
            {
                if (settleSeconds > 0) await Task.Delay(TimeSpan.FromSeconds(settleSeconds));
                try
                {
                    var sessions = await _brokerService.QueryHostSessionsAsync(host);
                    _brokerService.PublishHostSessions(host, sessions);
                }
                catch (Exception ex)
                {
                    return Ok(result with { Message = $"{result.Message} Статус сервера пока не получен: {ex.Message}" });
                }
            }
            return Ok(result);
        }
        finally
        {
            lock (ActiveHosts) ActiveHosts.Remove(key);
        }
    }

    private async Task<ActionResult?> ValidateHostAndUserAsync(UserActionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.TargetHost) || string.IsNullOrWhiteSpace(request.UserName))
        {
            return BadRequest(new { message = "Необходимо указать целевой хост и имя пользователя" });
        }

        if (!InputValidation.IsValidUserName(request.UserName))
        {
            return BadRequest(new { message = "Некорректное имя пользователя" });
        }

        return await ValidateTargetHostAsync(request.TargetHost, ct);
    }

    // The service connects to the target with its own credentials, so only hosts of the farm are accepted
    private async Task<ActionResult?> ValidateTargetHostAsync(string host, CancellationToken ct)
    {
        if (!InputValidation.IsValidHostName(host))
        {
            return BadRequest(new { message = "Некорректное имя хоста" });
        }

        var collections = await _brokerService.GetCollectionsAsync(false, ct);
        var sessions = await _brokerService.GetSessionsAsync(ct: ct);
        var known = InputValidation.BuildKnownHosts(_brokerConfig, collections, sessions);

        return known.Contains(host)
            ? null
            : BadRequest(new { message = $"Хост '{host}' не входит в список серверов фермы" });
    }
}
