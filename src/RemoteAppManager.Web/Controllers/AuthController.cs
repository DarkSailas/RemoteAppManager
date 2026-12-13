using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Web.Controllers;

public sealed record VerifyPasswordRequest(string Password);

[ApiController]
[Route("api/[controller]")]
public sealed class AuthController : ControllerBase
{
    private readonly IActiveDirectoryAuthService _authService;
    private readonly IAuditLogService _auditLog;
    private readonly IRdsBrokerService _brokerService;

    public AuthController(IActiveDirectoryAuthService authService, IAuditLogService auditLog, IRdsBrokerService brokerService)
    {
        _authService = authService;
        _auditLog = auditLog;
        _brokerService = brokerService;
    }

    [AllowAnonymous]
    [HttpPost("login")]
    public async Task<ActionResult<AuthUserDto>> Login([FromBody] LoginRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest(new { message = "Укажите имя пользователя и пароль" });
        }

        var user = await _authService.AuthenticateAsync(request.Username, request.Password, ct);
        if (user == null)
        {
            await _auditLog.LogActionAsync("Login", request.Username, request.Username, false, "Неверные учетные данные AD", ct: ct);
            return Unauthorized(new { message = "Неверное имя пользователя или пароль домена" });
        }

        if (!user.IsAdmin)
        {
            await _auditLog.LogActionAsync("Login", request.Username, request.Username, false, "Отказ: учетная запись не состоит в группе администраторов RDS", ct: ct);
            return StatusCode(403, new { message = "Доступ запрещен: учетная запись не входит в разрешенные группы доступа RDS" });
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, user.Username),
            new("DisplayName", user.DisplayName),
            new(ClaimTypes.Role, "RdsAdmin")
        };

        // AD groups are deliberately kept out of the cookie: with nested membership the list
        // grows to hundreds of names and the request headers exceed the server limit (HTTP 431)

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);

        await _auditLog.LogActionAsync("Login", user.Username, user.Username, true, "Успешная авторизация в веб-консоли", ct: ct);

        // Start a shared refresh before returning the login response.
        if (_brokerService.TryRequestLoginRefresh(out var refreshReason))
        {
            await _auditLog.LogActionAsync(
                action: "Refresh",
                target: "Ферма RDS (при авторизации)",
                actor: user.Username,
                success: true,
                message: $"Фоновая актуализация при входе: {refreshReason}",
                ct: ct);
        }

        return Ok(user);
    }

    [HttpGet("me")]
    public ActionResult<AuthUserDto> GetCurrentUser()
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            return Ok(new AuthUserDto
            {
                Username = "",
                DisplayName = "",
                IsAdmin = false
            });
        }

        string username = User.Identity.Name ?? "";
        string displayName = User.FindFirst("DisplayName")?.Value ?? username;

        return Ok(new AuthUserDto
        {
            Username = username,
            DisplayName = displayName,
            IsAdmin = true
        });
    }

    [Authorize]
    [HttpPost("verify-password")]
    public async Task<IActionResult> VerifyPassword([FromBody] VerifyPasswordRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest(new { ok = false, message = "Укажите пароль вашей учетной записи для подтверждения" });
        }

        string username = User.Identity?.Name ?? "";
        if (string.IsNullOrWhiteSpace(username))
        {
            return Unauthorized(new { ok = false, message = "Пользователь не авторизован" });
        }

        var user = await _authService.AuthenticateAsync(username, request.Password, ct);
        if (user == null)
        {
            await _auditLog.LogActionAsync("VerifyPassword", username, username, false, "Неудачная попытка подтверждения пароля", ct: ct);
            return Unauthorized(new { ok = false, message = "Неверный пароль учетной записи. Действие отменено." });
        }

        if (!user.IsAdmin)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { ok = false, message = "Учетная запись не входит в группу администраторов RDS" });
        }

        await _auditLog.LogActionAsync("VerifyPassword", username, username, true, "Успешное подтверждение пароля администратора", ct: ct);
        return Ok(new { ok = true });
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        string username = User.Identity?.Name ?? "Anonymous";
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        await _auditLog.LogActionAsync("Logout", username, username, true, "Выход из системы");
        return Ok(new { message = "Сессия завершена" });
    }
}
