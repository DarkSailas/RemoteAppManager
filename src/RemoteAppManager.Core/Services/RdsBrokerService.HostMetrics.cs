using System.Collections.Concurrent;
using System.Management;
using Microsoft.Extensions.Logging;
using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Services;

public sealed partial class RdsBrokerService
{
    // CollectedUtc - when the values were read; AttemptUtc - last try, including failed ones
    internal sealed record HostMetrics(DateTime? LastBootUtc, IReadOnlyList<HostDiskDto> Disks, DateTime CollectedUtc, DateTime AttemptUtc);

    private static readonly TimeSpan HostMetricsRetention = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HostMetricsQueryTimeout = TimeSpan.FromSeconds(4);

    private readonly ConcurrentDictionary<string, HostMetrics> _hostMetricsCache = new(StringComparer.OrdinalIgnoreCase);

    private async Task RefreshHostMetricsAsync(RdsSnapshot snapshot, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var ttl = TimeSpan.FromSeconds(Math.Max(15, _config.HostMetricsTtlSeconds));
        var due = SelectHostsDueForMetrics(snapshot, _hostMetricsCache, now, ttl);

        if (due.Count > 0)
        {
            await Parallel.ForEachAsync(due, new ParallelOptions
            {
                MaxDegreeOfParallelism = _hostQueries.BackgroundLimit,
                CancellationToken = ct
            }, async (host, token) =>
            {
                try
                {
                    var (lastBootUtc, disks) = await RunHostQueryAsync($"metrics:{host}", host, () => QueryHostMetrics(host),
                        HostMetricsQueryTimeout + TimeSpan.FromMilliseconds(500), token, background: true).ConfigureAwait(false);

                    var stamp = DateTime.UtcNow;
                    _hostMetricsCache[host] = new HostMetrics(lastBootUtc, disks, stamp, stamp);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (ex is HostQuerySkippedException or HostQueryCooldownException) return;

                    _logger.LogWarning("Could not query uptime and disks on host {Host}: {Error}", host, ex.Message);

                    // Remember the attempt, so an unreachable host is retried once per TTL and not on every cycle
                    var stamp = DateTime.UtcNow;
                    _hostMetricsCache.AddOrUpdate(
                        host,
                        _ => new HostMetrics(null, [], DateTime.MinValue, stamp),
                        (_, old) => old with { AttemptUtc = stamp });
                }
            }).ConfigureAwait(false);
        }

        var known = new HashSet<string>(snapshot.Collections.SelectMany(c => c.Hosts).Select(HostAddress), StringComparer.OrdinalIgnoreCase);
        foreach (var key in _hostMetricsCache.Keys)
        {
            if (!known.Contains(key))
            {
                _hostMetricsCache.TryRemove(key, out _);
            }
        }
    }

    private static string HostAddress(SessionHostDto host) =>
        !string.IsNullOrWhiteSpace(host.Fqdn) ? host.Fqdn : host.Name;

    internal static List<string> SelectHostsDueForMetrics(
        RdsSnapshot snapshot,
        IReadOnlyDictionary<string, HostMetrics> metrics,
        DateTime nowUtc,
        TimeSpan ttl)
    {
        return snapshot.Collections
            .SelectMany(c => c.Hosts)
            .Select(HostAddress)
            .Where(InputValidation.IsValidHostName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(h => !metrics.TryGetValue(h, out var m) || nowUtc - m.AttemptUtc >= ttl)
            .ToList();
    }

    internal static void ApplyHostMetrics(
        RdsSnapshot snapshot,
        IReadOnlyDictionary<string, HostMetrics> metrics,
        DateTime nowUtc,
        TimeSpan retention)
    {
        foreach (var collection in snapshot.Collections)
        {
            for (int i = 0; i < collection.Hosts.Count; i++)
            {
                var host = collection.Hosts[i];
                if (metrics.TryGetValue(HostAddress(host), out var m) && nowUtc - m.CollectedUtc <= retention)
                {
                    collection.Hosts[i] = host with { LastBootUtc = m.LastBootUtc, Disks = [.. m.Disks] };
                }
            }
        }
    }

    private (DateTime? LastBootUtc, List<HostDiskDto> Disks) QueryHostMetrics(string host)
    {
        var connectionOptions = new ConnectionOptions
        {
            Username = _config.QualifiedUsername,
            Password = _config.Password,
            Impersonation = ImpersonationLevel.Impersonate,
            Authentication = AuthenticationLevel.PacketPrivacy,
            Timeout = HostMetricsQueryTimeout
        };

        var scope = new ManagementScope($@"\\{host}\root\cimv2", connectionOptions);
        scope.Connect();

        var enumeration = new System.Management.EnumerationOptions { Timeout = HostMetricsQueryTimeout };

        DateTime? lastBootUtc = null;
        using (var searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_OperatingSystem", null, ["LastBootUpTime"]), enumeration))
        using (var systems = searcher.Get())
        {
            foreach (ManagementBaseObject os in systems)
            {
                using (os)
                {
                    string? raw = os["LastBootUpTime"]?.ToString();
                    if (!string.IsNullOrEmpty(raw))
                    {
                        lastBootUtc = ManagementDateTimeConverter.ToDateTime(raw).ToUniversalTime();
                    }
                }
            }
        }

        var disks = new List<HostDiskDto>();
        using (var searcher = new ManagementObjectSearcher(scope, new SelectQuery("Win32_LogicalDisk", "DriveType = 3", ["DeviceID", "Size", "FreeSpace"]), enumeration))
        using (var volumes = searcher.Get())
        {
            foreach (ManagementBaseObject volume in volumes)
            {
                using (volume)
                {
                    long size = Convert.ToInt64(volume["Size"] ?? 0UL);
                    if (size <= 0) continue;

                    disks.Add(new HostDiskDto
                    {
                        Name = volume["DeviceID"]?.ToString() ?? "",
                        SizeBytes = size,
                        FreeBytes = Convert.ToInt64(volume["FreeSpace"] ?? 0UL)
                    });
                }
            }
        }

        disks.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return (lastBootUtc, disks);
    }
}
