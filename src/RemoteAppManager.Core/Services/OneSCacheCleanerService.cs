using System.Management;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Interfaces;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Services;

public sealed partial class OneSCacheCleanerService : IOneSCacheCleanerService
{
    private readonly ILogger<OneSCacheCleanerService> _logger;
    private readonly CacheCleanerConfig _config;
    private readonly RdsBrokerConfig _brokerConfig;
    private readonly IAuditLogService _auditLog;

    [GeneratedRegex(@"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled)]
    private static partial Regex DefaultGuidRegex();

    public OneSCacheCleanerService(
        IOptions<CacheCleanerConfig> config,
        IOptions<RdsBrokerConfig> brokerConfig,
        IAuditLogService auditLog,
        ILogger<OneSCacheCleanerService> logger)
    {
        _logger = logger;
        _config = config.Value;
        _brokerConfig = brokerConfig.Value;
        _auditLog = auditLog;
    }

    public async Task<ActionResultDto> Clear1CCacheAsync(
        string host,
        string userName,
        string actor,
        CancellationToken ct = default)
    {
        string targetHost = string.IsNullOrWhiteSpace(host) ? _brokerConfig.BrokerHost : host;
        string cleanUser = userName.Contains('\\') ? userName.Split('\\')[1] : userName;
        string targetDesc = $"{targetHost} (User: {cleanUser})";

        try
        {
            return await HostQueryRunner.Administrative.RunAsync(
                Guid.NewGuid().ToString(), targetHost.Split('.')[0],
                () => ClearCoreAsync().GetAwaiter().GetResult(),
                TimeSpan.FromSeconds(Math.Clamp(_config.TimeoutSeconds, 15, 150)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException)
        {
            return new ActionResultDto
            {
                Action = "Clear1CCache",
                Target = targetDesc,
                Actor = actor,
                Success = false,
                Message = ex is TimeoutException
                    ? $"Тайм-аут очистки кэша на {targetHost}. Операция может ещё выполняться"
                    : ex.Message
            };
        }

        async Task<ActionResultDto> ClearCoreAsync()
        {
            var details = new List<string>();
            int deletedFolders = 0;
            long freedBytes = 0;
            bool startedOnHost = false;
            int failedFolders = 0;

            try
            {
                _logger.LogInformation("Starting 1C cache cleanup for user {User} on host {Host} by {Actor}", cleanUser, targetHost, actor);

                // 1. Terminate all running 1C processes for this user to release locked cache files
                int killedProcesses = TerminateUser1CProcesses(targetHost, cleanUser, details);
                if (killedProcesses > 0)
                {
                    _logger.LogInformation("Killed {Count} 1C processes for user {User} on host {Host} before cache purge", killedProcesses, cleanUser, targetHost);
                }

                string smbUserRoot = $@"\\{targetHost}\C$\Users\{cleanUser}";
                NetworkShareHelper.EnsureShareConnected($@"\\{targetHost}\C$", _brokerConfig.QualifiedUsername, _brokerConfig.Password);

                if (Directory.Exists(smbUserRoot))
                {
                    // Clean directly via SMB admin share
                    var guidRegex = string.IsNullOrEmpty(_config.GuidPattern)
                        ? DefaultGuidRegex()
                        : new Regex(_config.GuidPattern, RegexOptions.IgnoreCase);

                    foreach (var relPath in _config.RelativePaths)
                    {
                        string fullFolder = Path.Combine(smbUserRoot, relPath);
                        if (!Directory.Exists(fullFolder)) continue;

                        try
                        {
                            var subDirs = Directory.GetDirectories(fullFolder);
                            foreach (var dir in subDirs)
                            {
                                string dirName = Path.GetFileName(dir);
                                if (guidRegex.IsMatch(dirName))
                                {
                                    try
                                    {
                                        var dirInfo = new DirectoryInfo(dir);
                                        long dirSize = GetDirectorySize(dirInfo);

                                        dirInfo.Delete(true);
                                        deletedFolders++;
                                        freedBytes += dirSize;
                                        details.Add($"Удален кэш: {relPath}\\{dirName} ({FormatBytes(dirSize)})");
                                    }
                                    catch (Exception ex)
                                    {
                                        failedFolders++;
                                        details.Add($"Предупреждение: не удалось удалить {dirName} ({ex.Message})");
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            failedFolders++;
                            details.Add($"Ошибка сканирования {relPath}: {ex.Message}");
                        }
                    }
                }
                else
                {
                    // Fallback to remote WMI/CIM script execution on the host
                    _logger.LogInformation("SMB path {Path} not reachable directly. Executing cache cleaner script via CIM on {Host}", smbUserRoot, targetHost);
                    var cimResult = ExecuteCleanerViaCim(targetHost, cleanUser);
                    startedOnHost = cimResult.DeletedFolders > 0;
                    details.AddRange(cimResult.Details);
                    if (!startedOnHost) throw new IOException(string.Join(". ", cimResult.Details));
                }

                double freedMb = Math.Round((double)freedBytes / (1024 * 1024), 2);
                string procSuffix = killedProcesses > 0 ? $" Завершено {killedProcesses} процессов 1С." : "";
                string msg = deletedFolders > 0
                    ? $"Очистка кэша 1С для {cleanUser} завершена.{procSuffix} Удалено {deletedFolders} папок GUID, освобождено {freedMb} МБ"
                    : $"Кэш 1С для {cleanUser} на сервере {targetHost} чист.{procSuffix}";

                if (startedOnHost) msg = $"Очистка кэша 1С для {cleanUser} запущена на {targetHost}. Завершение ещё не подтверждено.{procSuffix}";
                if (failedFolders > 0) msg = $"Очистка кэша 1С выполнена частично. Удалено папок: {deletedFolders}. Ошибок: {failedFolders}.{procSuffix}";
                bool success = failedFolders == 0;
                await _auditLog.LogActionAsync("Clear1CCache", targetDesc, actor, success, msg, details, ct).ConfigureAwait(false);

                return new ActionResultDto
                {
                    Action = "Clear1CCache",
                    Target = targetDesc,
                    Actor = actor,
                    Success = success,
                    Message = msg,
                    Details = details
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to clear 1C cache for {User} on {Host}", cleanUser, targetHost);
                string err = $"Ошибка очистки кэша 1С для {cleanUser} на {targetHost}: {ex.Message}";
                await _auditLog.LogActionAsync("Clear1CCache", targetDesc, actor, false, err, [ex.ToString()], ct).ConfigureAwait(false);

                return new ActionResultDto
                {
                    Action = "Clear1CCache",
                    Target = targetDesc,
                    Actor = actor,
                    Success = false,
                    Message = err,
                    Details = [ex.Message]
                };
            }
        }
    }

    private (int DeletedFolders, long FreedBytes, List<string> Details) ExecuteCleanerViaCim(string host, string userName)
    {
        var details = new List<string>();
        int count = 0;
        long bytes = 0;

        try
        {
            var connOptions = new ConnectionOptions
            {
                Username = _brokerConfig.QualifiedUsername,
                Password = _brokerConfig.Password,
                Impersonation = ImpersonationLevel.Impersonate,
                Authentication = AuthenticationLevel.PacketPrivacy,
                Timeout = TimeSpan.FromSeconds(_config.TimeoutSeconds)
            };

            var scope = new ManagementScope($@"\\{host}\root\cimv2", connOptions);
            scope.Connect();

            string psScript = $$"""
            $user = '{{userName}}'
            $base = "C:\Users\$user"
            $paths = @(
                'AppData\Local\1C\1cv8',
                'AppData\Local\1C\1Cv82',
                'AppData\Roaming\1C\1cv8',
                'AppData\Roaming\1C\1Cv82'
            )
            $deleted = 0
            foreach ($p in $paths) {
                $dir = Join-Path $base $p
                if (Test-Path $dir) {
                    Get-ChildItem -Path $dir -Directory | Where-Object { $_.Name -match '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$' } | ForEach-Object {
                        try {
                            Remove-Item -Path $_.FullName -Recurse -Force -ErrorAction SilentlyContinue
                            $deleted++
                        } catch {}
                    }
                }
            }
            $deleted
            """;

            string b64 = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(psScript));
            using var procClass = new ManagementClass(scope, new ManagementPath("Win32_Process"), new ObjectGetOptions());
            using var inParams = procClass.GetMethodParameters("Create");
            inParams["CommandLine"] = $"cmd.exe /c powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand {b64}";

            using var outParams = procClass.InvokeMethod("Create", inParams, null);
            uint res = (uint)(outParams["ReturnValue"] ?? 1);

            if (res == 0)
            {
                details.Add($"Удаленный скрипт очистки успешно запущен на хосте {host}");
                count = 1; // Executed successfully
            }
            else
            {
                details.Add($"Ошибка запуска скрипта на хосте {host} (Код: {res})");
            }
        }
        catch (Exception ex)
        {
            details.Add($"Ошибка CIM вызова: {ex.Message}");
        }

        return (count, bytes, details);
    }

    private static long GetDirectorySize(DirectoryInfo dir)
    {
        long size = 0;
        try
        {
            var options = new System.IO.EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in dir.EnumerateFiles("*", options))
            {
                size += f.Length;
            }
        }
        catch
        {
            // Ignore access errors on locked files
        }
        return size;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{Math.Round((double)bytes / 1024, 1)} KB";
        return $"{Math.Round((double)bytes / (1024 * 1024), 2)} MB";
    }

    private int TerminateUser1CProcesses(string host, string userName, List<string> details)
    {
        int killed = 0;
        try
        {
            var connectionOptions = new ConnectionOptions
            {
                Username = _brokerConfig.QualifiedUsername,
                Password = _brokerConfig.Password,
                Impersonation = ImpersonationLevel.Impersonate,
                Authentication = AuthenticationLevel.PacketPrivacy,
                Timeout = TimeSpan.FromSeconds(10)
            };

            var scope = new ManagementScope($@"\\{host}\root\cimv2", connectionOptions);
            scope.Connect();

            var query = new SelectQuery("Win32_Process", "Name = '1cv8.exe' OR Name = '1cv8c.exe' OR Name = '1cv8s.exe' OR Name = '1cestart.exe'");
            using var searcher = new ManagementObjectSearcher(scope, query,
                new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(10) });
            using var processes = searcher.Get();

            foreach (ManagementObject proc in processes)
            {
                using var process = proc;
                try
                {
                    object[] outParams = new object[2];
                    proc.InvokeMethod("GetOwner", outParams);
                    string procOwner = outParams[0]?.ToString() ?? "";

                    if (string.Equals(procOwner, userName, StringComparison.OrdinalIgnoreCase))
                    {
                        uint pid = (uint)(proc["ProcessId"] ?? 0);
                        string procName = proc["Name"]?.ToString() ?? "1C";
                        if (proc.InvokeMethod("Terminate", [1]) is not uint result || result != 0) continue;
                        killed++;
                        details.Add($"Завершен процесс 1С: {procName} (PID {pid}) пользователя {userName}");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to terminate individual 1C process on host {Host}", host);
                }
            }

            if (killed > 0)
            {
                Thread.Sleep(500); // Allow file system handles to be released
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not query/terminate 1C processes on {Host} for user {User}", host, userName);
        }

        return killed;
    }
}
