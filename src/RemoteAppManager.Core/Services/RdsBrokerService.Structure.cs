using System.Data;
using System.DirectoryServices;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Services;

public sealed partial class RdsBrokerService
{
    private const string ExportDirectory = @"C:\ProgramData\RemoteAppManager";
    private const string ExportDirectoryShare = @"C$\ProgramData\RemoteAppManager";
    private const string ExportScriptName = "rd_export.ps1";
    private const string NotActivePrefix = "NOT_ACTIVE:";
    private const string ErrorPrefix = "ERROR:";
    private static readonly TimeSpan StaleExportAge = TimeSpan.FromMinutes(10);

    private volatile string? _lastGoodBrokerAddress;
    private readonly HashSet<string> _legacyCleanedHosts = new(StringComparer.OrdinalIgnoreCase);

    private async Task<(RdsSnapshot Snapshot, string Source)> FetchStructureAsync(CancellationToken ct)
    {
        switch (_config.DiscoveryMode)
        {
            case RdsDiscoveryMode.Domain:
                {
                    var hosts = await RunBlockingAsync(DiscoverDomainHosts, TimeSpan.FromSeconds(Math.Max(10, _config.CommandTimeoutSeconds)), ct).ConfigureAwait(false);
                    return (BuildHostListSnapshot(hosts, "DOMAIN", $"Домен {_config.Domain}"), $"Active Directory {_config.Domain}");
                }

            case RdsDiscoveryMode.Standalone:
                return (BuildHostListSnapshot(_config.StandaloneHosts, "STANDALONE", "Отдельные серверы (Standalone)"), "список StandaloneHosts");

            case RdsDiscoveryMode.Broker:
            default:
                {
                    var (snapshot, source) = !_config.ForceRemoteExecution && !string.IsNullOrWhiteSpace(_config.DirectDatabaseConnectionString)
                        ? (await FetchDirectDatabaseAsync(ct).ConfigureAwait(false), "база RD Connection Broker")
                        : await FetchStructureViaBrokerExportAsync(ct).ConfigureAwait(false);

                    // Extra machines from StandaloneHosts that the farm does not know go into a separate collection
                    var farmHosts = new HashSet<string>(snapshot.Collections.SelectMany(c => c.Hosts).Select(HostAddress), StringComparer.OrdinalIgnoreCase);
                    var extraHosts = _config.StandaloneHosts
                        .Where(h => !farmHosts.Contains(h) &&
                                    !h.Equals(_config.BrokerHost, StringComparison.OrdinalIgnoreCase) &&
                                    !h.Equals(_config.BrokerFqdn, StringComparison.OrdinalIgnoreCase) &&
                                    !h.Equals(_config.HaBrokerFqdn, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    if (extraHosts.Count > 0)
                    {
                        snapshot.Collections.AddRange(BuildHostListSnapshot(extraHosts, "STANDALONE", "Вне фермы (Standalone)").Collections);
                    }

                    return (snapshot, source);
                }
        }
    }

    // Journal target of a structure error: where the structure is read from
    private string StructureTarget() => _config.DiscoveryMode switch
    {
        RdsDiscoveryMode.Domain => $"Active Directory {_config.Domain}",
        RdsDiscoveryMode.Standalone => "список StandaloneHosts",
        _ => new[] { _config.HaBrokerFqdn, _config.BrokerFqdn, _config.BrokerHost }.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? "брокер"
    };

    private List<string> DiscoverDomainHosts()
    {
        var discoveredHosts = new List<string>();
        try
        {
            string ldapPath = !string.IsNullOrEmpty(_config.DomainController)
                ? $"LDAP://{_config.DomainController}"
                : (!string.IsNullOrEmpty(_config.Domain) ? $"LDAP://{_config.Domain}" : "");
            if (!string.IsNullOrWhiteSpace(_config.DomainHostsOu))
            {
                ldapPath = ldapPath.Length > 0 ? $"{ldapPath}/{_config.DomainHostsOu}" : $"LDAP://{_config.DomainHostsOu}";
            }

            using var entry = new DirectoryEntry(ldapPath, _config.QualifiedUsername, _config.Password, AuthenticationTypes.Secure);

            string searchFilter = string.IsNullOrWhiteSpace(_config.DomainHostsSearchFilter)
                ? "(&(objectCategory=computer)(operatingSystem=*Server*))"
                : _config.DomainHostsSearchFilter;

            using var searcher = new DirectorySearcher(entry) { Filter = searchFilter, PageSize = 100 };
            searcher.PropertiesToLoad.Add("dNSHostName");
            searcher.PropertiesToLoad.Add("cn");

            using var results = searcher.FindAll();
            foreach (SearchResult res in results)
            {
                string host = "";
                if (res.Properties.Contains("dNSHostName") && res.Properties["dNSHostName"].Count > 0)
                {
                    host = res.Properties["dNSHostName"][0]?.ToString() ?? "";
                }
                else if (res.Properties.Contains("cn") && res.Properties["cn"].Count > 0)
                {
                    host = res.Properties["cn"][0]?.ToString() ?? "";
                }

                if (!string.IsNullOrWhiteSpace(host)) discoveredHosts.Add(host);
            }

            _logger.LogInformation("Discovered {Count} server hosts from Active Directory in domain {Domain}", discoveredHosts.Count, _config.Domain);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to discover domain hosts via Active Directory in domain {Domain}", _config.Domain);
        }

        if (discoveredHosts.Count == 0 && _config.StandaloneHosts.Count > 0)
        {
            _logger.LogWarning("Domain discovery returned 0 hosts; falling back to StandaloneHosts list ({Count} hosts)", _config.StandaloneHosts.Count);
            discoveredHosts.AddRange(_config.StandaloneHosts);
        }

        return discoveredHosts;
    }

    internal static RdsSnapshot BuildHostListSnapshot(IReadOnlyList<string> hosts, string poolAlias, string poolDisplayName)
    {
        var snapshot = new RdsSnapshot();
        var distinct = hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count == 0) return snapshot;

        int collectionId = StableId($"pool|{poolAlias}");
        var hostList = distinct
            .Select(host => new SessionHostDto
            {
                Id = StableGuid($"host|{host}"),
                PoolId = collectionId,
                Name = host.Split('.')[0],
                Fqdn = host,
                Netbios = host.Split('.')[0],
                PoolAlias = poolAlias
            })
            .OrderBy(h => h.Fqdn, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var apps = new List<RemoteAppDto>
        {
            new()
            {
                Id = StableGuid($"app|{poolAlias}|1cv8"),
                PoolId = collectionId,
                Alias = "1cv8",
                DisplayName = "1C:Предприятие 8",
                ApplicationPath = @"C:\Program Files\1cv8\common\1cestart.exe",
                ReqdCmdLine = "ENTERPRISE",
                PoolAlias = poolAlias,
                PoolDisplayName = poolDisplayName,
                IsVisibleInWebAccess = true,
                AllowedGroups = ["Domain Users"]
            },
            new()
            {
                Id = StableGuid($"app|{poolAlias}|mstsc"),
                PoolId = collectionId,
                Alias = "mstsc",
                DisplayName = "Удаленный рабочий стол (RDS Desktop)",
                ApplicationPath = @"C:\Windows\System32\mstsc.exe",
                ReqdCmdLine = "",
                PoolAlias = poolAlias,
                PoolDisplayName = poolDisplayName,
                IsVisibleInWebAccess = true,
                AllowedGroups = ["Domain Users"]
            }
        };

        snapshot.Collections.Add(new RdsCollectionDto
        {
            Id = collectionId,
            Alias = poolAlias,
            DisplayName = poolDisplayName,
            Description = $"Серверы прямого подключения ({hostList.Count} хостов)",
            Type = 1,
            Hosts = hostList,
            Apps = apps
        });

        return snapshot;
    }

    // ---------- Broker export ----------

    private async Task<(RdsSnapshot Snapshot, string Source)> FetchStructureViaBrokerExportAsync(CancellationToken ct)
    {
        var pending = await ResolveBrokerCandidatesAsync(
            [_lastGoodBrokerAddress, _config.HaBrokerFqdn, _config.BrokerFqdn, _config.BrokerHost], ct).ConfigureAwait(false);

        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        int redirects = 0;

        while (pending.Count > 0)
        {
            string address = pending[0];
            pending.RemoveAt(0);
            if (!tried.Add(address)) continue;

            try
            {
                string content = await RunBrokerExportAsync(address, ct).ConfigureAwait(false);

                if (content.StartsWith(NotActivePrefix, StringComparison.Ordinal))
                {
                    string active = content[NotActivePrefix.Length..].Trim();
                    errors.Add($"{address}: не активный сервер управления (активный {active})");
                    if (redirects++ < 2 && InputValidation.IsValidHostName(active))
                    {
                        pending.InsertRange(0, await ResolveBrokerCandidatesAsync([active], ct).ConfigureAwait(false));
                    }
                    continue;
                }

                var (snapshot, brokerName) = ParseBrokerStructure(content);
                _lastGoodBrokerAddress = address;
                return (snapshot, $"брокер {(string.IsNullOrEmpty(brokerName) ? address : brokerName)}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Broker export on {Address} failed: {Error}", address, ex.Message);
                errors.Add($"{address}: {ex.Message}");
            }
        }

        throw new InvalidOperationException("брокер не ответил: " + (errors.Count > 0 ? string.Join("; ", errors) : "адрес брокера не задан"));
    }

    // Names are resolved to IPv4 so WMI and SMB authenticate the same way as with the old fixed address (NTLM),
    // and so every node behind the HA DNS name is tried
    private async Task<List<string>> ResolveBrokerCandidatesAsync(IEnumerable<string?> names, CancellationToken ct)
    {
        var result = new List<string>();
        foreach (var raw in names)
        {
            string name = raw?.Trim() ?? "";
            if (name.Length == 0 || !InputValidation.IsValidHostName(name)) continue;

            if (IPAddress.TryParse(name, out _))
            {
                result.Add(name);
                continue;
            }

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                result.AddRange(addresses.Select(a => a.ToString()));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not resolve broker name {Name}: {Error}", name, ex.Message);
                result.Add(name);
            }
        }

        return result.Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToList();
    }

    private async Task<string> RunBrokerExportAsync(string address, CancellationToken ct)
    {
        string outName = $"rd_cache_{Guid.NewGuid():N}.json";
        string smbDir = $@"\\{address}\{ExportDirectoryShare}";
        string smbOut = Path.Combine(smbDir, outName);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(_config.BrokerExportTimeoutSeconds, 30, 600));
        var rpcTimeout = TimeSpan.FromSeconds(Math.Max(10, _config.CommandTimeoutSeconds));

        var startTask = StartBlocking(() => PrepareAndStartExport(address, smbDir, outName, timeout));
        ExportStart start;
        try
        {
            start = await startTask.WaitAsync(rpcTimeout + rpcTimeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            // The start may still succeed or fail half-way later: remove the task and the process instead of leaving them on the broker
            _ = startTask.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result.TaskName == null)
                {
                    // Started over WMI: there is no task to delete
                }
                else
                {
                    try { DeleteExportTask(address, ExportTaskName(outName)); }
                    catch (Exception delEx) { _logger.LogDebug("Could not delete late export task on {Address}: {Error}", address, delEx.Message); }
                }

                try { TerminateExportProcess(address, outName); }
                catch (Exception killEx) { _logger.LogWarning("Could not stop late export process on {Address}: {Error}", address, killEx.Message); }
            }, CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);
            throw;
        }

        // Shown with a script error: the WMI start is the usual cause of "deployment does not exist" under HA
        string startNote = start.SchedulerError == null ? "" : $" (запуск через WMI, планировщик заданий недоступен: {start.SchedulerError})";

        bool finished = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (sw.Elapsed < timeout)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);

                string content;
                try
                {
                    // The script writes a .tmp file and renames it, so an existing file is always complete
                    // A hung SMB call must not outlive the export timeout
                    var remaining = timeout - sw.Elapsed;
                    if (remaining <= TimeSpan.Zero) break;
                    string? read = await RunBlockingAsync(() => File.Exists(smbOut) ? File.ReadAllText(smbOut, Encoding.UTF8) : null,
                        remaining < rpcTimeout ? remaining : rpcTimeout, ct).ConfigureAwait(false);
                    if (read == null) continue;
                    content = read.Trim().TrimStart('\uFEFF');
                }
                catch (IOException)
                {
                    continue;
                }
                catch (TimeoutException)
                {
                    continue;
                }

                if (content.Length == 0) continue;
                finished = true;

                if (content.StartsWith(ErrorPrefix, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("скрипт на брокере: " + content[ErrorPrefix.Length..].Trim() + startNote);
                }

                return content;
            }

            throw new TimeoutException($"скрипт на брокере не завершился за {timeout.TotalSeconds:0} с");
        }
        finally
        {
            if (start.TaskName != null)
            {
                try
                {
                    // Stopping the task also ends its powershell.exe
                    await RunBlockingAsync(() => { DeleteExportTask(address, start.TaskName); return true; }, rpcTimeout, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Could not remove export task {Task} on {Address}: {Error}", start.TaskName, address, ex.Message);
                }
            }

            if (!finished)
            {
                try
                {
                    await RunBlockingAsync(() => TerminateExportProcess(address, outName), rpcTimeout, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Could not stop export process on {Address}: {Error}", address, ex.Message);
                }
            }

            try
            {
                await RunBlockingAsync(() =>
                {
                    foreach (var path in new[] { smbOut, smbOut + ".tmp" })
                    {
                        try { File.Delete(path); }
                        catch (IOException) { /* Ignore: cleaned up on the next run */ }
                        catch (UnauthorizedAccessException) { /* Ignore: cleaned up on the next run */ }
                    }
                    return true;
                }, rpcTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Ignore: stale files are removed by CleanupStaleExportFiles on the next run
            }
        }
    }

    private ExportStart PrepareAndStartExport(string address, string smbDir, string outName, TimeSpan timeout)
    {
        string shareRoot = $@"\\{address}\C$";
        NetworkShareHelper.EnsureShareConnected(shareRoot, _config.QualifiedUsername, _config.Password);

        Directory.CreateDirectory(smbDir);

        // Rewritten whenever the content differs, so a new service version deploys its script
        string scriptPath = Path.Combine(smbDir, ExportScriptName);
        string? current = File.Exists(scriptPath) ? File.ReadAllText(scriptPath) : null;
        if (!string.Equals(current, ExportScriptContent, StringComparison.Ordinal))
        {
            File.WriteAllText(scriptPath, ExportScriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }

        CleanupStaleExportFiles(address, smbDir, shareRoot);

        // WMI is only housekeeping when the scheduler works, so its failure must not block the scheduler start
        var scope = new ManagementScope($@"\\{address}\root\cimv2", CreateConnectionOptions(TimeSpan.FromSeconds(Math.Max(10, _config.CommandTimeoutSeconds))));
        Exception? wmiError = null;
        try
        {
            scope.Connect();
            TerminateStaleExportProcesses(scope, address, timeout);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            wmiError = ex;
            _logger.LogWarning("WMI on broker {Address} is not usable: {Error}", address, ex.Message);
        }

        string arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{ExportDirectory}\\{ExportScriptName}\" -OutFile \"{ExportDirectory}\\{outName}\"";

        // A process started over WMI gets a network logon without the password: under HA the RemoteDesktop
        // module cannot reach the RDCB database on SQL from it (double hop) and reports "deployment does not exist".
        // A one-time scheduler task with the stored password logs on as a batch job and has those credentials.
        try
        {
            return new ExportStart(StartExportTask(address, outName, arguments, timeout), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (wmiError != null)
            {
                throw new InvalidOperationException($"планировщик заданий: {ex.Message}; WMI: {wmiError.Message}", ex);
            }

            _logger.LogWarning("Task Scheduler on broker {Address} is not usable, starting the export over WMI: {Error}", address, ex.Message);
            StartExportProcess(scope, "powershell.exe " + arguments);
            return new ExportStart(null, ex.Message);
        }
    }

    private sealed record ExportStart(string? TaskName, string? SchedulerError);

    private static void StartExportProcess(ManagementScope scope, string commandLine)
    {
        using var processClass = new ManagementClass(scope, new ManagementPath("Win32_Process"), new ObjectGetOptions());
        using var inParams = processClass.GetMethodParameters("Create");
        inParams["CommandLine"] = commandLine;

        using var outParams = processClass.InvokeMethod("Create", inParams, null);
        uint returnVal = (uint)(outParams["ReturnValue"] ?? 1u);
        if (returnVal != 0)
        {
            throw new InvalidOperationException($"Win32_Process.Create вернул код {returnVal}");
        }
    }

    private const string ExportTaskPrefix = "RemoteAppManager-Export-";
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonPassword = 1;

    private static string ExportTaskName(string outName) => ExportTaskPrefix + Path.GetFileNameWithoutExtension(outName);

    private string StartExportTask(string address, string outName, string arguments, TimeSpan timeout)
    {
        string taskName = ExportTaskName(outName);
        int limitMinutes = (int)Math.Ceiling(timeout.TotalMinutes) + 1;
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>RemoteAppManager: farm structure export, removed after the run</Description></RegistrationInfo>
              <Principals><Principal id="Author"><LogonType>Password</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>true</Hidden>
                <ExecutionTimeLimit>PT{limitMinutes}M</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author"><Exec><Command>powershell.exe</Command><Arguments>{SecurityElement.Escape(arguments)}</Arguments></Exec></Actions>
            </Task>
            """;

        WithTaskFolder(address, folder =>
        {
            DeleteStaleExportTasks(folder, address);
            folder.RegisterTask(taskName, xml, TaskCreateOrUpdate, _config.QualifiedUsername, _config.Password, TaskLogonPassword, null);
            folder.GetTask(taskName).Run(null);
        });

        return taskName;
    }

    private void DeleteExportTask(string address, string taskName) =>
        WithTaskFolder(address, folder =>
        {
            dynamic task = folder.GetTask(taskName);
            task.Stop(0);
            folder.DeleteTask(taskName, 0);
        });

    private void WithTaskFolder(string address, Action<dynamic> action)
    {
        var type = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!;
        dynamic service = Activator.CreateInstance(type)!;
        try
        {
            string account = _config.QualifiedUsername;
            int slash = account.IndexOf('\\');
            string? domain = slash > 0 ? account[..slash] : null;
            string user = slash > 0 ? account[(slash + 1)..] : account;
            service.Connect(address, user, domain, _config.Password);
            action(service.GetFolder("\\"));
        }
        finally
        {
            Marshal.FinalReleaseComObject(service);
        }
    }

    // Tasks left behind when the service stopped in the middle of an export
    private void DeleteStaleExportTasks(dynamic folder, string address)
    {
        try
        {
            var stale = new List<string>();
            foreach (dynamic task in folder.GetTasks(1))
            {
                string name = task.Name;
                int taskState = task.State;
                if (name.StartsWith(ExportTaskPrefix, StringComparison.OrdinalIgnoreCase) && taskState is not (2 or 4) /* queued, running */)
                {
                    stale.Add(name);
                }
            }

            foreach (var name in stale) folder.DeleteTask(name, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Could not clean old export tasks on {Address}: {Error}", address, ex.Message);
        }
    }

    private void CleanupStaleExportFiles(string address, string smbDir, string shareRoot)
    {
        var threshold = DateTime.UtcNow - StaleExportAge;
        bool cleanLegacy;
        lock (_legacyCleanedHosts)
        {
            cleanLegacy = _legacyCleanedHosts.Add(address);
        }

        // Before 1.4.0 the files lived in the root of C:, and abandoned ones were never removed
        var folders = cleanLegacy ? new[] { smbDir, shareRoot + "\\" } : new[] { smbDir };
        foreach (var folder in folders)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "rd_cache_*.json*"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < threshold) File.Delete(file);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogDebug("Could not delete stale export file {File}: {Error}", file, ex.Message);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug("Could not list export files in {Folder}: {Error}", folder, ex.Message);
            }
        }

        if (cleanLegacy)
        {
            try { File.Delete(Path.Combine(shareRoot + "\\", ExportScriptName)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Ignore */ }
        }
    }

    // Hung exports from earlier runs (including the old C:\rd_export.ps1) are stopped, so they cannot accumulate on the broker
    private void TerminateStaleExportProcesses(ManagementScope scope, string address, TimeSpan timeout)
    {
        var query = new SelectQuery("Win32_Process", "Name = 'powershell.exe' AND CommandLine LIKE '%rd[_]export.ps1%'", ["ProcessId", "CreationDate", "CommandLine"]);
        var enumeration = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(10) };
        using var searcher = new ManagementObjectSearcher(scope, query, enumeration);
        using var processes = searcher.Get();

        foreach (ManagementObject proc in processes)
        {
            using (proc)
            {
                try
                {
                    string? created = proc["CreationDate"]?.ToString();
                    if (string.IsNullOrEmpty(created)) continue;

                    var age = DateTime.Now - ManagementDateTimeConverter.ToDateTime(created);
                    if (age < timeout) continue;

                    proc.InvokeMethod("Terminate", [0u]);
                    _logger.LogWarning("Stopped hung export process {Pid} on broker {Address} (running {Minutes:0} min)", proc["ProcessId"], address, age.TotalMinutes);
                }
                catch (ManagementException ex)
                {
                    _logger.LogDebug("Could not stop export process on {Address}: {Error}", address, ex.Message);
                }
            }
        }
    }

    private bool TerminateExportProcess(string address, string outName)
    {
        var scope = new ManagementScope($@"\\{address}\root\cimv2", CreateConnectionOptions(TimeSpan.FromSeconds(10)));
        scope.Connect();

        // outName is generated here (rd_cache_<hex>.json); '_' is a WQL wildcard
        var query = new SelectQuery("Win32_Process", $"Name = 'powershell.exe' AND CommandLine LIKE '%{outName.Replace("_", "[_]")}%'", ["ProcessId", "CommandLine"]);
        using var searcher = new ManagementObjectSearcher(scope, query, new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(10) });
        using var processes = searcher.Get();

        foreach (ManagementObject proc in processes)
        {
            using (proc)
            {
                // The PID may already belong to another process: only our command line is stopped
                if (proc["CommandLine"]?.ToString()?.Contains(outName, StringComparison.OrdinalIgnoreCase) != true) continue;

                proc.InvokeMethod("Terminate", [0u]);
                _logger.LogWarning("Stopped export process {Pid} on broker {Address} after timeout", proc["ProcessId"], address);
                return true;
            }
        }

        return false;
    }

    internal static (RdsSnapshot Snapshot, string BrokerName) ParseBrokerStructure(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string brokerName = Str(root, "Broker");

        var pools = new List<(string Name, string Alias, string Description, byte Type)>();
        foreach (var e in Items(root, "Pools"))
        {
            string name = Str(e, "Name");
            string alias = Str(e, "Alias");
            if (alias.Length == 0) alias = name;
            if (alias.Length == 0) continue;
            pools.Add((name.Length > 0 ? name : alias, alias, Str(e, "Description"), (byte)Math.Clamp(Int(e, "Type"), 0, 255)));
        }

        var collections = new List<RdsCollectionDto>();
        foreach (var pool in pools)
        {
            int poolId = StableId($"pool|{pool.Alias}");

            var hosts = Items(root, "Hosts")
                .Where(e => Str(e, "Collection").Equals(pool.Name, StringComparison.OrdinalIgnoreCase))
                .Select(e => Str(e, "SessionHost"))
                .Where(h => h.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(fqdn => new SessionHostDto
                {
                    Id = StableGuid($"host|{fqdn}"),
                    PoolId = poolId,
                    PoolAlias = pool.Alias,
                    Name = fqdn.Split('.')[0],
                    Fqdn = fqdn,
                    Netbios = fqdn.Split('.')[0].ToUpperInvariant()
                })
                .OrderBy(h => h.Fqdn, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var apps = Items(root, "Apps")
                .Where(e => Str(e, "Collection").Equals(pool.Name, StringComparison.OrdinalIgnoreCase))
                .Select(e => new RemoteAppDto
                {
                    Id = StableGuid($"app|{pool.Alias}|{Str(e, "Alias")}"),
                    PoolId = poolId,
                    PoolAlias = pool.Alias,
                    PoolDisplayName = pool.Name,
                    Alias = Str(e, "Alias"),
                    DisplayName = Str(e, "DisplayName"),
                    ApplicationPath = Str(e, "FilePath"),
                    VirtualPath = Str(e, "FileVirtualPath"),
                    ReqdCmdLine = Str(e, "RequiredCommandLine"),
                    IsVisibleInWebAccess = Bool(e, "ShowInWebAccess"),
                    Folder = Str(e, "FolderName"),
                    AllowedGroups = Strings(e, "UserGroups")
                })
                .Where(a => a.Alias.Length > 0)
                .ToList();

            collections.Add(new RdsCollectionDto
            {
                Id = poolId,
                Alias = pool.Alias,
                DisplayName = pool.Name,
                Description = pool.Description,
                Type = pool.Type,
                Hosts = hosts,
                Apps = apps
            });
        }

        var brokerSessions = Items(root, "Sessions")
            .Select(session => new BrokerSession(
                Str(session, "HostServer"), Str(session, "UserName"), Str(session, "DomainName"),
                Int(session, "SessionId"), Str(session, "State")))
            .Where(session => session.Host.Length > 0 && session.User.Length > 0 && session.Id > 0)
            .DistinctBy(session => (session.Host.ToUpperInvariant(), session.Id))
            .ToLookup(session => session.Host, StringComparer.OrdinalIgnoreCase);

        return (new RdsSnapshot
        {
            Collections = collections.OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase).ToList(),
            BrokerSessions = brokerSessions,
            BrokerSessionsError = Str(root, "SessionsError")
        }, brokerName);
    }

    // ConvertTo-Json in PowerShell 5.1 turns a one-element array into an object: both forms are accepted
    private static IEnumerable<JsonElement> Items(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return [];
        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList(),
            JsonValueKind.Object => [value],
            _ => []
        };
    }

    private static string Str(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString()?.Trim() ?? "",
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
            _ => ""
        };
    }

    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i
        : int.TryParse(Str(e, name), out int parsed) ? parsed : 0;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True ||
                                              (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out bool b) && b));

    private static List<string> Strings(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return [];
        var values = v.ValueKind switch
        {
            JsonValueKind.Array => v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? ""),
            JsonValueKind.String => [v.GetString() ?? ""],
            _ => []
        };
        return values.Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---------- Direct database (non-HA deployments only; HA keeps its data in the shared SQL database) ----------

    private async Task<RdsSnapshot> FetchDirectDatabaseAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(_config.DirectDatabaseConnectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);

        const string sql = """
            SELECT Id, Alias, DisplayName, Description, Type FROM rds.Pool;
            SELECT Id, PoolId, Alias, DisplayName, ApplicationPath, VirtualPath, ReqdCmdLine, IsVisibleInWebAccess, Folder, SecurityDescriptor FROM rds.RemoteApp;
            SELECT Id, PoolId, Name, Fqdn, Netbios, State FROM rds.Target;
            """;

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = _config.CommandTimeoutSeconds };
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);

        var pools = new List<(int Id, string Alias, string DisplayName, string Description, byte Type)>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            pools.Add((reader.GetInt32(0), GetString(reader, 1), GetString(reader, 2), GetString(reader, 3), reader.IsDBNull(4) ? (byte)0 : Convert.ToByte(reader.GetValue(4))));
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var apps = new List<RemoteAppDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            apps.Add(new RemoteAppDto
            {
                Id = reader.GetGuid(0),
                PoolId = reader.GetInt32(1),
                Alias = GetString(reader, 2),
                DisplayName = GetString(reader, 3),
                ApplicationPath = GetString(reader, 4),
                VirtualPath = GetString(reader, 5),
                ReqdCmdLine = GetString(reader, 6),
                IsVisibleInWebAccess = !reader.IsDBNull(7) && reader.GetBoolean(7),
                Folder = GetString(reader, 8),
                SecurityDescriptor = GetString(reader, 9)
            });
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var targets = new List<SessionHostDto>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            targets.Add(new SessionHostDto
            {
                Id = reader.GetGuid(0),
                PoolId = reader.GetInt32(1),
                Name = GetString(reader, 2),
                Fqdn = GetString(reader, 3),
                Netbios = GetString(reader, 4)
            });
        }

        var collections = pools.Select(p =>
        {
            string displayName = string.IsNullOrWhiteSpace(p.DisplayName) ? p.Alias : p.DisplayName;
            return new RdsCollectionDto
            {
                Id = p.Id,
                Alias = p.Alias,
                DisplayName = displayName,
                Description = p.Description,
                Type = p.Type,
                Apps = apps.Where(a => a.PoolId == p.Id).Select(a => a with { PoolAlias = p.Alias, PoolDisplayName = displayName }).ToList(),
                Hosts = targets.Where(t => t.PoolId == p.Id).Select(t => t with { PoolAlias = p.Alias }).ToList()
            };
        }).OrderBy(c => c.DisplayName).ToList();

        return new RdsSnapshot { Collections = collections };
    }

    private static string GetString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : Convert.ToString(reader.GetValue(ordinal)) ?? "";

    // Windows PowerShell 5.1, ASCII only. Reads the farm through the RemoteDesktop module on the active
    // management server; on a standby HA node it only reports which node is active.
    private const string ExportScriptContent = """
        param(
            [Parameter(Mandatory = $true)][string]$OutFile
        )

        $ErrorActionPreference = 'Stop'
        $tmp = $OutFile + '.tmp'

        function Write-Result([string]$text) {
            [System.IO.File]::WriteAllText($tmp, $text, (New-Object System.Text.UTF8Encoding($false)))
            Move-Item -LiteralPath $tmp -Destination $OutFile -Force
        }

        function Get-Text($value) {
            if ($null -eq $value) { return '' }
            return ([string]$value).Trim()
        }

        try {
            $local = [System.Net.Dns]::GetHostEntry([string]$env:COMPUTERNAME).HostName
            Import-Module RemoteDesktop -ErrorAction Stop

            $ha = $null
            try { $ha = Get-RDConnectionBrokerHighAvailability -ConnectionBroker $local -ErrorAction Stop } catch { $ha = $null }

            if ($ha -and $ha.ActiveManagementServer) {
                $active = Get-Text $ha.ActiveManagementServer
                if ($active -ne $local) {
                    Write-Result ('NOT_ACTIVE:' + $active)
                    return
                }
            }

            $pools = @()
            $hosts = @()
            $apps = @()
            $appErrors = @()

            foreach ($c in @(Get-RDSessionCollection -ConnectionBroker $local -ErrorAction Stop)) {
                $name = Get-Text $c.CollectionName
                $description = Get-Text $c.CollectionDescription
                $type = 0
                try { $type = [int]$c.ResourceType } catch { $type = 0 }

                $pools += New-Object PSObject -Property ([ordered]@{
                    Name = $name
                    Alias = Get-Text $c.CollectionAlias
                    Description = $description
                    Type = $type
                })

                foreach ($h in @(Get-RDSessionHost -CollectionName $name -ConnectionBroker $local -ErrorAction Stop)) {
                    $hosts += New-Object PSObject -Property ([ordered]@{
                        Collection = $name
                        SessionHost = Get-Text $h.SessionHost
                        NewConnectionAllowed = Get-Text $h.NewConnectionAllowed
                    })
                }

                # ResourceType is not a reliable filter: RemoteApp collections also report 0, so every collection is asked
                $published = @()
                try { $published = @(Get-RDRemoteApp -CollectionName $name -ConnectionBroker $local -ErrorAction Stop) } catch { $appErrors += ($name + ': ' + $_.Exception.Message) }
                foreach ($a in $published) {
                    $apps += New-Object PSObject -Property ([ordered]@{
                        Collection = $name
                        Alias = Get-Text $a.Alias
                        DisplayName = Get-Text $a.DisplayName
                        FilePath = Get-Text $a.FilePath
                        FileVirtualPath = Get-Text $a.FileVirtualPath
                        RequiredCommandLine = Get-Text $a.RequiredCommandLine
                        CommandLineSetting = Get-Text $a.CommandLineSetting
                        ShowInWebAccess = [bool]$a.ShowInWebAccess
                        FolderName = Get-Text $a.FolderName
                        UserGroups = @($a.UserGroups | Where-Object { $_ } | ForEach-Object { [string]$_ })
                    })
                }
            }

            # A desktop collection may refuse Get-RDRemoteApp; only when nothing was read is it a real failure, not an empty farm
            if ($apps.Count -eq 0 -and $appErrors.Count -gt 0) { throw ('RemoteApp not read: ' + ($appErrors -join '; ')) }

            $sessions = @()
            $sessionsError = ""
            try {
                $sessions = @(Get-RDUserSession -ConnectionBroker $local -ErrorAction Stop | ForEach-Object {
                    [pscustomobject]@{
                        HostServer = Get-Text $_.HostServer
                        UserName = Get-Text $_.UserName
                        DomainName = Get-Text $_.DomainName
                        SessionId = $_.UnifiedSessionId
                        State = Get-Text $_.SessionState
                    }
                })
            } catch { $sessionsError = $_.Exception.Message }

            $result = New-Object PSObject -Property ([ordered]@{
                Broker = $local
                HighAvailability = [bool]$ha
                Pools = $pools
                Hosts = $hosts
                Apps = $apps
                Sessions = $sessions
                SessionsError = $sessionsError
            })

            Write-Result ($result | ConvertTo-Json -Depth 6 -Compress)
        } catch {
            $who = ''
            try {
                $id = [System.Security.Principal.WindowsIdentity]::GetCurrent()
                $admin = (New-Object System.Security.Principal.WindowsPrincipal $id).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
                $who = ' [account ' + $id.Name + ', administrator: ' + $admin + ']'
            } catch { }
            Write-Result ('ERROR: ' + $_.Exception.Message + $who)
        }
        """;
}
