using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Services;

/// <summary>
/// Завершение сеансов и удаление профилей. Каждое действие проверяется по живому состоянию сервера
/// (WTS API и Win32_UserProfile), а не по снимку: снимок мог устареть, а команда — не выполниться.
/// </summary>
public sealed class SessionManagerService : ISessionManagerService
{
    private static readonly TimeSpan LogoffConfirmTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProfileUnloadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly ILogger<SessionManagerService> _logger;
    private readonly RdsBrokerConfig _config;
    private readonly IAuditLogService _auditLog;
    private readonly IRdsBrokerService _brokerService;

    public SessionManagerService(
        IOptions<RdsBrokerConfig> config,
        IAuditLogService auditLog,
        IRdsBrokerService brokerService,
        ILogger<SessionManagerService> logger)
    {
        _logger = logger;
        _config = config.Value;
        _auditLog = auditLog;
        _brokerService = brokerService;
    }

    private TimeSpan RpcTimeout => TimeSpan.FromSeconds(Math.Max(10, _config.CommandTimeoutSeconds));

    public async Task<ActionResultDto> LogoffSessionAsync(
        string host,
        int sessionId,
        string? userName,
        string actor,
        CancellationToken ct = default)
    {
        string targetDesc = $"{host} (Session ID: {sessionId}, User: {userName ?? "N/A"})";
        if (!InputValidation.IsValidHostName(host))
        {
            return await ResultAsync("Logoff", targetDesc, actor, false, "Не указан сервер сеанса", ct: ct).ConfigureAwait(false);
        }

        // Without the owner the live session cannot be checked, and ids are reused by Windows
        if (string.IsNullOrWhiteSpace(userName))
        {
            return await ResultAsync("Logoff", targetDesc, actor, false, "Не указан пользователь сеанса", ct: ct).ConfigureAwait(false);
        }

        try
        {
            _logger.LogInformation("Logoff of session {SessionId} on host {Host} requested by {Actor}", sessionId, host, actor);
            var outcome = await LogoffCoreAsync(host, sessionId, userName, ct).ConfigureAwait(false);
            return await ResultAsync("Logoff", targetDesc, actor, outcome.Success, outcome.Message, ct: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to log off session {SessionId} on {Host}", sessionId, host);
            return await ResultAsync("Logoff", targetDesc, actor, false, $"Ошибка завершения сеанса {sessionId} на {host}: {ex.Message}",
                [ex.Message], ct).ConfigureAwait(false);
        }
    }

    public async Task<ActionResultDto> DeleteUserProfileAsync(
        string host,
        string userName,
        bool forceLogoffFirst,
        string actor,
        CancellationToken ct = default)
    {
        var (domain, cleanUser) = SplitUser(userName);
        string targetDesc = $"{host} (User: {cleanUser})";
        if (!InputValidation.IsValidHostName(host) || cleanUser.Length == 0)
        {
            return await ResultAsync("DeleteProfile", targetDesc, actor, false, "Не указан сервер или пользователь", ct: ct).ConfigureAwait(false);
        }

        bool loggedOff = false;
        try
        {
            _logger.LogInformation("Deleting profile of {User} on host {Host} (ForceLogoff: {Force}) by {Actor}", cleanUser, host, forceLogoffFirst, actor);
            var details = new List<string>();

            var live = await _brokerService.QueryHostSessionsAsync(host, ct).ConfigureAwait(false);
            var own = live.Where(s => IsSameUser(s, domain, cleanUser)).ToList();

            if (own.Count > 0 && !forceLogoffFirst)
            {
                string ids = string.Join(", ", own.Select(s => s.SessionId));
                return await ResultAsync("DeleteProfile", targetDesc, actor, false,
                    $"У пользователя {cleanUser} есть сеанс на {host} (ID {ids}). Завершите сеанс перед удалением профиля", ct: ct).ConfigureAwait(false);
            }

            foreach (var session in own)
            {
                var outcome = await LogoffCoreAsync(host, session.SessionId, cleanUser, ct).ConfigureAwait(false);
                loggedOff = true;
                details.Add(outcome.Message);
                await _auditLog.LogActionAsync("Logoff", $"{host} (Session ID: {session.SessionId}, User: {cleanUser})", actor,
                    outcome.Success, outcome.Message + " (перед удалением профиля)", ct: ct).ConfigureAwait(false);

                if (!outcome.Success)
                {
                    return await ResultAsync("DeleteProfile", targetDesc, actor, false,
                        $"Профиль {cleanUser} на {host} не удалён: сеанс {session.SessionId} не завершился", details, ct).ConfigureAwait(false);
                }
            }

            string? sid = await ResolveSidAsync(domain, cleanUser, ct).ConfigureAwait(false);
            // Without our logoff a loaded profile may still be unloading after a recent sign-out, so wait a little too
            var deadline = DateTime.UtcNow + (loggedOff ? ProfileUnloadTimeout : TimeSpan.FromSeconds(6));

            while (true)
            {
                var state = await RunHostActionCallAsync(host, () => TryDeleteProfile(host, sid, cleanUser), RpcTimeout + RpcTimeout, ct).ConfigureAwait(false);

                switch (state.Status)
                {
                    case ProfileStatus.Deleted:
                        details.Add($"Каталог профиля: {state.Path}");
                        return await ResultAsync("DeleteProfile", targetDesc, actor, true,
                            $"Профиль пользователя {cleanUser} ({state.Path}) на сервере {host} удалён", details, ct).ConfigureAwait(false);

                    case ProfileStatus.NotFound:
                        return await ResultAsync("DeleteProfile", targetDesc, actor, false,
                            $"Профиль пользователя {cleanUser} на сервере {host} не найден", details, ct).ConfigureAwait(false);
                }

                // Loaded: Windows unloads the registry hive a few seconds after the logoff
                if (DateTime.UtcNow >= deadline)
                {
                    return await ResultAsync("DeleteProfile", targetDesc, actor, false,
                        $"Профиль {cleanUser} на {host} ещё используется (загружен). Завершите сеанс пользователя и повторите", details, ct).ConfigureAwait(false);
                }

                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete user profile for {User} on {Host}", cleanUser, host);
            return await ResultAsync("DeleteProfile", targetDesc, actor, false, $"Ошибка при удалении профиля {cleanUser} на {host}: {ex.Message}",
                [ex.Message], ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<UserProfileDto>> GetUserProfilesAsync(string host, CancellationToken ct = default)
    {
        if (!InputValidation.IsValidHostName(host)) return [];

        try
        {
            return await RunHostActionCallAsync(host, () => QueryProfiles(host), RpcTimeout + RpcTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query user profiles on {Host}", host);
            return [];
        }
    }

    public async Task<ActionResultDto> RestartHostAsync(
        string host,
        string actor,
        string? reason = null,
        CancellationToken ct = default)
    {
        string targetDesc = $"{host} (RDSH)";
        if (!InputValidation.IsValidHostName(host))
        {
            return await ResultAsync("RestartHost", targetDesc, actor, false, "Некорректное имя хоста", ct: ct).ConfigureAwait(false);
        }

        try
        {
            _logger.LogWarning("Host restart requested for {Host} by {Actor}. Reason: {Reason}", host, actor, reason ?? "N/A");
            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(reason))
            {
                details.Add($"Причина: {reason.Trim()}");
            }

            // Snapshot live sessions count before restart for the audit trail
            try
            {
                var live = await _brokerService.QueryHostSessionsAsync(host, ct).ConfigureAwait(false);
                int active = live.Count(s => s.State == WtsApi.StateActive);
                int disconnected = live.Count(s => s.State != WtsApi.StateActive);
                details.Add($"Сеансов перед перезагрузкой: {live.Count} (активных: {active}, отключённых: {disconnected})");
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Could not query live sessions before restart on {Host}: {Error}", host, ex.Message);
            }

            await RunHostActionCallAsync(host, () =>
            {
                RebootCore(host, actor, reason);
                return true;
            }, RpcTimeout + TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);

            string message = $"Команда перезагрузки успешно отправлена на сервер {host}";
            details.Add("Флаг перезагрузки: принудительный (Forced Reboot)");
            return await ResultAsync("RestartHost", targetDesc, actor, true, message, details, ct: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restart host {Host}", host);
            return await ResultAsync("RestartHost", targetDesc, actor, false, $"Ошибка при перезагрузке сервера {host}: {ex.Message}",
                [ex.Message], ct: ct).ConfigureAwait(false);
        }
    }

    private void RebootCore(string host, string actor, string? reason)
    {
        Exception? wmiEx = null;
        try
        {
            RebootViaWmi(host);
            return;
        }
        catch (Exception ex)
        {
            wmiEx = ex;
            _logger.LogWarning(ex, "WMI Reboot failed on {Host}, falling back to shutdown.exe", host);
        }

        try
        {
            RebootViaShutdownExe(host, actor, reason);
        }
        catch (Exception cmdEx)
        {
            throw new AggregateException($"Не удалось перезагрузить {host} ни через WMI ({wmiEx?.Message}), ни через shutdown.exe ({cmdEx.Message})", wmiEx ?? cmdEx, cmdEx);
        }
    }

    private void RebootViaWmi(string host)
    {
        var scope = new ManagementScope($@"\\{host}\root\cimv2", new ConnectionOptions
        {
            Username = _config.QualifiedUsername,
            Password = _config.Password,
            Impersonation = ImpersonationLevel.Impersonate,
            Authentication = AuthenticationLevel.PacketPrivacy,
            EnablePrivileges = true,
            Timeout = RpcTimeout
        });
        scope.Connect();

        using var searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_OperatingSystem"));
        using var osList = searcher.Get();
        bool found = false;
        foreach (ManagementObject os in osList)
        {
            using (os)
            {
                found = true;
                var inParams = os.GetMethodParameters("Win32Shutdown");
                inParams["Flags"] = 6; // 2 (Reboot) + 4 (Forced)
                inParams["Reserved"] = 0;
                var outParams = os.InvokeMethod("Win32Shutdown", inParams, null);
                uint code = Convert.ToUInt32(outParams["ReturnValue"] ?? 0);
                if (code != 0)
                {
                    throw new Win32Exception((int)code, $"Win32Shutdown на сервере {host} вернул код ошибки {code}");
                }
                break;
            }
        }

        if (!found)
        {
            throw new InvalidOperationException($"Win32_OperatingSystem не найден на сервере {host}");
        }
    }

    private void RebootViaShutdownExe(string host, string actor, string? reason)
    {
        RemoteCredentials.Run(_config, () =>
        {
            string comment = string.IsNullOrWhiteSpace(reason)
                ? $"Перезагрузка инициирована администратором {actor} через RemoteAppManager"
                : $"Перезагрузка: {reason} (администратор {actor})";

            comment = comment.Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');

            var psi = new ProcessStartInfo
            {
                FileName = "shutdown.exe",
                Arguments = $"/r /m \\\\{host} /t 10 /f /d p:4:1 /c \"{comment}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Не удалось запустить процесс shutdown.exe");

            if (!proc.WaitForExit((int)RpcTimeout.TotalMilliseconds))
            {
                proc.Kill();
                throw new TimeoutException($"Таймаут выполнения shutdown.exe на сервере {host}");
            }

            if (proc.ExitCode != 0)
            {
                string err = proc.StandardError.ReadToEnd().Trim();
                throw new Win32Exception(proc.ExitCode, $"shutdown.exe вернул код {proc.ExitCode}: {err}");
            }

            return true;
        });
    }

    private Task<T> RunHostActionCallAsync<T>(string host, Func<T> action, TimeSpan timeout, CancellationToken ct) =>
        HostQueryRunner.Administrative.RunAsync(Guid.NewGuid().ToString(), host.Split('.')[0], action, timeout, ct);

    private sealed record LogoffOutcome(bool Success, string Message);

    /// <summary>Сверяет сеанс с живым списком, отправляет выход и ждёт, пока сеанс исчезнет с сервера.</summary>
    private async Task<LogoffOutcome> LogoffCoreAsync(string host, int sessionId, string? userName, CancellationToken ct)
    {
        var (domain, cleanUser) = SplitUser(userName);

        var live = await _brokerService.QueryHostSessionsAsync(host, ct).ConfigureAwait(false);
        var session = live.FirstOrDefault(s => s.SessionId == sessionId);
        if (session == null)
        {
            _brokerService.PublishHostSessions(host, live);
            return new LogoffOutcome(true, $"Сеанс {sessionId} на сервере {host} уже завершён");
        }

        // Session ids are reused: after the list was loaded the id may already belong to someone else
        if (!IsSameUser(session, domain, cleanUser))
        {
            return new LogoffOutcome(false,
                $"Сеанс {sessionId} на {host} сейчас принадлежит пользователю {session.UserName}, а не {cleanUser}. Обновите список сеансов");
        }

        await RunHostActionCallAsync(host,
            () => RemoteCredentials.Run(_config, () => WtsApi.LogoffSession(host, sessionId)), RpcTimeout, ct).ConfigureAwait(false);


        var deadline = DateTime.UtcNow + LogoffConfirmTimeout;
        var lastObserved = live;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);

            List<WtsSessionInfo> current;
            try
            {
                current = await _brokerService.QueryHostSessionsAsync(host, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Could not re-read sessions on {Host} after logoff: {Error}", host, ex.Message);
                continue;
            }

            lastObserved = current;

            // Gone, or the id was already taken by a new logon
            var still = current.FirstOrDefault(s => s.SessionId == sessionId);
            if (still == null || still.LogonTimeUtc != session.LogonTimeUtc || !still.UserName.Equals(session.UserName, StringComparison.OrdinalIgnoreCase))
            {
                _brokerService.PublishHostSessions(host, current);
                return new LogoffOutcome(true, $"Сеанс {sessionId} пользователя {session.UserName} на сервере {host} завершён");
            }
        }

        _brokerService.PublishHostSessions(host, lastObserved);
        return new LogoffOutcome(false,
            $"Команда выхода отправлена, но сеанс {sessionId} пользователя {session.UserName} на {host} не закрылся за {LogoffConfirmTimeout.TotalSeconds:0} с " +
            "(программы пользователя ещё завершаются или зависли). Обновите список позже");
    }

    private async Task<ActionResultDto> ResultAsync(string action, string target, string actor, bool success, string message,
        List<string>? details = null, CancellationToken ct = default)
    {
        // The audit entry is written even when the request was cancelled after the action
        await _auditLog.LogActionAsync(action, target, actor, success, message, details, CancellationToken.None).ConfigureAwait(false);
        return new ActionResultDto
        {
            Action = action,
            Target = target,
            Actor = actor,
            Success = success,
            Message = message,
            Details = details ?? []
        };
    }

    private static (string Domain, string User) SplitUser(string? userName)
    {
        string value = userName?.Trim() ?? "";
        int slash = value.IndexOf('\\');
        if (slash >= 0) return (value[..slash], value[(slash + 1)..]);

        int at = value.IndexOf('@');
        return at > 0 ? ("", value[..at]) : ("", value);
    }

    private static bool IsSameUser(WtsSessionInfo session, string domain, string user) =>
        session.UserName.Equals(user, StringComparison.OrdinalIgnoreCase) &&
        (domain.Length == 0 || session.Domain.Length == 0 || session.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase));

    private async Task<string?> ResolveSidAsync(string domain, string user, CancellationToken ct)
    {
        try
        {
            return await BlockingCall.RunAsync(() =>
            {
                var account = domain.Length > 0 ? new NTAccount(domain, user) : new NTAccount(user);
                return account.Translate(typeof(SecurityIdentifier)).Value;
            }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Without a SID the profile is matched by its folder name only
            _logger.LogInformation("Could not resolve SID of {User}: {Error}", user, ex.Message);
            return null;
        }
    }

    private enum ProfileStatus { NotFound, Loaded, Deleted }

    private sealed record ProfileState(ProfileStatus Status, string Path);

    private ProfileState TryDeleteProfile(string host, string? sid, string user)
    {
        var scope = Connect(host);
        var query = new SelectQuery("Win32_UserProfile", "Special = False", ["SID", "LocalPath", "Loaded"]);
        using var searcher = new ManagementObjectSearcher(scope, query, new System.Management.EnumerationOptions { Timeout = RpcTimeout });
        using var profiles = searcher.Get();

        ManagementObject? target = null;
        try
        {
            foreach (ManagementObject profile in profiles)
            {
                string path = profile["LocalPath"]?.ToString() ?? "";
                bool match = sid != null
                    ? string.Equals(profile["SID"]?.ToString(), sid, StringComparison.OrdinalIgnoreCase)
                    : System.IO.Path.GetFileName(path).Equals(user, StringComparison.OrdinalIgnoreCase);

                if (match && target == null)
                {
                    target = profile;
                }
                else
                {
                    profile.Dispose();
                }
            }

            if (target == null) return new ProfileState(ProfileStatus.NotFound, "");

            string targetPath = target["LocalPath"]?.ToString() ?? "";
            if (target["Loaded"] is true) return new ProfileState(ProfileStatus.Loaded, targetPath);

            // Win32_UserProfile.Delete removes the folder and the registry entry, and throws when it cannot
            target.Delete();
            return new ProfileState(ProfileStatus.Deleted, targetPath);
        }
        finally
        {
            target?.Dispose();
        }
    }

    private IReadOnlyList<UserProfileDto> QueryProfiles(string host)
    {
        var scope = Connect(host);
        var query = new SelectQuery("Win32_UserProfile", "Special = False", ["LocalPath", "Loaded", "LastUseTime"]);
        using var searcher = new ManagementObjectSearcher(scope, query, new System.Management.EnumerationOptions { Timeout = RpcTimeout });
        using var profiles = searcher.Get();

        var list = new List<UserProfileDto>();
        foreach (ManagementObject profile in profiles)
        {
            using (profile)
            {
                string path = profile["LocalPath"]?.ToString() ?? "";
                DateTime? lastUse = null;
                string? lastUseStr = profile["LastUseTime"]?.ToString();
                if (!string.IsNullOrEmpty(lastUseStr))
                {
                    try { lastUse = ManagementDateTimeConverter.ToDateTime(lastUseStr); } catch (ArgumentException) { /* Ignore format error */ }
                }

                list.Add(new UserProfileDto
                {
                    LocalPath = path,
                    UserName = System.IO.Path.GetFileName(path),
                    HostFqdn = host,
                    Loaded = profile["Loaded"] is true,
                    LastUseTime = lastUse
                });
            }
        }

        return list.OrderBy(p => p.UserName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private ManagementScope Connect(string host)
    {
        var scope = new ManagementScope($@"\\{host}\root\cimv2", new ConnectionOptions
        {
            Username = _config.QualifiedUsername,
            Password = _config.Password,
            Impersonation = ImpersonationLevel.Impersonate,
            Authentication = AuthenticationLevel.PacketPrivacy,
            Timeout = RpcTimeout
        });
        scope.Connect();
        return scope;
    }
}
